using Microsoft.EntityFrameworkCore;
using AmrGrandPrix.API.Data;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Models.Search;

namespace AmrGrandPrix.API.Services.Ask;

/// <summary>
/// Runs the model's <c>search_results</c> calls against the public search views. Arguments come from
/// a model, so anything unknown or misleading (e.g. ranking times across different courses) is
/// rejected with a message it can act on instead of returning a plausible wrong answer.
/// </summary>
public class ResultSearchService
{
    public const int MaxRowsPerGroup = 25;
    public const int MaxRows = 250;

    /// <summary>Default rows per group when comparing runners, so no shared race is cut off.</summary>
    private const int MaxSharedRows = 100;

    private const string UnknownAge = "Unknown age";

    private readonly SearchDbContext _db;

    public ResultSearchService(SearchDbContext db) => _db = db;

    public Task<List<SearchCourse>> GetCoursesAsync(CancellationToken ct = default) =>
        _db.Courses.AsNoTracking()
            .OrderBy(c => c.Series).ThenBy(c => c.DisplayOrder).ThenBy(c => c.Course)
            .ToListAsync(ct);

    public async Task<ResultSearchResult> SearchAsync(
        ResultSearchArgs args, IReadOnlyList<SearchCourse> courses, Asker? asker = null, CancellationToken ct = default)
    {
        var grouping = (args.GroupBy ?? []).Distinct().ToList();
        var runnerCount = args.Runners?.Count ?? 0;
        var (series, course) = ResolveCourse(args, courses);
        var byCourse = args.InCommon == ResultInCommon.Course;
        var sort = args.Sort ?? (byCourse || (runnerCount == 0 && course != null) ? ResultSort.Fastest : ResultSort.Newest);
        if (byCourse && course is null && !grouping.Contains(ResultGrouping.Course)) grouping.Add(ResultGrouping.Course);
        // DNF/DNS/DQ results have no time or place to rank by
        if (args.Status != ResultStatus.Finished && sort != ResultSort.Oldest) sort = ResultSort.Newest;
        var byTime = sort is ResultSort.Fastest or ResultSort.Slowest;
        if (args.Gender is null && runnerCount == 0 && !args.CombineGenders
            && (byTime || sort == ResultSort.Place) && !grouping.Contains(ResultGrouping.Gender))
            grouping.Add(ResultGrouping.Gender);
        var bestPerRunner = args.BestPerRunner ?? (byTime && runnerCount != 1);
        var limit = args.Limit ?? (args.InCommon is null ? 10 : MaxSharedRows);

        Validate(args, sort, grouping, series, course, courses);
        var runners = await RunnerFilter.ResolveAsync(_db, args.Runners, asker, ct);

        var query = _db.Results.AsNoTracking().Where(r => r.Status == args.Status);
        if (series != null) query = query.Where(r => r.Series == series);
        if (course != null) query = query.Where(r => r.Course == course);
        if (args.Gender is { } gender) query = query.Where(r => r.Gender == gender);
        if (args.YearFrom is { } from) query = query.Where(r => r.Year >= from);
        if (args.YearTo is { } to) query = query.Where(r => r.Year <= to);
        if (args.GrandPrixOnly) query = query.Where(r => r.IsGrandPrixRace);
        if (args.GenderWinnersOnly) query = query.Where(r => r.PlaceGender == 1);
        if (args.CourseRecordsOnly) query = query.Where(r => r.IsCourseRecord);
        if (byTime) query = query.Where(r => r.Time != null);
        if (runners.Count > 0)
        {
            var ids = RunnerFilter.Ids(runners);
            query = query.Where(r => ids.Contains(r.RunnerId));
        }

        var ages = args.AgeCategories ?? [];
        var usesAge = ages.Count > 0 || grouping.Contains(ResultGrouping.AgeCategory);
        var ageGroupsMayBeIncomplete =
            usesAge && await query.AnyAsync(r => r.IsAgeInferred || r.AgeCategory == null, ct);
        if (ages.Count > 0) query = query.Where(r => r.AgeCategory != null && ages.Contains(r.AgeCategory));

        // Grouped, ranked, and trimmed in memory: the whole archive is ~14k small rows, and most
        // searches name a race. Move to window functions if it grows by an order of magnitude.
        var matches = await query.ToListAsync(ct);
        var found = matches.Select(r => r.RunnerId).ToHashSet();
        if (args.InCommon is { } inCommon) matches = KeepShared(matches, runners, inCommon);

        var genderPlace = args.Gender != null || grouping.Contains(ResultGrouping.Gender);
        var groups = matches
            .GroupBy(r => new GroupKey(
                grouping.Contains(ResultGrouping.Course) ? RaceName(r) : null,
                grouping.Contains(ResultGrouping.Year) ? r.Year : null,
                grouping.Contains(ResultGrouping.AgeCategory) ? r.AgeCategory ?? UnknownAge : null,
                grouping.Contains(ResultGrouping.Gender) ? r.Gender : null))
            .OrderBy(g => g.Key.Race, StringComparer.Ordinal)
            .ThenByDescending(g => g.Key.Year)
            .ThenBy(g => AgeOrder(g.Key.Age))
            .ThenBy(g => g.Key.Gender)
            .Select(g =>
            {
                IEnumerable<SearchResultRow> ordered = Order(g, sort, genderPlace);
                if (bestPerRunner) ordered = ordered.DistinctBy(r => r.RunnerId);
                return new ResultSearchGroup
                {
                    Label = g.Key.Label,
                    TotalResults = g.Count(),
                    TotalRunners = g.Select(r => r.RunnerId).Distinct().Count(),
                    Rows = ordered.Take(limit).Select(ToRow).ToList()
                };
            })
            .ToList();

        var rowCount = groups.Sum(g => g.Rows.Count);
        if (rowCount > MaxRows)
            throw new ResultSearchException(
                $"That returns {rowCount} rows; the most is {MaxRows}. Lower limit, group by less, or add filters.");

        return new ResultSearchResult
        {
            Filters = Describe(args, sort, bestPerRunner, series, course, runners),
            Groups = groups,
            HeadToHead = args.InCommon == ResultInCommon.Race ? HeadToHead(matches, runners) : null,
            Notes = RunnerFilter.Notes(runners, found),
            AgeGroupsMayBeIncomplete = ageGroupsMayBeIncomplete
        };
    }

