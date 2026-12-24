using System.Text.Json.Serialization;
using AmrGrandPrix.API.Models;

namespace AmrGrandPrix.API.Services.Ask;

public enum ResultSort { Fastest, Slowest, Place, Newest, Oldest }

public enum ResultGrouping { Gender, AgeCategory, Year, Course }

public enum ResultInCommon { Race, Course }

/// <summary>The arguments of the model's <c>search_results</c> tool (snake_case JSON).</summary>
public record ResultSearchArgs
{
    public string? Series { get; init; }
    public string? Course { get; init; }

    /// <summary>Results of any of these people; "me" is the person asking.</summary>
    public List<string>? Runners { get; init; }

    /// <summary>
    /// For comparing people: only races (same day) or courses (any year) all of them finished.
    /// </summary>
    public ResultInCommon? InCommon { get; init; }
    public Gender? Gender { get; init; }
    public List<string>? AgeCategories { get; init; }
    public int? YearFrom { get; init; }
    public int? YearTo { get; init; }
    public ResultStatus Status { get; init; } = ResultStatus.Finished;
    public bool GrandPrixOnly { get; init; }
    public bool GenderWinnersOnly { get; init; }
    public bool CourseRecordsOnly { get; init; }
    public List<ResultGrouping>? GroupBy { get; init; }

    /// <summary>
    /// Rankings are split by gender unless this is set, the question names a gender, or it's about
    /// particular runners. A default here because the model doesn't reliably ask for the split itself.
    /// </summary>
    public bool CombineGenders { get; init; }
    public ResultSort? Sort { get; init; }

    /// <summary>Rows per group. Default 10, or enough for every shared race or course.</summary>
    public int? Limit { get; init; }

    /// <summary>Only each runner's first result (in sort order) within a group.</summary>
    public bool? BestPerRunner { get; init; }
}

/// <summary>A search the model can fix and retry; the message is sent back to it.</summary>
public class ResultSearchException(string message) : Exception(message);

public record ResultSearchResult
{
    /// <summary>What was actually searched, in words, so the reader can spot a misread question.</summary>
    public required IReadOnlyList<string> Filters { get; init; }
    public required IReadOnlyList<ResultSearchGroup> Groups { get; init; }

    /// <summary>
    /// Who finished ahead how often, when two runners' shared races are compared. Counted here
    /// because the model can't be trusted to tally rows.
    /// </summary>
    public string? HeadToHead { get; init; }

    /// <summary>Warnings for the model, e.g. a name that matched several runners.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>
    /// Set when age groups were used and some matching results have a missing or inferred age, so
    /// the age groups may be incomplete.
    /// </summary>
    public bool AgeGroupsMayBeIncomplete { get; init; }
}

public record ResultSearchGroup
{
    /// <summary>Null when the search isn't grouped.</summary>
    public string? Label { get; init; }

    /// <summary>Matches before the limit (and before keeping one result per runner).</summary>
    public required int TotalResults { get; init; }

    /// <summary>Different runners among those matches.</summary>
    public required int TotalRunners { get; init; }
    public required IReadOnlyList<ResultSearchRow> Rows { get; init; }
}

public record ResultSearchRow
{
    public required Guid RaceId { get; init; }
    public required Guid RunnerId { get; init; }
    public required string RunnerName { get; init; }

    /// <summary>Race and course, e.g. "Mount Marathon Race – Adult".</summary>
    public required string RaceName { get; init; }
    public required int Year { get; init; }
    public required Gender Gender { get; init; }
    public string? AgeCategory { get; init; }
    public required ResultStatus Status { get; init; }
    public TimeSpan? Time { get; init; }
    public int? Place { get; init; }
    public int? PlaceGender { get; init; }
    public bool IsCourseRecord { get; init; }
}
