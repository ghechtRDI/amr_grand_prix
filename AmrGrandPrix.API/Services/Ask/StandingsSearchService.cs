using Microsoft.EntityFrameworkCore;
using AmrGrandPrix.API.Data;
using AmrGrandPrix.API.Models;
using AmrGrandPrix.API.Models.Search;

namespace AmrGrandPrix.API.Services.Ask;

/// <summary>
/// Runs the model's <c>search_standings</c> calls: Grand Prix season standings with the race points
/// behind them. Like <see cref="ResultSearchService"/>, it rejects anything it can't answer properly.
/// </summary>
public class StandingsSearchService
{
    public const int MaxRowsPerGroup = 25;
    public const int MaxRows = 100;

    private readonly SearchDbContext _db;

    public StandingsSearchService(SearchDbContext db) => _db = db;

    /// <summary>Years with Grand Prix standings, oldest first.</summary>
    public Task<List<int>> GetYearsAsync(CancellationToken ct = default) =>
        _db.Standings.Select(s => s.Year).Distinct().OrderBy(y => y).ToListAsync(ct);

    public async Task<StandingsSearchResult> SearchAsync(StandingsSearchArgs args, Asker? asker, CancellationToken ct = default)
    {
        var ages = args.AgeCategories ?? [];
        Validate(args, ages);
        var runners = await RunnerFilter.ResolveAsync(_db, args.Runners, asker, ct);
        var lookup = runners.Count > 0;
        var division = args.Division
                       ?? (ages.Count > 0 ? StandingsDivision.AgeGroup : lookup ? null : StandingsDivision.Overall);

        var divisions = Enum.GetValues<Gender>()
            .Where(g => args.Gender is null || g == args.Gender)
            .SelectMany(g => division switch
            {
                StandingsDivision.Overall => new[] { GrandPrixConstants.GetOpenDivision(g) },
                StandingsDivision.AgeGroup => [GrandPrixConstants.GetAgeDivision(g)],
                _ => [GrandPrixConstants.GetOpenDivision(g), GrandPrixConstants.GetAgeDivision(g)]
            })
            .ToList();

        var query = _db.Standings.AsNoTracking().Where(s => divisions.Contains(s.Division));
        if (ages.Count > 0) query = query.Where(s => s.AgeCategory != null && ages.Contains(s.AgeCategory));
        if (args.YearFrom is { } from) query = query.Where(s => s.Year >= from);
        if (args.YearTo is { } to) query = query.Where(s => s.Year <= to);
        if (args.MaxRank is { } maxRank) query = query.Where(s => s.Rank <= maxRank);
        if (lookup)
        {
            var ids = RunnerFilter.Ids(runners);
            query = query.Where(s => ids.Contains(s.RunnerId));
        }
        var matches = await query.ToListAsync(ct);

        // Points only compare within a division, so each list holds one (a runner lookup keeps
        // all of a runner's standings together and names the division on each row instead)
        var byPoints = args.Sort == StandingsSort.Points;
        var groups = matches
            .GroupBy(s => new GroupKey(
                lookup || byPoints ? null : s.Year,
                lookup && !byPoints ? null : s.AgeCategory ?? "Overall",
                lookup ? null : GenderOf(s.Division)))
            .OrderByDescending(g => g.Key.Year)
            .ThenBy(g => AgeOrder(g.Key.Division))
            .ThenBy(g => g.Key.Gender)
            .Select(g => (
                g.Key.Label,
                Total: g.Count(),
                Rows: (byPoints
                        ? g.OrderByDescending(s => s.TotalPoints).ThenBy(s => s.Year)
                        : g.OrderByDescending(s => s.Year).ThenBy(s => AgeOrder(s.AgeCategory)).ThenBy(s => s.Rank))
                    .ThenBy(s => s.RunnerName, StringComparer.Ordinal)
                    .Take(args.Limit)
                    .ToList()))
            .ToList();

        var shown = groups.SelectMany(g => g.Rows).ToList();
        if (shown.Count > MaxRows)
            throw new ResultSearchException(
                $"That returns {shown.Count} rows; the most is {MaxRows}. Lower limit, or set the year, gender, or age category.");
        var points = await GetPointsAsync(shown, ct);

        return new StandingsSearchResult
        {
            Filters = Describe(args, division, ages, runners),
            Groups = groups
                .Select(g => new StandingsSearchGroup
                {
                    Label = g.Label,
                    TotalStandings = g.Total,
                    Rows = g.Rows.Select(s => ToRow(s, points[PointsKey(s.RunnerId, s.Year, s.Division, s.AgeCategory)])).ToList()
                })
                .ToList(),
            TentativeYears = shown.Where(s => !s.IsFinal).Select(s => s.Year).Distinct().Order().ToList(),
            Notes = RunnerFilter.Notes(runners, matches.Select(s => s.RunnerId).ToHashSet())
        };
    }

