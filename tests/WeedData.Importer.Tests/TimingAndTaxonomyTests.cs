using System.Text.Json;
using System.Text.RegularExpressions;
using KansasWeedId.Core.Data;
using WeedData.Importer.Parsing;
using WeedData.Importer.Taxonomy;

namespace WeedData.Importer.Tests;

[Collection("import")]
public sealed class TimingTests(ImportFixture fixture)
{
    private TimingData Timing => fixture.Data.Timing;

    // Whitespace is collapsed, and a space directly after "(" is ignored: the guide prints
    // "( June)" with a small gap on p. 153 that the PDF reader does not report as a space.
    private static string Flat(string s) => Regex.Replace(s, @"\s+", " ").Replace("( ", "(").Trim();

    [Fact]
    public void Rows_match_the_reference_rows_read_from_the_rendered_pages()
    {
        // TestData/kstate-reference-rows.json was built by reading the rendered pages of the guide
        // (printed pages 136, 138 and 149-153), independently of the importer.
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "kstate-reference-rows.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var reference = doc.RootElement.GetProperty("rows").EnumerateArray().Select(r => new
        {
            Heading = r.GetProperty("weedHeadingAsPrinted").GetString()!,
            Page = r.GetProperty("printedPage").GetInt32(),
            Index = r.GetProperty("rowIndexWithinWeed").GetInt32(),
            Product = Flat(r.GetProperty("productCell").GetString()!),
            Active = Flat(r.GetProperty("activeIngredientCell").GetString()!),
            Comments = Flat(r.GetProperty("comments").GetString()!),
        }).OrderBy(r => r.Page).ThenBy(r => r.Heading).ThenBy(r => r.Index).ToList();

        var actual = Timing.Entries.OrderBy(t => t.PrintedPage).ThenBy(t => t.WeedHeadingAsPrinted).ToList();
        Assert.Equal(60, reference.Count);
        Assert.Equal(reference.Count, actual.Count);

