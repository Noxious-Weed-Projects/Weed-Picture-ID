using KansasWeedId.Core.Data;
using KansasWeedId.Core.Profiles;
using KansasWeedId.Core.Storage;

namespace KansasWeedId.Core.Tests;

/// <summary>weeds.json read once for the profile and key tests.</summary>
public sealed class WeedDataFixture
{
    public WeedDataFile Data { get; } = WeedDataJson.Deserialize(File.ReadAllText(TestDatabase.WeedsJsonPath));

    public IReadOnlyList<WeedSummary> Summaries => Data.Weeds
        .Select(w => new WeedSummary(w.Id, w.CommonName, w.ScientificName, w.Status, w.County, w.RevisionDate, w.RevisionDateAsPrinted)).ToList();

    public Weed Weed(string id) => Data.Weeds.Single(w => w.Id == id);

    public WeedProfile Profile(string id) =>
        WeedProfileBuilder.Build(Weed(id), Data.Timing.Entries.Where(t => t.WeedIds.Contains(id)).ToList(), Data.Timing.Source, Summaries);
}

public sealed class WeedProfileTests(WeedDataFixture fixture) : IClassFixture<WeedDataFixture>
{
    private static string Join(IEnumerable<DocParagraph> paragraphs) => string.Join("\n\n", paragraphs.Select(p => p.Text));

    [Fact]
    public void Every_profile_shows_all_of_the_documents_text_and_nothing_else()
    {
        foreach (var weed in fixture.Data.Weeds)
        {
            var p = fixture.Profile(weed.Id);
            Assert.Equal(weed.Description.Text, Join(p.Description));
            Assert.Equal(weed.PreventionOfSpread.Text, Join(p.PreventionOfSpread));
            Assert.Equal(weed.ControlPractices.Text, Join(p.ControlPractices));
            Assert.Equal(weed.CulturalControl.Text, Join(p.CulturalControl));
            Assert.Equal(weed.MechanicalControl.Text, Join(p.MechanicalControl));

            // Chemical: the paragraphs plus the table rows account for the whole section.
            var table = "Herbicide\tMode of Action\n" + string.Join("\n", p.Herbicides.Select(h => $"{h.Name}\t{h.Group}"));
            var rebuilt = weed.ChemicalControl.Text.Split("\n\n").Select(b => b.Contains('\t') ? table : b);
            Assert.Equal(weed.ChemicalControl.Text, string.Join("\n\n", rebuilt));
            Assert.Equal(weed.ChemicalControl.Text.Split("\n\n").Where(b => !b.Contains('\t')), p.ChemicalText.Select(c => c.Text));
            Assert.Equal(weed.Herbicides.Count, p.Herbicides.Count);
            Assert.All(p.Herbicides, h => Assert.True(h.CostShareEligible));

            // Biological: paragraphs and agent lists, in the document's order, cover the section.
            var bio = p.BiologicalControl.Select(b => b.IsAgentList
                ? string.Join("\n", b.Agents.Select(a => a.CommonName is null ? a.ScientificName : $"{a.ScientificName}\t{a.CommonName}"))
                : b.Paragraph!);
            Assert.Equal(weed.BiologicalControl.Text, string.Join("\n\n", bio));
            Assert.Equal(weed.BiologicalAgents.Count, p.BiologicalControl.Sum(b => b.Agents.Count));
        }
    }

    [Fact]
    public void A_line_that_is_not_a_table_row_is_never_dropped_with_the_table()
    {
        Assert.Equal(["Intro sentence.", "Caption above the table"], WeedProfileBuilder.Paragraphs("Intro sentence.\n\nCaption above the table\nHerbicide\tMode of Action\nalphacide\t4"));
        Assert.Equal(["One.", "Two."], WeedProfileBuilder.Paragraphs("One.\r\n\r\nTwo."));
    }

    [Fact]
    public void Status_badge_and_source_line_follow_the_document()
    {
        var musk = fixture.Profile("musk-thistle");
        Assert.Equal(("State noxious weed", (string?)null), (musk.StatusBadge, musk.StatusDetail));
        Assert.Equal("Source: KDA Official Control Methods, revised May 20, 2020", musk.SourceLine);

        var bull = fixture.Profile("bull-thistle");
        Assert.Equal(("County-option noxious weed", "Atchison County"), (bull.StatusBadge, bull.StatusDetail));
        Assert.Equal("Source: KDA Official Control Methods, dated April 20, 2023", bull.SourceLine);
        Assert.Equal("Greenwood County", fixture.Profile("caucasian-bluestem").StatusDetail);
        Assert.Equal("Source: KDA Official Control Methods, revised April 2025", fixture.Profile("hoary-cress").SourceLine);

        // A county-option document that names no county shows the badge without a blank county.
        var noCounty = WeedDataJson.Deserialize(WeedDataJson.Serialize(fixture.Data)).Weeds.Single(w => w.Id == "bull-thistle");
        noCounty.County = null;
        Assert.Null(WeedProfileBuilder.Build(noCounty, [], null, fixture.Summaries).StatusDetail);
    }

