using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AmrGrandPrix.API.Services.LlmExtraction;

/// <summary>
/// Reads a large results file in several LLM calls. One call can't be relied on for ~1,000 rows:
/// its thinking counts toward the output limit and varies widely (26k-82k tokens for the same
/// Mount Marathon file), so some runs were cut off. Every call gets the whole file, so it can tell
/// when a page repeats results listed elsewhere, but outputs only its own pages' rows.
/// </summary>
public static partial class ExtractionParts
{
    /// <summary>Files estimated at or below this many rows are read in one call.</summary>
    public const int MaxRowsInOneCall = 400;
    private const int RowsPerPart = 250;
    private const int LinesPerBlock = 50;

    [GeneratedRegex(@"^--- Page (\d+) ---\r?$", RegexOptions.Multiline)]
    private static partial Regex PageMarker();

    /// <summary>
    /// The file's text (with page markers added if it had none, e.g. a CSV) and the page ranges to
    /// read separately. No ranges means the file is small enough for one call.
    /// </summary>
    public static (string Text, List<(int First, int Last)> Parts) Split(string text)
    {
        if ((ResultRowEstimator.Estimate(text) ?? 0) <= MaxRowsInOneCall)
            return (text, []);

        if (!PageMarker().IsMatch(text))
            text = AddMarkers(text);

        var parts = new List<(int First, int Last)>();
        var markers = PageMarker().Matches(text);
        int? first = null;
        var rows = 0;
        for (var i = 0; i < markers.Count; i++)
        {
            var page = int.Parse(markers[i].Groups[1].Value, CultureInfo.InvariantCulture);
            var end = i + 1 < markers.Count ? markers[i + 1].Index : text.Length;
            first ??= page;
            rows += ResultRowEstimator.Estimate(text[markers[i].Index..end]) ?? 0;
            if (rows < RowsPerPart && i + 1 < markers.Count)
                continue;
            parts.Add((first.Value, page));
            first = null;
            rows = 0;
        }
        return (text, parts.Count > 1 ? parts : []);
    }

    private static string AddMarkers(string text)
    {
        var marked = new StringBuilder();
        foreach (var (block, index) in text.Split('\n').Chunk(LinesPerBlock).Select((b, i) => (b, i)))
            marked.Append(CultureInfo.InvariantCulture, $"--- Page {index + 1} ---\n").AppendJoin('\n', block).Append('\n');
        return marked.ToString();
    }

    /// <summary>Added after the file's text to tell a call which pages are its own.</summary>
    public static string Instruction((int First, int Last) part) =>
        $"""

        ---
        This file is being read in parts, and other calls handle the other pages. Your pages are:
        {string.Join(", ", Enumerable.Range(part.First, part.Last - part.First + 1))}. Output every main result printed on them, from the line
        "--- Page {part.First} ---" to the end of page {part.Last}, including all of page {part.Last}, and nothing from other pages.
        A table may start on an earlier page: take its headings, gender and course from there.
        Label each section's course as if you were reading the whole file: if any part of it is another
        race (e.g. juniors), every section needs its course label, even if these pages hold only one race.
        Use the rest of the file to spot repeats: when the same results are listed more than once, only
        the main listing counts (the overall or gender results, or if there are none, whichever comes
        first in the file). A short list of its own, such as nonbinary runners or "Golden" racers,
        is a main listing too, unless its runners are also in the men's or women's overall list. Output nothing for pages {part.First} to {part.Last} that only repeat it in another view,
        such as age-group results. If none of these pages has a main listing, call extract_results
        with an empty sections array.
        """;

