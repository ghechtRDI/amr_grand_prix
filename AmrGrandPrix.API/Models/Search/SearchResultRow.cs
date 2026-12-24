namespace AmrGrandPrix.API.Models.Search;

/// <summary>
/// One race result as natural-language search sees it: a row of the <c>search.race_results</c> view.
/// Only fields that are already public on the site belong here — never a date of birth (verified or
/// estimated), email, alternate name, or free-text note.
/// </summary>
public class SearchResultRow
{
    public Guid ResultId { get; set; }
    public Guid RaceId { get; set; }
    public Guid RunnerId { get; set; }
    public string RunnerName { get; set; } = string.Empty;
    public string Series { get; set; } = string.Empty;
    public string Course { get; set; } = string.Empty;
    public int Year { get; set; }
    public DateOnly RaceDate { get; set; }
    public bool IsGrandPrixRace { get; set; }
    public Gender Gender { get; set; }
    public string? AgeCategory { get; set; }
    public bool IsAgeInferred { get; set; }
    public ResultStatus Status { get; set; }
    public TimeSpan? Time { get; set; }
    public int? Place { get; set; }
    public int? PlaceGender { get; set; }
    public bool IsCourseRecord { get; set; }
}

/// <summary>A course with results on record: a row of the <c>search.courses</c> view.</summary>
public class SearchCourse
{
    public Guid RaceVariantId { get; set; }
    public string Series { get; set; } = string.Empty;
    public string Course { get; set; } = string.Empty;
    public List<string> Aliases { get; set; } = new();
    public int DisplayOrder { get; set; }
    public int FirstYear { get; set; }
    public int LastYear { get; set; }
}

/// <summary>
/// One runner's season standing in one Grand Prix division: a row of the
/// <c>search.grand_prix_standings</c> view.
/// </summary>
public class SearchStandingRow
{
    public Guid StandingId { get; set; }
    public Guid RunnerId { get; set; }
    public string RunnerName { get; set; } = string.Empty;
    public int Year { get; set; }
    public Division Division { get; set; }

    /// <summary>Null for the Open divisions.</summary>
    public string? AgeCategory { get; set; }
    public int Rank { get; set; }
    public int TotalPoints { get; set; }

    /// <summary>Whether the season is finalized; otherwise its standings can still change.</summary>
    public bool IsFinal { get; set; }
}

/// <summary>
/// The Grand Prix points a runner scored in one race and division: a row of the
/// <c>search.grand_prix_points</c> view.
/// </summary>
public class SearchPointsRow
{
    public Guid PointsId { get; set; }
    public Guid RunnerId { get; set; }
    public Guid RaceId { get; set; }
    public string Series { get; set; } = string.Empty;
    public string Course { get; set; } = string.Empty;
    public int Year { get; set; }
    public DateOnly RaceDate { get; set; }
    public Division Division { get; set; }
    public string? AgeCategory { get; set; }
    public int Points { get; set; }
    public bool IsRecordBonus { get; set; }
}
