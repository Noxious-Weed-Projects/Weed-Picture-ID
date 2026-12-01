using KansasWeedId.Core.Data;

namespace WeedData.Importer.Tests;

[Collection("import")]
public sealed class ControlDocumentTests(ImportFixture fixture)
{
    private WeedDataFile Data => fixture.Data;

    /// <summary>The 18 documents these expectations were written for. A new PDF dropped into source-docs is imported and checked by the general tests, but does not change these totals.</summary>
    public static HashSet<string> KnownIds => Expected.Select(row => (string)row[0]).ToHashSet();

    private List<Weed> Known => Data.Weeds.Where(w => KnownIds.Contains(w.Id)).ToList();

    // What each of the 18 documents prints, checked by hand against the PDFs.
    // id, common name, scientific name as printed, K.A.R. (null = none printed), date as printed, herbicide rows, biological agents
    public static readonly TheoryData<string, string, string, string?, string, int, int> Expected = new()
    {
        { "field-bindweed", "Field bindweed", "Convolvulus arvensis L.", "K.A.R. 4-8-29", "Revised May 20, 2020", 9, 2 },
        { "musk-thistle", "Musk thistle", "Carduus nutans L.", "K.A.R. 4-8-27", "Revised May 20, 2020", 10, 3 },
        { "johnsongrass", "Johnsongrass", "Sorghum halepense (L.) Pers.", "K.A.R. 4-8-28", "Revised May 20, 2020", 13, 0 },
        { "bur-ragweed", "Bur ragweed", "Ambrosia grayii (A. Nelson) Shinners", "K.A.R. 4-8-32", "Revised May 20, 2020", 5, 0 },
        { "canada-thistle", "Canada thistle", "Cirsium arvense (L.) Scop.", "K.A.R. 4-8-33", "Revised May 20, 2020", 10, 2 },
        { "leafy-spurge", "Leafy spurge", "Euphorbia virgata Waldst. & Kit.", "K.A.R. 4-8-34", "Revised May 20, 2020", 6, 8 },
        { "hoary-cress", "Hoary cress", "Lepidium draba L.", "K.A.R. 4-8-27(d)", "Revised April 2025", 5, 0 },
        { "quackgrass", "Quackgrass", "Elymus repens (L.) Gould", "K.A.R. 4-8-35", "Revised May 20, 2020", 6, 0 },
        { "russian-knapweed", "Russian knapweed", "Rhaponticum repens (L.) Hidalgo", "K.A.R. 4-8-31", "Revised May 20, 2020", 8, 3 },
        { "kudzu", "Kudzu", "Pueraria montana var. lobata (Willd.) Maesen & S.M. Almeida ex Sanjapp & Predeep", "K.A.R. 4-8-37", "Revised May 20, 2020", 5, 0 },
        { "sericea-lespedeza", "Sericea lespedeza", "Lespedeza cuneata (Dum. Cours.) G. Don", "K.A.R. 4-8-27(k)", "Revised April 2025", 5, 0 },
        { "common-teasel", "Common teasel", "Dipsacus fullonum L.", "K.A.R. 4-8-27(o)", "Revised April 2025", 5, 0 },
        { "cutleaf-teasel", "Cutleaf teasel", "Dipsacus laciniatus L.", "K.A.R. 4-8-27(p)", "Revised April 2025", 6, 0 },
        { "diffuse-knapweed", "Diffuse knapweed", "Centaurea diffusa Lam.", "K.A.R. 4-8-27(m)", "Revised April 2025", 6, 8 },
        { "spotted-knapweed", "Spotted knapweed", "Centaurea stoebe L.", "K.A.R. 4-8-27(l)", "Revised April 2025", 6, 9 },
        { "amur-honeysuckle", "Amur honeysuckle", "Lonicera maackii (Rupr.) Maxim.", "K.A.R. 4-8-27(n)", "Revised April 2025", 5, 0 },
        { "bull-thistle", "Bull thistle", "Cirsium vulgare Zouhar, Kris.", null, "April 20, 2023", 9, 1 },
        { "caucasian-bluestem", "Caucasian bluestem", "Bothriochloa bladhii (Retz.) S.T.Blake", null, "Revised May 10, 2021", 2, 0 },
    };