        foreach (var group in reference.GroupBy(r => r.Heading))
        {
            var mine = Timing.Entries.Where(t => t.WeedHeadingAsPrinted == group.Key).ToList();
            var theirs = group.OrderBy(r => r.Index).ToList();
            Assert.Equal(theirs.Count, mine.Count);
            for (var i = 0; i < theirs.Count; i++)
            {
                Assert.Equal(theirs[i].Product, Flat(mine[i].ProductAndRate));
                Assert.Equal(theirs[i].Active, Flat(mine[i].ActiveIngredientCell));
                Assert.Equal(theirs[i].Comments, Flat(mine[i].Comments));
                Assert.Equal(theirs[i].Page, mine[i].PrintedPage);
                Assert.Equal(theirs[i].Page + 2, mine[i].PdfPage);
            }
        }
    }

    [Fact]
    public void Rows_are_attached_to_the_right_weeds()
    {
        int Rows(string id) => Timing.Entries.Count(t => t.WeedIds.Contains(id));
        Assert.Equal(5, Rows("bur-ragweed"));
        Assert.Equal(8, Rows("canada-thistle"));
        Assert.Equal(10, Rows("field-bindweed"));
        Assert.Equal(9, Rows("johnsongrass"));
        Assert.Equal(14, Rows("musk-thistle"));
        Assert.Equal(7, Rows("sericea-lespedeza"));
        Assert.Equal(5, Rows("common-teasel"));
        Assert.Equal(5, Rows("cutleaf-teasel"));
        Assert.Equal(2, Rows("caucasian-bluestem"));
        // The guide has no rows for these, so the app shows "Timing not loaded, see product label".
        foreach (var id in new[] { "leafy-spurge", "hoary-cress", "quackgrass", "russian-knapweed", "kudzu", "diffuse-knapweed", "spotted-knapweed", "amur-honeysuckle", "bull-thistle" })
            Assert.Equal(0, Rows(id));
        Assert.All(Timing.Entries, t => Assert.False(string.IsNullOrWhiteSpace(t.Comments)));
        Assert.Equal(2, Timing.Source!.PageOffset);
    }

    [Fact]
    public void Generic_thistle_rows_are_never_attached_to_a_particular_thistle()
    {
        var map = TimingMap.Load(Path.Combine(fixture.RepoRoot, "source-docs", "kstate", "timing-map.json"));
        Assert.Empty(KStateGuideParser.WeedIdsFor("Thistles", map, fixture.Data.Weeds));
        Assert.Empty(KStateGuideParser.WeedIdsFor("Annual broomweed Cocklebur Common ragweed Sunflower Thistles", map, fixture.Data.Weeds));
        Assert.Equal(["musk-thistle"], KStateGuideParser.WeedIdsFor("MUSK THISTLE", map, fixture.Data.Weeds));
        Assert.Equal(["bur-ragweed"], KStateGuideParser.WeedIdsFor("BUR RAGWEED (WOOLLY LEAF BURSAGE)", map, fixture.Data.Weeds));
        Assert.Equal(["caucasian-bluestem"], KStateGuideParser.WeedIdsFor("Old World Bluestems", map, fixture.Data.Weeds));
    }

    [Fact]
    public void Active_ingredients_and_groups_are_read_from_the_active_ingredient_cell()
    {
        var chaparral = Timing.Entries.First(t => t.WeedIds.Contains("musk-thistle") && t.ProductAndRate.Contains("Chaparral"));
        Assert.Equal(["Aminopyralid", "Metsulfuron"], chaparral.ActiveIngredients.Select(a => a.NameAsPrinted));
        Assert.Equal([4, 2], chaparral.ActiveIngredients.Select(a => a.Group!.Value));
        Assert.Equal(["aminopyralid", "metsulfuron"], chaparral.ActiveIngredients.Select(a => a.ActiveKey));
        Assert.Equal(152, chaparral.PrintedPage);
    }

    [Fact]
    public void Line_end_hyphens_in_the_guide_are_joined_like_the_printed_words()
    {
        var map = new TimingMap { KeepLineEndHyphenAfter = ["restricted"] };
        Assert.Equal("between application of Tordon", KStateGuideParser.JoinProse(["between appli-", "cation of Tordon"], map));
        Assert.Equal("a restricted-use pesticide", KStateGuideParser.JoinProse(["a restricted-", "use pesticide"], map));
        Assert.Equal("apply 2,4-D now", KStateGuideParser.JoinProse(["apply 2,4-", "D now"], map));
    }
}

[Collection("import")]
public sealed class TaxonomyTests(ImportFixture fixture)
{
    private string? TargetOf(string name)
    {
        var hits = fixture.Data.Taxonomy.Names.Where(n => n.CanonicalName == name.ToLowerInvariant()).Select(n => n.TargetId).Distinct().ToList();
        Assert.True(hits.Count <= 1, $"{name} leads to {string.Join(", ", hits)}");
        return hits.SingleOrDefault();
    }

    [Theory]
    [InlineData("Convolvulus arvensis", "field-bindweed")]
    [InlineData("Lepidium draba", "hoary-cress")]
    [InlineData("Cardaria draba", "hoary-cress")]
    [InlineData("Rhaponticum repens", "russian-knapweed")]
    [InlineData("Acroptilon repens", "russian-knapweed")]
    [InlineData("Centaurea repens", "russian-knapweed")]
    [InlineData("Euphorbia virgata", "leafy-spurge")]
    [InlineData("Euphorbia esula", "leafy-spurge")]
    [InlineData("Elymus repens", "quackgrass")]
    [InlineData("Agropyron repens", "quackgrass")]
    [InlineData("Elytrigia repens", "quackgrass")]
    [InlineData("Centaurea stoebe", "spotted-knapweed")]
    [InlineData("Centaurea maculosa", "spotted-knapweed")]
    [InlineData("Centaurea biebersteinii", "spotted-knapweed")]
    [InlineData("Pueraria montana var. lobata", "kudzu")]
    [InlineData("Pueraria lobata", "kudzu")]
    [InlineData("Dipsacus sylvestris", "common-teasel")]
    [InlineData("Bothriochloa caucasica", "caucasian-bluestem")]
    [InlineData("Ambrosia grayii", "bur-ragweed")]
    [InlineData("Ambrosia grayi", "bur-ragweed")]
    [InlineData("Cirsium lanceolatum", "bull-thistle")]
    [InlineData("Sorghum halepense", "johnsongrass")]
    [InlineData("Lonicera maackii", "amur-honeysuckle")]
    [InlineData("Imperata cylindrica", "fed-imperata-cylindrica")]
    public void Accepted_names_and_synonyms_lead_to_the_regulated_entry(string name, string target) =>
        Assert.Equal(target, TargetOf(name));