    [Fact]
    public void Warnings_about_the_source_sit_under_the_paragraph_they_concern()
    {
        // Bull thistle: the wrong-weed sentence carries its note where it is read.
        var bull = fixture.Profile("bull-thistle");
        var slip = Assert.Single(bull.ControlPractices, p => p.HasNote);
        Assert.StartsWith("Because musk thistle is a biennial", slip.Text);
        Assert.Contains("which is not the subject of this document", slip.Note);
        // Notes about the header (name, date, citation) have no paragraph and stay in the general list.
        Assert.Contains(bull.GeneralNotes, n => n.Note.Contains("Zouhar"));
        Assert.Contains(bull.GeneralNotes, n => n.Note.Contains("No K.A.R. citation"));
        Assert.DoesNotContain(bull.GeneralNotes, n => n.Note.Contains("copy-paste slip"));
        Assert.Equal(4, bull.AllNotes.Count);

        var bluestem = fixture.Profile("caucasian-bluestem");
        Assert.Contains("bur ragweed", Assert.Single(bluestem.CulturalControl, p => p.HasNote).Note);

        // The knapweed contradiction is flagged in Control Practices itself.
        Assert.Contains("both that the roots and the flowers must be destroyed", Assert.Single(fixture.Profile("spotted-knapweed").ControlPractices, p => p.HasNote).Note);
        Assert.Single(fixture.Profile("diffuse-knapweed").ControlPractices, p => p.HasNote);

        // Hoary cress prints one paragraph twice; the note is attached once.
        Assert.Single(fixture.Profile("hoary-cress").MechanicalControl, p => p.HasNote);

        // Every note is shown somewhere: under a paragraph or in the general list.
        foreach (var weed in fixture.Data.Weeds)
        {
            var p = fixture.Profile(weed.Id);
            var inline = new[] { p.Description, p.PreventionOfSpread, p.ControlPractices, p.CulturalControl, p.MechanicalControl, p.ChemicalText }
                .SelectMany(s => s).Where(x => x.HasNote).SelectMany(x => x.Note!.Split("\n\n"))
                .Concat(p.BiologicalControl.Where(b => b.HasNote).SelectMany(b => b.Note!.Split("\n\n")));
            Assert.Equal(weed.SourceNotes.Select(n => n.Note).Order(), inline.Concat(p.GeneralNotes.Select(n => n.Note)).Order());
        }
    }

    [Fact]
    public void Musk_thistle_biological_section_keeps_its_two_agent_lists_in_order()
    {
        var blocks = fixture.Profile("musk-thistle").BiologicalControl;
        Assert.Equal([false, true, false, true], blocks.Select(b => b.IsAgentList));
        Assert.Equal(["Cheilosia corydon"], blocks[1].Agents.Select(a => a.ScientificName));
        Assert.StartsWith("The below species are available for use within the state of Kansas", blocks[2].Paragraph);
        Assert.Equal(["Rhinocyllus conicus", "Trichosirocalus horridus"], blocks[3].Agents.Select(a => a.ScientificName));

        var bull = fixture.Profile("bull-thistle").BiologicalControl;
        Assert.Equal(new AgentLine("Urophora stylata", null), Assert.Single(bull[^1].Agents));
        Assert.DoesNotContain(fixture.Profile("kudzu").BiologicalControl, b => b.IsAgentList);
    }

