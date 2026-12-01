using KansasWeedId.Core.Data;
using WeedData.Importer.Parsing;

namespace WeedData.Importer.Tests;

[Collection("import")]
public sealed class FederalTests(ImportFixture fixture)
{
    private FederalQuarantine Federal => fixture.Data.Federal ?? throw new InvalidOperationException("Federal quarantine not imported.");

    private FederalGroup Group(string key) => Federal.Groups.Single(g => g.Key == key);

    [Fact]
    public void Three_groups_parse_with_the_printed_counts()
    {
        Assert.Equal(["aquatic", "parasitic", "terrestrial"], Federal.Groups.Select(g => g.Key));
        Assert.Equal(19, Group("aquatic").Entries.Count);
        Assert.Equal(5, Group("parasitic").Entries.Count);
        Assert.Equal(87, Group("terrestrial").Entries.Count);
        Assert.Equal("(a) Aquatic and wetland weeds:", Group("aquatic").HeadingAsPrinted);
    }

    [Fact]
    public void Exception_species_are_not_imported_as_regulated_weeds()
    {
        var cuscuta = Group("parasitic").Entries.Single(e => e.ScientificName == "Cuscuta");
        var orobanche = Group("parasitic").Entries.Single(e => e.ScientificName == "Orobanche");
        Assert.Equal(50, cuscuta.ExcludedSpecies.Count);
        Assert.Equal(13, orobanche.ExcludedSpecies.Count);
        Assert.Equal("Cuscuta americana", cuscuta.ExcludedSpecies[0].ScientificName);
        Assert.Equal("Cuscuta warneri", cuscuta.ExcludedSpecies[^1].ScientificName);
        Assert.Equal("Orobanche vallicola", orobanche.ExcludedSpecies[^1].ScientificName);
        // The Cuscuta list runs across a page break.
        Assert.Equal([2, 3], cuscuta.ExcludedSpecies.Select(x => x.Page).Distinct());

        var regulated = Federal.Groups.SelectMany(g => g.Entries).Select(e => e.ScientificName).ToHashSet();
        var excluded = cuscuta.ExcludedSpecies.Concat(orobanche.ExcludedSpecies).Select(x => x.ScientificName).ToList();
        Assert.Equal(63, excluded.Count);
        Assert.All(excluded, name => Assert.DoesNotContain(name, regulated));
        Assert.All(regulated, name => Assert.False(name.StartsWith("Cuscuta ", StringComparison.Ordinal) || name.StartsWith("Orobanche ", StringComparison.Ordinal)));

        // No excepted species has a name in the matching table either.
        var names = fixture.Data.Taxonomy.Names.Select(n => n.CanonicalName).ToHashSet();
        Assert.All(excluded, name => Assert.DoesNotContain(name.ToLowerInvariant(), names));

        // Same epithet, different genus: one excepted, one regulated.
        Assert.Contains("Cuscuta campestris", excluded);
        Assert.Contains("Prosopis campestris", regulated);
    }

    [Fact]
    public void Parasitic_entries_are_whole_genera()
    {
        Assert.Equal(["Aeginetia", "Alectra", "Cuscuta", "Orobanche", "Striga"], Group("parasitic").Entries.Select(e => e.ScientificName));
        Assert.All(Group("parasitic").Entries, e => Assert.Equal("genus", e.Rank));
        Assert.Equal(["dodders"], Group("parasitic").Entries[2].CommonNames);
        Assert.Equal(["witchweeds"], Group("parasitic").Entries[4].CommonNames);
        Assert.Empty(Group("parasitic").Entries[0].ExcludedSpecies);
    }

