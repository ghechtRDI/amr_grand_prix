using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace AmrGrandPrix.API.Models;

public class RaceResult
{
    [Key]
    public Guid ResultId { get; set; }

    [Required]
    public Guid RaceId { get; set; }

    [Required]
    public Guid RunnerId { get; set; }

    /// <summary>
    /// Bib number (optional)
    /// </summary>
    public int? Bib { get; set; }

    /// <summary>
    /// Overall place (null for DNF/DNS/DQ)
    /// </summary>
    public int? Place { get; set; }

    /// <summary>
    /// Place within gender (null for DNF/DNS/DQ)
    /// </summary>
    public int? PlaceGender { get; set; }

    /// <summary>
    /// Place within age category (null for DNF/DNS/DQ)
    /// </summary>
    public int? PlaceAgeCategory { get; set; }

    /// <summary>
    /// Finish time (null for DNF/DNS/DQ)
    /// </summary>
    public TimeSpan? Time { get; set; }

    /// <summary>
    /// Runner's exact age at time of race (null when only an age category was reported)
    /// </summary>
    public int? Age { get; set; }

    /// <summary>
    /// Age category at time of race (e.g. "40-49"). Set directly when the source only reported
    /// a category, or derived from <see cref="Age"/> when an exact age is known.
    /// </summary>
    [MaxLength(50)]
    public string? AgeCategory { get; set; }

    /// <summary>
    /// True when the results file listed no age or category and <see cref="Age"/>/<see cref="AgeCategory"/>
    /// were taken from the matched runner's verified or estimated age at upload. Cleared when an
    /// admin edits the result's age. The race results page shows a notice when a race has any.
    /// </summary>
    public bool IsAgeInferred { get; set; }

    [Required]
    public Gender Gender { get; set; }

    [Required]
    public ResultStatus Status { get; set; } = ResultStatus.Finished;

    /// <summary>
    /// Additional notes or comments
    /// </summary>
    [MaxLength(500)]
    public string? Notes { get; set; }

    /// <summary>
    /// Whether this result set a new course record
    /// </summary>
    public bool IsNewRecord { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// User ID of the person who uploaded this result
    /// </summary>
    public string? UploadedBy { get; set; }

    /// <summary>
    /// Groups results from the same upload
    /// </summary>
    [Required]
    public Guid UploadBatchId { get; set; }

    // Navigation properties
    [ForeignKey("RaceId")]
    public virtual Race Race { get; set; } = null!;

    [ForeignKey("RunnerId")]
    public virtual Runner Runner { get; set; } = null!;

    [ForeignKey("UploadBatchId")]
    public virtual UploadBatch UploadBatch { get; set; } = null!;

    /// <summary>Checkpoint times, for races that recorded them; empty otherwise.</summary>
    public virtual ICollection<RaceResultSplit> Splits { get; set; } = new List<RaceResultSplit>();

    public virtual ICollection<GrandPrixPoints> GrandPrixPoints { get; set; } = new List<GrandPrixPoints>();
}
