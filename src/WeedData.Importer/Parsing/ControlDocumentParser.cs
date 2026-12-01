using System.Globalization;
using System.Text.RegularExpressions;
using KansasWeedId.Core.Data;
using WeedData.Importer.Pdf;

namespace WeedData.Importer.Parsing;

/// <summary>
/// Parses one KDA "Official Control Methods" PDF. Handles both layouts: the older one with a
/// title block (K.A.R. number, common name, scientific name, date) and the newer one where the
/// names are in the first sentence and the K.A.R. number and revision date are in the page footer.
/// Nothing here is specific to a particular weed.
/// </summary>
public static partial class ControlDocumentParser
{
    private enum SectionKind { Description, Prevention, ControlPractices, Cultural, Mechanical, Chemical, Biological }

    private sealed class Section
    {
        public required SectionKind Kind { get; init; }
        public required PdfLine Heading { get; init; }
        public List<PdfLine> Lines { get; } = [];
    }

    [GeneratedRegex(@"^OFFICIAL CONTROL METHODS FOR\b\s*(?<name>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex TitleLine();

    [GeneratedRegex(@"^K\.\s?A\.\s?R\.\s*(?<num>[\d]+-[\d]+-[\d]+[a-z]?(?:\s?\([a-z0-9]+\))*)$", RegexOptions.IgnoreCase)]
    private static partial Regex KarLine();

    [GeneratedRegex(@"^Page\s+\d+\s+of\s+\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex PageOfLine();

    [GeneratedRegex(@"^(?<revised>Revised\s+)?(?<date>(?<month>" + TextUtil.MonthPattern + @")\s+(?:(?<day>\d{1,2}),\s*)?(?<year>\d{4}))$", RegexOptions.IgnoreCase)]
    private static partial Regex DateLine();

    [GeneratedRegex(@"^(?<county>.+?)\s+COUNTY,\s+KANSAS$", RegexOptions.IgnoreCase)]
    private static partial Regex CountyLine();

    [GeneratedRegex(@"^KANSAS DEPARTMENT OF AGRICULTURE$", RegexOptions.IgnoreCase)]
    private static partial Regex AgencyLine();

    [GeneratedRegex(@"^Herbicide\s+Mode\s+of\s+Action$", RegexOptions.IgnoreCase)]
    private static partial Regex HerbicideHeader();

    [GeneratedRegex(@"^(?<name>.+?)\s+(?<group>\d{1,2}(?:\s*[,/&+]\s*\d{1,2})*)$")]
    private static partial Regex HerbicideRow();

    [GeneratedRegex(@"^\d{1,2}(?:\s*[,/&+]\s*\d{1,2})*$")]
    private static partial Regex GroupCell();

    [GeneratedRegex(@"^[A-Z][a-z]+ [a-z-]+(?: (?:(?:subsp|ssp|var)\. )?[a-z-]+)?$")]
    private static partial Regex Binomial();

    public static bool LooksLikeControlDocument(IReadOnlyList<PdfPageText> pages) =>
        pages.SelectMany(p => p.Lines).Any(l => TitleLine().IsMatch(l.Text.Trim()))
        && pages.SelectMany(p => p.Lines).Any(l => l.Text.Trim().Equals("DESCRIPTION", StringComparison.OrdinalIgnoreCase));

    public static Weed Parse(string fileName, IReadOnlyList<PdfPageText> pages, HerbicideAliases aliases, List<string> warnings)
    {
        var weed = new Weed { SourceFile = fileName };
        var all = pages.SelectMany(p => p.Lines).ToList();
        var pitch = TextUtil.LinePitch(all);

        var descriptionIndex = all.FindIndex(l => l.Text.Trim().Equals("DESCRIPTION", StringComparison.OrdinalIgnoreCase));
        var titleBlock = all.Take(descriptionIndex).ToList();

        // ----- Title block, running headers and footers -----
        // Header and footer lines are only recognised in the title block or in the top and bottom
        // margins of a page, so a body sentence that happens to read "Revised June 2024" stays put.
        var pageHeights = pages.ToDictionary(p => p.Number, p => p.Height);
        var body = new List<PdfLine>();
        string? titleName = null;
        for (var index = 0; index < all.Count; index++)
        {
            var line = all[index];
            var inTitleBlock = index < descriptionIndex;
            var inMargin = line.Y < 90 || line.Y > pageHeights[line.Page] - 90;
            if (!inTitleBlock && !inMargin)
            {
                body.Add(line);
                continue;
            }

            var leftover = new List<string>();
            foreach (var cell in line.Cells)
            {
                var text = cell.Text.Trim();
                Match m;
                if ((m = KarLine().Match(text)).Success)
                {
                    var citation = "K.A.R. " + TextUtil.Collapse(m.Groups["num"].Value).Replace(" (", "(");
                    if (weed.KarCitation is null)
                    {
                        weed.KarCitation = citation;
                        weed.FieldPages["karCitation"] = line.Page;
                    }
                    else if (weed.KarCitation != citation)
                        warnings.Add($"{fileName}: page {line.Page} prints {citation} but an earlier page prints {weed.KarCitation}");
                }
                else if (PageOfLine().IsMatch(text) || AgencyLine().IsMatch(text)) { }
                else if ((m = DateLine().Match(text)).Success && (inTitleBlock || m.Groups["revised"].Success))
                {
                    if (weed.RevisionDateAsPrinted is null)
                    {
                        weed.RevisionDateAsPrinted = text;
                        weed.RevisionDate = ToIsoDate(m);
                        weed.FieldPages["revisionDate"] = line.Page;
                        if (!m.Groups["revised"].Success)
                            weed.SourceNotes.Add(new SourceNote { Note = "The date is printed without the word \"Revised\"; it is stored as the revision date.", Quote = text });
                    }
                    else if (weed.RevisionDateAsPrinted != text)
                        warnings.Add($"{fileName}: page {line.Page} prints \"{text}\" but an earlier page prints \"{weed.RevisionDateAsPrinted}\"");
                }
                else if ((m = CountyLine().Match(text)).Success && inTitleBlock)
                {
                    weed.County = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(m.Groups["county"].Value.ToLowerInvariant());
                    weed.FieldPages["county"] = line.Page;
                }
                else if ((m = TitleLine().Match(text)).Success)
                {
                    if (titleName is null && m.Groups["name"].Value.Length > 0)
                    {
                        titleName = m.Groups["name"].Value.Trim();
                        weed.FieldPages["commonName"] = line.Page;
                    }
                }
                else leftover.Add(text);
            }
            if (leftover.Count == 0) continue;

            if (!inTitleBlock)
            {
                // Ordinary text that happens to sit in a page margin.
                if (leftover.Count != line.Cells.Count)
                    warnings.Add($"{fileName}: page {line.Page} has text beside a header or footer that was kept as body text: \"{string.Join(" ", leftover)}\"");
                body.Add(line);
                continue;
            }

            // Old layout: what is left in the title block is the common name, then the scientific name.
            var rest = string.Join(" ", leftover);
            if (titleName is null)
            {
                titleName = rest;
                weed.FieldPages["commonName"] = line.Page;
            }
            else if (weed.ScientificNameAsPrinted.Length == 0)
            {
                weed.ScientificNameAsPrinted = rest;
                weed.FieldPages["scientificName"] = line.Page;
            }
            else warnings.Add($"{fileName}: unexpected title-block line \"{rest}\"");
        }

        if (weed.KarCitation is null && all.Any(l => l.Text.Contains("K.A.R", StringComparison.OrdinalIgnoreCase)))
            warnings.Add($"{fileName}: the text \"K.A.R.\" appears but no citation could be read; check the header and footer");

        weed.CommonNameAsPrinted = titleName ?? "";
        weed.Status = weed.County is null ? RegulatoryStatus.StateNoxious : RegulatoryStatus.CountyOption;

        // ----- Sections -----
        var sections = new List<Section>();
        foreach (var line in body)
        {
            var kind = ClassifyHeading(line);
            if (kind is not null) sections.Add(new Section { Kind = kind.Value, Heading = line });
            else if (sections.Count > 0) sections[^1].Lines.Add(line);
        }

        Section? Get(SectionKind k)
        {
            var found = sections.Where(s => s.Kind == k).ToList();
            if (found.Count == 0) warnings.Add($"{fileName}: section {k} not found");
            if (found.Count > 1)
            {
                // Nothing is dropped: later parts are joined to the first, heading line included.
                warnings.Add($"{fileName}: the heading for section {k} appears {found.Count} times; the parts were joined, check the text");
                foreach (var extra in found.Skip(1))
                {
                    found[0].Lines.Add(extra.Heading);
                    found[0].Lines.AddRange(extra.Lines);
                }
            }
            return found.FirstOrDefault();
        }

        weed.Description = Prose(Get(SectionKind.Description), pitch);
        weed.PreventionOfSpread = Prose(Get(SectionKind.Prevention), pitch);
        weed.ControlPractices = Prose(Get(SectionKind.ControlPractices), pitch);
        weed.CulturalControl = Prose(Get(SectionKind.Cultural), pitch);
        weed.MechanicalControl = Prose(Get(SectionKind.Mechanical), pitch);
        ParseChemical(weed, Get(SectionKind.Chemical), pitch, aliases, fileName, warnings);
        ParseBiological(weed, Get(SectionKind.Biological), pitch, warnings);

        // ----- Names -----
        if (weed.ScientificNameAsPrinted.Length == 0) ReadNamesFromFirstSentence(weed, fileName, warnings);
        (weed.ScientificName, weed.ScientificNameAuthority) = TextUtil.SplitScientificName(weed.ScientificNameAsPrinted);
        weed.CommonName = DisplayCommonName(weed);
        weed.Id = TextUtil.Slug(weed.CommonName);
        foreach (Match m in Regex.Matches(weed.Description.Text, @"also known as (?<n>[A-Z][A-Za-z'’ -]+?)(?=,|\.|\s+is\b)"))
            weed.OtherCommonNames.Add(m.Groups["n"].Value.Trim());

        if (weed.KarCitation is null)
            weed.SourceNotes.Add(new SourceNote { Note = "No K.A.R. citation is printed in this document." });

        ParseLifeCycle(weed);
        ParseFlowering(weed);

        weed.CombiningMethodsRule = FirstSentence([weed.ControlPractices.Text, weed.PreventionOfSpread.Text], @"must be used together");

        NoteDuplicateParagraphs(weed);
        return weed;
    }

    private static SectionKind? ClassifyHeading(PdfLine line)
    {
        if (line.Cells.Count != 1) return null;
        var t = line.Text.Trim();
        if (t.Length > 80) return null;
        if (t.Equals("DESCRIPTION", StringComparison.OrdinalIgnoreCase)) return SectionKind.Description;
        var isUpper = t == t.ToUpperInvariant();
        if (isUpper && t.StartsWith("PREVENTION OF SPREAD", StringComparison.Ordinal)) return SectionKind.Prevention;
        if (isUpper && t.EndsWith("CONTROL PRACTICES", StringComparison.Ordinal)) return SectionKind.ControlPractices;
        return t.ToLowerInvariant() switch
        {
            "cultural control" => SectionKind.Cultural,
            "mechanical control" => SectionKind.Mechanical,
            "chemical control" => SectionKind.Chemical,
            "biological control" => SectionKind.Biological,
            _ => null,
        };
    }

    private static string ToIsoDate(Match m)
    {
        var month = Array.FindIndex(TextUtil.MonthNames, n => n.Equals(m.Groups["month"].Value, StringComparison.OrdinalIgnoreCase)) + 1;
        var year = int.Parse(m.Groups["year"].Value, CultureInfo.InvariantCulture);
        return m.Groups["day"].Success
            ? $"{year:0000}-{month:00}-{int.Parse(m.Groups["day"].Value, CultureInfo.InvariantCulture):00}"
            : $"{year:0000}-{month:00}";
    }

    private static SectionText Prose(Section? section, double pitch)
    {
        if (section is null) return new SectionText();
        var paragraphs = TextUtil.SplitParagraphs(section.Lines, pitch)
            .Select(p => TextUtil.JoinLines(p.Select(l => l.Text)));
        return Finish(section, paragraphs);
    }

    private static SectionText Finish(Section section, IEnumerable<string> blocks) => new()
    {
        HeadingAsPrinted = section.Heading.Text.Trim(),
        Text = string.Join("\n\n", blocks.Where(b => b.Length > 0)),
        PageStart = section.Heading.Page,
        PageEnd = section.Lines.Count > 0 ? section.Lines[^1].Page : section.Heading.Page,
    };

    // ----- Chemical Control -----

    private static void ParseChemical(Weed weed, Section? section, double pitch, HerbicideAliases aliases, string fileName, List<string> warnings)
    {
        if (section is null) return;
        var lines = section.Lines;
        var header = lines.FindIndex(l => HerbicideHeader().IsMatch(TextUtil.Collapse(l.Text)));
        var blocks = new List<string>();
        var prose = new List<string>();

        void AddProse(IReadOnlyList<PdfLine> part)
        {
            foreach (var p in TextUtil.SplitParagraphs(part, pitch))
            {
                var text = TextUtil.JoinLines(p.Select(l => l.Text));
                blocks.Add(text);
                prose.Add(text);
            }
        }

        if (header < 0)
        {
            warnings.Add($"{fileName}: herbicide table header not found");
            AddProse(lines);
        }
        else
        {
            // A row is a line with exactly two cells whose second cell is a group number. Rows may
            // continue on the next page under a repeated header. Anything else is prose and is
            // never turned into a herbicide.
            AddProse(lines.Take(header).ToList());
            var table = new List<string> { "Herbicide\tMode of Action" };
            var after = new List<PdfLine>();
            foreach (var line in lines.Skip(header + 1))
            {
                if (HerbicideHeader().IsMatch(TextUtil.Collapse(line.Text))) continue;
                if (line.Cells.Count == 2 && GroupCell().IsMatch(line.Cells[1].Text.Trim()))
                {
                    var name = line.Cells[0].Text.Trim();
                    var group = line.Cells[1].Text.Trim();
                    weed.Herbicides.Add(new Herbicide
                    {
                        NameAsPrinted = name,
                        GroupAsPrinted = group,
                        Groups = Regex.Matches(group, @"\d+").Select(x => int.Parse(x.Value, CultureInfo.InvariantCulture)).ToList(),
                        ActiveKey = aliases.KeyFor(name),
                        Page = line.Page,
                    });
                    table.Add($"{name}\t{group}");
                    continue;
                }
                if (line.Cells.Count >= 2)
                    warnings.Add($"{fileName}: a line in the herbicide table area has columns but no group number and was kept as text: \"{line.Text.Trim()}\"");
                else if (after.Count == 0 && HerbicideRow().IsMatch(line.Text.Trim()) && line.Text.Trim().Length <= 40)
                    warnings.Add($"{fileName}: the line \"{line.Text.Trim()}\" follows the herbicide table and ends in a number; if it is a table row its columns are too close together to tell");
                after.Add(line);
            }
            if (weed.Herbicides.Count == 0) warnings.Add($"{fileName}: the herbicide table has a header but no rows could be read");
            blocks.Add(string.Join("\n", table));
            AddProse(after);
        }

        weed.ChemicalControl = Finish(section, blocks);

        var costShare = prose.Where(p => Regex.IsMatch(p, @"cost[- ]share", RegexOptions.IgnoreCase)).ToList();
        if (costShare.Count > 0) weed.CostShareText = string.Join("\n\n", costShare);

        // The documents make the whole table eligible in one sentence; there are no per-row marks.
        var tableEligible = prose.Any(p => Regex.IsMatch(p, @"herbicides(?: listed below)? may be used for cost-share", RegexOptions.IgnoreCase));
        foreach (var h in weed.Herbicides) h.CostShareEligible = tableEligible ? true : null;

        var proseText = string.Join("\n\n", prose);
        weed.ModeOfActionAdvice = FirstSentence([proseText], @"modes? of action");
        var timing = prose.Where(p => Regex.IsMatch(p, @"\bapplications? should be made\b|\bshould be applied\b", RegexOptions.IgnoreCase)).ToList();
        if (timing.Count > 0) weed.DocumentTimingText = string.Join("\n\n", timing);
    }

    // ----- Biological Control -----

    private static bool IsAgentLine(PdfLine line)
    {
        var first = line.Cells[0].Text.Trim();
        if (!Binomial().IsMatch(first)) return false;
        return line.Cells.Count == 2 || (line.Cells.Count == 1 && line.Text.Trim().Length < 40);
    }

    private static void ParseBiological(Weed weed, Section? section, double pitch, List<string> warnings)
    {
        if (section is null) return;
        var blocks = new List<string>();
        var pendingProse = new List<PdfLine>();
        var lastProse = new List<string>();

        void FlushProse()
        {
            if (pendingProse.Count == 0) return;
            lastProse = TextUtil.SplitParagraphs(pendingProse, pitch).Select(p => TextUtil.JoinLines(p.Select(l => l.Text))).ToList();
            blocks.AddRange(lastProse);
            pendingProse.Clear();
        }

        var lines = section.Lines;
        for (var i = 0; i < lines.Count; i++)
        {
            if (!IsAgentLine(lines[i]))
            {
                pendingProse.Add(lines[i]);
                continue;
            }
            FlushProse();
            var note = AvailabilityNote(lastProse);
            var rows = new List<string>();
            for (; i < lines.Count && IsAgentLine(lines[i]); i++)
            {
                var line = lines[i];
                var sci = line.Cells[0].Text.Trim();
                var common = line.Cells.Count == 2 ? line.Cells[1].Text.Trim() : null;
                weed.BiologicalAgents.Add(new BiologicalAgent { ScientificName = sci, CommonName = common, AvailabilityNote = note, Page = line.Page });
                rows.Add(common is null ? sci : $"{sci}\t{common}");
            }
            i--;
            blocks.Add(string.Join("\n", rows));
            lastProse = [];
        }
        FlushProse();

        weed.BiologicalControl = Finish(section, blocks);
        weed.NoBiologicalAgentsStatement = FirstSentence([weed.BiologicalControl.Text], @"There are no biological control");
        if (weed.BiologicalAgents.Count == 0 && weed.NoBiologicalAgentsStatement is null)
            warnings.Add($"{weed.SourceFile}: the Biological Control section has no agent list and no sentence saying there are none; check how its agents are laid out");
    }

    /// <summary>
    /// The document's own words about the agents listed right after them: from the first sentence
    /// that refers to "the following" or "the below" agents to the end of that paragraph.
    /// </summary>
    private static string? AvailabilityNote(List<string> precedingParagraphs)
    {
        if (precedingParagraphs.Count == 0) return null;
        var sentences = TextUtil.Sentences(precedingParagraphs[^1]);
        var start = sentences.FindIndex(s => Regex.IsMatch(s, @"\b(following|below)\b", RegexOptions.IgnoreCase));
        return start < 0 ? precedingParagraphs[^1] : string.Join(" ", sentences.Skip(start));
    }

    // ----- Names -----

    private static void ReadNamesFromFirstSentence(Weed weed, string fileName, List<string> warnings)
    {
        // New layout: "Hoary Cress (Lepidium draba L.) is a perennial forb ..."
        var text = weed.Description.Text;
        var open = text.IndexOf('(');
        var close = open < 0 ? -1 : TextUtil.MatchParen(text, open);
        if (open <= 0 || close < 0 || open > 80)
        {
            warnings.Add($"{fileName}: scientific name not found in the title block or the first sentence");
            return;
        }
        weed.ScientificNameAsPrinted = text[(open + 1)..(close - 1)].Trim();
        weed.FieldPages["scientificName"] = weed.Description.PageStart;
    }

    /// <summary>
    /// The title is usually in capitals, so the display name takes its capitalisation from how the
    /// document writes the name in running text ("Canada thistle", "Johnsongrass").
    /// </summary>
    private static string DisplayCommonName(Weed weed)
    {
        var title = weed.CommonNameAsPrinted;
        if (title.Length == 0) return "";
        var body = string.Join(" ", weed.Description.Text, weed.PreventionOfSpread.Text, weed.ControlPractices.Text, weed.CulturalControl.Text);
        var variants = Regex.Matches(body, @"(?<=[a-z,;]\s)" + Regex.Escape(title).Replace(@"\ ", @"\s+"), RegexOptions.IgnoreCase)
            .Select(m => TextUtil.Collapse(m.Value))
            .GroupBy(v => v)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefault();
        var name = variants ?? title.ToLowerInvariant();
        return char.ToUpperInvariant(name[0]) + name[1..];
    }

    // ----- Life cycle and flowering -----

    [GeneratedRegex(@"\b(winter annual|summer annual|short-lived perennial|annual|biennial|perennial)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LifeCycleTerm();

    private static void ParseLifeCycle(Weed weed)
    {
        (string Name, string Text)[] order =
        [
            ("Description", weed.Description.Text),
            ("Control Practices", weed.ControlPractices.Text),
            ("Mechanical Control", weed.MechanicalControl.Text),
        ];
        foreach (var (name, text) in order)
        {
            var sentences = TextUtil.Sentences(text).Where(s => LifeCycleTerm().IsMatch(s)).ToList();
            if (sentences.Count == 0) continue;
            // Outside the Description only the first statement is taken.
            if (name != "Description") sentences = sentences.Take(1).ToList();
            weed.LifeCycleText = string.Join(" ", sentences);
            weed.LifeCycleSourceSection = name;
            weed.LifeCycleTerms = sentences.SelectMany(s => LifeCycleTerm().Matches(s).Select(m => m.Value.ToLowerInvariant())).Distinct().ToList();
            return;
        }
    }

    private static void ParseFlowering(Weed weed)
    {
        var sentence = TextUtil.Sentences(weed.Description.Text).FirstOrDefault(s =>
            Regex.IsMatch(s, @"\b(flowering|flowers from)\b", RegexOptions.IgnoreCase)
            && Regex.IsMatch(s, @"\b(" + TextUtil.MonthPattern + @"|frost)\b")); // case-sensitive: the verb "may" is not May
        if (sentence is null) return;
        weed.FloweringText = sentence;

        var withoutAsides = Regex.Replace(sentence, @"\([^)]*\)", " ");
        var fruitAt = Regex.Match(withoutAsides, @"\bfruiting\b", RegexOptions.IgnoreCase);
        var flowerPart = fruitAt.Success ? withoutAsides[..fruitAt.Index] : withoutAsides;
        var fruitPart = fruitAt.Success ? withoutAsides[fruitAt.Index..] : null;

        var flowering = Range(flowerPart);
        var fruiting = fruitPart is null ? null : Range(fruitPart);
        // "Flowering and fruiting August-October." gives one range for both.
        if (flowering is null && fruiting is not null) flowering = new MonthRange { StartMonth = fruiting.StartMonth, EndMonth = fruiting.EndMonth, UntilFrost = fruiting.UntilFrost };
        // A printed aside such as "(occasionally until frost)" is kept with the part it sits in.
        foreach (Match aside in Regex.Matches(sentence, @"\([^)]*\)"))
        {
            var owner = fruitAt.Success && aside.Index > sentence.IndexOf("fruiting", StringComparison.OrdinalIgnoreCase) ? fruiting : flowering;
            if (owner is not null) owner.QualifierAsPrinted = owner.QualifierAsPrinted is null ? aside.Value : owner.QualifierAsPrinted + " " + aside.Value;
        }
        weed.Flowering = flowering;
        weed.Fruiting = fruiting;
    }

    private static MonthRange? Range(string text)
    {
        var months = Regex.Matches(text, @"\b(" + TextUtil.MonthPattern + @")\b")
            .Select(m => Array.IndexOf(TextUtil.MonthNames, m.Value) + 1)
            .ToList();
        var frost = Regex.IsMatch(text, @"\bfrost\b", RegexOptions.IgnoreCase);
        if (months.Count == 0 && !frost) return null;
        return new MonthRange
        {
            StartMonth = months.Count > 0 ? months[0] : null,
            EndMonth = frost ? null : months.Count > 0 ? months[^1] : null,
            UntilFrost = frost,
        };
    }

    // ----- Helpers -----

    private static string? FirstSentence(IEnumerable<string> texts, string pattern)
    {
        foreach (var text in texts)
        {
            var hit = TextUtil.Sentences(text).FirstOrDefault(s => Regex.IsMatch(s, pattern, RegexOptions.IgnoreCase));
            if (hit is not null) return hit;
        }
        return null;
    }

    private static void NoteDuplicateParagraphs(Weed weed)
    {
        (string Name, SectionText Section)[] sections =
        [
            ("Description", weed.Description), ("Prevention of Spread", weed.PreventionOfSpread), ("Control Practices", weed.ControlPractices),
            ("Cultural Control", weed.CulturalControl), ("Mechanical Control", weed.MechanicalControl),
            ("Chemical Control", weed.ChemicalControl), ("Biological Control", weed.BiologicalControl),
        ];
        var seen = new Dictionary<string, string>();
        foreach (var (name, section) in sections)
        {
            foreach (var paragraph in section.Text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (paragraph.Length < 60 || paragraph.Contains('\t')) continue;
                if (seen.TryGetValue(paragraph, out var first))
                    weed.SourceNotes.Add(new SourceNote { Note = first == name
                        ? $"This paragraph is printed twice in the {name} section. Both are kept."
                        : $"This paragraph is printed twice in the document ({first} and {name}). Both are kept.", Quote = paragraph });
                else seen[paragraph] = name;
            }
        }
    }
}
