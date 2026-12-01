using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace WeedData.Importer.Pdf;

/// <summary>One word with its position on the page (PDF points, origin bottom-left).</summary>
public sealed record PdfWord(string Text, double Left, double Right, double Bottom, double Top, double FontSize);

/// <summary>A run of words on one text line with no large horizontal gap inside it.</summary>
public sealed record PdfCell(string Text, double Left, double Right);

/// <summary>One visual text line, split into cells wherever there is a column-sized gap.</summary>
public sealed record PdfLine(int Page, double Y, double Left, double Right, double FontSize, IReadOnlyList<PdfCell> Cells, IReadOnlyList<PdfWord> Words)
{
    /// <summary>The whole line as printed, cells joined with one space.</summary>
    public string Text { get; } = string.Join(" ", Cells.Select(c => c.Text));

    public override string ToString() => $"p{Page} y{Y:0} x{Left:0}: {string.Join("  |  ", Cells.Select(c => c.Text))}";
}

public sealed record PdfPageText(int Number, double Width, double Height, IReadOnlyList<PdfLine> Lines, IReadOnlyList<PdfWord> Words);

/// <summary>
/// Reads the text layer of a PDF into positioned lines. All parsers work from this, so a
/// document is only ever interpreted from where its words actually sit on the page.
/// </summary>
public static class PdfText
{
    public static IReadOnlyList<PdfPageText> Read(string path)
    {
        using var document = PdfDocument.Open(path);
        var pages = new List<PdfPageText>();
        foreach (var page in document.GetPages())
        {
            var words = page.GetWords()
                .Where(w => !string.IsNullOrWhiteSpace(w.Text))
                .Select(ToWord)
                .ToList();
            pages.Add(new PdfPageText(page.Number, page.Width, page.Height, BuildLines(page.Number, words), words));
        }
        return pages;
    }

    /// <summary>True when the PDF has no usable text layer (a scan).</summary>
    public static bool IsImageOnly(IReadOnlyList<PdfPageText> pages) => pages.Sum(p => p.Words.Count) < 20;

    private static PdfWord ToWord(Word w)
    {
        var box = w.BoundingBox;
        var size = w.Letters.Count > 0 ? w.Letters.Max(l => l.PointSize) : box.Height;
        return new PdfWord(Normalize(w.Text), box.Left, box.Right, box.Bottom, box.Top, size);
    }

    /// <summary>Unicode normalisation that does not change what is printed: ligatures, odd spaces, soft hyphens.</summary>
    public static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            switch (ch)
            {
                case 'ﬀ': sb.Append("ff"); break;
                case 'ﬁ': sb.Append("fi"); break;
                case 'ﬂ': sb.Append("fl"); break;
                case 'ﬃ': sb.Append("ffi"); break;
                case 'ﬄ': sb.Append("ffl"); break;
                case ' ': sb.Append(' '); break;
                case '­': break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }

    public static List<PdfLine> BuildLines(int pageNumber, IReadOnlyList<PdfWord> words)
    {
        // Group words whose vertical centres are within half a line of each other.
        var ordered = words.OrderByDescending(w => (w.Top + w.Bottom) / 2).ThenBy(w => w.Left).ToList();
        var groups = new List<List<PdfWord>>();
        foreach (var w in ordered)
        {
            var centre = (w.Top + w.Bottom) / 2;
            var tolerance = Math.Max(2.0, w.FontSize * 0.35);
            var target = groups.LastOrDefault(g => Math.Abs(g.Average(x => (x.Top + x.Bottom) / 2) - centre) <= tolerance);
            if (target is null) groups.Add([w]); else target.Add(w);
        }

        var lines = new List<PdfLine>();
        foreach (var g in groups)
        {
            var sorted = g.OrderBy(w => w.Left).ToList();
            var fontSize = sorted.Max(w => w.FontSize);
            var gapLimit = Math.Max(9.0, fontSize * 1.2);
            var cells = new List<PdfCell>();
            var current = new List<PdfWord> { sorted[0] };
            for (var i = 1; i < sorted.Count; i++)
            {
                if (sorted[i].Left - sorted[i - 1].Right > gapLimit)
                {
                    cells.Add(ToCell(current));
                    current = [];
                }
                current.Add(sorted[i]);
            }
            cells.Add(ToCell(current));
            lines.Add(new PdfLine(pageNumber, sorted.Average(w => w.Bottom), sorted[0].Left, sorted[^1].Right, fontSize, cells, sorted));
        }
        return lines.OrderByDescending(l => l.Y).ToList();
    }

    private static PdfCell ToCell(List<PdfWord> words) =>
        new(string.Join(" ", words.Select(w => w.Text)), words[0].Left, words[^1].Right);
}