    /// <summary>Only the races or courses where every entry of the runners list has a result.</summary>
    private static List<SearchResultRow> KeepShared(
        List<SearchResultRow> rows, List<RunnerMatch> runners, ResultInCommon inCommon)
    {
        object Key(SearchResultRow r) => inCommon == ResultInCommon.Race ? r.RaceId : (r.Series, r.Course);
        return rows
            .GroupBy(Key)
            .Where(g => runners.All(m => g.Any(r => m.Runners.ContainsKey(r.RunnerId))))
            .SelectMany(g => g)
            .ToList();
    }

    private static string? HeadToHead(List<SearchResultRow> shared, List<RunnerMatch> runners)
    {
        // Only when each name is one person and they're different people
        if (runners.Count != 2 || runners.Any(m => m.Runners.Count != 1) || RunnerFilter.Ids(runners).Count != 2)
            return null;
        var (a, b) = (runners[0].Runners.Single(), runners[1].Runners.Single());
        var pairs = shared
            .Where(r => r.Time != null)
            .GroupBy(r => r.RaceId)
            .Select(g => (A: g.FirstOrDefault(r => r.RunnerId == a.Key)?.Time, B: g.FirstOrDefault(r => r.RunnerId == b.Key)?.Time))
            .Where(p => p.A != null && p.B != null)
            .ToList();
        if (pairs.Count == 0) return null;
        var ties = pairs.Count(p => p.A == p.B);
        return $"Races both finished: {pairs.Count}. {a.Value} was faster in {pairs.Count(p => p.A < p.B)}, " +
               $"{b.Value} in {pairs.Count(p => p.B < p.A)}{(ties > 0 ? $", tied in {ties}" : "")}.";
    }

    private static (string? Series, string? Course) ResolveCourse(ResultSearchArgs args, IReadOnlyList<SearchCourse> courses)
    {
        if (string.IsNullOrWhiteSpace(args.Series))
        {
            if (!string.IsNullOrWhiteSpace(args.Course))
                throw new ResultSearchException("course needs a series.");
            return (null, null);
        }

        var inSeries = courses.Where(c => Same(c.Series, args.Series)).ToList();
        if (inSeries.Count == 0)
            throw new ResultSearchException(
                $"No race named \"{args.Series}\". Use one of: {string.Join("; ", courses.Select(c => c.Series).Distinct())}.");
        if (string.IsNullOrWhiteSpace(args.Course))
            return (inSeries[0].Series, inSeries.Count == 1 ? inSeries[0].Course : null);

        var match = inSeries.FirstOrDefault(c => Same(c.Course, args.Course))
                    ?? inSeries.FirstOrDefault(c => c.Aliases.Any(a => Same(a, args.Course)))
                    ?? throw new ResultSearchException(
                        $"{inSeries[0].Series} has no course \"{args.Course}\". Use one of: {string.Join("; ", inSeries.Select(c => c.Course))}.");
        return (match.Series, match.Course);
    }

