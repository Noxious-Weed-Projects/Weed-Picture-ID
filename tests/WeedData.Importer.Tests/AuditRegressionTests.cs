using KansasWeedId.Core.Data;

namespace WeedData.Importer.Tests;

/// <summary>Checks added after an independent audit of weeds.json against the source PDFs.</summary>
[Collection("import")]
public sealed class AuditRegressionTests(ImportFixture fixture)
{
    private WeedDataFile Data => fixture.Data;

    private List<TaxonName> NamesFor(string canonical) => Data.Taxonomy.Names.Where(n => n.CanonicalName == canonical).ToList();

    [Fact]
    public void Field_pages_use_the_same_camel_case_names_as_the_fields()
    {
        var weed = fixture.Weed("hoary-cress");
        Assert.InRange(weed.FieldPages["karCitation"], 1, 2);
        Assert.Contains("commonName", weed.FieldPages.Keys);
        Assert.Contains("scientificName", weed.FieldPages.Keys);
        Assert.Contains("revisionDate", weed.FieldPages.Keys);
        Assert.Contains("county", fixture.Weed("bull-thistle").FieldPages.Keys);
        Assert.All(Data.Weeds.SelectMany(w => w.FieldPages.Keys), key => Assert.True(char.IsLower(key[0]), key));
    }

    [Fact]
    public void A_printed_aside_on_the_flowering_range_is_kept()
    {
        var musk = fixture.Weed("musk-thistle");
        Assert.Equal("(occasionally until frost)", musk.Flowering!.QualifierAsPrinted);
        Assert.Null(musk.Fruiting!.QualifierAsPrinted);
        Assert.Null(fixture.Weed("kudzu").Flowering!.QualifierAsPrinted);
    }

    [Fact]
    public void Bract_colour_is_not_recorded_as_flower_colour()
    {
        // "…surrounded by broad greenish-yellow bracts": the document gives no flower colour for leafy spurge.
        Assert.Empty(fixture.Weed("leafy-spurge").Facets.FlowerColors);
        // "cream-colored with purple markings" describes the flower; the markings colour is not a flower colour.
        Assert.Equal(["cream"], fixture.Weed("sericea-lespedeza").Facets.FlowerColors.Select(f => f.Value));
        Assert.Equal(["red", "lavender", "purple"], fixture.Weed("kudzu").Facets.FlowerColors.Select(f => f.Value));
    }

    [Fact]
    public void The_whole_federal_order_is_carried_not_only_selected_paragraphs()
    {
        var order = Data.Federal!.OrderText;
        Assert.Contains(order, p => p.IsHeading && p.Text == "DEFINITIONS:");
        Assert.Contains(order, p => p.Text.StartsWith("This quarantine shall apply to any \"person\" as defined by K.S.A. 2-2113"));
        Assert.Contains(order, p => p.IsHeading && p.Text == "EFFECTIVE DATE OF QUARANTINE:");
        Assert.Contains(order, p => p.Text.Contains("shall remain in effect until rescinded or modified"));
        Assert.Contains(order, p => p.Text == "Federal Noxious Weed Quarantine issued on January 22, 2004.");
        Assert.Contains(order, p => p.Text.StartsWith("WHEREAS, these federally designated noxious weeds have innate tendencies for invasiveness"));
        Assert.Contains(order, p => p.Text == Data.Federal.MovementProhibitionText && p.Page == 1);
        // The species lists are not repeated in the prose.
        Assert.DoesNotContain(order, p => p.Text.StartsWith("Cuscuta ") || p.Text.StartsWith("Prosopis "));
        Assert.Equal([1, 2, 5, 6], order.Select(p => p.Page).Distinct().Order());
    }

    [Fact]
    public void An_entry_below_species_rank_keeps_both_printed_authorities()
    {
        var setaria = Data.Federal!.Groups.SelectMany(g => g.Entries).Single(e => e.ScientificName == "Setaria pumila subsp. pallidefusca");
        Assert.Equal("(Poir.) Roem. & Schult.", setaria.SpeciesAuthority);
        Assert.Equal("(Schumach.) B.K. Simon", setaria.Authority);
        var mimosa = Data.Federal.Groups.SelectMany(g => g.Entries).Single(e => e.ScientificName == "Mimosa pigra var. pigra");
        Assert.Null(mimosa.SpeciesAuthority);
    }

    [Fact]
    public void Every_active_ingredient_in_a_timing_row_is_read()
    {
        var row = Data.Timing.Entries.Single(t => t.ProductAndRate.StartsWith("Treflan, Fusilade"));
        Assert.Equal(["Trifluralin", "Fluazifop-P", "Nicosulfuron", "Primisulfuron", "Quizalofop"], row.ActiveIngredients.Select(a => a.NameAsPrinted));
        Assert.Equal([3, 1, 2, 2, 1], row.ActiveIngredients.Select(a => a.Group!.Value));
        Assert.All(Data.Timing.Entries, t =>
            Assert.Equal(System.Text.RegularExpressions.Regex.Matches(t.ActiveIngredientCell, @"\(\d{1,2}\)").Count, t.ActiveIngredients.Count));
        Assert.DoesNotContain(Data.Warnings, w => w.Contains("not every active ingredient"));
    }

