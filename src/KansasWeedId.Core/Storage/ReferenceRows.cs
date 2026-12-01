using SQLite;

namespace KansasWeedId.Core.Storage;

// Tables holding the contents of weeds.json. They are rebuilt whenever the bundled file changes
// and are never edited by the app. Whole objects are kept as JSON next to the columns that are
// searched, so the verbatim text is stored exactly as the importer wrote it.

[Table("Meta")]
internal sealed class MetaRow
{
    [PrimaryKey] public string Key { get; set; } = "";
    public string? Value { get; set; }
}

[Table("Weed")]
internal sealed class WeedRow
{
    [PrimaryKey] public string Id { get; set; } = "";
    public int Position { get; set; }
    public string CommonName { get; set; } = "";
    public string ScientificName { get; set; } = "";
    public string Status { get; set; } = "";
    public string? County { get; set; }
    public string? RevisionDate { get; set; }
    public string? RevisionDateAsPrinted { get; set; }
    public string Json { get; set; } = "";
}

[Table("FederalEntry")]
internal sealed class FederalEntryRow
{
    [PrimaryKey] public string Id { get; set; } = "";
    public int Position { get; set; }
    public string GroupKey { get; set; } = "";
    public string Rank { get; set; } = "";
    public string ScientificName { get; set; } = "";
    /// <summary>Lower-case genus, for whole-genus entries and for matching a result by genus.</summary>
    [Indexed] public string Genus { get; set; } = "";
    public string Json { get; set; } = "";
}

/// <summary>A species the federal order lists as NOT regulated, under each name it is known by.</summary>
[Table("FederalExclusion")]
internal sealed class FederalExclusionRow
{
    [PrimaryKey, AutoIncrement] public int RowId { get; set; }
    [Indexed] public string CanonicalName { get; set; } = "";
    public string EntryId { get; set; } = "";
    /// <summary>The excepted species as the order prints it.</summary>
    public string PrintedName { get; set; } = "";
}

[Table("TaxonName")]
internal sealed class TaxonNameRow
{
    [PrimaryKey, AutoIncrement] public int RowId { get; set; }
    [Indexed] public string CanonicalName { get; set; } = "";
    public string Json { get; set; } = "";
}

[Table("TimingEntry")]
internal sealed class TimingRow
{
    [PrimaryKey, AutoIncrement] public int RowId { get; set; }
    public int Position { get; set; }
    public string Json { get; set; } = "";
}

[Table("TimingWeed")]
internal sealed class TimingWeedRow
{
    [PrimaryKey, AutoIncrement] public int RowId { get; set; }
    [Indexed] public string WeedId { get; set; } = "";
    public int Position { get; set; }
}