    [Fact]
    public void Sixteen_state_noxious_weeds_and_two_county_option_weeds()
    {
        Assert.Equal(18, Known.Count);
        Assert.Equal(16, Known.Count(w => w.Status == RegulatoryStatus.StateNoxious));
        Assert.Equal(2, Known.Count(w => w.Status == RegulatoryStatus.CountyOption));
        Assert.Equal(18, Known.Select(w => w.Id).Distinct().Count());
    }

    [Fact]
    public void County_option_weeds_carry_their_county()
    {
        Assert.Equal("Atchison", fixture.Weed("bull-thistle").County);
        Assert.Equal("Greenwood", fixture.Weed("caucasian-bluestem").County);
        Assert.All(Data.Weeds.Where(w => w.Status == RegulatoryStatus.StateNoxious), w => Assert.Null(w.County));
    }

    [Theory]
    [MemberData(nameof(Expected))]
    public void Header_fields_match_the_document(string id, string common, string scientific, string? kar, string date, int herbicides, int agents)
    {
        var w = fixture.Weed(id);
        Assert.Equal(common, w.CommonName);
        Assert.Equal(scientific, w.ScientificNameAsPrinted);
        Assert.Equal(kar, w.KarCitation);
        Assert.Equal(date, w.RevisionDateAsPrinted);
        Assert.Equal(herbicides, w.Herbicides.Count);
        Assert.Equal(agents, w.BiologicalAgents.Count);
        Assert.Equal(scientific, (w.ScientificName + " " + w.ScientificNameAuthority).Trim());
    }

    [Fact]
    public void Every_weed_has_herbicides_and_all_seven_sections()
    {
        Assert.All(Data.Weeds, w =>
        {
            Assert.NotEmpty(w.Herbicides);
            Assert.All(w.Herbicides, h =>
            {
                Assert.False(string.IsNullOrWhiteSpace(h.NameAsPrinted));
                Assert.NotEmpty(h.Groups);
                Assert.True(h.CostShareEligible, $"{w.CommonName}: every document says its listed herbicides may be used for cost-share");
                Assert.True(h.Page > 0);
            });
            foreach (var section in new[] { w.Description, w.PreventionOfSpread, w.ControlPractices, w.CulturalControl, w.MechanicalControl, w.ChemicalControl, w.BiologicalControl })
            {
                Assert.False(string.IsNullOrWhiteSpace(section.Text), $"{w.CommonName}: empty section {section.HeadingAsPrinted}");
                Assert.False(string.IsNullOrWhiteSpace(section.HeadingAsPrinted));
                Assert.True(section.PageStart >= 1 && section.PageEnd >= section.PageStart);
            }
            Assert.False(string.IsNullOrWhiteSpace(w.CostShareText));
            Assert.Contains("cost-share", w.CostShareText);
            Assert.False(string.IsNullOrWhiteSpace(w.SourceFile));
        });
    }

    [Fact]
    public void Herbicide_tables_total_121_rows_with_the_groups_as_printed()
    {
        Assert.Equal(121, Known.Sum(w => w.Herbicides.Count));
        Assert.Equal([1, 2, 4, 7, 9, 19, 22], Known.SelectMany(w => w.Herbicides).SelectMany(h => h.Groups).Distinct().Order().ToArray());

        var musk = fixture.Weed("musk-thistle").Herbicides.Select(h => $"{h.NameAsPrinted}={h.GroupAsPrinted}");
        Assert.Equal(
            ["2,4-D=4", "aminopyralid=4", "chlorsulfuron=2", "clopyralid=4", "dicamba=4", "diflufenzopyr=19", "imazapic=2", "metsulfuron methyl=2", "picloram=4", "triasulfuron=2"],
            musk);

        // Printed oddities are kept, not corrected.
        Assert.Equal("1", fixture.Weed("johnsongrass").Herbicides.Single(h => h.NameAsPrinted == "primisulfuron").GroupAsPrinted);
        Assert.Contains(fixture.Weed("caucasian-bluestem").Herbicides, h => h.NameAsPrinted == "Glyphosate");
        Assert.Contains(fixture.Weed("canada-thistle").Herbicides, h => h.NameAsPrinted == "metsulfuron-methyl");
    }

