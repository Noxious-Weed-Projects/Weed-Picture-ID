using System.Text;
using KansasWeedId.Core.Data;

namespace WeedData.Importer;

/// <summary>A plain-text summary of weeds.json for review.</summary>
public static class Summary
{
    private static readonly string[] Months = ["", "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

    private static string Range(MonthRange? r) => r is null ? "-" :
        $"{(r.StartMonth is { } s ? Months[s] : "?")}-{(r.UntilFrost ? "frost" : r.EndMonth is { } e ? Months[e] : "?")}";

    public static string Build(WeedDataFile f)
    {
        var sb = new StringBuilder();
        var state = f.Weeds.Count(w => w.Status == RegulatoryStatus.StateNoxious);
        var county = f.Weeds.Count(w => w.Status == RegulatoryStatus.CountyOption);
        sb.AppendLine($"Sources read: {f.Sources.Count} PDFs ({string.Join(", ", f.Sources.GroupBy(s => s.Kind).Select(g => $"{g.Count()} {g.Key}"))})");
        sb.AppendLine($"Weeds: {f.Weeds.Count} ({state} state noxious, {county} county option)");
        sb.AppendLine();
        sb.AppendLine("WEED | SCIENTIFIC NAME AS PRINTED | STATUS | K.A.R. | REVISED | HERBICIDES (groups) | BIO AGENTS | FLOWERING / FRUITING | LIFE CYCLE | NOTES");
        foreach (var w in f.Weeds)
        {
            var status = w.Status == RegulatoryStatus.CountyOption ? $"county option ({w.County})" : "state noxious";
            var groups = string.Join(",", w.Herbicides.SelectMany(h => h.Groups).Distinct().Order());
            sb.AppendLine($"{w.CommonName} | {w.ScientificNameAsPrinted} | {status} | {w.KarCitation ?? "(none printed)"} | {w.RevisionDateAsPrinted} | {w.Herbicides.Count} ({groups}) | {w.BiologicalAgents.Count} | {Range(w.Flowering)} / {Range(w.Fruiting)} | {string.Join(", ", w.LifeCycleTerms)} | {w.SourceNotes.Count}");
        }
        sb.AppendLine();
        var herbicides = f.Weeds.SelectMany(w => w.Herbicides).ToList();
        sb.AppendLine($"Herbicide rows: {herbicides.Count}; distinct printed names: {herbicides.Select(h => h.NameAsPrinted.ToLowerInvariant()).Distinct().Count()}; distinct active ingredients: {herbicides.Select(h => h.ActiveKey).Distinct().Count()}");
        sb.AppendLine($"Biological agents: {f.Weeds.Sum(w => w.BiologicalAgents.Count)}");
        sb.AppendLine($"Mode-of-action advice sentence in: {string.Join(", ", f.Weeds.Where(w => w.ModeOfActionAdvice is not null).Select(w => w.CommonName))}");
        sb.AppendLine($"Application timing in the control document itself: {string.Join(", ", f.Weeds.Where(w => w.DocumentTimingText is not null).Select(w => w.CommonName))}");
        sb.AppendLine($"\"Must be used together\" rule in {f.Weeds.Count(w => w.CombiningMethodsRule is not null)} of {f.Weeds.Count}; without it: {string.Join(", ", f.Weeds.Where(w => w.CombiningMethodsRule is null).Select(w => w.CommonName))}");

        sb.AppendLine();
        sb.AppendLine("SOURCE NOTES");
        foreach (var w in f.Weeds)
        {
            foreach (var n in w.SourceNotes)
                sb.AppendLine($"- {w.CommonName} [{n.Origin}]: {n.Note}{(n.Quote is null ? "" : $" Quote: \"{Shorten(n.Quote)}\"")}");
        }

        sb.AppendLine();
        if (f.Federal is null) sb.AppendLine("FEDERAL QUARANTINE: not loaded");
        else
        {
            sb.AppendLine($"FEDERAL QUARANTINE ({f.Federal.SourceFile}, via {f.Federal.TranscriptFile})");
            foreach (var g in f.Federal.Groups)
                sb.AppendLine($"- {g.HeadingAsPrinted} {g.Entries.Count} regulated entries ({g.Entries.Count(e => e.Rank == "genus")} whole genera, {g.Entries.Count(e => e.Rank == "infraspecific")} below species rank)");
            foreach (var e in f.Federal.Groups.SelectMany(g => g.Entries).Where(e => e.ExcludedSpecies.Count > 0))
                sb.AppendLine($"- {e.ScientificName}: {e.ExcludedSpecies.Count} excepted species, kept out of the regulated list");
            sb.AppendLine($"- Movement prohibition: \"{f.Federal.MovementProhibitionText}\"");
        }

        sb.AppendLine();
        sb.AppendLine($"SPRAY TIMING ({f.Timing.Source?.FileName ?? "no guide loaded"}): {f.Timing.Entries.Count} rows");
        foreach (var g in f.Timing.Entries.GroupBy(t => t.WeedHeadingAsPrinted))
            sb.AppendLine($"- \"{g.Key}\" -> {string.Join(", ", g.First().WeedIds)}: {g.Count()} rows, printed p. {string.Join(", ", g.Select(t => t.PrintedPage).Distinct())}");
        var covered = f.Timing.Entries.SelectMany(t => t.WeedIds).ToHashSet();
        sb.AppendLine($"- No timing loaded for: {string.Join(", ", f.Weeds.Where(w => !covered.Contains(w.Id) && w.DocumentTimingText is null).Select(w => w.CommonName))}");

        sb.AppendLine();
        sb.AppendLine($"NAMES FOR MATCHING: {f.Taxonomy.Names.Count} ({f.Taxonomy.Names.Count(n => n.TargetKind == "weed")} for the weeds, {f.Taxonomy.Names.Count(n => n.TargetKind == "federal")} for federal entries); retrieved {f.Taxonomy.RetrievedUtc ?? "never"}");
        foreach (var n in f.Taxonomy.Names.Where(n => n.Uncertain))
            sb.AppendLine($"- uncertain: {n.DisplayName} -> {n.TargetId} ({n.Relation}, {n.Source}) {n.Note}");

        sb.AppendLine();
        sb.AppendLine("MANUAL KEY FACETS (from the Description sections; please review)");
        foreach (var w in f.Weeds)
        {
            sb.AppendLine($"- {w.CommonName}: form = {Join(w.Facets.GrowthForms)}; flower colour = {Join(w.Facets.FlowerColors)}");
            foreach (var x in w.Facets.GrowthForms.Concat(w.Facets.FlowerColors).GroupBy(x => x.SourceSentence))
                sb.AppendLine($"    {string.Join(", ", x.Select(v => v.Value))}: \"{x.Key}\"");
        }

        sb.AppendLine();
        sb.AppendLine($"WARNINGS: {f.Warnings.Count}");
        foreach (var x in f.Warnings) sb.AppendLine($"- {x}");
        return sb.ToString();
    }

    private static string Join(List<Facet> facets) => facets.Count == 0 ? "(none found)" : string.Join(", ", facets.Select(x => x.Value));

    private static string Shorten(string s) => s.Length <= 160 ? s : s[..157] + "...";
}