    private async Task<ILookup<(Guid, int, Division, string?), SearchPointsRow>> GetPointsAsync(
        List<SearchStandingRow> standings, CancellationToken ct)
    {
        var runnerIds = standings.Select(s => s.RunnerId).Distinct().ToList();
        var years = standings.Select(s => s.Year).Distinct().ToList();
        var points = await _db.Points.AsNoTracking()
            .Where(p => runnerIds.Contains(p.RunnerId) && years.Contains(p.Year))
            .ToListAsync(ct);
        return points.ToLookup(p => PointsKey(p.RunnerId, p.Year, p.Division, p.AgeCategory));
    }

    private static (Guid, int, Division, string?) PointsKey(Guid runnerId, int year, Division division, string? ageCategory) =>
        (runnerId, year, division, ageCategory);

    private static void Validate(StandingsSearchArgs args, List<string> ages)
    {
        if (args.Limit is < 1 or > MaxRowsPerGroup)
            throw new ResultSearchException($"limit must be 1 to {MaxRowsPerGroup}.");
        if (args.YearFrom > args.YearTo)
            throw new ResultSearchException("year_from is after year_to.");
        if (args.MaxRank < 1)
            throw new ResultSearchException("max_rank must be 1 or more.");
        ResultSearchService.ValidateAgeCategories(ages);
        if (ages.Count > 0 && args.Division == StandingsDivision.Overall)
            throw new ResultSearchException("The overall division has no age categories: use division age_group.");
    }

    private static List<string> Describe(
        StandingsSearchArgs args, StandingsDivision? division, List<string> ages, List<RunnerMatch> runners)
    {
        var filters = new List<string> { "Grand Prix standings" };
        if (runners.Count > 0) filters.Add(RunnerFilter.Describe(runners));
        if (division == StandingsDivision.Overall) filters.Add("Overall");
        else if (ages.Count > 0) filters.Add($"Age {string.Join(", ", ages)}");
        else if (division == StandingsDivision.AgeGroup) filters.Add("Age groups");
        if (args.Gender != null) filters.Add(args.Gender.ToString()!);
        if (ResultSearchService.DescribeYears(args.YearFrom, args.YearTo) is { } years) filters.Add(years);
        if (args.MaxRank is { } maxRank) filters.Add(maxRank == 1 ? "Winners" : $"Top {maxRank}");
        if (args.Sort == StandingsSort.Points) filters.Add("Most points first");
        return filters;
    }

    private static StandingsSearchRow ToRow(SearchStandingRow s, IEnumerable<SearchPointsRow> points) => new()
    {
        RunnerId = s.RunnerId,
        RunnerName = s.RunnerName,
        Year = s.Year,
        Gender = GenderOf(s.Division),
        AgeCategory = s.AgeCategory,
        Rank = s.Rank,
        TotalPoints = s.TotalPoints,
        // Same best-four selection as the standings breakdown (ties broken by race date)
        Races = points
            .OrderByDescending(p => p.Points).ThenBy(p => p.RaceDate)
            .Select((p, i) => new StandingsRacePoints
            {
                RaceId = p.RaceId,
                RaceName = ResultSearchService.RaceName(p.Series, p.Course),
                Points = p.Points,
                Counted = i < GrandPrixConstants.BestRacesCounted,
                IsRecordBonus = p.IsRecordBonus
            })
            .ToList()
    };

    private static Gender GenderOf(Division division) => division switch
    {
        Division.OpenMale or Division.AgeMale => Gender.Male,
        Division.OpenFemale or Division.AgeFemale => Gender.Female,
        _ => Gender.Nonbinary
    };

    /// <summary>Overall (no category) first, then youngest to oldest.</summary>
    private static int AgeOrder(string? category) => GrandPrixConstants.AgeCategories.FindIndex(c => c.Name == category);

    private sealed record GroupKey(int? Year, string? Division, Gender? Gender)
    {
        public string? Label
        {
            get
            {
                var parts = new[] { Year?.ToString(), Division, Gender?.ToString() }.Where(p => p != null).ToList();
                return parts.Count == 0 ? null : string.Join(" · ", parts);
            }
        }
    }
}
