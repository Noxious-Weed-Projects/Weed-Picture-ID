using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KansasWeedId.Core.Data;
using WeedData.Importer.Parsing;

namespace WeedData.Importer.Taxonomy;

/// <summary>Hand-maintained additions, loaded from source-docs/taxonomy/manual-names.json.</summary>
public sealed class ManualNames
{
    public sealed class Entry
    {
        public string Name { get; set; } = "";
        public string TargetId { get; set; } = "";
        /// <summary>manual or rollup</summary>
        public string Relation { get; set; } = "manual";
        public bool Uncertain { get; set; } = true;
        public string? Note { get; set; }
    }

    /// <summary>Entry id to an extra name to look up in ITIS and USDA PLANTS, for when the printed name is spelled differently there.</summary>
    public Dictionary<string, string> LookupAs { get; set; } = [];
    public Dictionary<string, string> LookupAsNotes { get; set; } = [];
    public List<Entry> Names { get; set; } = [];

    public static ManualNames Load(string path)
    {
        if (!File.Exists(path)) return new ManualNames();
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip };
        return JsonSerializer.Deserialize<ManualNames>(File.ReadAllText(path), options) ?? new ManualNames();
    }
}

/// <summary>
/// Builds the table of accepted names and synonyms used to match an identification result to the
/// regulated lists. Sources: ITIS (web service) and the USDA PLANTS complete checklist. Every
/// response is cached under source-docs/taxonomy/cache so the importer runs offline and the table
/// is reproducible; pass --refresh-taxonomy to fetch anything missing.
///
/// An identification service returns a name without its author, so a name is only trusted when it
/// can mean one plant. A link is marked uncertain when the name is misapplied ("auct. non"), when
/// the same spelling is also used for another plant, when it stands for a broader taxon than the
/// regulated one, or when the two sources disagree. A name that is itself the accepted name of a
/// different, unregulated species is not linked at all.
/// </summary>
public sealed class TaxonomyBuilder(string taxonomyDir, bool allowNetwork, List<string> warnings)
{
    private const string ItisBase = "https://www.itis.gov/ITISWebService/jsonservice/";
    private const string PlantsChecklistUrl = "https://plants.sc.egov.usda.gov/DocumentLibrary/Txt/plantlst.txt";

    // Pl@ntNet's own species search (the one its website uses; no key). It answers a search for an
    // older name with the name Pl@ntNet files the plant under, which is the name an identification
    // returns. Queried once per name and cached like the other sources.
    private const string PlantNetSearchUrl = "https://api.plantnet.org/v1/projects/k-world-flora/species";

    private readonly string _cache = Path.Combine(taxonomyDir, "cache");
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private readonly List<TaxonName> _names = [];
    private readonly List<string> _notInItis = [];
    private readonly HashSet<string> _notCached = [];
    private readonly List<string> _plantNetAmbiguous = [];
    private readonly List<string> _plantNetDisagrees = [];
    private int _fetched;

    private sealed class Target(string kind, string id, string documentName, List<string> lookupNames, bool withInfraspecific)
    {
        public string Kind { get; } = kind;
        public string Id { get; } = id;
        public string DocumentName { get; } = documentName;
        public List<string> LookupNames { get; } = lookupNames;
        public bool WithInfraspecific { get; } = withInfraspecific;
        /// <summary>ITIS TSNs that are this taxon: the accepted record and its infraspecific children.</summary>
        public HashSet<string> Tsns { get; } = [];
        public HashSet<string> PlantsSymbols { get; } = [];
        /// <summary>ITIS files the printed name under another accepted name, which may cover more than the regulated plant.</summary>
        public bool Broader { get; set; }
    }

    public TaxonomyData Build(IReadOnlyList<Weed> weeds, FederalQuarantine? federal)
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("WeedData.Importer/1.0");
        if (allowNetwork)
        {
            Directory.CreateDirectory(Path.Combine(_cache, "itis"));
            Directory.CreateDirectory(Path.Combine(_cache, "plants"));
            Directory.CreateDirectory(Path.Combine(_cache, "plantnet"));
        }
        var manual = ManualNames.Load(Path.Combine(taxonomyDir, "manual-names.json"));

        List<string> Lookups(string id, string documentName)
        {
            var list = new List<string> { documentName };
            if (manual.LookupAs.TryGetValue(id, out var alt) && !list.Contains(alt)) list.Add(alt);
            return list;
        }