    [Fact]
    public void Timing_comes_from_the_guide_with_page_references_and_the_guides_own_headings()
    {
        var musk = fixture.Profile("musk-thistle");
        Assert.Equal(14, musk.Timing.Count);
        Assert.Null(musk.TimingMessage);
        Assert.StartsWith("Apply during rosette stage of growth.", musk.Timing[0].Comments);
        Assert.Equal("2026 Chemical Weed Control for Field Crops, Pastures, Rangeland, and Noncropland, p. 152", musk.Timing[0].PageReference);
        Assert.All(musk.Timing, t => Assert.Matches(@", p\. 15[23]$", t.PageReference));
        Assert.All(musk.Timing, t => Assert.Equal("Herbicides for Noxious Weeds", t.TableTitle));
        Assert.Null(musk.Timing[0].GuideHeading);
        Assert.StartsWith("Source: 2026 Chemical Weed Control for Field Crops", musk.TimingSourceLine);

        // The rate figures are captioned with the guide's column headings, and its footnotes are carried.
        Assert.Equal("Formulated product/acre", musk.ProductHeading);
        Assert.Equal("Herbicide and lb active ingredient needed/acre", musk.ActiveIngredientHeading);
        Assert.Equal("Comments and limitations", musk.CommentsHeading);
        Assert.Equal(2, musk.TimingFootnotes.Count);
        Assert.StartsWith("1 Numbers in parentheses indicate herbicide site of action", musk.TimingFootnotes[0]);
        Assert.Equal("2 See product label for complete use instructions and restrictions.", musk.TimingFootnotes[1]);

        // The guide files these under a broader heading, which the profile shows.
        var bluestem = fixture.Profile("caucasian-bluestem").Timing;
        Assert.Equal(2, bluestem.Count);
        Assert.All(bluestem, t => Assert.Equal(("Old World Bluestems", "Herbicides for Rangeland Weeds"), (t.GuideHeading, t.TableTitle)));
        foreach (var id in new[] { "common-teasel", "cutleaf-teasel" })
        {
            var teasel = fixture.Profile(id).Timing;
            Assert.Equal(5, teasel.Count);
            Assert.All(teasel, t => Assert.Equal("Common and cutleaf teasel", t.GuideHeading));
        }
        // A heading that says more than the weed's name is shown too.
        Assert.Equal("BUR RAGWEED (WOOLLY LEAF BURSAGE)", fixture.Profile("bur-ragweed").Timing[0].GuideHeading);
    }

    [Fact]
    public void Where_there_is_no_timing_the_profile_says_so_and_fills_nothing_in()
    {
        foreach (var id in new[] { "leafy-spurge", "hoary-cress", "quackgrass", "russian-knapweed", "kudzu", "diffuse-knapweed", "spotted-knapweed", "bull-thistle" })
        {
            var p = fixture.Profile(id);
            Assert.Empty(p.Timing);
            Assert.Equal("Timing not loaded, see product label.", p.TimingMessage);
            Assert.Null(p.DocumentTiming);
            Assert.Null(p.TimingSourceLine);
            Assert.Null(p.UncoveredHerbicides);
            Assert.Empty(p.TimingFootnotes);
        }

        // Amur honeysuckle: the control document's own timing, no guide rows, no "not loaded" message.
        var amur = fixture.Profile("amur-honeysuckle");
        Assert.Empty(amur.Timing);
        Assert.Null(amur.TimingMessage);
        Assert.Contains("Cut-stump treatments can be performed throughout the year.", amur.DocumentTiming);

        // The guide folder is empty: a weed the guide would cover shows the same message.
        var empty = WeedProfileBuilder.Build(fixture.Weed("musk-thistle"), [], null, fixture.Summaries);
        Assert.Equal("Timing not loaded, see product label.", empty.TimingMessage);
        Assert.Null(empty.TimingSourceLine);

        // The guide covers the weed but not every KDA-listed herbicide: those are named.
        Assert.Equal("No timing in the guide for: imazapic. Timing not loaded, see product label.", fixture.Profile("musk-thistle").UncoveredHerbicides);
        Assert.Equal("No timing in the guide for: chlorsulfuron, diflufenzopyr, imazapyr. Timing not loaded, see product label.", fixture.Profile("canada-thistle").UncoveredHerbicides);
    }