    private static void Validate(
        ResultSearchArgs args, ResultSort sort, List<ResultGrouping> grouping,
        string? series, string? course, IReadOnlyList<SearchCourse> courses)
    {
        if (args.Limit is < 1 or > MaxRowsPerGroup)
            throw new ResultSearchException($"limit must be 1 to {MaxRowsPerGroup}.");
        if (args.YearFrom > args.YearTo)
            throw new ResultSearchException("year_from is after year_to.");
        ValidateAgeCategories(args.AgeCategories ?? []);
        if (args.InCommon != null && (args.Runners?.Count ?? 0) < 2)
            throw new ResultSearchException("in_common compares people: list two or more in runners.");

        // Times on different courses can't be ranked against each other
        if (sort is ResultSort.Fastest or ResultSort.Slowest && course == null && !grouping.Contains(ResultGrouping.Course))
        {
            if (series == null)
                throw new ResultSearchException("Times on different races can't be compared: set series, or add course to group_by.");
            var names = courses.Where(c => c.Series == series).Select(c => c.Course).ToList();
            throw new ResultSearchException(
                $"{series} has several courses ({string.Join("; ", names)}) whose times can't be compared: set course, or add course to group_by.");
        }
    }

    internal static void ValidateAgeCategories(IEnumerable<string> categories)
    {
        if (categories.Any(a => GrandPrixConstants.AgeCategories.All(c => c.Name != a)))
            throw new ResultSearchException(
                $"Unknown age category. Use one of: {string.Join(", ", GrandPrixConstants.AgeCategories.Select(c => c.Name))}.");
    }

    private static IEnumerable<SearchResultRow> Order(IEnumerable<SearchResultRow> rows, ResultSort sort, bool genderPlace) => (sort switch
    {
        ResultSort.Fastest => rows.OrderBy(r => r.Time).ThenBy(r => r.RaceDate),
        ResultSort.Slowest => rows.OrderByDescending(r => r.Time).ThenBy(r => r.RaceDate),
        ResultSort.Place => rows.OrderBy(r => (genderPlace ? r.PlaceGender : r.Place) ?? int.MaxValue).ThenByDescending(r => r.RaceDate),
        ResultSort.Oldest => rows.OrderBy(r => r.RaceDate).ThenBy(r => r.Place ?? int.MaxValue),
        _ => rows.OrderByDescending(r => r.RaceDate).ThenBy(r => r.Place ?? int.MaxValue)
    }).ThenBy(r => r.RunnerName, StringComparer.Ordinal);

    private static List<string> Describe(
        ResultSearchArgs args, ResultSort sort, bool bestPerRunner, string? series, string? course, List<RunnerMatch> runners)
    {
        var filters = new List<string> { series is null ? "All races" : RaceName(series, course) };
        if (series != null && course is null) filters[0] = series;
        if (runners.Count > 0) filters.Add(RunnerFilter.Describe(runners));
        if (args.InCommon is { } inCommon) filters.Add(inCommon == ResultInCommon.Race ? "Races in common" : "Courses in common");
        if (args.Gender != null) filters.Add(args.Gender.ToString()!);
        if (args.AgeCategories is { Count: > 0 } ages) filters.Add($"Age {string.Join(", ", ages)}");
        if (DescribeYears(args.YearFrom, args.YearTo) is { } years) filters.Add(years);
        if (args.Status != ResultStatus.Finished) filters.Add(args.Status.ToString());
        if (args.GrandPrixOnly) filters.Add("Grand Prix races");
        if (args.GenderWinnersOnly) filters.Add("Winners by gender");
        if (args.CourseRecordsOnly) filters.Add("Course records");
        filters.Add(sort switch
        {
            ResultSort.Fastest => "Fastest first",
            ResultSort.Slowest => "Slowest first",
            ResultSort.Place => "By place",
            ResultSort.Oldest => "Oldest first",
            _ => "Newest first"
        });
        if (bestPerRunner) filters.Add("One result per runner");
        return filters;
    }

    internal static string? DescribeYears(int? from, int? to) => (from, to) switch
    {
        (null, null) => null,
        (null, _) => $"Through {to}",
        (_, null) => $"{from} on",
        _ => from == to ? $"{from}" : $"{from}–{to}"
    };

    private static ResultSearchRow ToRow(SearchResultRow r) => new()
    {
        RaceId = r.RaceId,
        RunnerId = r.RunnerId,
        RunnerName = r.RunnerName,
        RaceName = RaceName(r),
        Year = r.Year,
        Gender = r.Gender,
        AgeCategory = r.AgeCategory,
        Status = r.Status,
        Time = r.Time,
        Place = r.Place,
        PlaceGender = r.PlaceGender,
        IsCourseRecord = r.IsCourseRecord
    };

    private static string RaceName(SearchResultRow r) => RaceName(r.Series, r.Course);

    internal static string RaceName(string series, string? course) =>
        course is null or RaceVariant.StandardName ? series : $"{series} – {course}";

    private static bool Same(string a, string b) => string.Equals(a, b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static int AgeOrder(string? category)
    {
        var index = GrandPrixConstants.AgeCategories.FindIndex(c => c.Name == category);
        return index < 0 ? int.MaxValue : index;
    }

    private sealed record GroupKey(string? Race, int? Year, string? Age, Gender? Gender)
    {
        public string? Label
        {
            get
            {
                var parts = new[] { Race, Year?.ToString(), Age, Gender?.ToString() }.Where(p => p != null).ToList();
                return parts.Count == 0 ? null : string.Join(" · ", parts);
            }
        }
    }
}
