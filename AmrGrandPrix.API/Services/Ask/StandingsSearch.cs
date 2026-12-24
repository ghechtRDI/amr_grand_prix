using System.Text.Json.Serialization;
using AmrGrandPrix.API.Models;

namespace AmrGrandPrix.API.Services.Ask;

public enum StandingsDivision { Overall, AgeGroup }

public enum StandingsSort { Rank, Points }

/// <summary>The arguments of the model's <c>search_standings</c> tool (snake_case JSON).</summary>
public record StandingsSearchArgs
{
    public List<string>? Runners { get; init; }
    public Gender? Gender { get; init; }

    /// <summary>Default overall, or both when looking up runners.</summary>
    public StandingsDivision? Division { get; init; }
    public List<string>? AgeCategories { get; init; }
    public int? YearFrom { get; init; }
    public int? YearTo { get; init; }

    /// <summary>Only standings ranked this high or better, e.g. 1 for season winners.</summary>
    public int? MaxRank { get; init; }

    /// <summary>Points ranks season totals across years instead of listing each year's standings.</summary>
    public StandingsSort Sort { get; init; } = StandingsSort.Rank;
    public int Limit { get; init; } = 10;
}

public record StandingsSearchResult
{
    /// <summary>What was actually searched, in words, so the reader can spot a misread question.</summary>
    public required IReadOnlyList<string> Filters { get; init; }
    public required IReadOnlyList<StandingsSearchGroup> Groups { get; init; }

    /// <summary>Years shown whose standings aren't final and can still change.</summary>
    public IReadOnlyList<int> TentativeYears { get; init; } = [];

    /// <summary>Warnings for the model, e.g. a name that matched several runners.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> Notes { get; init; } = [];
}

public record StandingsSearchGroup
{
    /// <summary>Null for a runner lookup, which is one list.</summary>
    public string? Label { get; init; }

    /// <summary>Matches before the limit.</summary>
    public required int TotalStandings { get; init; }
    public required IReadOnlyList<StandingsSearchRow> Rows { get; init; }
}

public record StandingsSearchRow
{
    public required Guid RunnerId { get; init; }
    public required string RunnerName { get; init; }
    public required int Year { get; init; }
    public required Gender Gender { get; init; }

    /// <summary>Null for the overall (Open) division.</summary>
    public string? AgeCategory { get; init; }
    public required int Rank { get; init; }
    public required int TotalPoints { get; init; }

    /// <summary>Every race the runner scored in, most points first.</summary>
    public required IReadOnlyList<StandingsRacePoints> Races { get; init; }
}

public record StandingsRacePoints
{
    public required Guid RaceId { get; init; }
    public required string RaceName { get; init; }
    public required int Points { get; init; }

    /// <summary>Whether it's one of the best four that make up the season total.</summary>
    public required bool Counted { get; init; }
    public required bool IsRecordBonus { get; init; }
}