    [Fact]
    public void A_timing_row_names_any_active_that_is_not_on_the_kda_list()
    {
        var musk = fixture.Profile("musk-thistle").Timing;
        Assert.Null(musk[0].NotOnKdaList);                                                    // 2,4-D amine: listed as "2,4-D"
        Assert.Null(musk.Single(t => t.ProductAndRate.Contains("Chaparral")).NotOnKdaList);   // aminopyralid + metsulfuron: both listed
        var johnson = fixture.Profile("johnsongrass").Timing;
        Assert.Equal("Trifluralin is not on the KDA cost-share list above.", johnson.Single(t => t.ProductAndRate.StartsWith("Treflan")).NotOnKdaList);
        Assert.Equal("Prometon is not on the KDA cost-share list above.", johnson.Single(t => t.ProductAndRate.Contains("Pramitol")).NotOnKdaList);

        // A row whose actives could not be read claims nothing either way.
        var row = new TimingEntry { WeedIds = ["musk-thistle"], WeedHeadingAsPrinted = "MUSK THISTLE", ProductAndRate = "x", ActiveIngredientCell = "see label", Comments = "y", PrintedPage = 1 };
        Assert.Null(WeedProfileBuilder.Build(fixture.Weed("musk-thistle"), [row], null, fixture.Summaries).Timing[0].NotOnKdaList);
        Assert.Equal("p. 1", WeedProfileBuilder.Build(fixture.Weed("musk-thistle"), [row], null, fixture.Summaries).Timing[0].PageReference);
    }

    [Fact]
    public void Similar_named_weeds_are_the_thistles_the_teasels_and_the_knapweeds()
    {
        string[] Ids(string id) => fixture.Profile(id).LookAlikes.Select(l => l.WeedId).Order().ToArray();
        Assert.Equal(["bull-thistle", "canada-thistle"], Ids("musk-thistle"));
        Assert.Equal(["canada-thistle", "musk-thistle"], Ids("bull-thistle"));
        Assert.Equal(["cutleaf-teasel"], Ids("common-teasel"));
        Assert.Equal(["common-teasel"], Ids("cutleaf-teasel"));
        Assert.Equal(["diffuse-knapweed", "russian-knapweed"], Ids("spotted-knapweed"));
        Assert.Equal(["diffuse-knapweed", "spotted-knapweed"], Ids("russian-knapweed"));
        foreach (var id in new[] { "kudzu", "johnsongrass", "quackgrass", "field-bindweed", "leafy-spurge", "hoary-cress", "amur-honeysuckle", "sericea-lespedeza", "bur-ragweed", "caucasian-bluestem" })
            Assert.Empty(Ids(id));

        // One-word names and missing scientific names never group by accident.
        WeedSummary[] odd =
        [
            new("a", "Kudzu", "", RegulatoryStatus.StateNoxious, null, null, null),
            new("b", "Quackgrass", "", RegulatoryStatus.StateNoxious, null, null, null),
        ];
        Assert.Empty(LookAlikes.For("a", odd));
        Assert.Contains("the app's", AppText.SimilarNames);
    }

