using System.Text;
using System.Text.RegularExpressions;
using WeedData.Importer.Pdf;

namespace WeedData.Importer.Parsing;

public static partial class TextUtil
{
    public static readonly string[] MonthNames =
    [
        "January", "February", "March", "April", "May", "June",
        "July", "August", "September", "October", "November", "December",
    ];

    public const string MonthPattern = "January|February|March|April|May|June|July|August|September|October|November|December";

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    public static string Collapse(string s) => Whitespace().Replace(s, " ").Trim();

    /// <summary>
    /// Joins wrapped lines into one paragraph. A line ending in a hyphen is joined to the next
    /// without a space and the hyphen is kept ("6-" + "12 feet" gives "6-12 feet", "pre-" + "mix" gives "pre-mix").
    /// </summary>
    public static string JoinLines(IEnumerable<string> lines)
    {
        var sb = new StringBuilder();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (sb.Length > 0 && sb[^1] != '-') sb.Append(' ');
            sb.Append(line);
        }
        return sb.ToString();
    }

    /// <summary>Median distance between consecutive baselines on the same page: the normal line pitch.</summary>
    public static double LinePitch(IReadOnlyList<PdfLine> lines)
    {
        var gaps = new List<double>();
        for (var i = 1; i < lines.Count; i++)
        {
            if (lines[i].Page != lines[i - 1].Page) continue;
            var gap = lines[i - 1].Y - lines[i].Y;
            if (gap > 4 && gap < 40) gaps.Add(gap);
        }
        if (gaps.Count == 0) return 13;
        gaps.Sort();
        return gaps[gaps.Count / 2];
    }

    private static bool EndsSentence(string text)
    {
        var t = text.TrimEnd();
        return t.Length > 0 && ".!?:\"”)".Contains(t[^1]);
    }

    /// <summary>
    /// Splits lines into paragraphs using what is visible on the page: a blank gap, a change of
    /// indent, or a short line that ends a sentence (how consecutive bullet items look once the
    /// bullet glyphs, which are drawn as graphics, are gone).
    /// </summary>
    public static List<List<PdfLine>> SplitParagraphs(IReadOnlyList<PdfLine> lines, double pitch)
    {
        var result = new List<List<PdfLine>>();
        if (lines.Count == 0) return result;
        var rightEdge = lines.Max(l => l.Right);
        var current = new List<PdfLine> { lines[0] };
        for (var i = 1; i < lines.Count; i++)
        {
            var prev = lines[i - 1];
            var line = lines[i];
            bool breakHere;
            if (line.Page != prev.Page)
            {
                breakHere = EndsSentence(prev.Text);
            }
            else
            {
                var gap = prev.Y - line.Y;
                var indentChanged = Math.Abs(line.Left - prev.Left) > 6;
                // The previous line ended a sentence with room to spare for this line's first
                // word, so the line break was deliberate: a new paragraph or list item.
                var firstWord = line.Words.Count > 0 ? line.Words[0].Right - line.Words[0].Left : 0;
                var shortSentenceEnd = EndsSentence(prev.Text) && prev.Right + 4 + firstWord < rightEdge;
                breakHere = gap > pitch * 1.45 || indentChanged || shortSentenceEnd;
            }
            if (breakHere)
            {
                result.Add(current);
                current = [];
            }
            current.Add(line);
        }
        result.Add(current);
        return result;
    }

    [GeneratedRegex(@"(?<=[.!?][""”)]?)\s+(?=[""“(]?[A-Z])")]
    private static partial Regex SentenceBoundary();

    /// <summary>Sentence split that is good enough for the short, plain prose in these documents.</summary>
    public static List<string> Sentences(string text)
    {
        var list = new List<string>();
        foreach (var paragraph in text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (paragraph.Contains('\t')) continue; // table rows are not sentences
            var parts = SentenceBoundary().Split(paragraph.Trim());
            // Re-join pieces split after an abbreviation such as "L." or "et." or "K.S.A."
            var sb = new StringBuilder();
            foreach (var part in parts)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(part);
                if (EndsWithAbbreviation(sb) || OpenParens(sb) > 0) continue;
                list.Add(sb.ToString());
                sb.Clear();
            }
            if (sb.Length > 0) list.Add(sb.ToString());
        }
        return list;
    }

    [GeneratedRegex(@"(?:^|[\s(])(?:[A-Z]|et|var|subsp|ssp|spp|cf|St|Dr|No|[A-Z]\.[A-Z](?:\.[A-Z])*)\.$")]
    private static partial Regex AbbreviationEnd();

    private static int OpenParens(StringBuilder sb)
    {
        var depth = 0;
        for (var i = 0; i < sb.Length; i++)
        {
            if (sb[i] == '(') depth++;
            else if (sb[i] == ')' && depth > 0) depth--;
        }
        return depth;
    }

    private static bool EndsWithAbbreviation(StringBuilder sb)
    {
        var tail = sb.Length > 16 ? sb.ToString(sb.Length - 16, 16) : sb.ToString();
        return AbbreviationEnd().IsMatch(tail);
    }

    public static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch)) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    /// <summary>Index just past the parenthesis that closes the one opening at <paramref name="open"/>, or -1.</summary>
    public static int MatchParen(string s, int open)
    {
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            if (s[i] == '(') depth++;
            else if (s[i] == ')' && --depth == 0) return i + 1;
        }
        return -1;
    }

    [GeneratedRegex(@"^(?<name>[A-Z][a-z-]+(?:\s+[x×])?\s+[a-z-]+(?:\s+(?:var\.|subsp\.|ssp\.|f\.)\s+[a-z-]+)?)(?:\s+(?<auth>.+))?$")]
    private static partial Regex ScientificNameShape();

    /// <summary>Splits "Genus epithet [var. x] Authority" into the name and the authority, both as printed.</summary>
    public static (string Name, string Authority) SplitScientificName(string printed)
    {
        var m = ScientificNameShape().Match(printed.Trim());
        return m.Success ? (m.Groups["name"].Value, m.Groups["auth"].Value.Trim()) : (printed.Trim(), "");
    }

    /// <summary>Lower-case lookup key for a scientific name without its author.</summary>
    public static string CanonicalName(string name)
    {
        var s = name.Replace("×", "x ").Replace("subsp.", "ssp.");
        s = Regex.Replace(s, @"<[^>]+>", "");
        return Collapse(s).ToLowerInvariant();
    }
}
