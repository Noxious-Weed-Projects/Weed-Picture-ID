using System.Text.RegularExpressions;
using KansasWeedId.Core.Data;
using KansasWeedId.Core.Storage;

namespace KansasWeedId.Core.Profiles;

// Everything a profile screen shows, worked out from the stored documents. The words shown as
// document text are the documents' own; the few lines the app adds itself are the constants in
// AppText, so it is always clear which is which.

/// <summary>Wording written for the app, not taken from any document.</summary>
public static class AppText
{
    /// <summary>Shown permanently on every chemical-control screen.</summary>
    public const string LabelNotice = "Read and follow the product label. The label is the law.";

    public const string TimingNotLoaded = "Timing not loaded, see product label.";

    public const string RatesNotice = "Rates and timing below are quoted from the K-State guide. Where the product label differs, the label governs.";

    public const string ConfirmByDescription = "Check the plant against this description before acting. A photo match is never certain.";

    public const string KeyNarrowsOnly = "This key only narrows the list. Open a weed and check the plant against its full description before acting.";

    public const string SimilarNames = "These weeds in the list have similar names. Compare their descriptions. (This grouping is the app's, not from the documents.)";

    public const string DocumentTimingAlsoAbove = "From the control document (the same paragraph appears in the text above):";

    public const string FederalNoControlMethods = "The federal quarantine order gives no control methods. It prohibits moving these plants.";

    /// <summary>The order itself has no reporting instruction; this line is the app's.</summary>
    public const string FederalReport = "If you find a plant you believe is on this list, report it to the Kansas Department of Agriculture. (This reporting advice is the app's wording; the order does not include one.)";

    public const string FederalLetterhead = "The order's letterhead gives these offices and numbers. The order does not say which one takes reports.";
}

/// <summary>A paragraph of document text, with any note about an oddity printed in it.</summary>
public sealed record DocParagraph(string Text, string? Note = null)
{
    public bool HasNote => Note is not null;
}

public sealed record HerbicideLine(string Name, string Group, IReadOnlyList<int> Groups, bool CostShareEligible, string ActiveKey);

public sealed record AgentLine(string ScientificName, string? CommonName);

/// <summary>One piece of the Biological Control section, in the document's order: a paragraph or a list of agents.</summary>
public sealed record BiologicalBlock(string? Paragraph, IReadOnlyList<AgentLine> Agents, string? Note = null)
{
    public bool IsAgentList => Agents.Count > 0;
    public bool HasNote => Note is not null;
}

public sealed record TimingLine(
    string ProductAndRate,
    string ActiveIngredients,
    string Comments,
    string PageReference,
    string TableTitle,
    /// <summary>The guide's heading when it is not exactly the weed's own name (for example "Old World Bluestems").</summary>
    string? GuideHeading,
    /// <summary>
    /// Says which active ingredients in the row are not on the weed's KDA herbicide list; null
    /// when all are listed, or when the row's active ingredients could not be read.
    /// </summary>
    string? NotOnKdaList)
{
    public bool HasNotOnKdaList => NotOnKdaList is not null;
}

public sealed record LookAlike(string WeedId, string CommonName, string ScientificName);

public sealed class WeedProfile
{
    public required Weed Weed { get; init; }
    public required string StatusBadge { get; init; }
    public string? StatusDetail { get; init; }
    public required string SourceLine { get; init; }

    public required IReadOnlyList<DocParagraph> Description { get; init; }
    public required IReadOnlyList<DocParagraph> PreventionOfSpread { get; init; }
    public required IReadOnlyList<DocParagraph> ControlPractices { get; init; }
    public required IReadOnlyList<DocParagraph> CulturalControl { get; init; }
    public required IReadOnlyList<DocParagraph> MechanicalControl { get; init; }

