using KansasWeedId.Core.Data;

namespace WeedData.Importer.Tests;

/// <summary>Runs the importer once over the real source-docs folder (offline, from the committed cache).</summary>
public sealed class ImportFixture
{
    public WeedDataFile Data { get; }
    public string RepoRoot { get; }

    public ImportFixture()
    {
        RepoRoot = FindRepoRoot();
        Data = WeedImporter.Run(new ImportOptions { SourceDir = Path.Combine(RepoRoot, "source-docs") });
    }

    public Weed Weed(string id) => Data.Weeds.Single(w => w.Id == id);

    public static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "source-docs"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("source-docs folder not found above the test output folder.");
    }
}

[CollectionDefinition("import")]
public sealed class ImportCollection : ICollectionFixture<ImportFixture>;
