using System.Text.RegularExpressions;
using KansasWeedId.Core.Data;

namespace WeedData.Importer.Parsing;

/// <summary>
/// Parses the proofread transcript of the scanned Federal Noxious Weed Quarantine order.
/// The scan has no text layer, so the importer reads source-docs/federal/&lt;pdf name&gt;.transcript.txt.
/// Transcript conventions: "=== Page N ===" page markers, *italic*, **bold**, and a four-space
/// indent on the lines the order prints indented, which are the species it lists as NOT regulated.
/// </summary>
public static partial class FederalTranscriptParser
{
    [GeneratedRegex(@"^=== Page (\d+) ===$")]
    private static partial Regex PageMarker();

    [GeneratedRegex(@"^\((?<letter>[a-z])\)\s*(?<title>.+?):?$")]
    private static partial Regex GroupHeading();

    [GeneratedRegex(@"\b(var\.|subsp\.|ssp\.|f\.)\s+(?<epithet>[a-z-]+)")]
    private static partial Regex InfraMarker();

    private sealed record Line(int Page, string Raw, bool Indented)
    {
        public string Plain { get; } = Raw.Replace("*", "").Trim();
    }

    public static FederalQuarantine Parse(string pdfFileName, string transcriptFileName, string transcript, List<string> warnings)
    {
        var result = new FederalQuarantine { SourceFile = pdfFileName, TranscriptFile = transcriptFileName };
        var lines = new List<Line?>(); // null marks a blank line
        var page = 0;
        foreach (var raw in transcript.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.StartsWith("# ", StringComparison.Ordinal) || raw == "#") continue;
            var marker = PageMarker().Match(raw.Trim());
            if (marker.Success)
            {
                page = int.Parse(marker.Groups[1].Value);
                continue;
            }
            if (raw.Trim().Length == 0)
            {
                lines.Add(null);
                continue;
            }
            // Any leading whitespace counts as the printed indent, so one mistyped space cannot
            // turn an excepted species into a regulated one.
            lines.Add(new Line(page, raw.TrimEnd(), char.IsWhiteSpace(raw[0])));
        }

        string? ParagraphAfter(string headingPattern)
        {
            var i = lines.FindIndex(l => l is not null && Regex.IsMatch(l.Plain, headingPattern, RegexOptions.IgnoreCase));
            if (i < 0) return null;
            return lines.Skip(i + 1).FirstOrDefault(l => l is not null)?.Plain;
        }

        result.Title = lines.FirstOrDefault(l => l is not null && l.Plain.Contains("NOXIOUS WEED QUARANTINE", StringComparison.Ordinal) && l.Plain == l.Plain.ToUpperInvariant())?.Plain ?? "";
        result.MovementProhibitionText = ParagraphAfter(@"^THE SECRETARY DOES THEREFORE ORDER THAT:?$") ?? "";
        if (result.MovementProhibitionText.Length == 0) warnings.Add($"{transcriptFileName}: movement prohibition paragraph not found");
        result.QuarantinedAreasText = ParagraphAfter(@"^QUARANTINED AREAS:?$");
        result.ViolationText = ParagraphAfter(@"^VIOLATION OF THIS QUARANTINE:?$");
        result.RegulatedArticlesText = lines.FirstOrDefault(l => l is not null && l.Plain.StartsWith("Entire plants and all parts", StringComparison.Ordinal))?.Plain;
        result.OrderDateText = lines.FirstOrDefault(l => l is not null && l.Plain.StartsWith("IT IS SO ORDERED", StringComparison.Ordinal))?.Plain;