        var targets = new List<Target>();
        foreach (var w in weeds) targets.Add(new Target("weed", w.Id, w.ScientificName, Lookups(w.Id, w.ScientificName), withInfraspecific: true));
        foreach (var e in federal?.Groups.SelectMany(g => g.Entries) ?? [])
            if (e.Rank != "genus") targets.Add(new Target("federal", e.Id, e.ScientificName, Lookups(e.Id, e.ScientificName), withInfraspecific: false));

        // 1. Printed names, their species-rank roll-ups, and ITIS.
        foreach (var t in targets)
        {
            Add(t, t.DocumentName, "document", t.Kind == "weed" ? "KDA" : "KDA federal quarantine", null, false, null);
            var species = SpeciesOf(t.DocumentName);
            if (species is not null)
                Add(t, species, "rollup", "manual", null, true, $"The regulated plant is {t.DocumentName}. An identification at species rank does not show which variety or subspecies it is.");
            var found = false;
            foreach (var name in t.LookupNames)
            {
                if (name != t.DocumentName)
                {
                    manual.LookupAsNotes.TryGetValue(t.Id, out var why);
                    Add(t, name, "manual", "manual", null, false, why ?? "Spelling used to look this entry up in ITIS and USDA PLANTS.");
                }
                found |= AddFromItis(t, name);
            }
            if (!found && !t.LookupNames.Any(_notCached.Contains)) _notInItis.Add(t.DocumentName);
        }

        // 2. The same spelling used for another plant in ITIS.
        ResolveItisHomonyms(targets);

        // 2b. The name Pl@ntNet itself uses for each plant.
        foreach (var t in targets) AddFromPlantNet(t);
        if (_plantNetDisagrees.Count > 0)
            warnings.Add($"taxonomy: ITIS and Pl@ntNet name different plants for {_plantNetDisagrees.Count} federal entries, so Pl@ntNet's name was not linked: {string.Join("; ", _plantNetDisagrees)}");
        if (_plantNetAmbiguous.Count > 0)
            warnings.Add($"taxonomy: Pl@ntNet's species search gave more than one answer for {_plantNetAmbiguous.Count} names, so none was used: {string.Join(", ", _plantNetAmbiguous)}");

        // 3. USDA PLANTS, then names on which the two sources disagree.
        var plants = LoadPlantsChecklist(_names.Select(n => n.CanonicalName).ToHashSet());
        foreach (var t in targets) AddFromPlants(t, plants);
        ResolvePlantsConflicts(targets, plants);

        // 4. Hand-maintained names override whatever the sources gave for the same name.
        foreach (var m in manual.Names)
        {
            var target = targets.FirstOrDefault(t => t.Id == m.TargetId);
            if (target is null)
            {
                warnings.Add($"manual-names.json: target \"{m.TargetId}\" is not a weed or federal entry in this import");
                continue;
            }
            var existing = Find(target, m.Name);
            if (existing is null) Add(target, m.Name, m.Relation, "manual", null, m.Uncertain, m.Note);
            else
            {
                existing.Uncertain = m.Uncertain;
                existing.Note = m.Note ?? existing.Note;
            }
        }

        // 5. A name that leads to two regulated entries: the entry whose document prints it wins.
        foreach (var clash in _names.GroupBy(n => n.CanonicalName).Where(g => g.Select(n => n.TargetId).Distinct().Count() > 1).ToList())
        {
            var printed = clash.Where(n => n.Relation == "document").ToList();
            if (printed.Count == 1)
            {
                foreach (var n in clash.Where(n => n.TargetId != printed[0].TargetId)) _names.Remove(n);
                continue;
            }
            foreach (var n in clash) n.Uncertain = true;
            warnings.Add($"taxonomy: \"{clash.Key}\" leads to more than one regulated entry ({string.Join(", ", clash.Select(n => n.TargetId).Distinct())}); marked uncertain");
        }

        // 6. Other names of the species the federal order excepts, so a whole-genus match can skip them.
        foreach (var entry in federal?.Groups.SelectMany(g => g.Entries).Where(e => e.ExcludedSpecies.Count > 0) ?? [])
            foreach (var excluded in entry.ExcludedSpecies)
                excluded.OtherNames = OtherNamesOf(excluded.ScientificName);

