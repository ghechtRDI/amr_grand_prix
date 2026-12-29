using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace AmrGrandPrix.API.Models.DTOs.RaceResults;

public class UploadResultsRequest
{
    /// <summary>The race to upload to. Omitted for a multi-variant upload (<see cref="IncludedVariantIds"/>).</summary>
    public Guid? RaceId { get; set; }

    /// <summary>
    /// With <see cref="IncludedVariantIds"/> and no <see cref="RaceId"/>: the series and date the
    /// file covers. Each variant's race is created when its reviewed results are saved.
    /// </summary>
    public Guid? RaceSeriesId { get; set; }
    public DateOnly? RaceDate { get; set; }

    public IFormFile File { get; set; } = null!;

    /// <summary>
    /// Comma-separated course/variant names already known for this event (e.g. from other race
    /// instances in the same series), used to hint the LLM when this file covers multiple
    /// variants at once. Optional.
    /// </summary>
    public string? KnownVariants { get; set; }

    /// <summary>
    /// The series variants the admin says this file contains (a multi-variant upload). The LLM is
    /// told the list is complete, and sections are only routed to these variants.
    /// </summary>
    public List<Guid> IncludedVariantIds { get; set; } = new();
}

public class UploadResultsResponse
{
    public Guid UploadBatchId { get; set; }
    public List<ResultRow> ParsedResults { get; set; } = new();
    public int TotalRows { get; set; }
    public int ValidRows { get; set; }
    public int RowsWithIssues { get; set; }
}

/// <summary>202 response to an upload: extraction runs in the background, poll its status.</summary>
public class UploadAcceptedResponse
{
    public Guid UploadBatchId { get; set; }
    public int? ExpectedRows { get; set; }
}

public enum ExtractionState
{
    /// <summary>Waiting behind another upload's extraction.</summary>
    Queued,
    /// <summary>The LLM is extracting results.</summary>
    Extracting,
    /// <summary>Done; <see cref="UploadStatusResponse.Result"/> holds the parsed results.</summary>
    Ready,
    Failed
}

/// <summary>Progress of a background extraction (GET api/results/upload/{id}).</summary>
public class UploadStatusResponse
{
    public Guid UploadBatchId { get; set; }
    public ExtractionState State { get; set; }
    /// <summary>Result rows the LLM has written so far (live while extracting).</summary>
    public int RowsExtracted { get; set; }
    /// <summary>Rough number of result rows in the file; null if it couldn't be estimated.</summary>
    public int? ExpectedRows { get; set; }
    public string? Error { get; set; }
    public UploadResultsResponse? Result { get; set; }
}

public class ResumeBatchResponse
{
    public Guid UploadBatchId { get; set; }
    /// <summary>Null (with <see cref="RaceVariantId"/>) for a pending multi-variant upload.</summary>
    public Guid? RaceId { get; set; }
    public string RaceName { get; set; } = string.Empty;
    public DateOnly RaceDate { get; set; }
    public bool IsGrandPrixRace { get; set; }
    public Guid RaceSeriesId { get; set; }
    public Guid? RaceVariantId { get; set; }
    public string? CourseVariant { get; set; }
    /// <summary>Variants a pending multi-variant upload covers; empty for a single-race upload.</summary>
    public List<Guid> IncludedVariantIds { get; set; } = new();
    public List<string> IncludedVariantNames { get; set; } = new();
    public string FileName { get; set; } = string.Empty;
    public List<ResultRow> ParsedResults { get; set; } = new();
    public int TotalRows { get; set; }
    public int ValidRows { get; set; }
    public int RowsWithIssues { get; set; }

    /// <summary>
    /// The admin's saved Data Review draft (see <see cref="UploadBatch.ReviewDraftJson"/>), returned
    /// as-is for the client to restore; null when no draft has been saved.
    /// </summary>
    public JsonElement? ReviewDraft { get; set; }
    public DateTime? ReviewDraftSavedAt { get; set; }
}

public class SaveReviewDraftResponse
{
    public DateTime SavedAt { get; set; }
}

public class SaveResultsRequest
{
    /// <summary>
    /// The batch to save against. Leave null (and set <see cref="SourceUploadBatchId"/> instead)
    /// when saving an additional course-variant group split out of one upload into a different
    /// race — the server will clone a new batch from the source for audit lineage.
    /// </summary>
    public Guid? UploadBatchId { get; set; }

    /// <summary>
    /// When <see cref="UploadBatchId"/> is null, the original batch to clone audit fields
    /// (raw LLM JSON, model, token counts, file name/type) from for this group's new batch.
    /// </summary>
    public Guid? SourceUploadBatchId { get; set; }

    public Guid RaceId { get; set; }
    public List<ResultRow> Results { get; set; } = new();

    /// <summary>
    /// The file's split columns to save, in course order, and which of the course's splits each
    /// one is. Rows' split times under any other label are not saved.
    /// </summary>
    public List<SplitColumn> SplitColumns { get; set; } = new();
}

/// <summary>Maps a file's split column to a split on the course.</summary>
public class SplitColumn
{
    /// <summary>The column heading in the file, as on <see cref="ResultRowSplit.Label"/>.</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>
    /// The course split's name or alias. With <see cref="Kind"/>, picks an existing
    /// <see cref="RaceVariantSplit"/>, or creates one if there's no match.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    public SplitKind Kind { get; set; }
}

public class SaveResultsResponse
{
    public bool Success { get; set; }
    public Guid RaceId { get; set; }
    public int ResultsSaved { get; set; }
    public int NewRunnersCreated { get; set; }
    /// <summary>How many of the saved results have at least one split time.</summary>
    public int ResultsWithSplits { get; set; }
    public List<Guid> ResultIds { get; set; } = new();
    public List<SkippedResultDto> SkippedResults { get; set; } = new();
    public string? Message { get; set; }
}

/// <summary>
/// A result row that was not saved, and why.
/// </summary>
public class SkippedResultDto
{
    public int RowNumber { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}

/// <summary>
/// Fields an admin can edit on an already-saved RaceResult.
/// </summary>
public class UpdateRaceResultRequest
{
    public int? Bib { get; set; }
    public int? Place { get; set; }
    public string? TimeString { get; set; }
    public int? Age { get; set; }
    public string? AgeCategory { get; set; }
    public Gender Gender { get; set; }
    public ResultStatus Status { get; set; }
    public string? Notes { get; set; }

    /// <summary>Whether this result is a course record; only allowed for its gender's winner.</summary>
    public bool IsCourseRecord { get; set; }
}