        // ----- The three lists -----
        var inLists = false;
        FederalGroup? group = null;
        FederalEntry? lastRegulated = null;
        var ids = new HashSet<string>();
        foreach (var line in lines)
        {
            if (line is null) continue;
            var heading = GroupHeading().Match(line.Plain);
            if (heading.Success && heading.Groups["title"].Value.Contains("weeds", StringComparison.OrdinalIgnoreCase) && !line.Indented)
            {
                inLists = true;
                var title = heading.Groups["title"].Value.Trim();
                group = new FederalGroup { HeadingAsPrinted = line.Plain, Key = GroupKey(title) };
                result.Groups.Add(group);
                lastRegulated = null;
                continue;
            }
            var looksLikeEntry = line.Raw.TrimStart().StartsWith('*') && line.Raw.TrimStart().IndexOf('*', 1) > 1 && !line.Raw.TrimStart().StartsWith("**", StringComparison.Ordinal);
            if (group is null)
            {
                // Everything outside the lists is the order's own prose.
                if (inLists && looksLikeEntry)
                    warnings.Add($"{transcriptFileName}: \"{line.Plain}\" looks like a list entry but comes after the end of a list; it was not imported");
                result.OrderText.Add(new FederalParagraph { Text = line.Plain, Page = line.Page, IsHeading = IsHeadingLine(line) });
                continue;
            }

            // List entries start with an italic scientific name. The first line that does not ends the list.
            if (!looksLikeEntry)
            {
                if (line.Raw.TrimStart().StartsWith('*'))
                    warnings.Add($"{transcriptFileName}: \"{line.Plain}\" has an unclosed italic marker; the list was ended here");
                group = null;
                result.OrderText.Add(new FederalParagraph { Text = line.Plain, Page = line.Page, IsHeading = IsHeadingLine(line) });
                continue;
            }

            var entry = ParseEntry(line);
            if (!line.Indented && lastRegulated is { Rank: "genus", ExcludedSpecies.Count: > 0 } && entry.ScientificName.StartsWith(lastRegulated.ScientificName + " ", StringComparison.Ordinal))
                warnings.Add($"{transcriptFileName}: \"{line.Plain}\" is not indented but follows the exception list of {lastRegulated.ScientificName}; check whether it is an exception");
            if (line.Indented)
            {
                if (lastRegulated is null || lastRegulated.Rank != "genus" || !entry.ScientificName.StartsWith(lastRegulated.ScientificName + " ", StringComparison.Ordinal))
                {
                    warnings.Add($"{transcriptFileName}: indented line \"{line.Plain}\" does not follow a genus entry of the same genus; it was left out");
                    continue;
                }
                lastRegulated.ExcludedSpecies.Add(new ExcludedSpecies { ScientificName = entry.ScientificName, Authority = entry.Authority, Page = line.Page });
                continue;
            }

            entry.Id = "fed-" + TextUtil.Slug(entry.ScientificName);
            if (!ids.Add(entry.Id)) warnings.Add($"{transcriptFileName}: duplicate entry {entry.ScientificName}");
            group.Entries.Add(entry);
            lastRegulated = entry;
        }

