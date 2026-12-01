using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KansasWeedId.Core.Data;
using WeedData.Importer.Pdf;

namespace WeedData.Importer.Parsing;

/// <summary>Settings for reading the K-State guide, loaded from source-docs/kstate/timing-map.json.</summary>
public sealed class TimingMap
{
    public sealed class Table
    {
        public string Title { get; set; } = "";
        /// <summary>True when the table's first column names the weed (rangeland table); false when weeds are band headings.</summary>
        public bool WeedColumn { get; set; }
    }

    public List<Table> Tables { get; set; } = [];
    /// <summary>Guide heading (as printed) to weed ids, for headings that do not contain a weed's common name.</summary>
    public Dictionary<string, List<string>> HeadingMap { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Word beginnings after which a hyphen at the end of a line is a real hyphen, not a split word.</summary>
    public List<string> KeepLineEndHyphenAfter { get; set; } = [];
    public string? Title { get; set; }
    public string? Citation { get; set; }
    /// <summary>Column headings of the timing tables as the guide prints them (the header cells span several lines, so they are entered here).</summary>
    public string? ProductHeading { get; set; }
    public string? ActiveIngredientHeading { get; set; }
    public string? CommentsHeading { get; set; }
    /// <summary>Footnotes printed under the tables, verbatim.</summary>
    public List<string> Footnotes { get; set; } = [];

    public static TimingMap Load(string path)
    {
        if (!File.Exists(path)) return new TimingMap();
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip };
        var map = JsonSerializer.Deserialize<TimingMap>(File.ReadAllText(path), options) ?? new TimingMap();
        map.HeadingMap = new Dictionary<string, List<string>>(map.HeadingMap, StringComparer.OrdinalIgnoreCase);
        return map;
    }
}

/// <summary>
/// Reads herbicide rows for regulated weeds out of the K-State "Chemical Weed Control" guide.
/// Cells are copied verbatim; the importer does not derive growth stage, season or restrictions
/// from the comment text. Tables have no ruling lines between rows, so columns come from the
/// x-position of the header cells and rows from the blank line between them.
/// </summary>
public static partial class KStateGuideParser
{
    private const double RowGap = 16; // line pitch is about 10.8 pt; rows are at least 21 pt apart

    // An active ingredient is the name directly before a "(group number)": "Aminopyralid (4)",
    // "2,4-D LVE (4)", "Fluazifop-P (1)", "Glyphosate(9)".
    [GeneratedRegex(@"(?<name>(?:2,4-DB?|[A-Za-z][A-Za-z]+(?:-[A-Za-z]+)*)(?:\s+(?:LVE|amine|ester))?)\*?\s*\((?<group>\d{1,2})\)")]
    private static partial Regex ActiveWithGroup();

    public static bool LooksLikeGuide(IReadOnlyList<PdfPageText> pages, TimingMap map) =>
        map.Tables.Count > 0 && pages.Any(p => TableFor(p, map) is not null);

    private static TimingMap.Table? TableFor(PdfPageText page, TimingMap map)
    {
        if (page.Lines.Count == 0) return null;
        var first = TextUtil.Collapse(page.Lines[0].Text);
        return map.Tables.FirstOrDefault(t => first.Equals(t.Title, StringComparison.OrdinalIgnoreCase));
    }