    [Fact]
    public void Timing_rows_join_to_the_kda_herbicide_lists_by_active_ingredient()
    {
        // The guide prints "2,4-D LVE (4)" and "2,4-D amine (4)"; the KDA tables print "2,4-D" and "2,4-D LV Ester".
        var keys = Data.Timing.Entries.SelectMany(t => t.ActiveIngredients).Where(a => a.NameAsPrinted.StartsWith("2,4-D", StringComparison.Ordinal)).Select(a => a.ActiveKey).Distinct();
        Assert.Equal(["2,4-d"], keys);
        var kdaKeys = fixture.Weed("johnsongrass").Herbicides.Select(h => h.ActiveKey).ToHashSet();
        var guideKeys = Data.Timing.Entries.Where(t => t.WeedIds.Contains("johnsongrass")).SelectMany(t => t.ActiveIngredients).Select(a => a.ActiveKey).ToHashSet();
        Assert.Contains("quizalofop", kdaKeys.Intersect(guideKeys));
        Assert.Contains("fluazifop-p", kdaKeys.Intersect(guideKeys));
        // The group number always comes from the document, never from the alias file.
        Assert.Equal("1", fixture.Weed("johnsongrass").Herbicides.Single(h => h.NameAsPrinted == "quizalofop-p").GroupAsPrinted);
    }

    [Theory]
    [InlineData("euphorbia heterophylla")]   // an accepted species of its own; a homonym is a synonym of a federal entry
    [InlineData("paspalum virgatum")]
    [InlineData("pennisetum alopecuroides")]
    [InlineData("salvinia natans")]
    [InlineData("melaleuca leucadendra")]
    [InlineData("euphorbia orientalis")]
    [InlineData("sagittaria latifolia")]     // native arrowhead: ITIS lumps the federal Sagittaria sagittifolia into it, Pl@ntNet keeps them apart, so it is not linked
    public void A_name_that_properly_belongs_to_an_unregulated_plant_is_never_a_certain_match(string canonical) =>
        Assert.DoesNotContain(NamesFor(canonical), n => !n.Uncertain);

    [Theory]
    [InlineData("prosopis velutina")]
    [InlineData("centaurea maculosa")]       // misapplied name ("auct. non Lam.")
    [InlineData("convolvulus incanus")]
    [InlineData("pueraria montana")]         // species rank; the regulated plant is a variety
    [InlineData("setaria pumila")]
    [InlineData("franseria tomentosa")]      // also a synonym of Ambrosia tomentosa
    public void Broader_misapplied_or_ambiguous_names_are_only_possible_matches(string canonical)
    {
        var names = NamesFor(canonical);
        Assert.NotEmpty(names);
        Assert.All(names, n => Assert.True(n.Uncertain, $"{n.DisplayName} -> {n.TargetId}"));
        Assert.All(names, n => Assert.False(string.IsNullOrWhiteSpace(n.Note)));
    }

    [Theory]
    [InlineData("euphorbia virgata", "leafy-spurge")]
    [InlineData("euphorbia esula", "leafy-spurge")]
    [InlineData("lepidium draba", "hoary-cress")]
    [InlineData("cardaria draba", "hoary-cress")]
    [InlineData("rhaponticum repens", "russian-knapweed")]
    [InlineData("acroptilon repens", "russian-knapweed")]
    [InlineData("centaurea stoebe", "spotted-knapweed")]
    [InlineData("elymus repens", "quackgrass")]
    [InlineData("agropyron repens", "quackgrass")]
    [InlineData("bothriochloa bladhii", "caucasian-bluestem")]
    [InlineData("dipsacus fullonum", "common-teasel")]
    [InlineData("drymaria arenarioides", "fed-drymaria-arenariodes")]
    public void The_names_an_identification_service_is_likely_to_return_stay_certain(string canonical, string target)
    {
        var name = Assert.Single(NamesFor(canonical));
        Assert.Equal(target, name.TargetId);
        Assert.False(name.Uncertain, name.Note);
    }

    [Fact]
    public void Excepted_dodders_are_also_known_by_their_other_itis_names()
    {
        var cuscuta = Data.Federal!.Groups.SelectMany(g => g.Entries).Single(e => e.ScientificName == "Cuscuta");
        var ceanothi = cuscuta.ExcludedSpecies.Single(x => x.ScientificName == "Cuscuta ceanothi");
        Assert.Contains("Cuscuta subinclusa", ceanothi.OtherNames);
        // None of these other names is linked to a regulated entry.
        var linked = Data.Taxonomy.Names.Select(n => n.CanonicalName).ToHashSet();
        Assert.All(cuscuta.ExcludedSpecies.SelectMany(x => x.OtherNames), n => Assert.DoesNotContain(n.ToLowerInvariant(), linked));
    }

    [Fact]
    public void An_offline_import_from_the_committed_cache_is_complete()
    {
        Assert.DoesNotContain(Data.Warnings, w => w.Contains("--refresh-taxonomy"));
        Assert.DoesNotContain(Data.Warnings, w => w.Contains("leads to more than one regulated entry"));
    }
}
