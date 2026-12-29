namespace AmrGrandPrix.API.Models.DTOs.RaceResults;

/// <summary>
/// Represents a processed result row with validation
/// </summary>
public class ResultRow
{
    public int RowNumber { get; set; }
    public string Name { get; set; } = string.Empty;
    public int? Age { get; set; }

    /// <summary>
    /// Age category (e.g. "40-49"), set when only a category was reported instead of an exact age
    /// </summary>
    public string? AgeCategory { get; set; }
    public int? Place { get; set; }
    public string? TimeString { get; set; }
    public TimeSpan? Time { get; set; }
    public Gender? Gender { get; set; }
    public int? Bib { get; set; }
    public ResultStatus Status { get; set; } = ResultStatus.Finished;
    public string? Notes { get; set; }

    /// <summary>
    /// The row's split times, in the file's column order. Columns the runner has no time for are
    /// included with a null time during review.
    /// </summary>
    public List<ResultRowSplit> Splits { get; set; } = new();

    /// <summary>
    /// Course/event variant this row's source section was tagged with (e.g. "Full Monty",
    /// "Junior 1-Mile"), as detected by the LLM — rewritten to the canonical variant name when it
    /// matches a known variant or alias. Null when the uploaded document describes only one race.
    /// Used only during upload review to group rows and route them to the correct Race — not
    /// persisted on the saved RaceResult.
    /// </summary>
    public string? CourseVariant { get; set; }

    /// <summary>
    /// The series variant <see cref="CourseVariant"/> resolved to, or null if it matched none
    /// (a new variant) or no course was detected.
    /// </summary>
    public Guid? RaceVariantId { get; set; }

    /// <summary>
    /// Validation issues found for this row
    /// </summary>
    public List<ValidationIssue> ValidationIssues { get; set; } = new();

    /// <summary>
    /// Possible runner matches from existing database
    /// </summary>
    public List<RunnerMatchDto>? RunnerMatches { get; set; }

    /// <summary>
    /// Selected runner ID (if matched to existing runner)
    /// </summary>
    public Guid? MatchedRunnerId { get; set; }

    /// <summary>
    /// When matched to an existing runner whose estimated birth date range doesn't fit this row's
    /// exact age, whether to replace the range with the one this age implies (otherwise the
    /// contradicting age is ignored). Never affects a verified date of birth.
    /// </summary>
    public bool UpdateRunnerAge { get; set; }

    /// <summary>
    /// Marks this result as a new course record (saved as <see cref="RaceResult.IsNewRecord"/>).
    /// Only allowed on the gender winner of the race the row is saved to — see
    /// <see cref="Services.ResultsProcessing.CourseRecordRules"/>.
    /// </summary>
    public bool IsCourseRecord { get; set; }
}

/// <summary>
/// One split time on a row being reviewed
/// </summary>
public class ResultRowSplit
{
    /// <summary>The split's column heading in the file (see <see cref="SplitColumn.Label"/>).</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>As detected by the LLM; on save, <see cref="SplitColumn.Kind"/> is what counts.</summary>
    public SplitKind Kind { get; set; }

    public string? TimeString { get; set; }
}

/// <summary>
/// Represents a validation issue with a result row
/// </summary>
public class ValidationIssue
{
    public string Field { get; set; } = string.Empty;
    public ValidationSeverity Severity { get; set; }
    public string Message { get; set; } = string.Empty;
}

/// <summary>
/// Severity levels for validation issues
/// </summary>
public enum ValidationSeverity
{
    Info,
    Warning,
    Error
}
