using AmrGrandPrix.API.Services.LlmExtraction.TextExtractors;
using FluentAssertions;

namespace AmrGrandPrix.API.Tests.Services.LlmExtraction;

public class PdfGlyphTextTests
{
    // Sizes measured from the 2014 Mount Marathon PDF
    [Theory]
    [InlineData("_", 0.634, 0.614, "tt")]
    [InlineData("H", 0.634, 0.614, "tt")]
    [InlineData("E", 0.557, 0.656, "ti")]
    [InlineData("f", 0.616, 0.692, "ft")]
    [InlineData("-\u00AD\u2010", 0.306, 0.067, "-")]
    [InlineData("\uFB00", 0.615, 0.687, "ff")]
    [InlineData("\uFB03", 0.840, 0.687, "ffi")]
    // The real characters keep their text
    [InlineData("H", 0.623, 0.638, "H")]
    [InlineData("E", 0.488, 0.632, "E")]
    [InlineData("_", 0.498, 0.065, "_")]
    public void Read_Calibri(string value, double width, double height, string expected) =>
        PdfGlyphText.Read("MJOTAH+Calibri", value, width, height).Should().Be(expected);

    [Theory]
    [InlineData("ABCDEF+Arial")]
    [InlineData("ABCDEF+Calibri-Bold")]
    [InlineData(null)]
    public void Read_OtherFonts_AreLeftAlone(string? font) =>
        PdfGlyphText.Read(font, "H", 0.634, 0.614).Should().Be("H");
}