    [Theory]
    [InlineData("Dipsacus sativus")]          // cultivated teasel, a different species
    [InlineData("Bothriochloa ischaemum")]    // yellow bluestem, a look-alike but not listed
    [InlineData("Ambrosia tomentosa")]
    [InlineData("Cuscuta campestris")]        // excepted from the federal list
    [InlineData("Helianthus annuus")]
    public void Names_that_are_not_regulated_lead_nowhere(string name) => Assert.Null(TargetOf(name));

    [Fact]
    public void Every_weed_is_reachable_by_its_printed_name_and_no_name_leads_to_two_weeds()
    {
        var names = fixture.Data.Taxonomy.Names;
        Assert.All(fixture.Data.Weeds.Where(w => ControlDocumentTests.KnownIds.Contains(w.Id)), w => Assert.Contains(names, n => n.TargetId == w.Id && n.Relation == "document" && n.CanonicalName == w.ScientificName.ToLowerInvariant()));
        Assert.DoesNotContain(names.GroupBy(n => n.CanonicalName), g => g.Select(n => n.TargetId).Distinct().Count() > 1);
        Assert.All(fixture.Data.Weeds.Where(w => ControlDocumentTests.KnownIds.Contains(w.Id)), w => Assert.Contains(names, n => n.TargetId == w.Id && n.Source.Contains("ITIS")));
        Assert.All(fixture.Data.Weeds.Where(w => ControlDocumentTests.KnownIds.Contains(w.Id)), w => Assert.Contains(names, n => n.TargetId == w.Id && n.Source.Contains("USDA PLANTS")));
    }

    [Fact]
    public void Roll_ups_and_manual_aliases_are_marked_uncertain()
    {
        var names = fixture.Data.Taxonomy.Names;
        Assert.True(names.Single(n => n.CanonicalName == "pueraria montana").Uncertain);
        Assert.True(names.Single(n => n.CanonicalName == "leuzea repens").Uncertain);
        Assert.False(names.Single(n => n.CanonicalName == "lepidium draba" && n.TargetId == "hoary-cress").Uncertain);
        Assert.Equal(3, fixture.Data.Taxonomy.Citations.Count);
        Assert.Contains("Pl@ntNet", fixture.Data.Taxonomy.Citations[2]);
        Assert.Contains("ITIS", fixture.Data.Taxonomy.Citations[0]);
        Assert.Contains("PLANTS", fixture.Data.Taxonomy.Citations[1]);
        Assert.NotNull(fixture.Data.Taxonomy.RetrievedUtc);
    }

    [Theory]
    [InlineData("Centaurea stoebe L. ssp. micranthos (Gugler) Hayek", "centaurea stoebe ssp. micranthos")]
    [InlineData("Pueraria montana (Lour.) Merr. var. lobata (Willd.) Maesen & S. Almeida", "pueraria montana var. lobata")]
    [InlineData("Acroptilon repens (L.) DC.", "acroptilon repens")]
    public void Usda_plants_names_are_reduced_to_the_name_without_authors(string printed, string canonical) =>
        Assert.Equal(canonical, TaxonomyBuilder.PlantsCanonical(printed));
}
