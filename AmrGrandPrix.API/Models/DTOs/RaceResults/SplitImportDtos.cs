using System.ComponentModel.DataAnnotations;

namespace AmrGrandPrix.API.Models.DTOs.RaceResults;

/// <summary>The split times read from a file, paired with the results already saved.</summary>
public class SplitImportPreview
{
    public Guid UploadBatchId { get; set; }
    public string FileName { get; set; } = string.Empty;
    /// <summary>The race the admin started from; the file may cover others that year.</summary>
    public string RaceName { get; set; } = string.Empty;
    public int Year { get; set; }
    public List<SplitImportRace> Races { get; set; } = new();
    /// <summary>Rows in the file that match no saved result (they can't be added here).</summary>
    public List<SplitImportUnmatchedRow> Unmatched { get; set; } = new();
}

public class SplitImportRace
{
    public Guid RaceId { get; set; }
    public string RaceName { get; set; } = string.Empty;
    public int ResultCount { get; set; }
    /// <summary>Results that already have split times.</summary>
    public int ResultsWithSplits { get; set; }
    /// <summary>The splits already defined on the course.</summary>
    public List<SplitImportCourseSplit> CourseSplits { get; set; } = new();
    /// <summary>Saved results the file has at least one split time for.</summary>
    public List<SplitImportRow> Rows { get; set; } = new();
}

public class SplitImportCourseSplit
{
    public string Name { get; set; } = string.Empty;
    public List<string> Aliases { get; set; } = new();
    public SplitKind Kind { get; set; }
}

public class SplitImportRow
{
    public Guid ResultId { get; set; }
    public string RunnerName { get; set; } = string.Empty;
    public int? Place { get; set; }
    public Gender Gender { get; set; }
    public TimeSpan? Time { get; set; }
    public ResultStatus Status { get; set; }
    /// <summary>The name and finish as the file has them.</summary>
    public string FileName { get; set; } = string.Empty;
    public string? FileTime { get; set; }
    /// <summary>Why this pairing needs an admin's OK; null when name and time agree.</summary>
    public string? CheckReason { get; set; }
    /// <summary>Warnings about the split times themselves.</summary>
    public List<string> Warnings { get; set; } = new();
    public List<ResultRowSplit> Splits { get; set; } = new();
}

public class SplitImportUnmatchedRow
{
    public string Name { get; set; } = string.Empty;
    public int? Place { get; set; }
    public string? Time { get; set; }
    public ResultStatus Status { get; set; }
    public string? Course { get; set; }
}

public class SaveSplitImportRequest
{
    [Required]
    public List<SaveSplitImportRace> Races { get; set; } = new();
}

public class SaveSplitImportRace
{
    public Guid RaceId { get; set; }
    public List<SplitColumn> SplitColumns { get; set; } = new();
    public List<SaveSplitImportRow> Rows { get; set; } = new();
}

public class SaveSplitImportRow
{
    public Guid ResultId { get; set; }
    public List<ResultRowSplit> Splits { get; set; } = new();
}

public class SaveSplitImportResponse
{
    public int ResultsUpdated { get; set; }
}