    /// <summary>The Chemical Control paragraphs, without the herbicide table.</summary>
    public required IReadOnlyList<DocParagraph> ChemicalText { get; init; }
    public required IReadOnlyList<HerbicideLine> Herbicides { get; init; }
    /// <summary>Timing the control document itself gives (only Amur honeysuckle has one).</summary>
    public string? DocumentTiming { get; init; }
    public required IReadOnlyList<TimingLine> Timing { get; init; }
    /// <summary>Set when neither the control document nor the guide gives timing for this weed.</summary>
    public string? TimingMessage { get; init; }
    /// <summary>Set when the guide has rows for this weed but none for some of its KDA-listed herbicides.</summary>
    public string? UncoveredHerbicides { get; init; }
    public string? TimingSourceLine { get; init; }
    public string? ProductHeading { get; init; }
    public string? ActiveIngredientHeading { get; init; }
    public string? CommentsHeading { get; init; }
    public required IReadOnlyList<string> TimingFootnotes { get; init; }

    public required IReadOnlyList<BiologicalBlock> BiologicalControl { get; init; }

    /// <summary>Notes that are not tied to a paragraph (the name, the citation, a table row).</summary>
    public required IReadOnlyList<SourceNote> GeneralNotes { get; init; }
    public required IReadOnlyList<SourceNote> AllNotes { get; init; }
    public required IReadOnlyList<LookAlike> LookAlikes { get; init; }
}

public static class WeedProfileBuilder
{
    public static WeedProfile Build(Weed weed, IReadOnlyList<TimingEntry> timing, TimingSource? timingSource, IReadOnlyList<WeedSummary> allWeeds)
    {
        var listed = weed.Herbicides.Select(h => h.ActiveKey).ToHashSet();
        var timingLines = timing.Select(t => new TimingLine(
            t.ProductAndRate,
            t.ActiveIngredientCell,
            t.Comments,
            timingSource is null ? $"p. {t.PrintedPage}" : $"{timingSource.Title}, p. {t.PrintedPage}",
            t.TableTitle,
            string.Equals(t.WeedHeadingAsPrinted.Trim(), weed.CommonName, StringComparison.OrdinalIgnoreCase) ? null : t.WeedHeadingAsPrinted,
            NotOnList(t, listed))).ToList();

        // KDA-listed herbicides that no guide row for this weed mentions.
        var covered = timing.SelectMany(t => t.ActiveIngredients).Select(a => a.ActiveKey).ToHashSet();
        var uncovered = timingLines.Count == 0 ? [] : weed.Herbicides.Where(h => !covered.Contains(h.ActiveKey)).Select(h => h.NameAsPrinted).ToList();

        // A note that quotes the document is shown under the paragraph containing the quote.
        var placed = new HashSet<SourceNote>(ReferenceEqualityComparer.Instance);
        IReadOnlyList<DocParagraph> Section(string text) => Paragraphs(text).Select(p => new DocParagraph(p, NoteFor(p, weed.SourceNotes, placed))).ToList();

        var description = Section(weed.Description.Text);
        var prevention = Section(weed.PreventionOfSpread.Text);
        var practices = Section(weed.ControlPractices.Text);
        var cultural = Section(weed.CulturalControl.Text);
        var mechanical = Section(weed.MechanicalControl.Text);
        var chemical = Section(weed.ChemicalControl.Text);
        var biological = BiologicalBlocks(weed, placed);

        return new WeedProfile
        {
            Weed = weed,
            StatusBadge = weed.Status switch
            {
                RegulatoryStatus.StateNoxious => "State noxious weed",
                RegulatoryStatus.CountyOption => "County-option noxious weed",
                _ => "Federal quarantine",
            },
            StatusDetail = weed.Status == RegulatoryStatus.CountyOption && !string.IsNullOrWhiteSpace(weed.County) ? $"{weed.County} County" : null,
            SourceLine = SourceCitation.For(weed),
            Description = description,
            PreventionOfSpread = prevention,
            ControlPractices = practices,
            CulturalControl = cultural,
            MechanicalControl = mechanical,
            ChemicalText = chemical,
            Herbicides = weed.Herbicides.Select(h => new HerbicideLine(h.NameAsPrinted, h.GroupAsPrinted, h.Groups, h.CostShareEligible == true, h.ActiveKey)).ToList(),
            DocumentTiming = weed.DocumentTimingText,
            Timing = timingLines,
            TimingMessage = timingLines.Count == 0 && weed.DocumentTimingText is null ? AppText.TimingNotLoaded : null,
            UncoveredHerbicides = uncovered.Count == 0 ? null : $"No timing in the guide for: {string.Join(", ", uncovered)}. {AppText.TimingNotLoaded}",
            TimingSourceLine = timingLines.Count == 0 || timingSource is null ? null : "Source: " + (timingSource.Citation ?? timingSource.Title),
            ProductHeading = timingSource?.ProductHeading,
            ActiveIngredientHeading = timingSource?.ActiveIngredientHeading,
            CommentsHeading = timingSource?.CommentsHeading,
            TimingFootnotes = timingLines.Count == 0 ? [] : timingSource?.Footnotes ?? [],
            BiologicalControl = biological,
            GeneralNotes = weed.SourceNotes.Where(n => !placed.Contains(n)).ToList(),
            AllNotes = weed.SourceNotes,
            LookAlikes = LookAlikes.For(weed.Id, allWeeds),
        };
    }

