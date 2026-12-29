namespace AmrGrandPrix.API.Models.DTOs;

/// <summary>
/// DTO for RaceResult data transfer
/// </summary>
public class RaceResultDto
{
    public Guid ResultId { get; set; }
    public Guid RaceId { get; set; }
    public string RaceName { get; set; } = string.Empty;
    public DateOnly RaceDate { get; set; }
    public Guid RunnerId { get; set; }
    public string RunnerName { get; set; } = string.Empty;
    public int? Bib { get; set; }
    public int? Place { get; set; }
    public int? PlaceGender { get; set; }
    public int? PlaceAgeCategory { get; set; }
    public TimeSpan? Time { get; set; }
    public int? Age { get; set; }
    public string? AgeCategory { get; set; }
    /// <summary>See <see cref="Models.RaceResult.IsAgeInferred"/>.</summary>
    public bool IsAgeInferred { get; set; }
    public Gender Gender { get; set; }
    public ResultStatus Status { get; set; }
    public string? Notes { get; set; }
    public bool IsNewRecord { get; set; }
    public DateTime CreatedAt { get; set; }
    /// <summary>
    /// The runner's split times, in course order; empty if none were recorded. Only filled in by
    /// <c>GET api/results/race/{raceId}</c>.
    /// </summary>
    public List<ResultSplitDto> Splits { get; set; } = new();
}

public class ResultSplitDto
{
    public string Name { get; set; } = string.Empty;
    public SplitKind Kind { get; set; }
    /// <summary>The split's position along the course.</summary>
    public int Order { get; set; }
    public TimeSpan Time { get; set; }
}

/// <summary>
/// DTO for detailed race result with runner information
/// </summary>
public class RaceResultDetailDto : RaceResultDto
{
    public RunnerDto Runner { get; set; } = null!;
    public RaceDto Race { get; set; } = null!;
    public List<GrandPrixPointsDto>? GrandPrixPoints { get; set; }
}

/// <summary>
/// DTO for upload batch summary (admin management)
/// </summary>
public class UploadBatchDto
{
    public Guid UploadBatchId { get; set; }
    /// <summary>Null for a pending multi-variant upload not yet saved to any race.</summary>
    public Guid? RaceId { get; set; }
    public string RaceName { get; set; } = string.Empty;
    public DateOnly RaceDate { get; set; }
    public bool IsGrandPrixRace { get; set; }
    public Guid RaceSeriesId { get; set; }
    public string RaceSeriesName { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public FileType FileType { get; set; }
    public int RecordsUploaded { get; set; }
    public string UploadedBy { get; set; } = string.Empty;
    public DateTime UploadedAt { get; set; }
    public UploadStatus Status { get; set; }
    /// <summary>Why extraction failed, for a <see cref="UploadStatus.Failed"/> batch.</summary>
    public string? ExtractionError { get; set; }
    /// <summary>When the admin last saved a Data Review draft for this pending batch, if ever.</summary>
    public DateTime? ReviewDraftSavedAt { get; set; }
    /// <summary>The batch only adds split times to results already in the race.</summary>
    public bool SplitsOnly { get; set; }
    /// <summary>How many of this batch's results have at least one split time.</summary>
    public int ResultsWithSplits { get; set; }
    /// <summary>Whether splits can be read from the text kept for this file, without the file.</summary>
    public StoredFileText StoredText { get; set; }
}

/// <summary>What's kept of an uploaded file's text, least useful first.</summary>
public enum StoredFileText
{
    /// <summary>Uploaded before the text was kept.</summary>
    None,
    /// <summary>
    /// A PDF uploaded before the text kept its column spacing: a blank split can't be seen, so the
    /// times after it may be read into the wrong column.
    /// </summary>
    WithoutColumns,
    Good
}