        if (result.Groups.Count == 0) warnings.Add($"{transcriptFileName}: no \"(a) ... weeds:\" list headings were found; nothing was imported");
        foreach (var empty in result.Groups.Where(g => g.Entries.Count == 0))
            warnings.Add($"{transcriptFileName}: the list \"{empty.HeadingAsPrinted}\" has no entries");
        foreach (var entry in result.Groups.SelectMany(g => g.Entries))
        {
            var saysOtherThan = entry.AsPrinted.Contains("other than", StringComparison.OrdinalIgnoreCase);
            if (saysOtherThan && entry.ExcludedSpecies.Count == 0)
                warnings.Add($"{transcriptFileName}: \"{entry.AsPrinted}\" announces exceptions but none were found");
            if (!saysOtherThan && entry.ExcludedSpecies.Count > 0)
                warnings.Add($"{transcriptFileName}: \"{entry.AsPrinted}\" has indented lines under it but does not say \"other than\"");
        }
        return result;
    }

    private static bool IsHeadingLine(Line line) =>
        line.Raw.StartsWith("**", StringComparison.Ordinal) && line.Raw.TrimEnd().EndsWith("**", StringComparison.Ordinal) && line.Plain.Length < 90;

    private static string GroupKey(string title)
    {
        var t = title.ToLowerInvariant();
        if (t.Contains("aquatic")) return "aquatic";
        if (t.Contains("parasitic")) return "parasitic";
        if (t.Contains("terrestrial")) return "terrestrial";
        return TextUtil.Slug(title);
    }

    private static FederalEntry ParseEntry(Line line)
    {
        var entry = new FederalEntry { AsPrinted = line.Plain, Page = line.Page };
        var raw = line.Raw.Trim();

        // The first italic run is the name (on one line the authority is italic too).
        var close = raw.IndexOf('*', 1);
        var italic = raw[1..close].Trim();
        var rest = raw[(close + 1)..].Replace("*", "").Trim();
        var (name, italicAuthority) = TextUtil.SplitScientificName(italic);
        if (!italic.Contains(' ')) name = italic; // a genus on its own
        if (italicAuthority.Length > 0) rest = (italicAuthority + " " + rest).Trim();

        if (rest.StartsWith("spp.", StringComparison.Ordinal))
        {
            entry.Rank = "genus";
            entry.ScientificName = name;
            var after = rest[4..].Trim();
            if (after.StartsWith('('))
            {
                var end = TextUtil.MatchParen(after, 0);
                entry.CommonNames = SplitNames(after[1..(end - 1)]);
                after = after[end..].Trim().TrimStart(',').Trim();
            }
            if (after.Length > 0) entry.Qualifier = after.TrimEnd(':').Trim();
            return entry;
        }

        // Trailing parenthesised groups: the last one holds common names, unless it is a qualifier.
        var qualifiers = new List<string>();
        while (rest.EndsWith(')'))
        {
            var open = LastTopLevelOpen(rest);
            if (open < 0) break;
            var inside = rest[(open + 1)..^1].Trim();
            var before = rest[..open].TrimEnd();
            var isQualifier = inside.Equals("complex", StringComparison.OrdinalIgnoreCase) || inside.StartsWith("including ", StringComparison.OrdinalIgnoreCase);
            // Author parentheses, "(Linnaeus) Swartz", are always followed by another author, so a
            // group at the very end of the line is either a qualifier or the common names.
            if (isQualifier) qualifiers.Insert(0, "(" + inside + ")");
            else if (entry.CommonNames.Count == 0 && qualifiers.Count == 0) entry.CommonNames = SplitNames(inside);
            else break;
            rest = before;
        }

        var infra = InfraMarker().Match(rest);
        if (infra.Success)
        {
            entry.Rank = "infraspecific";
            entry.ScientificName = $"{name} {infra.Groups[1].Value} {infra.Groups["epithet"].Value}";
            var speciesAuthor = rest[..infra.Index].Trim();
            var infraAuthor = rest[(infra.Index + infra.Length)..].Trim();
            entry.Authority = infraAuthor.Length > 0 ? infraAuthor : speciesAuthor;
            if (infraAuthor.Length > 0 && speciesAuthor.Length > 0) entry.SpeciesAuthority = speciesAuthor;
        }
        else
        {
            entry.Rank = "species";
            entry.ScientificName = name;
            var comma = rest.IndexOf(", ", StringComparison.Ordinal);
            if (comma >= 0)
            {
                qualifiers.Insert(0, rest[(comma + 2)..].Trim());
                rest = rest[..comma];
            }
            entry.Authority = rest.Trim();
        }
        if (string.IsNullOrEmpty(entry.Authority)) entry.Authority = null;
        if (qualifiers.Count > 0) entry.Qualifier = string.Join(" ", qualifiers);
        return entry;
    }

    private static int LastTopLevelOpen(string s)
    {
        var depth = 0;
        for (var i = s.Length - 1; i >= 0; i--)
        {
            if (s[i] == ')') depth++;
            else if (s[i] == '(' && --depth == 0) return i;
        }
        return -1;
    }

    private static List<string> SplitNames(string inside) =>
        inside.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
