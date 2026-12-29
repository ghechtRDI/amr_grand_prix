using System.ComponentModel.DataAnnotations;

namespace AmrGrandPrix.API.Models;

/// <summary>
/// A timing checkpoint recorded on a <see cref="RaceVariant"/>'s course (e.g. Mount Marathon's
/// "Up"). Defined on the variant rather than each year's race so the same split lines up across
/// years; which splits a given year has is simply which ones its results hold times for.
/// A split is identified by its name (or an alias) together with its <see cref="Kind"/>.
/// </summary>
public class RaceVariantSplit
{
    public const int MaxNameLength = 100;

    [Key]
    public Guid RaceVariantSplitId { get; set; }

    [Required]
    public Guid RaceVariantId { get; set; }

    [Required]
    [MaxLength(MaxNameLength)]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Column headings this split has appeared under in results files (e.g. "Top Time" and
    /// "Summit Time" for "Up"). Learned when results are saved, so later uploads map themselves.
    /// </summary>
    public List<string> Aliases { get; set; } = new();

    public SplitKind Kind { get; set; }

    /// <summary>Order along the course (lowest first).</summary>
    public int DisplayOrder { get; set; }

    public virtual RaceVariant RaceVariant { get; set; } = null!;
    public virtual ICollection<RaceResultSplit> ResultSplits { get; set; } = new List<RaceResultSplit>();

    /// <summary>Whether <paramref name="label"/> and <paramref name="kind"/> identify this split.</summary>
    public bool Matches(string label, SplitKind kind) =>
        Kind == kind &&
        (string.Equals(Name, label.Trim(), StringComparison.OrdinalIgnoreCase) ||
         Aliases.Contains(label.Trim(), StringComparer.OrdinalIgnoreCase));
}
