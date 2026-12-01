using KansasWeedId.Core.Data;
using WeedData.Importer;
using WeedData.Importer.Pdf;

// Usage:
//   WeedData.Importer [--source <dir>] [--out <weeds.json>] [--refresh-taxonomy]
//   WeedData.Importer dump <file.pdf> [page]      print the positioned text of a PDF (for debugging a parser)

if (args.Length >= 2 && args[0] == "dump")
{
    int? only = args.Length >= 3 ? int.Parse(args[2]) : null;
    foreach (var page in PdfText.Read(args[1]))
    {
        if (only is not null && page.Number != only) continue;
        Console.WriteLine($"=== page {page.Number} ({page.Width:0}x{page.Height:0}) ===");
        foreach (var line in page.Lines) Console.WriteLine(line);
    }
    return 0;
}

Console.OutputEncoding = System.Text.Encoding.UTF8;
var root = FindRepoRoot();
var sourceDir = Option("--source") ?? Path.Combine(root, "source-docs");
var outFile = Path.GetFullPath(Option("--out") ?? Path.Combine(root, "data", "weeds.json"));

var data = WeedImporter.Run(new ImportOptions
{
    SourceDir = sourceDir,
    RefreshTaxonomy = args.Contains("--refresh-taxonomy"),
    Log = Console.WriteLine,
});

Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
File.WriteAllText(outFile, WeedDataJson.Serialize(data).ReplaceLineEndings("\n") + "\n");
var summary = Summary.Build(data);
File.WriteAllText(Path.Combine(Path.GetDirectoryName(outFile)!, "weeds-summary.txt"), summary.ReplaceLineEndings("\n"));
Console.WriteLine();
Console.WriteLine(summary);
Console.WriteLine($"Wrote {outFile}");
return 0;

string? Option(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
    while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "source-docs"))) dir = dir.Parent;
    return dir?.FullName ?? Directory.GetCurrentDirectory();
}