        if (_notInItis.Count > 0)
            warnings.Add($"taxonomy: {_notInItis.Count} names were not found in ITIS, so they are matched by their printed name only: {string.Join(", ", _notInItis.Distinct())}");
        if (_notCached.Count > 0)
            warnings.Add($"taxonomy: {_notCached.Count} ITIS lookups are not in the cache, so the name table is incomplete. Run the importer once with --refresh-taxonomy while online. First few: {string.Join(", ", _notCached.Take(5))}");

        if (_fetched > 0) WriteProvenance();
        var provenance = ReadProvenance();
        var data = new TaxonomyData
        {
            Names = _names.OrderBy(n => n.TargetKind == "weed" ? 0 : 1).ThenBy(n => n.TargetId).ThenBy(n => n.CanonicalName).ToList(),
            RetrievedUtc = provenance?["retrievedUtc"]?.GetValue<string>(),
        };
        var date = data.RetrievedUtc is { Length: >= 10 } r ? r[..10] : "not yet retrieved";
        data.Citations =
        [
            $"Integrated Taxonomic Information System (ITIS) on-line database, www.itis.gov, CC0. https://doi.org/10.5066/F7KH0KBK. Retrieved {date}.",
            $"USDA, NRCS. The PLANTS Database (http://plants.usda.gov, {date}). National Plant Data Team, Greensboro, NC 27401-4901 USA.",
            $"Pl@ntNet species search, World flora project (identify.plantnet.org), used for the names Pl@ntNet returns. Retrieved {date}.",
        ];
        return data;
    }

    /// <summary>"Pueraria montana var. lobata" gives "Pueraria montana"; a species-rank name gives null.</summary>
    private static string? SpeciesOf(string name)
    {
        var m = Regex.Match(name, @"^(?<species>[A-Z][a-z-]+ [a-z-]+)\s+(var\.|subsp\.|ssp\.|f\.)\s");
        return m.Success ? m.Groups["species"].Value : null;
    }

    private TaxonName? Find(Target t, string name)
    {
        var canonical = TextUtil.CanonicalName(name);
        return _names.FirstOrDefault(n => n.CanonicalName == canonical && n.TargetId == t.Id && n.TargetKind == t.Kind);
    }

    private TaxonName? Add(Target t, string name, string relation, string source, string? sourceId, bool uncertain, string? note)
    {
        var canonical = TextUtil.CanonicalName(name);
        if (canonical.Length == 0) return null;
        var existing = Find(t, name);
        if (existing is not null)
        {
            // Keep the first record, but remember a second source agreeing with it.
            if (source != "manual" && !existing.Source.Contains(source, StringComparison.Ordinal)) existing.Source += " + " + source;
            return existing;
        }
        var record = new TaxonName
        {
            CanonicalName = canonical, DisplayName = name.Trim(), Relation = relation, Source = source, SourceId = sourceId,
            TargetKind = t.Kind, TargetId = t.Id, Uncertain = uncertain, Note = note,
        };
        _names.Add(record);
        return record;
    }

    // ---------------- ITIS ----------------

    private static bool IsMisapplied(string? author) =>
        author is not null && Regex.IsMatch(author, @"\bauct\b|\bnon\b|\bsensu\b", RegexOptions.IgnoreCase);

    /// <summary>ITIS records whose name is exactly <paramref name="name"/>, plants first, misapplied uses last.</summary>
    private List<JsonNode> ItisExactMatches(string name)
    {
        var search = Itis("searchByScientificName", "srchKey", name, TextUtil.Slug(name) + ".search");
        var canonical = TextUtil.CanonicalName(name);
        return (search?["scientificNames"] as JsonArray ?? [])
            .Where(n => n is not null && TextUtil.CanonicalName(n["combinedName"]?.GetValue<string>() ?? "") == canonical)
            .Select(n => n!)
            .OrderBy(n => n["kingdom"]?.GetValue<string>() == "Plantae" ? 0 : 1)
            .ThenBy(n => IsMisapplied(n["author"]?.GetValue<string>()) ? 1 : 0)
            .ToList();
    }

    /// <summary>The accepted record for a TSN: (tsn, name), or null when the TSN is itself accepted.</summary>
    private (string Tsn, string Name)? ItisAccepted(string tsn)
    {
        var accepted = (Itis("getAcceptedNamesFromTSN", "tsn", tsn, tsn + ".accepted")?["acceptedNames"] as JsonArray)?.FirstOrDefault(a => a is not null);
        var acceptedTsn = accepted?["acceptedTsn"]?.GetValue<string>();
        var acceptedName = accepted?["acceptedName"]?.GetValue<string>();
        return acceptedTsn is null || acceptedName is null ? null : (acceptedTsn, TextUtil.Collapse(acceptedName));
    }

    private bool AddFromItis(Target t, string lookupName)
    {
        var matches = ItisExactMatches(lookupName);
        var match = matches.FirstOrDefault(m => !IsMisapplied(m["author"]?.GetValue<string>()));
        var tsn = match?["tsn"]?.GetValue<string>();
        if (tsn is null) return false;

        var accepted = ItisAccepted(tsn);
        if (accepted is not null)
        {
            // ITIS files the printed name under another accepted name. That taxon may be broader
            // than the regulated plant, so it is linked as a possible match and not expanded.
            Add(t, accepted.Value.Name, "accepted", "ITIS", "TSN " + accepted.Value.Tsn, true,
                $"ITIS treats {lookupName} as a synonym of {accepted.Value.Name}, which may cover more than the regulated plant.");
            t.Broader = true;
            return true;
        }

        t.Tsns.Add(tsn);
        Add(t, lookupName, "accepted", "ITIS", "TSN " + tsn, false, null);
        AddItisSynonyms(t, tsn, null);

        if (!t.WithInfraspecific) return true;
        // Subspecies and varieties of a regulated species, and their synonyms, are the same weed.
        var children = Itis("getHierarchyDownFromTSN", "tsn", tsn, tsn + ".children")?["hierarchyList"] as JsonArray;
        foreach (var child in children?.Where(c => c is not null) ?? [])
        {
            var childTsn = child!["tsn"]?.GetValue<string>();
            var childName = child["taxonName"]?.GetValue<string>();
            if (childTsn is null || childName is null || childTsn == tsn) continue;
            if (child["parentTsn"]?.GetValue<string>() is { } parent && parent != tsn) continue;
            t.Tsns.Add(childTsn);
            Add(t, TextUtil.Collapse(childName), "synonym", "ITIS", "TSN " + childTsn, false, $"Infraspecific taxon of {lookupName} in ITIS.");
            AddItisSynonyms(t, childTsn, $"Synonym of {TextUtil.Collapse(childName)} in ITIS.");
        }
        return true;
    }

    private void AddItisSynonyms(Target t, string tsn, string? note)
    {
        var synonyms = Itis("getSynonymNamesFromTSN", "tsn", tsn, tsn + ".synonyms")?["synonyms"] as JsonArray;
        foreach (var s in synonyms?.Where(s => s is not null) ?? [])
        {
            var name = s!["sciName"]?.GetValue<string>();
            if (name is null) continue;
            var author = s["author"]?.GetValue<string>();
            var misapplied = IsMisapplied(author);
            Add(t, TextUtil.Collapse(name), "synonym", "ITIS", "TSN " + s["tsn"]?.GetValue<string>(), misapplied,
                misapplied ? $"ITIS lists this as a misapplied name ({author}); the name properly belongs to another plant." : note);
        }
    }

    /// <summary>
    /// A synonym is stored without its author. When ITIS has the same spelling under another
    /// record that leads to a different plant, the bare name cannot be trusted.
    /// </summary>
    private void ResolveItisHomonyms(List<Target> targets)
    {
        var byKey = targets.ToDictionary(t => (t.Kind, t.Id));
        foreach (var record in _names.Where(n => n.Source.StartsWith("ITIS", StringComparison.Ordinal) && n.SourceId is not null).ToList())
        {
            var target = byKey[(record.TargetKind, record.TargetId)];
            var ownTsn = record.SourceId![4..];
            foreach (var other in ItisExactMatches(record.DisplayName))
            {
                var otherTsn = other["tsn"]?.GetValue<string>();
                if (otherTsn is null || otherTsn == ownTsn || target.Tsns.Contains(otherTsn)) continue;
                var accepted = ItisAccepted(otherTsn);
                if (accepted is not null && target.Tsns.Contains(accepted.Value.Tsn)) continue; // another spelling of the same plant
                var otherAuthor = other["author"]?.GetValue<string>();

                if (accepted is null && !IsMisapplied(otherAuthor))
                {
                    // The same spelling is the accepted name of a different species.
                    if (record.Relation is "synonym")
                    {
                        _names.Remove(record);
                        break;
                    }
                    record.Uncertain = true;
                    record.Note = $"ITIS also has {record.DisplayName} {otherAuthor} as a separate accepted species (TSN {otherTsn}).";
                }
                else
                {
                    record.Uncertain = true;
                    record.Note = $"ITIS also uses this name for another plant ({record.DisplayName} {otherAuthor}, TSN {otherTsn}{(accepted is null ? "" : ", a synonym of " + accepted.Value.Name)}).";
                }
            }
        }
    }

    private List<string> OtherNamesOf(string name)
    {
        var result = new List<string>();
        var match = ItisExactMatches(name).FirstOrDefault(m => !IsMisapplied(m["author"]?.GetValue<string>()));
        var tsn = match?["tsn"]?.GetValue<string>();
        if (tsn is null) return result;
        var accepted = ItisAccepted(tsn);
        if (accepted is not null)
        {
            result.Add(accepted.Value.Name);
            return result;
        }
        var synonyms = Itis("getSynonymNamesFromTSN", "tsn", tsn, tsn + ".synonyms")?["synonyms"] as JsonArray;
        foreach (var s in synonyms?.Where(s => s is not null) ?? [])
        {
            var synonym = s!["sciName"]?.GetValue<string>();
            if (synonym is not null && !IsMisapplied(s["author"]?.GetValue<string>())) result.Add(TextUtil.Collapse(synonym));
        }
        return result.Where(n => !n.Equals(name, StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
    }

    private JsonNode? Itis(string method, string parameter, string value, string cacheName)
    {
        var file = Path.Combine(_cache, "itis", cacheName + ".json");
        if (!File.Exists(file))
        {
            if (!allowNetwork)
            {
                _notCached.Add(value);
                return null;
            }
            // The ITIS service is slow and sometimes answers 502; try a few times before giving up.
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    var bytes = _http.GetByteArrayAsync($"{ItisBase}{method}?{parameter}={Uri.EscapeDataString(value)}").GetAwaiter().GetResult();
                    File.WriteAllText(file, Decode(bytes), new UTF8Encoding(false));
                    _fetched++;
                    Thread.Sleep(100);
                    break;
                }
                catch (Exception ex) when (attempt < 4)
                {
                    _ = ex;
                    Thread.Sleep(2000 * attempt);
                }
                catch (Exception ex)
                {
                    warnings.Add($"taxonomy: ITIS {method}({value}) failed after {attempt} attempts: {ex.Message}. Run --refresh-taxonomy again.");
                    _notCached.Add(value);
                    return null;
                }
            }
        }
        try { return JsonNode.Parse(File.ReadAllText(file)); }
        catch (JsonException) { warnings.Add($"taxonomy: cached ITIS file {cacheName}.json is not valid JSON"); return null; }
    }

    /// <summary>ITIS sends some author names as Latin-1 without declaring it.</summary>
    private static string Decode(byte[] bytes)
    {
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(bytes); }
    }

    // ---------------- USDA PLANTS ----------------

    private sealed record PlantsRow(string Symbol, string SynonymSymbol, string NameWithAuthor, string CommonName, string Canonical)
    {
        public bool IsAccepted => SynonymSymbol.Length == 0;
        public bool Misapplied => IsMisapplied(NameWithAuthor);
    }

    private List<PlantsRow> LoadPlantsChecklist(HashSet<string> wanted)
    {
        var subset = Path.Combine(_cache, "plants", "plantlst.subset.csv");
        var full = Path.Combine(_cache, "plants", "plantlst.txt");
        if (allowNetwork)
        {
            if (!File.Exists(full))
            {
                try
                {
                    var bytes = _http.GetByteArrayAsync(PlantsChecklistUrl).GetAwaiter().GetResult();
                    File.WriteAllBytes(full, bytes);
                    File.WriteAllText(Path.Combine(_cache, "plants", "plantlst.sha256"), Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
                    _fetched++;
                }
                catch (Exception ex) { warnings.Add($"taxonomy: USDA PLANTS checklist download failed: {ex.Message}"); }
            }
            if (File.Exists(full))
            {
                // Keep only what this import uses, so the committed cache stays small: every row
                // spelled like a name we hold, every row of the groups those belong to, and the
                // infraspecific taxa of those groups.
                var all = File.ReadLines(full, Encoding.UTF8).Skip(1).Select(ParsePlantsLine).Where(r => r is not null).Select(r => r!).ToList();
                var symbols = all.Where(r => wanted.Contains(r.Canonical)).Select(r => r.Symbol).ToHashSet();
                var acceptedCanon = all.Where(r => symbols.Contains(r.Symbol) && r.IsAccepted).Select(r => r.Canonical).ToHashSet();
                foreach (var r in all.Where(r => r.IsAccepted))
                {
                    var species = SpeciesKey(r.Canonical);
                    if (species != r.Canonical && acceptedCanon.Contains(species)) symbols.Add(r.Symbol);
                }
                var sb = new StringBuilder("\"Symbol\",\"Synonym Symbol\",\"Scientific Name with Author\",\"Common Name\"\n");
                foreach (var r in all.Where(r => symbols.Contains(r.Symbol)))
                    sb.Append($"\"{r.Symbol}\",\"{r.SynonymSymbol}\",\"{r.NameWithAuthor.Replace("\"", "\"\"")}\",\"{r.CommonName.Replace("\"", "\"\"")}\"\n");
                var text = sb.ToString();
                if (!File.Exists(subset) || File.ReadAllText(subset) != text)
                {
                    File.WriteAllText(subset, text, new UTF8Encoding(false));
                    _fetched++;
                }
            }
        }

        if (!File.Exists(subset)) return [];
        return File.ReadLines(subset, Encoding.UTF8).Skip(1).Select(ParsePlantsLine).Where(r => r is not null).Select(r => r!).ToList();
    }

    private static string SpeciesKey(string canonical)
    {
        var parts = canonical.Split(' ');
        return parts.Length > 2 && parts[1] != "x" ? parts[0] + " " + parts[1] : canonical;
    }

    private static PlantsRow? ParsePlantsLine(string line)
    {
        var fields = Regex.Matches(line, "\"((?:[^\"]|\"\")*)\"").Select(m => m.Groups[1].Value.Replace("\"\"", "\"")).ToList();
        if (fields.Count < 4) return null;
        return new PlantsRow(fields[0], fields[1], fields[2], fields[3], PlantsCanonical(fields[2]));
    }

    /// <summary>"Centaurea stoebe L. ssp. micranthos (Gugler) Hayek" gives "centaurea stoebe ssp. micranthos".</summary>
    public static string PlantsCanonical(string nameWithAuthor)
    {
        var m = Regex.Match(nameWithAuthor.Trim(), @"^(?<g>[A-Z][a-z-]+)\s+(?<x>[×x]\s*)?(?<e>[a-z-]+)");
        if (!m.Success) return TextUtil.CanonicalName(nameWithAuthor);
        var isHybrid = m.Groups["x"].Success && (m.Groups["x"].Value.Trim() == "×" || m.Groups["x"].Value.EndsWith(' '));
        var name = isHybrid ? $"{m.Groups["g"].Value} x {m.Groups["e"].Value}" : $"{m.Groups["g"].Value} {m.Groups["x"].Value}{m.Groups["e"].Value}";
        // "f." is a forma only when an epithet follows; "L. f." and "Hook. f. ex Benth." are authors.
        foreach (Match infra in Regex.Matches(nameWithAuthor[m.Length..], @"(?<![A-Za-z])(ssp\.|subsp\.|var\.|f\.)\s+(?<e>[a-z-]+)(?![a-z.])"))
        {
            var epithet = infra.Groups["e"].Value;
            if (infra.Groups[1].Value == "f." && epithet is "ex" or "non" or "et" or "in" or "nom") continue;
            name += $" {infra.Groups[1].Value} {epithet}";
        }
        return TextUtil.CanonicalName(name);
    }

    private void AddFromPlants(Target t, List<PlantsRow> plants)
    {
        if (plants.Count == 0) return;
        // The printed and looked-up names first, then names ITIS gave that are not in doubt.
        var candidates = t.LookupNames.Select(TextUtil.CanonicalName)
            .Concat(_names.Where(n => n.TargetId == t.Id && n.TargetKind == t.Kind && !n.Uncertain && n.Relation is "accepted" or "synonym").Select(n => n.CanonicalName))
            .Distinct();
        var hit = candidates.Select(k => plants.FirstOrDefault(r => r.Canonical == k && !r.Misapplied)).FirstOrDefault(r => r is not null);
        if (hit is null)
        {
            if (t.Kind == "weed") warnings.Add($"taxonomy: \"{t.DocumentName}\" ({t.Id}) was not found in the USDA PLANTS checklist under any known name");
            return;
        }
        var accepted = plants.FirstOrDefault(r => r.Symbol == hit.Symbol && r.IsAccepted);
        if (accepted is null) return;
        AddPlantsGroup(t, plants, accepted, null);

        if (!t.WithInfraspecific) return;
        foreach (var child in plants.Where(r => r.IsAccepted && r.Canonical != accepted.Canonical && SpeciesKey(r.Canonical) == SpeciesKey(accepted.Canonical) && r.Canonical.StartsWith(accepted.Canonical + " ", StringComparison.Ordinal)))
            AddPlantsGroup(t, plants, child, $"Infraspecific taxon of {Display(accepted)} in USDA PLANTS.");
    }

    private void AddPlantsGroup(Target t, List<PlantsRow> plants, PlantsRow accepted, string? note)
    {
        t.PlantsSymbols.Add(accepted.Symbol);
        // When the printed name is only a synonym of a broader accepted name, the other names in
        // that group may be plants the order does not list, so they are possible matches only.
        var broader = t.Broader ? $"USDA PLANTS groups this with {t.DocumentName} under {Display(accepted)}, which may cover more than the regulated plant." : null;
        Add(t, Display(accepted), note is null ? "accepted" : "synonym", "USDA PLANTS", accepted.Symbol, broader is not null, broader ?? note);
        foreach (var syn in plants.Where(r => r.Symbol == accepted.Symbol && !r.IsAccepted))
        {
            Add(t, Display(syn), "synonym", "USDA PLANTS", syn.SynonymSymbol, syn.Misapplied || broader is not null,
                syn.Misapplied ? $"USDA PLANTS lists this as a misapplied name ({syn.NameWithAuthor})." : broader ?? (note is null ? null : $"Synonym of {Display(accepted)} in USDA PLANTS."));
        }
    }

    // ---------------- Pl@ntNet ----------------

    private void AddFromPlantNet(Target t)
    {
        foreach (var lookup in t.LookupNames)
        {
            var results = PlantNetSearch(lookup);
            if (results is null || results.Count == 0) continue;
            var canonical = TextUtil.CanonicalName(lookup);
            // Pl@ntNet has the plant under the same name: nothing to add.
            if (results.Any(r => TextUtil.CanonicalName(r) == canonical)) continue;
            if (results.Count > 1)
            {
                _plantNetAmbiguous.Add(lookup);
                continue;
            }
            // Where ITIS already names a different accepted plant for this entry and Pl@ntNet names
            // yet another, the sources disagree about what the plant is, so neither answer is trusted.
            var itisAccepted = _names.Where(n => n.TargetId == t.Id && n.TargetKind == t.Kind && n.Relation == "accepted" && n.Source.StartsWith("ITIS", StringComparison.Ordinal)).Select(n => n.CanonicalName).ToList();
            if (t.Broader && itisAccepted.Count > 0 && !itisAccepted.Contains(TextUtil.CanonicalName(results[0])))
            {
                _plantNetDisagrees.Add($"{lookup} (ITIS: {string.Join("/", itisAccepted)}; Pl@ntNet: {results[0]})");
                continue;
            }
            // One answer under a different name: that is the name Pl@ntNet returns for this plant.
            var note = t.Broader
                ? $"Pl@ntNet files {lookup} under this name, which may cover more than the regulated plant."
                : $"Pl@ntNet files {lookup} under this name.";
            Add(t, results[0], "synonym", "Pl@ntNet", null, t.Broader, note);
        }
    }

    /// <summary>Names Pl@ntNet's species search returns for a name; null when not cached and offline.</summary>
    private List<string>? PlantNetSearch(string name)
    {
        var file = Path.Combine(_cache, "plantnet", TextUtil.Slug(name) + ".json");
        if (!File.Exists(file))
        {
            if (!allowNetwork)
            {
                _notCached.Add(name);
                return null;
            }
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    var url = $"{PlantNetSearchUrl}?pageSize=5&page=0&lang=en&search={Uri.EscapeDataString(name)}";
                    using var response = _http.GetAsync(url).GetAwaiter().GetResult();
                    // The search answers 404 when it has nothing for the name.
                    var text = response.StatusCode == System.Net.HttpStatusCode.NotFound ? "[]" : response.EnsureSuccessStatusCode().Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    // Only the names are kept; the reply also carries image links and counts that change daily.
                    var names = ReadPlantNetNames(text);
                    File.WriteAllText(file, JsonSerializer.Serialize(new { search = name, names }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                    _fetched++;
                    Thread.Sleep(150);
                    break;
                }
                catch (Exception) when (attempt < 4)
                {
                    Thread.Sleep(2000 * attempt);
                }
                catch (Exception ex)
                {
                    warnings.Add($"taxonomy: Pl@ntNet species search for {name} failed after {attempt} attempts: {ex.Message}. Run --refresh-taxonomy again.");
                    _notCached.Add(name);
                    return null;
                }
            }
        }
        try
        {
            return (JsonNode.Parse(File.ReadAllText(file))?["names"] as JsonArray)?.Select(n => n?.GetValue<string>()).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!).ToList() ?? [];
        }
        catch (JsonException)
        {
            warnings.Add($"taxonomy: cached Pl@ntNet file {Path.GetFileName(file)} is not valid JSON");
            return null;
        }
    }

    private static List<string> ReadPlantNetNames(string json)
    {
        var node = JsonNode.Parse(json);
        var items = node as JsonArray ?? node?["species"] as JsonArray ?? node?["results"] as JsonArray ?? [];
        return items.Select(i => i?["name"]?.GetValue<string>() ?? i?["scientificNameWithoutAuthor"]?.GetValue<string>())
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => TextUtil.Collapse(n!)).Distinct().ToList();
    }

    /// <summary>A name ITIS gave that USDA PLANTS files under a different plant, or the reverse.</summary>
    private void ResolvePlantsConflicts(List<Target> targets, List<PlantsRow> plants)
    {
        if (plants.Count == 0) return;
        var byKey = targets.ToDictionary(t => (t.Kind, t.Id));
        var byCanonical = plants.ToLookup(r => r.Canonical);
        foreach (var record in _names.ToList())
        {
            if (record.Relation is "document" or "rollup") continue;
            var target = byKey[(record.TargetKind, record.TargetId)];
            if (target.PlantsSymbols.Count == 0) continue;
            var elsewhere = byCanonical[record.CanonicalName].Where(r => !target.PlantsSymbols.Contains(r.Symbol)).ToList();
            if (elsewhere.Count == 0) continue;
            var separate = elsewhere.FirstOrDefault(r => r.IsAccepted && !r.Misapplied);
            var itisOnly = record.Source == "ITIS" && (record.Relation == "synonym" || (record.Relation == "accepted" && record.Uncertain));
            if (separate is not null && itisOnly)
            {
                // An accepted species of its own in USDA PLANTS: not linked.
                _names.Remove(record);
                continue;
            }
            record.Uncertain = true;
            var row = separate ?? elsewhere[0];
            record.Note = $"USDA PLANTS files this name under a different plant ({row.NameWithAuthor}, symbol {row.Symbol}).";
        }
    }

    private static string Display(PlantsRow row)
    {
        var c = row.Canonical;
        return char.ToUpperInvariant(c[0]) + c[1..];
    }

    // ---------------- Provenance ----------------

    private string ProvenanceFile => Path.Combine(_cache, "provenance.json");

    private JsonNode? ReadProvenance() => File.Exists(ProvenanceFile) ? JsonNode.Parse(File.ReadAllText(ProvenanceFile)) : null;

    private void WriteProvenance()
    {
        var sha = Path.Combine(_cache, "plants", "plantlst.sha256");
        var node = new JsonObject
        {
            ["retrievedUtc"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["itis"] = new JsonObject { ["service"] = ItisBase, ["citation"] = "https://www.itis.gov/citation.html" },
            ["usdaPlants"] = new JsonObject
            {
                ["checklistUrl"] = PlantsChecklistUrl,
                ["sha256"] = File.Exists(sha) ? File.ReadAllText(sha) : null,
            },
        };
        File.WriteAllText(ProvenanceFile, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