    public static TimingData Parse(string fileName, IReadOnlyList<PdfPageText> pages, TimingMap map, IReadOnlyList<Weed> weeds, HerbicideAliases aliases, List<string> warnings)
    {
        var data = new TimingData
        {
            Source = new TimingSource
            {
                FileName = fileName, Title = map.Title ?? "", Citation = map.Citation,
                ProductHeading = map.ProductHeading, ActiveIngredientHeading = map.ActiveIngredientHeading, CommentsHeading = map.CommentsHeading,
                Footnotes = map.Footnotes,
            },
        };
        // The headings and footnotes in timing-map.json must still be what the guide prints.
        var guideText = string.Join(" ", pages.Where(p => TableFor(p, map) is not null).SelectMany(p => p.Lines).Select(l => TextUtil.Collapse(l.Text)));
        foreach (var footnote in map.Footnotes)
        {
            var body = Regex.Replace(footnote, @"^\d+\s+", "");
            var firstSentence = body.Split(". ")[0];
            if (!guideText.Contains(firstSentence, StringComparison.Ordinal))
                warnings.Add($"{fileName}: the footnote \"{firstSentence}\" in timing-map.json was not found in the guide's tables; check it against the new edition");
        }
        var unmapped = new HashSet<string>();
        var carriedWeedCell = new Dictionary<string, string?>(); // table title -> weed cell text carried across pages
        var carriedBand = new Dictionary<string, string?>();

        foreach (var page in pages)
        {
            var table = TableFor(page, map);
            if (table is null) continue;

            var header = page.Lines.FirstOrDefault(l => l.Text.Contains("Comments and limitations", StringComparison.OrdinalIgnoreCase));
            var expectedColumns = table.WeedColumn ? 4 : 3;
            if (header is null || header.Cells.Count != expectedColumns)
            {
                warnings.Add($"{fileName} p.{page.Number}: header row of \"{table.Title}\" not understood; page skipped");
                continue;
            }
            var columns = header.Cells.Select(c => c.Left).ToArray();
            var footnote = page.Lines.Where(l => Regex.IsMatch(l.Text, @"^1\s+Numbers in parentheses")).Select(l => (double?)l.Y).FirstOrDefault();
            var pageNumberLine = page.Lines.LastOrDefault(l => Regex.IsMatch(l.Text.Trim(), @"^\d{1,3}$"));
            var printedPage = pageNumberLine is null ? 0 : int.Parse(pageNumberLine.Text.Trim(), CultureInfo.InvariantCulture);
            if (printedPage > 0) data.Source.PageOffset = page.Number - printedPage;
            var floor = footnote is not null ? footnote.Value + 6 : (pageNumberLine?.Y ?? 0) + 6;

            var bodyWords = page.Words.Where(w => w.Bottom < header.Y - 4 && w.Bottom > floor).ToList();
            var bodyLines = PdfText.BuildLines(page.Number, bodyWords);

            // Band headings and the full-width intro paragraph are not table rows.
            var bands = new List<PdfLine>();
            var skipWords = new HashSet<PdfWord>(ReferenceEqualityComparer.Instance);
            for (var i = 0; i < bodyLines.Count; i++)
            {
                var line = bodyLines[i];
                if (line.Cells.Count != 1 || Math.Abs(line.Left - columns[0]) > 3) continue;
                var text = line.Text.Trim();
                var gapAbove = i == 0 ? double.MaxValue : bodyLines[i - 1].Y - line.Y;
                var gapBelow = i == bodyLines.Count - 1 ? double.MaxValue : line.Y - bodyLines[i + 1].Y;
                var isBand = text.Any(char.IsLetter) && !text.Any(char.IsLower) && !text.Any(char.IsDigit) && gapAbove > RowGap && gapBelow > RowGap;
                var isFullWidthProse = line.Right > columns[^1] + 40;
                if (isBand) bands.Add(line);
                if (isBand || isFullWidthProse) foreach (var w in line.Words) skipWords.Add(w);
            }

            int ColumnOf(PdfWord w)
            {
                var c = 0;
                for (var i = 0; i < columns.Length; i++) if (w.Left >= columns[i] - 3) c = i;
                return c;
            }

            var content = bodyWords.Where(w => !skipWords.Contains(w)).ToList();
            var firstDataColumn = table.WeedColumn ? 1 : 0;

            // Weed cells (rangeland table): their own clusters in column 0.
            var weedCells = new List<(double Top, string Text)>();
            if (table.WeedColumn)
            {
                foreach (var cluster in Cluster(PdfText.BuildLines(page.Number, content.Where(w => ColumnOf(w) == 0).ToList())))
                    weedCells.Add((cluster[0].Y, TextUtil.JoinLines(cluster.Select(l => l.Text))));
            }

            var dataLines = PdfText.BuildLines(page.Number, content.Where(w => ColumnOf(w) >= firstDataColumn).ToList());
            foreach (var rowLines in Cluster(dataLines, bands))
            {
                var top = rowLines[0].Y;
                var band = bands.Where(b => b.Y > top).OrderBy(b => b.Y).Select(b => b.Text.Trim()).FirstOrDefault();
                if (band is not null) carriedBand[table.Title] = band; else carriedBand.TryGetValue(table.Title, out band);

                string? heading;
                if (table.WeedColumn)
                {
                    var cell = weedCells.Where(c => c.Top >= top - 3).OrderBy(c => c.Top).Select(c => c.Text).FirstOrDefault();
                    if (cell is not null) carriedWeedCell[table.Title] = cell; else carriedWeedCell.TryGetValue(table.Title, out cell);
                    heading = cell;
                }
                else heading = band;
                if (heading is null) continue;

                var weedIds = WeedIdsFor(heading, map, weeds);
                if (weedIds.Count == 0)
                {
                    if (!table.WeedColumn) unmapped.Add(heading);
                    continue;
                }

                string Cell(int column, bool prose)
                {
                    var words = rowLines.SelectMany(l => l.Words).Where(w => ColumnOf(w) == column).ToList();
                    var lines = PdfText.BuildLines(page.Number, words).Select(l => l.Text).ToList();
                    return prose ? JoinProse(lines, map) : string.Join(" ", lines.Select(l => l.Trim()));
                }

                var active = Cell(firstDataColumn + 1, prose: false);
                if (ActiveWithGroup().Matches(active).Count != Regex.Matches(active, @"\(\d{1,2}\)").Count)
                    warnings.Add($"{fileName} p.{printedPage}: not every active ingredient could be read from \"{active}\"");
                data.Entries.Add(new TimingEntry
                {
                    WeedIds = weedIds,
                    WeedHeadingAsPrinted = heading,
                    TableTitle = table.Title,
                    ProductAndRate = Cell(firstDataColumn, prose: false),
                    ActiveIngredientCell = active,
                    ActiveIngredients = ActiveWithGroup().Matches(active).Select(m => new TimingActive
                    {
                        NameAsPrinted = m.Groups["name"].Value,
                        Group = int.Parse(m.Groups["group"].Value, CultureInfo.InvariantCulture),
                        ActiveKey = aliases.KeyFor(m.Groups["name"].Value),
                    }).ToList(),
                    Comments = Cell(firstDataColumn + 2, prose: true),
                    PrintedPage = printedPage,
                    PdfPage = page.Number,
                });
            }
        }

        foreach (var heading in unmapped.Order())
            warnings.Add($"{fileName}: guide heading \"{heading}\" does not match any weed in source-docs; add it to timing-map.json if it should");
        return data;
    }

