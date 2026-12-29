using System.ComponentModel.DataAnnotations;

namespace AmrGrandPrix.API.Models;

/// <summary>
/// One runner's time at (or for) one split. A runner with no time recorded there has no row.
/// DNF results can have splits: the ones the runner reached.
/// </summary>
public class RaceResultSplit
{
    [Key]
    public Guid RaceResultSplitId { get; set; }

    [Required]
    public Guid ResultId { get; set; }

    [Required]
    public Guid RaceVariantSplitId { get; set; }

    /// <summary>Time since the start, or the leg's own duration, per <see cref="RaceVariantSplit.Kind"/>.</summary>
    public TimeSpan Time { get; set; }

    public virtual RaceResult Result { get; set; } = null!;
    public virtual RaceVariantSplit Split { get; set; } = null!;
}
