using System.Globalization;
using System.Text.RegularExpressions;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Models.DTOs.RaceResults;

namespace AmrGrandPrix.API.Services.ResultsProcessing;

/// <summary>
/// Reading and sanity-checking split times. PDF text has no cell boundaries, so when a runner is
/// missing a split the times after it slide left and can be read into the wrong column; the
/// arithmetic between splits and the finish time catches that.
/// </summary>
public static partial class SplitRules
{
    /// <summary>Files round each time separately, so sums can be off by a second or so.</summary>
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(2);

    [GeneratedRegex(@"^(?:(\d{1,2}):)?(\d{1,3}):(\d{2})(?:[.,](\d{1,7}))?$")]
    private static partial Regex TimePattern();

    /// <summary>
    /// Parse a split time. Unlike <see cref="ResultsProcessingService.ParseTime"/>, two fields are
    /// always MM:SS ("17:22" is 17 minutes): splits are routinely under 24 minutes, where the
    /// H:MM reading would otherwise win. "36:48:00" is 36:48 too: Excel exports MM:SS that way, and
    /// no split takes 10 hours. Null if it isn't a valid time (e.g. "19:82").
    /// </summary>
    public static TimeSpan? ParseTime(string? value)
    {
        var match = TimePattern().Match(value?.Trim() ?? "");
        if (!match.Success)
            return null;

        static int Int(Group g) => g.Success ? int.Parse(g.Value, CultureInfo.InvariantCulture) : 0;
        var (hours, minutes, seconds) = (Int(match.Groups[1]), Int(match.Groups[2]), Int(match.Groups[3]));
        if (seconds > 59 || (match.Groups[1].Success && minutes > 59))
            return null;

        var ticks = match.Groups[4].Success
            ? long.Parse(match.Groups[4].Value.PadRight(7, '0'), CultureInfo.InvariantCulture)
            : 0;
        if (hours >= 10 && seconds == 0 && ticks == 0)
            return new TimeSpan(0, hours, minutes);
        return new TimeSpan(hours, minutes, seconds) + TimeSpan.FromTicks(ticks);
    }

    /// <summary>
    /// Add a warning to rows of one section whose splits don't add up. A rule most of the section
    /// breaks isn't one this file follows (e.g. columns not in course order), so it's ignored.
    /// </summary>
    public static void FlagInconsistentSplits(IReadOnlyList<ResultRow> rows)
    {
        var columns = rows.SelectMany(r => r.Splits).Select(s => (s.Label, s.Kind)).Distinct().ToList();
        if (columns.Count == 0)
            return;

        var elapsed = columns.Where(c => c.Kind == SplitKind.Elapsed).Select(c => c.Label).ToList();
        var timed = rows.Select(r => new TimedRow(r)).ToList();

        FlagUnlessCommon(timed, r => OutOfOrder(r, elapsed));
        foreach (var segment in columns.Where(c => c.Kind == SplitKind.Segment).Select(c => c.Label))
            FlagSegment(timed, segment, elapsed);
    }

    private static void FlagUnlessCommon(List<TimedRow> rows, Func<TimedRow, string?> check)
    {
        var found = rows.Select(r => (Row: r, Message: check(r))).Where(f => f.Message != null).ToList();
        if (found.Count * 2 > rows.Count)
            return;
        foreach (var (row, message) in found)
            row.Warn(message!);
    }

    private static string? OutOfOrder(TimedRow row, List<string> elapsed)
    {
        (string Label, TimeSpan Time)? previous = null;
        foreach (var label in elapsed)
        {
            if (row[label] is not { } time)
                continue;
            if (time > row.Finish + Tolerance)
                return $"{label} ({Format(time)}) is later than the finish ({Format(row.Finish!.Value)}). Check the splits.";
            if (previous is { } p && time < p.Time)
                return $"{label} ({Format(time)}) is earlier than {p.Label} ({Format(p.Time)}). Check the splits.";
            previous = (label, time);
        }
        return null;
    }

    /// <summary>
    /// Work out which two points a leg runs between (e.g. "Down" is from "Up" to the finish) from
    /// what holds for most rows, then flag the rows where it doesn't.
    /// </summary>
    private static void FlagSegment(List<TimedRow> rows, string segment, List<string> elapsed)
    {
        // null stands for the start (as "from") or the finish (as "to")
        var points = elapsed.Cast<string?>().ToList();
        var best = (from fromLabel in points.Prepend(null)
                    from toLabel in points.Append(null)
                    where fromLabel != toLabel || fromLabel == null
                    let checkable = rows.Where(r => r[segment] != null && r.From(fromLabel) != null && r.To(toLabel) != null).ToList()
                    let agreeing = checkable.Count(r => Close(r.To(toLabel)!.Value - r.From(fromLabel)!.Value, r[segment]!.Value))
                    where agreeing >= 3 && agreeing * 2 > checkable.Count
                    orderby agreeing descending
                    select new { From = fromLabel, To = toLabel }).FirstOrDefault();
        if (best == null)
            return;

        foreach (var row in rows)
        {
            if (row[segment] is not { } time)
                continue;
            var from = row.From(best.From);
            var to = row.To(best.To);
            var leg = $"{best.From ?? "the start"} to {best.To ?? "the finish"}";

            if (from != null && to != null)
            {
                if (!Close(to.Value - from.Value, time))
                    row.Warn($"{segment} ({Format(time)}) doesn't match the time from {leg}. Check the splits.");
                continue;
            }

            // One end is blank: if its implied time is sitting under another split, it was read
            // into the wrong column.
            var (blank, implied) = from == null ? (best.From, to - time) : (best.To, from + time);
            if (blank != null && implied is { } expected &&
                elapsed.FirstOrDefault(l => row[l] is { } other && Close(other, expected)) is { } holder)
                row.Warn($"{holder} ({Format(row[holder]!.Value)}) looks like the {blank} time read into the wrong column. Check the splits.");
        }
    }

    private static bool Close(TimeSpan a, TimeSpan b) => (a - b).Duration() <= Tolerance;

    private static string Format(TimeSpan time) =>
        time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture);

    private sealed class TimedRow
    {
        private readonly ResultRow _row;
        private readonly Dictionary<string, TimeSpan?> _times;

        public TimedRow(ResultRow row)
        {
            _row = row;
            _times = row.Splits.ToDictionary(s => s.Label, s => ParseTime(s.TimeString));
            Finish = row.Status == ResultStatus.Finished ? ParseTime(row.TimeString) : null;
        }

        public TimeSpan? Finish { get; }
        public TimeSpan? this[string label] => _times.GetValueOrDefault(label);
        public TimeSpan? From(string? label) => label == null ? TimeSpan.Zero : this[label];
        public TimeSpan? To(string? label) => label == null ? Finish : this[label];

        public void Warn(string message) => _row.ValidationIssues.Add(new()
        {
            Field = "Splits", Severity = ValidationSeverity.Warning, Message = message
        });
    }
}
