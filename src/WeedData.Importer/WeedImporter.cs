using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KansasWeedId.Core.Data;
using WeedData.Importer.Parsing;
using WeedData.Importer.Pdf;
using WeedData.Importer.Taxonomy;

namespace WeedData.Importer;

public sealed class ImportOptions
{
    public required string SourceDir { get; init; }
    /// <summary>Fetch names missing from the taxonomy cache from ITIS and USDA PLANTS.</summary>
    public bool RefreshTaxonomy { get; init; }
    public Action<string>? Log { get; init; }
}

/// <summary>
/// Reads every PDF under source-docs and produces the contents of weeds.json. What each PDF is
/// (control document, federal quarantine scan, K-State guide) is decided from the file itself,
/// so a new control document is picked up by dropping it in the folder.
/// </summary>
public static class WeedImporter
{
    public static WeedDataFile Run(ImportOptions options)
    {
        var log = options.Log ?? (_ => { });
        var source = Path.GetFullPath(options.SourceDir);
        var file = new WeedDataFile { GeneratedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ") };
        var warnings = file.Warnings;
        var aliases = HerbicideAliases.Load(Path.Combine(source, "herbicide-aliases.json"));
        var timingMap = TimingMap.Load(Path.Combine(source, "kstate", "timing-map.json"));
        var guides = new List<(string Name, IReadOnlyList<PdfPageText> Pages)>();

        foreach (var path in Directory.EnumerateFiles(source, "*.pdf", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetRelativePath(source, path).Replace('\\', '/');
            IReadOnlyList<PdfPageText> pages;
            try { pages = PdfText.Read(path); }
            catch (Exception ex)
            {
                warnings.Add($"{name}: could not be read as a PDF ({ex.Message})");
                continue;
            }
            var doc = new SourceDocument { FileName = name, Pages = pages.Count, Sha256 = Sha256(path) };
            file.Sources.Add(doc);

            if (PdfText.IsImageOnly(pages))
            {
                var transcript = Path.Combine(source, "federal", Path.GetFileNameWithoutExtension(path) + ".transcript.txt");
                if (!File.Exists(transcript))
                {
                    doc.Kind = "unrecognised";
                    warnings.Add($"{name}: scanned image with no text layer and no transcript at federal/{Path.GetFileName(transcript)}; not imported");
                    continue;
                }
                doc.Kind = "federal";
                file.Federal = FederalTranscriptParser.Parse(name, "federal/" + Path.GetFileName(transcript), File.ReadAllText(transcript, Encoding.UTF8), warnings);
                log($"federal  {name}: {file.Federal.Groups.Sum(g => g.Entries.Count)} regulated entries");
            }
            else if (ControlDocumentParser.LooksLikeControlDocument(pages))
            {
                doc.Kind = "control";
                var weed = ControlDocumentParser.Parse(name, pages, aliases, warnings);
                weed.Facets = FacetExtractor.Extract(weed);
                file.Weeds.Add(weed);
                log($"control  {name}: {weed.CommonName}, {weed.Herbicides.Count} herbicides");
            }
            else if (KStateGuideParser.LooksLikeGuide(pages, timingMap))
            {
                doc.Kind = "timing";
                guides.Add((name, pages));
            }
            else
            {
                doc.Kind = "unrecognised";
                warnings.Add($"{name}: not recognised as a control document, federal scan or timing guide; not imported");
            }
        }

        file.Weeds = file.Weeds.OrderBy(w => w.Status).ThenBy(w => w.CommonName, StringComparer.OrdinalIgnoreCase).ToList();
        // A revised edition dropped in beside the old one: the later revision is used.
        foreach (var dup in file.Weeds.GroupBy(w => w.Id).Where(g => g.Count() > 1).ToList())
        {
            var keep = dup.OrderByDescending(w => w.RevisionDate ?? "", StringComparer.Ordinal).First();
            foreach (var older in dup.Where(w => !ReferenceEquals(w, keep))) file.Weeds.Remove(older);
            warnings.Add($"More than one document describes \"{keep.CommonName}\" ({string.Join(", ", dup.Select(w => $"{w.SourceFile}: {w.RevisionDateAsPrinted ?? "undated"}"))}). {keep.SourceFile} is used; remove the superseded file from source-docs.");
        }

        AddCrossWeedNotes(file.Weeds);
        AddManualNotes(file.Weeds, Path.Combine(source, "source-notes.json"), warnings);

        foreach (var (name, pages) in guides)
        {
            var timing = KStateGuideParser.Parse(name, pages, timingMap, file.Weeds, aliases, warnings);
            if (file.Timing.Entries.Count > 0) warnings.Add($"{name}: a second timing guide was found; its rows were added to the first");
            file.Timing.Source ??= timing.Source;
            file.Timing.Entries.AddRange(timing.Entries);
            log($"timing   {name}: {timing.Entries.Count} rows");
        }

        file.Taxonomy = new TaxonomyBuilder(Path.Combine(source, "taxonomy"), options.RefreshTaxonomy, warnings).Build(file.Weeds, file.Federal);
        log($"taxonomy {file.Taxonomy.Names.Count} names");
        return file;
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>
    /// Flags a sentence outside the Description that names a different weed from the same set.
    /// (Descriptions legitimately compare one plant with another.) The text itself is not changed.
    /// </summary>
    private static void AddCrossWeedNotes(List<Weed> weeds)
    {
        foreach (var weed in weeds)
        {
            (string Name, SectionText Section)[] sections =
            [
                ("Prevention of Spread", weed.PreventionOfSpread), ("Control Practices", weed.ControlPractices),
                ("Cultural Control", weed.CulturalControl), ("Mechanical Control", weed.MechanicalControl),
                ("Chemical Control", weed.ChemicalControl), ("Biological Control", weed.BiologicalControl),
            ];
            foreach (var other in weeds)
            {
                if (ReferenceEquals(other, weed)) continue;
                if (weed.CommonName.Contains(other.CommonName, StringComparison.OrdinalIgnoreCase)) continue;
                var pattern = @"\b" + Regex.Escape(other.CommonName) + @"\b";
                foreach (var (name, section) in sections)
                {
                    foreach (var sentence in TextUtil.Sentences(section.Text).Where(s => Regex.IsMatch(s, pattern, RegexOptions.IgnoreCase)))
                    {
                        weed.SourceNotes.Add(new SourceNote
                        {
                            Note = $"The {name} section names \"{other.CommonName.ToLowerInvariant()}\", which is not the subject of this document. This looks like a copy-paste slip in the source. The sentence is kept exactly as printed.",
                            Quote = sentence,
                        });
                    }
                }
            }
        }
    }

    private static void AddManualNotes(List<Weed> weeds, string path, List<string> warnings)
    {
        if (!File.Exists(path)) return;
        using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        if (!doc.RootElement.TryGetProperty("notes", out var notes)) return;
        foreach (var n in notes.EnumerateArray())
        {
            var fileName = n.GetProperty("file").GetString() ?? "";
            var weed = weeds.FirstOrDefault(w => w.SourceFile.Equals(fileName, StringComparison.OrdinalIgnoreCase));
            if (weed is null)
            {
                warnings.Add($"source-notes.json: no control document named \"{fileName}\"");
                continue;
            }
            var quote = n.TryGetProperty("quote", out var q) ? q.GetString() : null;
            if (quote is not null && !AllText(weed).Contains(quote, StringComparison.Ordinal))
                warnings.Add($"source-notes.json: the quote \"{quote}\" was not found in {fileName}; the note may be out of date");
            weed.SourceNotes.Add(new SourceNote { Origin = "manual", Note = n.GetProperty("note").GetString() ?? "", Quote = quote });
        }
    }

    public static string AllText(Weed w) => string.Join("\n", w.ScientificNameAsPrinted, w.CommonNameAsPrinted,
        w.Description.Text, w.PreventionOfSpread.Text, w.ControlPractices.Text, w.CulturalControl.Text,
        w.MechanicalControl.Text, w.ChemicalControl.Text, w.BiologicalControl.Text);
}