    [Fact]
    public void Names_authorities_qualifiers_and_common_names_are_separated()
    {
        FederalEntry E(string name) => Federal.Groups.SelectMany(g => g.Entries).Single(e => e.ScientificName == name);

        var azolla = E("Azolla pinnata");
        Assert.Equal(("R. Brown", "species"), (azolla.Authority, azolla.Rank));
        Assert.Equal(["mosquito fern", "water velvet"], azolla.CommonNames);

        var caulerpa = E("Caulerpa taxifolia");
        Assert.Equal("(Vahl) C. Agardh", caulerpa.Authority);
        Assert.Equal("Mediterranean strain", caulerpa.Qualifier);
        Assert.Equal(["killer algae"], caulerpa.CommonNames);

        var eichhornia = E("Eichhornia azurea");
        Assert.Equal("(Swartz) Kunth", eichhornia.Authority);
        Assert.Empty(eichhornia.CommonNames);

        var ottelia = E("Ottelia alismoides");
        Assert.Equal("(L.) Pers.", ottelia.Authority);

        var avena = E("Avena sterilis");
        Assert.Equal("Linnaeus", avena.Authority);
        Assert.Equal("(including Avena ludoviciana Durieu)", avena.Qualifier);
        Assert.Equal(["animated oat", "wild oat"], avena.CommonNames);

        var rubus = E("Rubus fruticosus");
        Assert.Equal("(complex)", rubus.Qualifier);
        Assert.Equal(["wild blackberry"], rubus.CommonNames);

        var mimosa = E("Mimosa pigra var. pigra");
        Assert.Equal("infraspecific", mimosa.Rank);
        Assert.Equal(["catclaw mimosa"], mimosa.CommonNames);

        var setaria = E("Setaria pumila subsp. pallidefusca");
        Assert.Equal("(Schumach.) B.K. Simon", setaria.Authority);
        Assert.Equal(["cattail grass"], setaria.CommonNames);

        Assert.Equal("Prosopis reptans var. reptans", Federal.Groups.SelectMany(g => g.Entries).Single(e => e.AsPrinted.StartsWith("Prosopis reptans", StringComparison.Ordinal)).ScientificName);
        // Printed misspellings are kept.
        Assert.Equal("Linneaus", mimosa.Authority);
        Assert.Contains(Federal.Groups.SelectMany(g => g.Entries), e => e.ScientificName == "Drymaria arenariodes");
        Assert.Equal(25, Group("terrestrial").Entries.Count(e => e.ScientificName.StartsWith("Prosopis ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Order_text_is_carried_verbatim_and_there_are_no_control_methods()
    {
        Assert.Equal("FEDERAL NOXIOUS WEED QUARANTINE", Federal.Title);
        Assert.Equal(
            "In order to prevent, retard, suppress, and control the spread of plant pests, the movement of all weeds identified in 7 CFR 360.200 and listed herein into the State of Kansas from any other state of the United States, by any person is prohibited. Further, the movement of all such weeds within the State of Kansas by any person is prohibited.",
            Federal.MovementProhibitionText);
        Assert.StartsWith("Entire plants and all parts of plants", Federal.RegulatedArticlesText);
        Assert.StartsWith("All areas within the borders of the State of Kansas", Federal.QuarantinedAreasText);
        Assert.Contains("K.S.A. 2-2124 or K.S.A. 2-2125", Federal.ViolationText);
        Assert.Contains("2021", Federal.OrderDateText);
        // Federal species are not weeds with control sections.
        Assert.DoesNotContain(fixture.Data.Weeds, w => w.Status == RegulatoryStatus.FederalQuarantine);
        Assert.Equal(111, Federal.Groups.Sum(g => g.Entries.Count));
        Assert.Equal(111, Federal.Groups.SelectMany(g => g.Entries).Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public void Parser_keeps_indented_lines_out_of_the_regulated_list()
    {
        const string transcript = """
            # comment
            === Page 1 ===
            **THE SECRETARY DOES THEREFORE ORDER THAT:**

            Movement is prohibited.

            **(b) *Parasitic weeds:***
            *Alectra* spp.
            *Cuscuta* spp. (dodders), other than following species:
                *Cuscuta americana* Linnaeus
            === Page 2 ===
                *Cuscuta warneri* Yuncker
            *Striga* spp. (witchweeds)

            **(c) *Terrestrial weeds:***
            *Emex spinosa* (Linnaeus) Campdera (devil's thorn)

            Entire plants and all parts of plants are regulated.
            """;
        // The raw string literal strips the common indentation, leaving exactly four spaces on the exception lines.
        var warnings = new List<string>();
        var result = FederalTranscriptParser.Parse("x.pdf", "x.transcript.txt", transcript, warnings);

        Assert.Empty(warnings);
        Assert.Equal(["Alectra", "Cuscuta", "Striga"], result.Groups[0].Entries.Select(e => e.ScientificName));
        Assert.Equal(["Cuscuta americana", "Cuscuta warneri"], result.Groups[0].Entries[1].ExcludedSpecies.Select(x => x.ScientificName));
        Assert.Equal([1, 2], result.Groups[0].Entries[1].ExcludedSpecies.Select(x => x.Page));
        var emex = Assert.Single(result.Groups[1].Entries);
        Assert.Equal(("Emex spinosa", "(Linnaeus) Campdera"), (emex.ScientificName, emex.Authority));
        Assert.Equal(["devil's thorn"], emex.CommonNames);
    }

    [Fact]
    public void Parser_warns_when_an_indented_line_has_no_genus_entry_above_it()
    {
        const string transcript = """
            === Page 1 ===
            **(c) *Terrestrial weeds:***
            *Emex spinosa* (Linnaeus) Campdera
                *Cuscuta americana* Linnaeus
            """;
        var warnings = new List<string>();
        var result = FederalTranscriptParser.Parse("x.pdf", "x.transcript.txt", transcript, warnings);
        Assert.Single(result.Groups[0].Entries);
        Assert.Single(warnings, w => w.Contains("indented line"));
    }
}