    /// <summary>
    /// Join the parts' extract_results JSON, in file order, into one document of the same shape.
    /// Sections that carried on across a part boundary are rejoined, and a runner that two parts
    /// both output (same course, name, and time) is kept once.
    /// </summary>
    public static string Merge(IEnumerable<string> partsJson)
    {
        var merged = new List<JsonObject>();
        var seen = new HashSet<string>();
        foreach (var json in partsJson)
        {
            var sections = (JsonNode.Parse(json)?["sections"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            // Only against earlier parts: within one part, repeats are left for the admin to see
            var seenInPart = new HashSet<string>();
            foreach (var section in sections)
            {
                UseEarlierHeadings(section, merged);

                var rows = new JsonArray();
                foreach (var row in (section["rows"] as JsonArray)?.OfType<JsonObject>() ?? [])
                {
                    var key = string.Join('|', Text(section["course"]), Text(row["name"]), Text(row["time_string"]), Text(row["status"]));
                    seenInPart.Add(key);
                    if (!seen.Contains(key))
                        rows.Add(row.DeepClone());
                }
                if (rows.Count == 0)
                    continue;

                var continued = merged.LastOrDefault(m => Same(m, section, "gender") && Same(m, section, "course") &&
                                                          Same(m, section, "splits") &&
                                                          // Calls word names differently ("Men (pages 6-8)"); a name
                                                          // matters only when the gender has to come from it
                                                          (Same(m, section, "name") || Text(section["gender"]) != ""));
                if (continued != null)
                {
                    foreach (var row in rows)
                        ((JsonArray)continued["rows"]!).Add(row!.DeepClone());
                    continue;
                }
                section["rows"] = rows;
                merged.Add((JsonObject)section.DeepClone());
            }
            seen.UnionWith(seenInPart);
        }
        return new JsonObject { ["sections"] = new JsonArray([.. merged]) }.ToJsonString();
    }

    [GeneratedRegex(@"(?<![\d:])\d{1,2}:\d{2}(?!\d)")]
    private static partial Regex ClockTime();

    /// <summary>
    /// Page ranges the calls skipped: most lines with a time name nobody in the merged results. (The
    /// LLM now and then leaves out a whole page.) Pages that repeat results listed elsewhere aren't
    /// included, since their runners are in the results.
    /// </summary>
    public static List<(int First, int Last)> SkippedPages(string text, string mergedJson)
    {
        var names = ((JsonNode.Parse(mergedJson)?["sections"] as JsonArray) ?? [])
            .SelectMany(s => (s?["rows"] as JsonArray) ?? [])
            .Select(r => Text(r?["name"]).Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(words => words.Length > 1)
            // As printed "First Last" or "Last, First"
            .SelectMany(words => new[] { Letters(string.Concat(words)), Letters(words[^1] + string.Concat(words[..^1])) })
            .ToHashSet();

        var skipped = new List<(int First, int Last)>();
        var markers = PageMarker().Matches(text);
        for (var i = 0; i < markers.Count; i++)
        {
            var end = i + 1 < markers.Count ? markers[i + 1].Index : text.Length;
            var lines = text[markers[i].Index..end].Split('\n').Where(l => ClockTime().IsMatch(l)).Select(Letters).ToList();
            if (lines.Count < 5 || lines.Count(l => names.Any(l.Contains)) * 2 >= lines.Count)
                continue;

            var page = int.Parse(markers[i].Groups[1].Value, CultureInfo.InvariantCulture);
            if (skipped.Count > 0 && skipped[^1].Last == page - 1)
                skipped[^1] = (skipped[^1].First, page);
            else
                skipped.Add((page, page));
        }
        return skipped;
    }

    // Column layout can put gaps inside names, so compare letters only
    private static string Letters(string value) => string.Concat(value.Where(char.IsLetter)).ToUpperInvariant();

    /// <summary>
    /// Two calls can word the same column heading differently ("Road" / "Road Up"), so splits of the
    /// same number and kinds on the same course take the headings of the first section that had them.
    /// </summary>
    private static void UseEarlierHeadings(JsonObject section, List<JsonObject> merged)
    {
        if (section["splits"] is not JsonArray { Count: > 0 } splits)
            return;
        string Kinds(JsonNode? s) => string.Join(',', (s as JsonArray)?.Select(x => Text(x?["kind"])) ?? []);
        var earlier = merged.FirstOrDefault(m => Same(m, section, "course") && Kinds(m["splits"]) == Kinds(splits));
        if (earlier != null)
            section["splits"] = earlier["splits"]!.DeepClone();
    }

    private static bool Same(JsonObject a, JsonObject b, string property) =>
        a[property] is JsonArray || b[property] is JsonArray
            ? JsonNode.DeepEquals(a[property] ?? new JsonArray(), b[property] ?? new JsonArray())
            : Text(a[property]) == Text(b[property]);

    private static string Text(JsonNode? node) =>
        node is null || node.GetValueKind() == JsonValueKind.Null ? "" : node.ToString().Trim().ToUpperInvariant();
}