    [Fact]
    public void Spellings_of_one_active_ingredient_share_a_key_but_keep_their_printed_name()
    {
        var keys = new[] { "musk-thistle", "canada-thistle", "cutleaf-teasel" }
            .Select(id => fixture.Weed(id).Herbicides.Single(h => h.NameAsPrinted.StartsWith("metsulfuron", StringComparison.Ordinal)).ActiveKey)
            .Distinct();
        Assert.Equal(["metsulfuron"], keys);
        Assert.Equal("2,4-d", fixture.Weed("leafy-spurge").Herbicides.Single(h => h.NameAsPrinted == "2,4-D LV Ester").ActiveKey);
    }

    [Fact]
    public void Copy_paste_slips_are_kept_verbatim_and_flagged()
    {
        var bull = fixture.Weed("bull-thistle");
        Assert.Contains("Because musk thistle is a biennial or short-lived perennial", bull.ControlPractices.Text);
        Assert.Contains(bull.SourceNotes, n => n.Origin == "auto" && n.Note.Contains("musk thistle") && n.Quote!.Contains("Because musk thistle"));

        var bluestem = fixture.Weed("caucasian-bluestem");
        Assert.Contains("will prevent bur ragweed from becoming established", bluestem.CulturalControl.Text);
        Assert.Contains(bluestem.SourceNotes, n => n.Origin == "auto" && n.Note.Contains("bur ragweed"));

        // Comparisons inside a Description are not slips.
        Assert.Contains("similar to Johnsongrass", bluestem.Description.Text);
        Assert.DoesNotContain(bluestem.SourceNotes, n => n.Note.Contains("johnsongrass", StringComparison.OrdinalIgnoreCase));

        // No other document names a different weed outside its Description.
        var flagged = Known.Where(w => w.SourceNotes.Any(n => n.Note.Contains("copy-paste slip"))).Select(w => w.Id);
        Assert.Equal(["bull-thistle", "caucasian-bluestem"], flagged.Order());
    }

    [Fact]
    public void Text_is_verbatim_where_lines_wrap_on_a_hyphen()
    {
        Assert.Contains("up to 6-12 feet tall", fixture.Weed("johnsongrass").Description.Text);
        Assert.Contains("time-consuming", fixture.Weed("johnsongrass").MechanicalControl.Text);
        Assert.Contains("1/16-1/8 inch long", fixture.Weed("bur-ragweed").Description.Text);
        Assert.Contains("2-3 feet", fixture.Weed("diffuse-knapweed").Description.Text);
        Assert.Contains("2-18 inches", fixture.Weed("quackgrass").Description.Text);
        Assert.Contains("August-October", fixture.Weed("kudzu").Description.Text);
        Assert.Contains("heart-shaped", fixture.Weed("hoary-cress").Description.Text);
        Assert.Contains("cross-pollinated", fixture.Weed("sericea-lespedeza").Description.Text);
        Assert.Contains("pre-mix", fixture.Weed("bull-thistle").ChemicalControl.Text);
        // Fractions printed as single characters survive.
        Assert.Contains("½-1-inch", fixture.Weed("musk-thistle").Description.Text);
        Assert.Contains("¼ inch", fixture.Weed("amur-honeysuckle").Description.Text);
        // Printed typos are not tidied.
        Assert.Contains("Flowering May -September and; fruiting June-October.", fixture.Weed("leafy-spurge").Description.Text);
        Assert.Contains("entire..", fixture.Weed("leafy-spurge").Description.Text);
    }