    /// <summary>Groups lines into blocks separated by a blank line (or by a band heading lying between them).</summary>
    private static List<List<PdfLine>> Cluster(List<PdfLine> lines, List<PdfLine>? bands = null)
    {
        var result = new List<List<PdfLine>>();
        foreach (var line in lines)
        {
            var startNew = result.Count == 0
                || result[^1][^1].Y - line.Y > RowGap
                || (bands?.Any(b => b.Y < result[^1][^1].Y && b.Y > line.Y) ?? false);
            if (startNew) result.Add([]);
            result[^1].Add(line);
        }
        return result;
    }

    public static List<string> WeedIdsFor(string heading, TimingMap map, IReadOnlyList<Weed> weeds)
    {
        var clean = TextUtil.Collapse(heading);
        if (map.HeadingMap.TryGetValue(clean, out var mapped))
            return mapped.Where(id => weeds.Any(w => w.Id == id)).ToList();
        // Otherwise the heading has to contain the weed's own common name, so a generic
        // heading such as "Thistles" never matches a particular thistle.
        return weeds.Where(w => Regex.IsMatch(clean, @"\b" + Regex.Escape(w.CommonName) + @"\b", RegexOptions.IgnoreCase)).Select(w => w.Id).ToList();
    }

    /// <summary>
    /// Joins the wrapped lines of a comment cell. The guide splits words at line ends
    /// ("appli-" / "cation"), so a hyphen at the end of a line is removed unless the word start
    /// is listed in timing-map.json as taking a real hyphen ("restricted-" / "use").
    /// </summary>
    public static string JoinProse(IReadOnlyList<string> lines, TimingMap map)
    {
        var sb = new StringBuilder();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (sb.Length > 0)
            {
                if (sb[^1] == '-' && char.IsLower(line[0]))
                {
                    var start = sb.Length - 1;
                    while (start > 0 && char.IsLetter(sb[start - 1])) start--;
                    var fragment = sb.ToString(start, sb.Length - 1 - start);
                    var keep = fragment.Length == 0 || !fragment.All(char.IsLetter)
                        || map.KeepLineEndHyphenAfter.Contains(fragment, StringComparer.OrdinalIgnoreCase);
                    if (!keep) sb.Length--;
                }
                else if (sb[^1] != '-') sb.Append(' ');
            }
            sb.Append(line);
        }
        return sb.ToString();
    }
}