    [Fact]
    public void Federal_screens_use_the_orders_own_words()
    {
        var federal = fixture.Data.Federal!;
        var letterhead = FederalText.Letterhead(federal);
        Assert.Contains("785-564-6700", letterhead);
        Assert.Contains("1320 Research Park Drive", letterhead);
        Assert.DoesNotContain(letterhead, l => l.StartsWith('['));
        Assert.DoesNotContain(letterhead, l => l.Contains("QUARANTINE"));
        Assert.True(letterhead.Count < 15);

        Assert.Equal(["Aquatic and wetland weeds", "Parasitic weeds", "Terrestrial weeds"], federal.Groups.Select(FederalText.GroupTitle));
        var all = federal.Groups.SelectMany(g => g.Entries).ToList();
        var cuscuta = all.Single(e => e.ScientificName == "Cuscuta");
        Assert.Equal("Whole genus, other than 50 listed species", FederalText.RankText(cuscuta));
        Assert.Equal("Whole genus", FederalText.RankText(all.Single(e => e.ScientificName == "Striga")));
        Assert.Equal("Species", FederalText.RankText(all[0]));
        Assert.Equal("Not covered by this order: Cuscuta spp. “other than the following species” (50)", FederalText.ExceptionsHeading(cuscuta));

        // A printed qualifier that narrows the listing is part of the name shown.
        Assert.Equal("Cuscuta spp.", FederalText.DisplayName(cuscuta));
        Assert.Equal("Caulerpa taxifolia, Mediterranean strain", FederalText.DisplayName(all.Single(e => e.ScientificName == "Caulerpa taxifolia")));
        Assert.Equal("Rubus fruticosus (complex)", FederalText.DisplayName(all.Single(e => e.ScientificName == "Rubus fruticosus")));
        Assert.Equal("Avena sterilis (including Avena ludoviciana Durieu)", FederalText.DisplayName(all.Single(e => e.ScientificName == "Avena sterilis")));
        Assert.Equal("Imperata cylindrica", FederalText.DisplayName(all.Single(e => e.ScientificName == "Imperata cylindrica")));

        Assert.Equal("Source: KDA Federal Noxious Weed Quarantine order, signed July 1, 2021", FederalText.SourceLine(federal));

        // The reporting line is the app's and says so; the order has none.
        Assert.Contains("app's wording", AppText.FederalReport);
        Assert.DoesNotContain(federal.OrderText, p => p.Text.Contains("report", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void An_unrecognised_order_layout_shows_no_letterhead_and_no_invented_date()
    {
        var federal = new FederalQuarantine
        {
            Title = "FEDERAL NOXIOUS WEED QUARANTINE",
            OrderText = [new FederalParagraph { Page = 1, Text = "Some office" }, new FederalParagraph { Page = 1, Text = "A paragraph of the order." }],
        };
        Assert.Empty(FederalText.Letterhead(federal)); // the title never appears, so nothing is passed off as letterhead
        Assert.Equal("Source: KDA Federal Noxious Weed Quarantine order", FederalText.SourceLine(federal));
    }

    [Fact]
    public void The_label_notice_is_the_owners_wording()
    {
        Assert.Equal("Read and follow the product label. The label is the law.", AppText.LabelNotice);
        Assert.Equal("Timing not loaded, see product label.", AppText.TimingNotLoaded);
    }
}

public sealed class ManualKeyTests(WeedDataFixture fixture) : IClassFixture<WeedDataFixture>
{
    private KeyResult Filter(string? form = null, string? color = null, int? month = null) =>
        ManualKey.Filter(fixture.Data.Weeds, new KeyChoices(form, color, month));

    private static string[] Ids(IEnumerable<KeyMatch> matches) => matches.Select(m => m.Weed.Id).Order().ToArray();

    [Fact]
    public void Options_are_only_what_the_descriptions_state()
    {
        var options = ManualKey.Options(fixture.Data.Weeds);
        Assert.Equal(["forb", "grass", "shrub", "vine"], options.GrowthForms);
        Assert.Contains("purple", options.FlowerColors);
        Assert.Contains("white", options.FlowerColors);
        Assert.DoesNotContain("brown", options.FlowerColors);
        Assert.DoesNotContain("green", options.FlowerColors);
    }

    [Fact]
    public void No_choices_means_every_weed()
    {
        var all = Filter();
        Assert.Equal(18, all.Matches.Count);
        Assert.Empty(all.Possible);
        Assert.Empty(all.RuledOut);
    }

    [Fact]
    public void Every_weed_lands_in_exactly_one_of_the_three_lists()
    {
        foreach (var result in new[] { Filter(form: "grass"), Filter(color: "pink", month: 7), Filter(form: "forb", color: "white", month: 12) })
            Assert.Equal(fixture.Data.Weeds.Select(w => w.Id).Order(), Ids(result.Matches).Concat(Ids(result.Possible)).Concat(Ids(result.RuledOut)).Order());
    }

    [Fact]
    public void Growth_form_narrows_the_list_and_never_rules_out_a_weed_whose_document_is_silent()
    {
        var grass = Filter(form: "grass");
        Assert.Equal(["caucasian-bluestem", "johnsongrass", "quackgrass"], Ids(grass.Matches));
        // These documents never state a growth form; they stay in view, marked as not stated.
        Assert.Equal(["bull-thistle", "common-teasel", "cutleaf-teasel", "diffuse-knapweed", "spotted-knapweed"], Ids(grass.Possible));
        Assert.All(grass.Possible, m => Assert.Equal(["growth form"], m.NotStated));
        // Ruled out, with the sentence that says otherwise.
        var kudzu = grass.RuledOut.Single(m => m.Weed.Id == "kudzu");
        Assert.StartsWith("Kudzu is a long-lived, semi-woody, vine", Assert.Single(kudzu.Evidence));

        Assert.Equal(["amur-honeysuckle"], Ids(Filter(form: "shrub").Matches));
        Assert.Equal(["field-bindweed", "kudzu"], Ids(Filter(form: "vine").Matches));
    }

    [Fact]
    public void A_ruled_out_weed_shows_the_sentence_that_ruled_it_out()
    {
        // Someone looking at a pinkish-purple thistle chooses "pink". Musk thistle is not a match,
        // but it is not hidden: the document's own colour sentence is shown.
        var pink = Filter(color: "pink");
        Assert.Contains("canada-thistle", Ids(pink.Matches));
        var musk = pink.RuledOut.Single(m => m.Weed.Id == "musk-thistle");
        Assert.Contains("purple (rarely white) flowers", Assert.Single(musk.Evidence));
        Assert.All(pink.RuledOut, m =>
        {
            Assert.NotEmpty(m.Evidence);
            Assert.All(m.Evidence, sentence => Assert.Contains(sentence, m.Weed.Description.Text));
        });
        Assert.All(pink.Matches, m => Assert.All(m.Evidence, sentence => Assert.Contains(sentence, m.Weed.Description.Text)));
        // Grasses, bur ragweed and leafy spurge have no flower colour in their documents.
        Assert.Equal(["bur-ragweed", "caucasian-bluestem", "johnsongrass", "leafy-spurge", "quackgrass"], Ids(pink.Possible));
    }

    [Fact]
    public void A_month_is_only_a_match_when_the_document_prints_a_range_that_contains_it()
    {
        // April: only Amur honeysuckle (April-June) is in flower.
        var april = Filter(month: 4);
        Assert.Equal(["amur-honeysuckle"], Ids(april.Matches));
        Assert.Empty(april.Possible);

        // "Flowering July-frost": July is stated; later months are neither confirmed nor ruled out,
        // because the document gives no month for frost.
        var spotted = fixture.Weed("spotted-knapweed");
        Assert.Equal(ManualKey.MonthFit.Stated, ManualKey.Flowering(spotted, 7));
        Assert.Equal(ManualKey.MonthFit.OpenEnded, ManualKey.Flowering(spotted, 9));
        Assert.Equal(ManualKey.MonthFit.OpenEnded, ManualKey.Flowering(spotted, 12));
        Assert.Equal(ManualKey.MonthFit.Outside, ManualKey.Flowering(spotted, 6));

        var december = Filter(month: 12);
        Assert.Empty(december.Matches);
        Assert.Contains("spotted-knapweed", Ids(december.Possible));
        Assert.Contains("gives no month for the end of flowering", Assert.Single(december.Possible.Single(m => m.Weed.Id == "spotted-knapweed").NotStated));

        // Musk thistle flowers May-September "(occasionally until frost)".
        var musk = fixture.Weed("musk-thistle");
        Assert.Equal(ManualKey.MonthFit.Stated, ManualKey.Flowering(musk, 9));
        Assert.Equal(ManualKey.MonthFit.Occasional, ManualKey.Flowering(musk, 11));
        Assert.Equal(ManualKey.MonthFit.Outside, ManualKey.Flowering(musk, 3));
        Assert.Contains("occasionally until frost", Assert.Single(december.Possible.Single(m => m.Weed.Id == "musk-thistle").NotStated));

        // Synthetic ranges: wrap-around, start only, nothing printed.
        Weed W(MonthRange? range, string? text = "Flowering.") => new() { Flowering = range, FloweringText = text };
        Assert.Equal(ManualKey.MonthFit.Stated, ManualKey.Flowering(W(new MonthRange { StartMonth = 11, EndMonth = 2 }), 1));
        Assert.Equal(ManualKey.MonthFit.Outside, ManualKey.Flowering(W(new MonthRange { StartMonth = 11, EndMonth = 2 }), 6));
        Assert.Equal(ManualKey.MonthFit.OpenEnded, ManualKey.Flowering(W(new MonthRange { StartMonth = 6 }), 7));
        Assert.Equal(ManualKey.MonthFit.NoRange, ManualKey.Flowering(W(new MonthRange()), 6));
        Assert.Equal(ManualKey.MonthFit.NoRange, ManualKey.Flowering(W(null), 6));
        // An aside that mentions frost for another reason does not extend the range.
        Assert.Equal(ManualKey.MonthFit.Outside, ManualKey.Flowering(W(new MonthRange { StartMonth = 5, EndMonth = 6, QualifierAsPrinted = "(after the last frost)" }), 9));
    }

    [Fact]
    public void Choices_combine()
    {
        var result = Filter(form: "forb", color: "white", month: 6);
        Assert.Equal(["canada-thistle", "field-bindweed", "hoary-cress", "musk-thistle"], Ids(result.Matches));
        Assert.Contains("cutleaf-teasel", Ids(result.Possible));     // white, June, growth form not stated
        Assert.Contains("amur-honeysuckle", Ids(result.RuledOut));   // a shrub
        Assert.Contains("kudzu", Ids(result.RuledOut));
        Assert.True(new KeyChoices().IsEmpty);
        Assert.Equal("June", ManualKey.MonthName(6));
    }
}
