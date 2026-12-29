namespace AmrGrandPrix.API.Services.LlmExtraction;

public record ExtractionResult(
    List<ExtractedSection> Sections,
    string RawModelJson,
    string LlmModel,
    int InputTokens,
    int OutputTokens);

/// <param name="Splits">The section's split-time columns, in file order; null or empty if it has none.</param>
public record ExtractedSection(
    string? Name, string? Gender, string? Course, List<ExtractedRow> Rows,
    List<ExtractedSplitColumn>? Splits = null);

/// <param name="Kind">"elapsed" (time since the start) or "segment" (one leg's duration).</param>
public record ExtractedSplitColumn(string? Label, string? Kind);

public record ExtractedRow(
    int? Place,
    string Name,
    int? Age,
    string? AgeCategory,
    string? Gender,
    string? TimeString,
    string? Status,
    string? Notes,
    // One entry per section split column, in the same order; null where the runner has no time
    List<string?>? Splits = null);