    private static string? NotOnList(TimingEntry row, HashSet<string> listed)
    {
        // When the active ingredients of a row could not be read, nothing is claimed either way.
        if (row.ActiveIngredients.Count == 0) return null;
        var missing = row.ActiveIngredients.Where(a => !listed.Contains(a.ActiveKey)).Select(a => a.NameAsPrinted).Distinct().ToList();
        return missing.Count switch
        {
            0 => null,
            1 => $"{missing[0]} is not on the KDA cost-share list above.",
            _ => $"{string.Join(", ", missing)} are not on the KDA cost-share list above.",
        };
    }

    private static string? NoteFor(string paragraph, IReadOnlyList<SourceNote> notes, HashSet<SourceNote> placed)
    {
        var here = notes.Where(n => !string.IsNullOrEmpty(n.Quote) && paragraph.Contains(n.Quote!, StringComparison.Ordinal) && placed.Add(n)).ToList();
        return here.Count == 0 ? null : string.Join("\n\n", here.Select(n => n.Note));
    }

    /// <summary>The paragraphs of a section, leaving out table rows (which are shown as tables).</summary>
    public static IReadOnlyList<string> Paragraphs(string sectionText)
    {
        var result = new List<string>();
        foreach (var block in sectionText.ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            // Only the table rows of a block are left out; any other line in it is kept.
            var kept = string.Join("\n", block.Split('\n').Where(line => !line.Contains('\t')));
            if (kept.Trim().Length > 0) result.Add(kept);
        }
        return result;
    }

    private static List<BiologicalBlock> BiologicalBlocks(Weed weed, HashSet<SourceNote> placed)
    {
        var agents = new Dictionary<string, BiologicalAgent>(StringComparer.Ordinal);
        foreach (var agent in weed.BiologicalAgents) agents.TryAdd(agent.ScientificName, agent);

        var blocks = new List<BiologicalBlock>();
        foreach (var block in weed.BiologicalControl.Text.ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = block.Split('\n');
            // An agent line is exactly "scientific name" or "scientific name<TAB>common name" as the importer wrote it.
            bool IsAgent(string line)
            {
                var cells = line.Split('\t');
                return agents.TryGetValue(cells[0].Trim(), out var a) && (cells.Length == 1 ? a.CommonName is null : cells.Length == 2 && cells[1].Trim() == a.CommonName);
            }
            if (lines.All(IsAgent))
                blocks.Add(new BiologicalBlock(null, lines.Select(l => agents[l.Split('\t')[0].Trim()]).Select(a => new AgentLine(a.ScientificName, a.CommonName)).ToList()));
            else
            {
                // Anything else is shown as printed (a tab between columns becomes a space).
                var text = block.Replace('\t', ' ');
                blocks.Add(new BiologicalBlock(text, [], NoteFor(text, weed.SourceNotes, placed)));
            }
        }
        return blocks;
    }
}

