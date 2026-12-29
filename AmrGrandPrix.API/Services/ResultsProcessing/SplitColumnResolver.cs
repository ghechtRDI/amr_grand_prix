using AmrGrandPrix.API.Data;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Models.DTOs.RaceResults;
using Microsoft.EntityFrameworkCore;

namespace AmrGrandPrix.API.Services.ResultsProcessing;

public static class SplitColumnResolver
{
    /// <summary>
    /// Match the upload's split columns to the course's splits, adding new splits for columns that
    /// match none, and remembering each column heading as an alias so the next upload using it maps
    /// itself. Returns the splits by column label, or an error (having changed nothing).
    /// </summary>
    public static async Task<(Dictionary<string, RaceVariantSplit> ByLabel, string? Error)> ResolveAsync(
        ApplicationDbContext context, Guid raceVariantId, IReadOnlyList<ResultRow> rows, IReadOnlyList<SplitColumn> splitColumns)
    {
        var byLabel = new Dictionary<string, RaceVariantSplit>(StringComparer.OrdinalIgnoreCase);

        var timesByLabel = rows
            .SelectMany(r => r.Splits.Where(s => !string.IsNullOrWhiteSpace(s.TimeString)).Select(s => (Row: r, Split: s)))
            .ToLookup(t => t.Split.Label, StringComparer.OrdinalIgnoreCase);
        // A column with no times has nothing to save, so it shouldn't add a split to the course
        var columns = splitColumns.Where(c => timesByLabel.Contains(c.Label)).ToList();
        if (columns.Count == 0)
            return (byLabel, null);

        foreach (var column in columns)
        {
            column.Name = column.Name.Trim();
            if (column.Name.Length is 0 or > RaceVariantSplit.MaxNameLength)
                return (byLabel, $"The \"{column.Label}\" split needs a name of up to {RaceVariantSplit.MaxNameLength} characters");
            var invalid = timesByLabel[column.Label].FirstOrDefault(t => SplitRules.ParseTime(t.Split.TimeString) == null);
            if (invalid.Row != null)
                return (byLabel, $"\"{invalid.Split.TimeString}\" isn't a valid {column.Label} time for {invalid.Row.Name}");
        }

        var ordered = await context.RaceVariantSplits
            .Where(s => s.RaceVariantId == raceVariantId)
            .OrderBy(s => s.DisplayOrder)
            .ToListAsync();
        var added = new List<RaceVariantSplit>();
        var insertAt = 0; // a new split goes right after the column before it in the file
        foreach (var column in columns)
        {
            var split = ordered.FirstOrDefault(s => s.Matches(column.Name, column.Kind));
            if (split == null)
            {
                split = new RaceVariantSplit
                {
                    RaceVariantSplitId = Guid.NewGuid(),
                    RaceVariantId      = raceVariantId,
                    Name               = column.Name,
                    Kind               = column.Kind
                };
                ordered.Insert(insertAt, split);
                added.Add(split);
            }
            insertAt = ordered.IndexOf(split) + 1;

            if (!byLabel.TryAdd(column.Label, split))
                return (byLabel, $"The \"{column.Label}\" split is listed twice");
        }

        // Two columns can share a split (men's and women's sections may word it differently), but
        // not on the same row: a result has one time per split.
        foreach (var row in rows)
        {
            var clash = row.Splits
                .Where(s => !string.IsNullOrWhiteSpace(s.TimeString) && byLabel.ContainsKey(s.Label))
                .GroupBy(s => byLabel[s.Label])
                .FirstOrDefault(g => g.Count() > 1);
            if (clash != null)
                return (byLabel, $"{string.Join(" and ", clash.Select(s => $"\"{s.Label}\""))} are both set to " +
                                 $"\"{clash.Key.Name}\", but {row.Name} has a time in each. Give them different names.");
        }

        foreach (var column in columns)
        {
            var label = column.Label.Trim();
            if (label.Length <= RaceVariantSplit.MaxNameLength && !ordered.Any(s => s.Matches(label, column.Kind)))
                byLabel[column.Label].Aliases = [.. byLabel[column.Label].Aliases, label];
        }
        for (var i = 0; i < ordered.Count; i++)
            ordered[i].DisplayOrder = i;
        context.RaceVariantSplits.AddRange(added);
        return (byLabel, null);
    }
}
