namespace AmrGrandPrix.API.Services.LlmExtraction.TextExtractors;

/// <summary>
/// The text a PDF glyph stands for, where the PDF itself gets it wrong. Calibri draws "tt", "ti"
/// and "ft" as one joined glyph (a ligature), and some PDFs made on a Mac don't say what those
/// glyphs mean. They then read as whatever character has the glyph's internal number, which differs
/// from font to font: in the 2014 Mount Marathon results, Letty was "Le_y" and Martin "MarEn".
/// </summary>
public static class PdfGlyphText
{
    private const double Tolerance = 0.0015;

    // Calibri's sizes, as a fraction of the point size. No other Calibri glyph has these.
    private static readonly (double Width, double Height, string Text)[] CalibriGlyphs =
    [
        (0.634, 0.614, "tt"),
        (0.557, 0.656, "ti"),
        (0.616, 0.692, "ft"),
        (0.306, 0.067, "-")
    ];

    /// <param name="value">The text the PDF gives for the glyph.</param>
    /// <param name="width">Advance width as a fraction of the point size.</param>
    /// <param name="height">Height of the drawn glyph as a fraction of the point size.</param>
    public static string Read(string? fontName, string value, double width, double height)
    {
        if (fontName != null && fontName.EndsWith("Calibri", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var glyph in CalibriGlyphs)
                if (Math.Abs(width - glyph.Width) < Tolerance && Math.Abs(height - glyph.Height) < Tolerance)
                    return glyph.Text;
        }

        // Ligatures that do have a character of their own, e.g. U+FB00 for "ff"
        return value.Length == 1 && value[0] is >= '\uFB00' and <= '\uFB06'
            ? value.Normalize(System.Text.NormalizationForm.FormKC)
            : value;
    }
}
