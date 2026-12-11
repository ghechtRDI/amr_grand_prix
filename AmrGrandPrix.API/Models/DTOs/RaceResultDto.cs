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
}
