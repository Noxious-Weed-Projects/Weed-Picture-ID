namespace KansasWeedId.Core.Data;

// The shape of weeds.json. The importer writes it; the app reads it into SQLite on first run.
// Text properties documented as "verbatim" are copied from the source documents without edits.

public sealed class WeedDataFile
{
    public int SchemaVersion { get; set; } = 1;
    public string GeneratedUtc { get; set; } = "";
    public List<SourceDocument> Sources { get; set; } = [];
    public List<Weed> Weeds { get; set; } = [];
    public FederalQuarantine? Federal { get; set; }
    public TimingData Timing { get; set; } = new();
    public TaxonomyData Taxonomy { get; set; } = new();
    /// <summary>Things the importer could not parse or that need a human look.</summary>
    public List<string> Warnings { get; set; } = [];
}

public sealed class SourceDocument
{
    public string FileName { get; set; } = "";
    /// <summary>control | federal | timing | unrecognised</summary>
    public string Kind { get; set; } = "";
    public int Pages { get; set; }
    public string Sha256 { get; set; } = "";
}

public enum RegulatoryStatus
{
    StateNoxious,
    CountyOption,
    FederalQuarantine,
}

public sealed class Weed
{
    public string Id { get; set; } = "";
    public string CommonName { get; set; } = "";
    /// <summary>The name exactly as it appears in the document title.</summary>
    public string CommonNameAsPrinted { get; set; } = "";
    public List<string> OtherCommonNames { get; set; } = [];

    public string ScientificName { get; set; } = "";
    public string ScientificNameAuthority { get; set; } = "";
    /// <summary>Scientific name with authority exactly as printed.</summary>
    public string ScientificNameAsPrinted { get; set; } = "";

    public RegulatoryStatus Status { get; set; }
    /// <summary>County named in the title block of a county-option document, as printed.</summary>
    public string? County { get; set; }
    public string? KarCitation { get; set; }
    public string? RevisionDateAsPrinted { get; set; }
    /// <summary>yyyy-MM-dd or yyyy-MM, depending on what the document gives.</summary>
    public string? RevisionDate { get; set; }

    /// <summary>Verbatim sentence(s) that state the life cycle.</summary>
    public string? LifeCycleText { get; set; }
    public List<string> LifeCycleTerms { get; set; } = [];
    public string? LifeCycleSourceSection { get; set; }

    /// <summary>Verbatim flowering and fruiting sentence.</summary>
    public string? FloweringText { get; set; }
    public MonthRange? Flowering { get; set; }
    public MonthRange? Fruiting { get; set; }

    public SectionText Description { get; set; } = new();
    public SectionText PreventionOfSpread { get; set; } = new();
    public SectionText ControlPractices { get; set; } = new();
    public SectionText CulturalControl { get; set; } = new();
    public SectionText MechanicalControl { get; set; } = new();
    public SectionText ChemicalControl { get; set; } = new();
    public SectionText BiologicalControl { get; set; } = new();

    public List<Herbicide> Herbicides { get; set; } = [];
    /// <summary>Verbatim cost-share paragraphs from Chemical Control.</summary>
    public string? CostShareText { get; set; }
    /// <summary>Verbatim sentence recommending switching modes of action, when the document has one.</summary>
    public string? ModeOfActionAdvice { get; set; }
    /// <summary>Verbatim application-timing paragraph, when the control document itself has one.</summary>
    public string? DocumentTimingText { get; set; }
    /// <summary>Verbatim sentence saying methods must be used together, when the document has one.</summary>
    public string? CombiningMethodsRule { get; set; }

    public List<BiologicalAgent> BiologicalAgents { get; set; } = [];
    /// <summary>Verbatim sentence saying no agents are available, when the document has one.</summary>
    public string? NoBiologicalAgentsStatement { get; set; }

    public WeedFacets Facets { get; set; } = new();

    public string SourceFile { get; set; } = "";
    public string SourceTitle { get; set; } = "KDA Official Control Methods";
    /// <summary>Page of the source file each header field was read from (camelCase field name to page).</summary>
    public Dictionary<string, int> FieldPages { get; set; } = [];
    public List<SourceNote> SourceNotes { get; set; } = [];
}

public sealed class MonthRange
{
    /// <summary>1-12, or null when the document does not name a month.</summary>
    public int? StartMonth { get; set; }
    public int? EndMonth { get; set; }
    /// <summary>The document gives "frost" as the end point.</summary>
    public bool UntilFrost { get; set; }
    /// <summary>A printed aside that qualifies the range, such as "(occasionally until frost)".</summary>
    public string? QualifierAsPrinted { get; set; }
}

public sealed class SectionText
{
    public string HeadingAsPrinted { get; set; } = "";
    /// <summary>
    /// Verbatim text. Paragraphs are separated by a blank line. Table rows inside a section are kept
    /// in place, one row per line, with a tab between columns.
    /// </summary>
    public string Text { get; set; } = "";
    public int PageStart { get; set; }
    public int PageEnd { get; set; }
}

public sealed class Herbicide
{
    public string NameAsPrinted { get; set; } = "";
    /// <summary>Mode-of-action group exactly as printed in the table.</summary>
    public string GroupAsPrinted { get; set; } = "";
    public List<int> Groups { get; set; } = [];
    /// <summary>True when the document says the listed herbicides may be used for cost-share.</summary>
    public bool? CostShareEligible { get; set; }
    /// <summary>Lower-case key used only to recognise the same active ingredient across documents.</summary>
    public string ActiveKey { get; set; } = "";
    public int Page { get; set; }
}

public sealed class BiologicalAgent
{
    public string ScientificName { get; set; } = "";
    public string? CommonName { get; set; }
    /// <summary>Verbatim sentence(s) the document gives about using this agent.</summary>
    public string? AvailabilityNote { get; set; }
    public int Page { get; set; }
}

