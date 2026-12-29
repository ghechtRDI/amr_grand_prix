using System.Globalization;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Models.DTOs.RaceResults;
using AmrGrandPrix.API.Services.Runners;

namespace AmrGrandPrix.API.Services.ResultsProcessing;

/// <summary>
/// Pairs a re-read file's rows with the results already saved from it, to add split times to them.
/// The runner matching used for new results isn't: it asks who a person is, while here the saved
/// finish time settles it. Pairs that don't agree on both name and time are for an admin to check.
/// </summary>
public static class SplitImportMatcher
{
    /// <param name="CheckReason">Why an admin should confirm the pair; null when it's certain.</param>
    public sealed record Pair(ResultRow Row, RaceResult Result, string? CheckReason);

    private const double SimilarName = 0.8;

    /// <param name="results">Saved results, with their runners.</param>
    /// <param name="nameSimilarity">0 to 1.</param>
    /// <param name="parseFinish">Reads a finish time as saving it did.</param>
    public static List<Pair> Match(
        IReadOnlyList<ResultRow> rows, IReadOnlyList<RaceResult> results,
        Func<string, string, double> nameSimilarity, Func<string?, TimeSpan?> parseFinish)
    {
        var files = rows.Select(r => new FileRow(r, FinishTimes(r, parseFinish))).ToList();
        var saved = results.Select(r => new SavedResult(r, RunnerNames.NameCandidates(r.Runner),
            r.Status == ResultStatus.Finished && r.Time > TimeSpan.Zero ? Seconds(r.Time.Value) : null)).ToList();
        var byName = saved.SelectMany(s => s.Names.Select(n => (Name: n, Saved: s)))
            .ToLookup(x => x.Name, x => x.Saved, StringComparer.OrdinalIgnoreCase);
        var byTime = saved.Where(s => s.Finish != null).ToLookup(s => s.Finish!.Value);

        var pairs = new List<Pair>();
        var paired = (Rows: new HashSet<FileRow>(), Results: new HashSet<SavedResult>());

        IEnumerable<SavedResult> SameName(FileRow row) =>
            byName[RunnerNames.Normalize([row.Row.Name]).FirstOrDefault() ?? ""].Where(s => !paired.Results.Contains(s));
        IEnumerable<SavedResult> SameTime(FileRow row) =>
            row.Finishes.SelectMany(t => byTime[t]).Where(s => !paired.Results.Contains(s));
        double Similarity(FileRow row, SavedResult s) => s.Names.Max(n => nameSimilarity(row.Row.Name, n));

        // Each pass only sees what the more certain ones before it left
        void Pass(Func<FileRow, SavedResult?> find, Func<FileRow, SavedResult, string?> checkReason)
        {
            foreach (var row in files.Where(f => !paired.Rows.Contains(f)))
            {
                if (find(row) is not { } match)
                    continue;
                paired.Rows.Add(row);
                paired.Results.Add(match);
                pairs.Add(new Pair(row.Row, match.Result, checkReason(row, match)));
            }
        }

        Pass(row => SameName(row).FirstOrDefault(s => s.Finish is { } t ? row.Finishes.Contains(t) : row.Finishes.Count == 0),
            (_, _) => null);
        Pass(row => SameTime(row).Select(s => (Saved: s, Score: Similarity(row, s)))
                .Where(m => m.Score >= SimilarName).OrderByDescending(m => m.Score).FirstOrDefault().Saved,
            (_, _) => null);
        Pass(row => Only(SameName(row)),
            (row, s) => $"The finish is {(string.IsNullOrWhiteSpace(row.Row.TimeString) ? "blank" : row.Row.TimeString)} in the file " +
                        $"but {(s.Finish is { } t ? Format(t) : s.Result.Status.ToString())} in the saved results.");
        // e.g. a runner renamed since, or one the AI misspelled. Two people can share a time, so
        // the place has to agree too.
        Pass(row => Only(SameTime(row).Where(s => s.Result.Place > 0 && s.Result.Place == row.Row.Place && SameGender(row, s))),
            (_, _) => "The time and place match, but the name is different.");

        return pairs;
    }

    private static bool SameGender(FileRow row, SavedResult saved) =>
        row.Row.Gender == null || row.Row.Gender == saved.Result.Gender;

    private static SavedResult? Only(IEnumerable<SavedResult> matches) =>
        matches.Distinct().Take(2).ToList() is [var one] ? one : null;

    /// <summary>
    /// The row's finish, read both ways "43:08" can be: an admin may have corrected how it was
    /// first saved.
    /// </summary>
    private static HashSet<long> FinishTimes(ResultRow row, Func<string?, TimeSpan?> parseFinish) =>
        row.Status != ResultStatus.Finished
            ? []
            : new[] { parseFinish(row.TimeString), SplitRules.ParseTime(row.TimeString) }
                .Where(t => t > TimeSpan.Zero).Select(t => Seconds(t!.Value)).ToHashSet();

    private static long Seconds(TimeSpan time) => (long)time.TotalSeconds;

    private static string Format(long seconds) =>
        TimeSpan.FromSeconds(seconds).ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture);

    private sealed class FileRow(ResultRow row, HashSet<long> finishes)
    {
        public ResultRow Row { get; } = row;
        public HashSet<long> Finishes { get; } = finishes;
    }

    private sealed class SavedResult(RaceResult result, List<string> names, long? finish)
    {
        public RaceResult Result { get; } = result;
        public List<string> Names { get; } = names;
        public long? Finish { get; } = finish;
    }
}
