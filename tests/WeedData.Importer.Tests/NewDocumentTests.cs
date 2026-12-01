using KansasWeedId.Core.Data;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace WeedData.Importer.Tests;

/// <summary>
/// "Dropping a new PDF in the folder and re-running the importer must add that weed with no code
/// change." These tests build control documents for made-up weeds in both layouts, put them in an
/// empty folder and run the importer on it. The plant, herbicide and insect names are invented.
/// </summary>
public sealed class NewDocumentTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "weed-importer-tests-" + Guid.NewGuid().ToString("N"));

    public NewDocumentTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>Writes lines top-down. A null entry leaves a blank line; a tuple puts two cells on one line.</summary>
    private static byte[] BuildPdf(IEnumerable<object?[]> pages)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var lines in pages)
        {
            var page = builder.AddPage(PageSize.Letter);
            double y = 740;
            foreach (var line in lines)
            {
                switch (line)
                {
                    case null: break;
                    case string text: page.AddText(text, 10, new PdfPoint(72, y), font); break;
                    case (string left, string right):
                        page.AddText(left, 10, new PdfPoint(200, y), font);
                        page.AddText(right, 10, new PdfPoint(330, y), font);
                        break;
                    case (double x, string text): page.AddText(text, 10, new PdfPoint(x, y), font); break;
                    case 0: y = 77 + 13; break; // jump to the footer area at the bottom of the page
                }
                y -= 13;
            }
        }
        return builder.Build();
    }

    private static object?[] Body(string weed, string upper) =>
    [
        null, "PREVENTION OF SPREAD", null,
        $"The Noxious Weed Act requires all landowners to control the spread of {weed}.", null,
        $"{upper} CONTROL PRACTICES", null,
        $"Because {weed} is a perennial, one or more of the following methods must be used together to",
        $"control {weed}.", null,
        "Cultural Control", null,
        "Cultural weed control involves land and vegetation management techniques.", null,
        "Mechanical Control", null,
        $"Repeated mowing before flowering will reduce {weed} seed production over a two-", "year period.", null,
        "Chemical Control", null,
        "The following herbicides may be used for cost-share with landowners. Be sure to follow all label", "directions.", null,
        ("Herbicide", "Mode of Action"),
        ("alphacide", "4"),
        ("betacide methyl", "2"),
        ("gammacide", "14"), null,
        "Biological Control", null,
        $"The following agent is permitted for use on {weed} in Kansas.", null,
        ("Fictus weevilus", "made-up seed weevil"),
    ];

    private WeedDataFile Import() => WeedImporter.Run(new ImportOptions { SourceDir = _dir });

    [Fact]
    public void A_new_document_in_the_older_layout_is_imported_as_a_county_option_weed()
    {
        object?[] page =
        [
            (240.0, "KANSAS DEPARTMENT OF AGRICULTURE"),
            (260.0, "RUSH COUNTY, KANSAS"), null,
            (245.0, "OFFICIAL CONTROL METHODS FOR"),
            (280.0, "YELLOW TESTWEED"),
            (270.0, "Testus luteus (L.) Example"),
            (265.0, "Revised June 1, 2026"), null,
            "DESCRIPTION", null,
            "Yellow testweed is a perennial forb with yellow flowers. Stems grow 1-",
            "2 feet tall. Flowering June-August; fruiting July-frost.",
            .. Body("yellow testweed", "YELLOW TESTWEED"),
        ];
        File.WriteAllBytes(Path.Combine(_dir, "yellowtestweed.pdf"), BuildPdf([page]));

        var data = Import();
        var weed = Assert.Single(data.Weeds);
        Assert.DoesNotContain(data.Warnings, w => w.Contains(".pdf"));
        Assert.Equal(("yellow-testweed", "Yellow testweed"), (weed.Id, weed.CommonName));
        Assert.Equal(RegulatoryStatus.CountyOption, weed.Status);
        Assert.Equal("Rush", weed.County);
        Assert.Null(weed.KarCitation);
        Assert.Equal(("Testus luteus", "(L.) Example"), (weed.ScientificName, weed.ScientificNameAuthority));
        Assert.Equal(("Revised June 1, 2026", "2026-06-01"), (weed.RevisionDateAsPrinted, weed.RevisionDate));
        Assert.Contains("Stems grow 1-2 feet tall.", weed.Description.Text);
        Assert.Equal((6, 8), (weed.Flowering!.StartMonth, weed.Flowering.EndMonth));
        Assert.True(weed.Fruiting!.UntilFrost);
        Assert.Equal(["alphacide=4", "betacide methyl=2", "gammacide=14"], weed.Herbicides.Select(h => $"{h.NameAsPrinted}={h.GroupAsPrinted}"));
        Assert.All(weed.Herbicides, h => Assert.True(h.CostShareEligible));
        var agent = Assert.Single(weed.BiologicalAgents);
        Assert.Equal(("Fictus weevilus", "made-up seed weevil"), (agent.ScientificName, agent.CommonName));
        Assert.Contains("over a two-year period.", weed.MechanicalControl.Text);
        Assert.NotNull(weed.CombiningMethodsRule);
        Assert.Equal(["forb"], weed.Facets.GrowthForms.Select(f => f.Value));
        Assert.Equal(["yellow"], weed.Facets.FlowerColors.Select(f => f.Value));
        Assert.Contains(data.Taxonomy.Names, n => n.TargetId == "yellow-testweed" && n.CanonicalName == "testus luteus");
    }

    [Fact]
    public void A_new_document_in_the_newer_layout_is_imported_as_a_state_noxious_weed()
    {
        object?[] page1 =
        [
            (200.0, "OFFICIAL CONTROL METHODS FOR PURPLE TESTWEED"), null,
            "DESCRIPTION", null,
            "Purple testweed (Testus purpureus (Dum. Cours.) G. Example), also known as Sample weed, is a",
            "biennial or short-lived perennial. Flowers are purple. Flowering occurs from May until July, and",
            "fruiting occurs from June until August.",
            .. Body("purple testweed", "PURPLE TESTWEED").Take(19),
            0,
            (450.0, "K.A.R. 4-8-27(z)"),
            (470.0, "Page 1 of 2"),
            "Revised June 2026",
        ];
        object?[] page2 =
        [
            (240.0, "KANSAS DEPARTMENT OF AGRICULTURE"),
            (200.0, "OFFICIAL CONTROL METHODS FOR PURPLE TESTWEED"),
            .. Body("purple testweed", "PURPLE TESTWEED").Skip(19),
            0,
            (450.0, "K.A.R. 4-8-27(z)"),
            (470.0, "Page 2 of 2"),
            "Revised June 2026",
        ];
        File.WriteAllBytes(Path.Combine(_dir, "Purple Testweed Control Methods.pdf"), BuildPdf([page1, page2]));

        var data = Import();
        var weed = Assert.Single(data.Weeds);
        Assert.DoesNotContain(data.Warnings, w => w.Contains(".pdf"));
        Assert.Equal("Purple testweed", weed.CommonName);
        Assert.Equal(RegulatoryStatus.StateNoxious, weed.Status);
        Assert.Equal("K.A.R. 4-8-27(z)", weed.KarCitation);
        Assert.Equal(("Revised June 2026", "2026-06"), (weed.RevisionDateAsPrinted, weed.RevisionDate));
        Assert.Equal("Testus purpureus (Dum. Cours.) G. Example", weed.ScientificNameAsPrinted);
        Assert.Equal("Testus purpureus", weed.ScientificName);
        Assert.Equal(["Sample weed"], weed.OtherCommonNames);
        Assert.Equal(["biennial", "short-lived perennial"], weed.LifeCycleTerms);
        Assert.Equal(3, weed.Herbicides.Count);
        Assert.Equal(2, weed.Herbicides[0].Page);
        Assert.Single(weed.BiologicalAgents);
        Assert.DoesNotContain("K.A.R.", WeedImporter.AllText(weed));
        Assert.DoesNotContain("Page 1 of 2", WeedImporter.AllText(weed));
    }

    [Fact]
    public void Awkward_layouts_do_not_lose_or_invent_content()
    {
        object?[] page1 =
        [
            (200.0, "OFFICIAL CONTROL METHODS FOR GREEN TESTWEED"), null,
            "DESCRIPTION", null,
            "Green testweed (Testus viridis L.) is a perennial forb. Flowering plants may reach 6 feet.",
            "Flowering July-August; fruiting August-September.", null,
            "PREVENTION OF SPREAD", null,
            "The Noxious Weed Act requires all landowners to control the spread of green testweed.", null,
            "GREEN TESTWEED CONTROL PRACTICES", null,
            "Contact your county noxious weed director for more information.", null,
            "Cultural Control", null,
            "The list of practices in this section replaces the list that was issued as part of the document",
            "Revised June 2024",
            "and earlier lists.", null,
            "Mechanical Control", null,
            "Mowing before flowering reduces seed production. Retreatment is usually needed in year 2", null,
            "Chemical Control", null,
            "The following herbicides may be used for cost-share with landowners.", null,
            ("Herbicide", "Mode of Action"),
            ("alphacide", "4"),
            0,
            (450.0, "K.A.R. 4-8-27 (y)"),
            (470.0, "Page 1 of 2"),
            "Revised June 2026",
        ];
        object?[] page2 =
        [
            (240.0, "KANSAS DEPARTMENT OF AGRICULTURE"),
            (200.0, "OFFICIAL CONTROL METHODS FOR GREEN TESTWEED"), null,
            ("Herbicide", "Mode of Action"),
            ("betacide methyl", "2"),
            ("gammacide + deltacide", "14, 15"), null,
            "Retreatment is usually needed in year 2", null,
            "Biological Control", null,
            "The following agents are permitted for use on green testweed in Kansas.", null,
            ("Fictus weevilus", "made-up seed weevil"),
            ("Fictus weevilus minor", "lesser made-up weevil"),
            ("Fictus motus var. alba", "pale moth"),
        ];
        File.WriteAllBytes(Path.Combine(_dir, "Green Testweed Control Methods.pdf"), BuildPdf([page1, page2]));

        var data = Import();
        var weed = Assert.Single(data.Weeds);

        // A table that continues on the next page under a repeated header is read to the end.
        Assert.Equal(["alphacide=4", "betacide methyl=2", "gammacide + deltacide=14, 15"], weed.Herbicides.Select(h => $"{h.NameAsPrinted}={h.GroupAsPrinted}"));
        Assert.Equal([14, 15], weed.Herbicides[2].Groups);
        Assert.Equal([1, 2, 2], weed.Herbicides.Select(h => h.Page));
        // A sentence that ends in a number is not a herbicide; it stays in the text and is reported.
        Assert.Contains("Retreatment is usually needed in year 2", weed.ChemicalControl.Text);
        Assert.Contains("Retreatment is usually needed in year 2", weed.MechanicalControl.Text);
        Assert.Contains(data.Warnings, w => w.Contains("Retreatment is usually needed in year 2"));

        // A body line that reads like a footer stays in the body; the real footer gives the date.
        Assert.Equal(("Revised June 2026", "2026-06"), (weed.RevisionDateAsPrinted, weed.RevisionDate));
        Assert.Contains("Revised June 2024", weed.CulturalControl.Text);
        Assert.Contains("and earlier lists.", weed.CulturalControl.Text);
        Assert.Equal("K.A.R. 4-8-27(y)", weed.KarCitation);
        Assert.DoesNotContain("K.A.R.", WeedImporter.AllText(weed));

        // The verb "may" is not the month May.
        Assert.Equal("Flowering July-August; fruiting August-September.", weed.FloweringText);
        Assert.Equal((7, 8), (weed.Flowering!.StartMonth, weed.Flowering.EndMonth));

        // Agents with three-part names are agents.
        Assert.Equal(["Fictus weevilus", "Fictus weevilus minor", "Fictus motus var. alba"], weed.BiologicalAgents.Select(a => a.ScientificName));
        Assert.All(weed.BiologicalAgents, a => Assert.Equal("The following agents are permitted for use on green testweed in Kansas.", a.AvailabilityNote));
    }

    [Fact]
    public void A_revised_edition_beside_the_old_one_replaces_it()
    {
        object?[] Page(string date, string herbicide) =>
        [
            (240.0, "KANSAS DEPARTMENT OF AGRICULTURE"), null,
            (245.0, "OFFICIAL CONTROL METHODS FOR"),
            (280.0, "YELLOW TESTWEED"),
            (270.0, "Testus luteus (L.) Example"),
            (265.0, date), null,
            "DESCRIPTION", null,
            "Yellow testweed is a perennial forb with yellow flowers. Flowering June-August; fruiting July-frost.",
            .. Body("yellow testweed", "YELLOW TESTWEED").Select(l => l is ("alphacide", "4") ? (object?)(herbicide, "4") : l),
        ];
        File.WriteAllBytes(Path.Combine(_dir, "old.pdf"), BuildPdf([Page("Revised June 1, 2020", "alphacide")]));
        File.WriteAllBytes(Path.Combine(_dir, "new.pdf"), BuildPdf([Page("Revised March 2026", "omegacide")]));

        var data = Import();
        var weed = Assert.Single(data.Weeds);
        Assert.Equal("new.pdf", weed.SourceFile);
        Assert.Equal("omegacide", weed.Herbicides[0].NameAsPrinted);
        Assert.Contains(data.Warnings, w => w.Contains("More than one document describes") && w.Contains("new.pdf is used"));
    }

    [Fact]
    public void A_new_weed_without_cached_taxonomy_says_so()
    {
        object?[] page =
        [
            (200.0, "OFFICIAL CONTROL METHODS FOR PURPLE TESTWEED"), null,
            "DESCRIPTION", null,
            "Purple testweed (Testus purpureus L.) is a perennial forb.",
            .. Body("purple testweed", "PURPLE TESTWEED"),
        ];
        File.WriteAllBytes(Path.Combine(_dir, "p.pdf"), BuildPdf([page]));
        var data = Import();
        Assert.Contains(data.Warnings, w => w.Contains("--refresh-taxonomy"));
        Assert.False(Directory.Exists(Path.Combine(_dir, "taxonomy")), "an offline import must not write into source-docs");
    }

    [Fact]
    public void A_scan_without_a_transcript_and_an_unknown_pdf_are_reported_not_imported()
    {
        File.WriteAllBytes(Path.Combine(_dir, "scan.pdf"), BuildPdf([[]]));
        File.WriteAllBytes(Path.Combine(_dir, "letter.pdf"), BuildPdf([["Dear reader, this is a letter with enough words in it to count as a text PDF.", "It has several lines of ordinary prose and nothing else of interest to an importer at all."]]));

        var data = Import();
        Assert.Empty(data.Weeds);
        Assert.Null(data.Federal);
        Assert.Contains(data.Warnings, w => w.StartsWith("scan.pdf") && w.Contains("no transcript"));
        Assert.Contains(data.Warnings, w => w.StartsWith("letter.pdf") && w.Contains("not recognised"));
    }
}