public sealed class WeedFacets
{
    public List<Facet> GrowthForms { get; set; } = [];
    public List<Facet> FlowerColors { get; set; } = [];
}

public sealed class Facet
{
    public string Value { get; set; } = "";
    /// <summary>The Description sentence the value was taken from.</summary>
    public string SourceSentence { get; set; } = "";
}

public sealed class SourceNote
{
    /// <summary>auto (found by the importer) or manual (from source-docs/source-notes.json).</summary>
    public string Origin { get; set; } = "auto";
    public string Note { get; set; } = "";
    public string? Quote { get; set; }
}

// ---------- Federal quarantine ----------

public sealed class FederalQuarantine
{
    public string SourceFile { get; set; } = "";
    public string TranscriptFile { get; set; } = "";
    public string Title { get; set; } = "";
    public string? OrderDateText { get; set; }
    /// <summary>Verbatim order paragraph prohibiting movement.</summary>
    public string MovementProhibitionText { get; set; } = "";
    public string? RegulatedArticlesText { get; set; }
    public string? QuarantinedAreasText { get; set; }
    public string? ViolationText { get; set; }
    /// <summary>Every prose paragraph and heading of the order, in order, verbatim (the species lists are in Groups).</summary>
    public List<FederalParagraph> OrderText { get; set; } = [];
    public List<FederalGroup> Groups { get; set; } = [];
}

public sealed class FederalParagraph
{
    public string Text { get; set; } = "";
    public bool IsHeading { get; set; }
    public int Page { get; set; }
}

public sealed class FederalGroup
{
    /// <summary>aquatic | parasitic | terrestrial</summary>
    public string Key { get; set; } = "";
    public string HeadingAsPrinted { get; set; } = "";
    public List<FederalEntry> Entries { get; set; } = [];
}

public sealed class FederalEntry
{
    public string Id { get; set; } = "";
    /// <summary>species | genus | infraspecific</summary>
    public string Rank { get; set; } = "";
    public string ScientificName { get; set; } = "";
    public string? Authority { get; set; }
    /// <summary>For an entry below species rank that prints two authorities: the one after the species name.</summary>
    public string? SpeciesAuthority { get; set; }
    /// <summary>Printed qualifiers that are not names, such as "Mediterranean strain" or "(complex)".</summary>
    public string? Qualifier { get; set; }
    public List<string> CommonNames { get; set; } = [];
    public string AsPrinted { get; set; } = "";
    public int Page { get; set; }
    /// <summary>For genus entries: species the order lists as NOT regulated.</summary>
    public List<ExcludedSpecies> ExcludedSpecies { get; set; } = [];
}

public sealed class ExcludedSpecies
{
    public string ScientificName { get; set; } = "";
    public string? Authority { get; set; }
    public int Page { get; set; }
    /// <summary>Other names ITIS gives for this excepted species, so it is recognised under them too.</summary>
    public List<string> OtherNames { get; set; } = [];
}

// ---------- Spray timing (K-State guide) ----------

public sealed class TimingData
{
    public TimingSource? Source { get; set; }
    public List<TimingEntry> Entries { get; set; } = [];
}

public sealed class TimingSource
{
    public string FileName { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Citation { get; set; }
    public int PageOffset { get; set; }
    /// <summary>The guide's column headings for the three cells of a timing row, verbatim (without the footnote marks).</summary>
    public string? ProductHeading { get; set; }
    public string? ActiveIngredientHeading { get; set; }
    public string? CommentsHeading { get; set; }
    /// <summary>The footnotes printed under the guide's tables, verbatim.</summary>
    public List<string> Footnotes { get; set; } = [];
}

public sealed class TimingEntry
{
    /// <summary>Ids of the weeds this row is shown for.</summary>
    public List<string> WeedIds { get; set; } = [];
    /// <summary>The weed heading or weed cell exactly as the guide prints it.</summary>
    public string WeedHeadingAsPrinted { get; set; } = "";
    public string TableTitle { get; set; } = "";
    /// <summary>Verbatim "Formulated product/acre" cell.</summary>
    public string ProductAndRate { get; set; } = "";
    /// <summary>Verbatim "Herbicide and lb active ingredient needed/acre" cell.</summary>
    public string ActiveIngredientCell { get; set; } = "";
    public List<TimingActive> ActiveIngredients { get; set; } = [];
    /// <summary>Verbatim "Comments and limitations" cell. This is where the guide states timing.</summary>
    public string Comments { get; set; } = "";
    public int PrintedPage { get; set; }
    public int PdfPage { get; set; }
}

public sealed class TimingActive
{
    public string NameAsPrinted { get; set; } = "";
    public int? Group { get; set; }
    public string ActiveKey { get; set; } = "";
}

// ---------- Names used to match identification results ----------

public sealed class TaxonomyData
{
    public List<string> Citations { get; set; } = [];
    public string? RetrievedUtc { get; set; }
    public List<TaxonName> Names { get; set; } = [];
}

public sealed class TaxonName
{
    /// <summary>Lower-case name without author, rank markers normalised; the lookup key.</summary>
    public string CanonicalName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    /// <summary>document | accepted | synonym | rollup | manual</summary>
    public string Relation { get; set; } = "";
    /// <summary>KDA | ITIS | USDA PLANTS | manual</summary>
    public string Source { get; set; } = "";
    public string? SourceId { get; set; }
    /// <summary>weed | federal</summary>
    public string TargetKind { get; set; } = "";
    public string TargetId { get; set; } = "";
    /// <summary>True when a match through this name should be shown as "possible", not "regulated".</summary>
    public bool Uncertain { get; set; }
    public string? Note { get; set; }
}