/// <summary>
/// Weeds in the list whose names say they are the same kind of plant: the thistles, the teasels,
/// the knapweeds. This is the app's grouping by name, not a statement from any document.
/// </summary>
public static class LookAlikes
{
    public static IReadOnlyList<LookAlike> For(string weedId, IReadOnlyList<WeedSummary> all)
    {
        var self = all.FirstOrDefault(w => w.Id == weedId);
        if (self is null) return [];
        return all.Where(w => w.Id != weedId && (SameKind(w.CommonName, self.CommonName) || SameGenus(w.ScientificName, self.ScientificName)))
            .Select(w => new LookAlike(w.Id, w.CommonName, w.ScientificName)).ToList();
    }

    private static bool SameKind(string a, string b)
    {
        var ka = Kind(a);
        return ka is not null && ka == Kind(b);
    }

    private static bool SameGenus(string a, string b)
    {
        var ga = NameKey.Genus(a);
        return ga.Length > 0 && ga == NameKey.Genus(b);
    }

    /// <summary>The last word of a two-word or longer common name: "thistle", "teasel", "knapweed". One-word names have no kind.</summary>
    private static string? Kind(string commonName)
    {
        var words = commonName.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 1 ? words[^1] : null;
    }
}

/// <summary>What the federal list screens show.</summary>
public static partial class FederalText
{
    [GeneratedRegex(@"\[handwritten: (?<day>\d{1,2})\w*\]\s+DAY OF\s+\[handwritten: (?<month>[A-Za-z]+)\]\s+(?<year>\d{4})")]
    private static partial Regex SignatureDate();

    /// <summary>The letterhead lines of the order (addresses and telephone numbers), verbatim. Empty when the top of the order cannot be recognised.</summary>
    public static IReadOnlyList<string> Letterhead(FederalQuarantine federal)
    {
        var lines = new List<string>();
        foreach (var paragraph in federal.OrderText)
        {
            if (paragraph.Page != 1) return [];
            // The letterhead ends at the first heading or at the order's title.
            if (paragraph.IsHeading || (federal.Title.Length > 0 && paragraph.Text.Contains(federal.Title, StringComparison.OrdinalIgnoreCase))) return lines;
            if (paragraph.Text.StartsWith('[')) continue; // "[letterhead logo]"
            lines.Add(paragraph.Text);
        }
        return []; // no title found: do not pass the whole order off as a letterhead
    }

    /// <summary>"Source: KDA Federal Noxious Weed Quarantine order, signed July 1, 2021" (the date is read from the order's signature line).</summary>
    public static string SourceLine(FederalQuarantine federal)
    {
        const string title = "Source: KDA Federal Noxious Weed Quarantine order";
        var m = SignatureDate().Match(federal.OrderDateText ?? "");
        return m.Success ? $"{title}, signed {m.Groups["month"].Value} {m.Groups["day"].Value}, {m.Groups["year"].Value}" : title;
    }

    public static string GroupTitle(FederalGroup group) => group.Key switch
    {
        "aquatic" => "Aquatic and wetland weeds",
        "parasitic" => "Parasitic weeds",
        "terrestrial" => "Terrestrial weeds",
        _ => group.HeadingAsPrinted,
    };

    /// <summary>The name as the order narrows it: "Cuscuta spp.", "Caulerpa taxifolia, Mediterranean strain", "Rubus fruticosus (complex)".</summary>
    public static string DisplayName(FederalEntry entry)
    {
        if (entry.Rank == "genus") return entry.ScientificName + " spp.";
        if (string.IsNullOrWhiteSpace(entry.Qualifier)) return entry.ScientificName;
        return entry.Qualifier.StartsWith('(') ? $"{entry.ScientificName} {entry.Qualifier}" : $"{entry.ScientificName}, {entry.Qualifier}";
    }

    public static string RankText(FederalEntry entry) => entry.Rank switch
    {
        "genus" when entry.ExcludedSpecies.Count > 0 => $"Whole genus, other than {entry.ExcludedSpecies.Count} listed species",
        "genus" => "Whole genus",
        "infraspecific" => "A named variety or subspecies",
        _ => "Species",
    };

    /// <summary>Heading for the species the order leaves out of a genus entry, in the order's own words.</summary>
    public static string ExceptionsHeading(FederalEntry entry) =>
        $"Not covered by this order: {entry.ScientificName} spp. “other than the following species” ({entry.ExcludedSpecies.Count})";
}