    [Fact]
    public void Page_headers_and_footers_do_not_leak_into_section_text()
    {
        Assert.All(Data.Weeds, w =>
        {
            var text = WeedImporter.AllText(w);
            Assert.DoesNotContain("Page 1 of", text);
            Assert.DoesNotContain("Page 2 of", text);
            Assert.DoesNotContain("K.A.R.", text);
            Assert.DoesNotContain("KANSAS DEPARTMENT OF AGRICULTURE", text);
            Assert.DoesNotContain("OFFICIAL CONTROL METHODS", text);
            Assert.DoesNotMatch(@"Revised (April|May) ", text);
        });
    }

    [Fact]
    public void A_section_split_by_a_page_break_is_rejoined()
    {
        var sericea = fixture.Weed("sericea-lespedeza").MechanicalControl;
        Assert.Equal(1, sericea.PageStart);
        Assert.Equal(2, sericea.PageEnd);
        Assert.Contains("repeated mowing in the flower bud stage should reduce the vigor of sericea lespedeza.", sericea.Text);

        var hoary = fixture.Weed("hoary-cress").MechanicalControl.Text;
        Assert.Equal(2, hoary.Split("It is important to clean hoary cress roots and root fragments").Length - 1);
        Assert.Contains(fixture.Weed("hoary-cress").SourceNotes, n => n.Note.Contains("printed twice"));
    }

    [Fact]
    public void Flowering_and_fruiting_months_are_read_from_the_description()
    {
        void Check(string id, int? fs, int? fe, bool fFrost, int? rs, int? re, bool rFrost)
        {
            var w = fixture.Weed(id);
            Assert.NotNull(w.FloweringText);
            Assert.Equal((fs, fe, fFrost), (w.Flowering!.StartMonth, w.Flowering.EndMonth, w.Flowering.UntilFrost));
            if (rs is null && re is null && !rFrost) Assert.Null(w.Fruiting);
            else Assert.Equal((rs, re, rFrost), (w.Fruiting!.StartMonth, w.Fruiting.EndMonth, w.Fruiting.UntilFrost));
        }

        Check("amur-honeysuckle", 4, 6, false, 9, 10, false);
        Check("musk-thistle", 5, 9, false, 5, null, true);          // "(occasionally until frost)" is an aside
        Check("johnsongrass", 5, null, true, 6, null, true);        // "May - frost"
        Check("kudzu", 8, 10, false, 8, 10, false);                 // "Flowering and fruiting August-October."
        Check("leafy-spurge", 5, 9, false, 6, 10, false);           // "May -September and; fruiting"
        Check("hoary-cress", 5, 7, false, 6, 8, false);             // "from May until July"
        Check("bull-thistle", 7, 9, false, null, null, false);      // no fruiting period given
        Check("caucasian-bluestem", 6, 7, false, null, null, false);
        Assert.All(Data.Weeds, w => Assert.NotNull(w.Flowering));
    }

    [Fact]
    public void Life_cycle_is_taken_from_the_documents_own_words()
    {
        Assert.Equal(["biennial", "winter annual", "short-lived perennial"], fixture.Weed("musk-thistle").LifeCycleTerms);
        Assert.Equal(["biennial", "short-lived perennial", "summer annual"], fixture.Weed("common-teasel").LifeCycleTerms);
        // Bull thistle's own Description says biennial; the borrowed musk thistle sentence is not used.
        Assert.Equal(["biennial"], fixture.Weed("bull-thistle").LifeCycleTerms);
        Assert.Equal("Control Practices", fixture.Weed("kudzu").LifeCycleSourceSection);
        Assert.All(Data.Weeds, w => Assert.NotEmpty(w.LifeCycleTerms));
    }

