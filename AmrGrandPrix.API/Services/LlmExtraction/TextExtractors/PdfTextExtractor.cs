using System.Globalization;
using System.Text;
using UglyToad.PdfPig; // PdfPig NuGet package
using UglyToad.PdfPig.Content;

namespace AmrGrandPrix.API.Services.LlmExtraction.TextExtractors;

public static class PdfTextExtractor
{
    public static string Extract(Stream stream)
    {
        var sb = new StringBuilder();

        using var document = PdfDocument.Open(stream);
        foreach (var page in document.GetPages())
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"--- Page {page.Number} ---");
            // GetWords() preserves relative spatial ordering better than raw characters
            var words = page.GetWords().ToList();
            if (words.Count > 0)
            {
                var left = words.Min(w => w.BoundingBox.Left);
                var charWidth = TypicalCharWidth(words);
                foreach (var line in GroupIntoLines(words))
                    sb.AppendLine(LayOut(line, left, charWidth));
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    // Place each word at the text column matching its position on the page, so table columns stay
    // lined up under their headings and a blank cell (e.g. a missed split) shows as a gap. Joining
    // words with single spaces instead let later values slide into the blank column.
    private static string LayOut(List<Word> line, double left, double charWidth)
    {
        var text = new StringBuilder();
        foreach (var word in line)
        {
            var column = (int)Math.Round((word.BoundingBox.Left - left) / charWidth);
            if (text.Length > 0)
                text.Append(' ', Math.Max(1, column - text.Length));
            text.Append(TextOf(word));
        }
        return text.ToString();
    }

    private static string TextOf(Word word) =>
        string.Concat(word.Letters.Select(l => l.PointSize > 0
            ? PdfGlyphText.Read(l.FontName, l.Value, l.Width / l.PointSize, l.GlyphRectangle.Height / l.PointSize)
            : l.Value));

    // On the narrow side of the page's character widths: too wide, and tightly spaced columns would
    // run out of room and lose their alignment.
    private static double TypicalCharWidth(List<Word> words)
    {
        var widths = words
            .Where(w => w.Text.Length > 1 && w.BoundingBox.Width > 0)
            .Select(w => w.BoundingBox.Width / w.Text.Length)
            .Order()
            .ToList();
        return widths.Count > 0 ? Math.Max(1, widths[widths.Count / 4]) : 5;
    }

    // Group words into approximate visual lines by Y-coordinate bucket.
    private static List<List<Word>> GroupIntoLines(IEnumerable<Word> words)
    {
        var groups = new SortedDictionary<int, List<Word>>();

        foreach (var word in words)
        {
            // Round Y to nearest 4 points to bucket lines robustly
            var bucket = (int)(Math.Round(word.BoundingBox.Bottom / 4.0) * 4);
            if (!groups.TryGetValue(bucket, out var list))
                groups[bucket] = list = new List<Word>();
            list.Add(word);
        }

        // PDF Y axis is bottom-up, so reverse for reading order
        return groups.Values
            .Reverse()
            .Select(g => g.OrderBy(w => w.BoundingBox.Left).ToList())
            .ToList();
    }
}