    [Fact]
    public void Biological_agents_keep_the_documents_note_on_their_use()
    {
        var musk = fixture.Weed("musk-thistle").BiologicalAgents;
        Assert.Equal(["Cheilosia corydon", "Rhinocyllus conicus", "Trichosirocalus horridus"], musk.Select(a => a.ScientificName));
        Assert.Equal("flower fly", musk[0].CommonName);
        Assert.StartsWith("The following agent is permitted for use on musk thistle in Kansas.", musk[0].AvailabilityNote);
        Assert.StartsWith("The below species are available for use within the state of Kansas", musk[1].AvailabilityNote);
        Assert.Equal(musk[1].AvailabilityNote, musk[2].AvailabilityNote);

        var bindweed = fixture.Weed("field-bindweed").BiologicalAgents;
        Assert.All(bindweed, a => Assert.Contains("they have proven to be ineffective in the state of Kansas", a.AvailabilityNote));

        var bull = Assert.Single(fixture.Weed("bull-thistle").BiologicalAgents);
        Assert.Equal("Urophora stylata", bull.ScientificName);
        Assert.Null(bull.CommonName);

        Assert.Equal(36, Known.Sum(w => w.BiologicalAgents.Count));
        Assert.All(Known.Where(w => w.BiologicalAgents.Count == 0), w => Assert.StartsWith("There are no biological control", w.NoBiologicalAgentsStatement));
    }

    [Fact]
    public void Timing_rotation_and_combining_sentences_exist_only_where_the_document_has_them()
    {
        Assert.Equal(["amur-honeysuckle"], Known.Where(w => w.DocumentTimingText is not null).Select(w => w.Id));
        Assert.StartsWith("Chemical controls should be used in a way as to minimize damage to native and desirable species. Applications should be made early in the spring", fixture.Weed("amur-honeysuckle").DocumentTimingText);
        Assert.Contains("Chemical controls should be used in a way as to minimize damage to native and desirable species.", fixture.Weed("amur-honeysuckle").ChemicalControl.Text);
        Assert.Contains("Cut-stump treatments can be performed throughout the year.", fixture.Weed("amur-honeysuckle").DocumentTimingText);

        Assert.Equal(["field-bindweed", "hoary-cress"], Known.Where(w => w.ModeOfActionAdvice is not null).Select(w => w.Id).Order());
        Assert.Equal("It is highly recommended that you switch between herbicides with different modes of action often.", fixture.Weed("field-bindweed").ModeOfActionAdvice);

        var withoutRule = Known.Where(w => w.CombiningMethodsRule is null).Select(w => w.Id).Order();
        Assert.Equal(["bull-thistle", "common-teasel", "cutleaf-teasel", "diffuse-knapweed", "musk-thistle", "spotted-knapweed"], withoutRule);
        Assert.Contains("two or more of the following methods must be used together", fixture.Weed("field-bindweed").CombiningMethodsRule);
    }

    [Fact]
    public void Facets_quote_a_sentence_from_the_description()
    {
        Assert.All(Data.Weeds, w =>
        {
            foreach (var facet in w.Facets.GrowthForms.Concat(w.Facets.FlowerColors))
                Assert.Contains(facet.SourceSentence, w.Description.Text);
        });
        Assert.Equal(["grass"], fixture.Weed("johnsongrass").Facets.GrowthForms.Select(f => f.Value));
        Assert.Equal(["shrub"], fixture.Weed("amur-honeysuckle").Facets.GrowthForms.Select(f => f.Value));
        Assert.Contains("purple", fixture.Weed("bull-thistle").Facets.FlowerColors.Select(f => f.Value));
        // Fruit colour is not flower colour.
        Assert.DoesNotContain("brown", fixture.Weed("sericea-lespedeza").Facets.FlowerColors.Select(f => f.Value));
    }

    [Fact]
    public void No_importer_warnings_about_the_control_documents()
    {
        Assert.DoesNotContain(Data.Warnings, w => w.Contains(".pdf", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(Data.Warnings, w => w.Contains("source-notes.json"));
    }

    [Fact]
    public void Weeds_json_round_trips()
    {
        var json = WeedDataJson.Serialize(Data);
        var back = WeedDataJson.Deserialize(json);
        Assert.Equal(json, WeedDataJson.Serialize(back));
        Assert.Contains("\"status\": \"CountyOption\"", json);
    }
}
