using System.Text.RegularExpressions;
using KansasWeedId.Core.Data;

namespace WeedData.Importer.Parsing;

/// <summary>
/// Pulls the facts the manual key filters on (growth form, flower colour) out of the Description
/// section. Every value keeps the sentence it came from so it can be checked against the document.
/// Nothing is added that the Description does not say.
/// </summary>
public static class FacetExtractor
{
    private static readonly (string Value, string Pattern)[] GrowthForms =
    [
        ("grass", @"\b(bunch\s?grass|grass)\b"),
        ("forb", @"\bforb\b"),
        ("shrub", @"\bshrub\b"),
        ("vine", @"\b(vine|twining|climbing)\b"),
        ("tree", @"\btree\b"),
    ];

    private static readonly string[] Colors =
    [
        "white", "cream", "yellow", "pink", "rose", "red", "lavender", "purple", "violet", "magenta", "blue", "green", "brown",
    ];

    private const string FlowerWords = @"\b(flowers?|florets?|petals?|corollas?|flower\s?heads?|heads?|blooms?|blossoms?|spikelets?|panicle|inflorescence)\b";

    private const string SubjectNotFlower = @"^\s*(the\s+)?(seed-like\s+)?(fruits?|seeds?|leaves|leaf|leaflets?|stems?|pods?|bracts?)\b";

    private const string OtherPartNoun = @"(bracts?|leaves|leaf|leaflets?|stems?|fruits?|berries|berry|pods?|seeds?|bark|sap|hairs?|spines?|bristles|markings)\b";

    /// <summary>"purple" also matches "purplish", "white" matches "whitish", "red" matches "reddish", "cream" matches "cream-colored".</summary>
    private static string ColorPattern(string color)
    {
        var stem = color.EndsWith('e') ? color[..^1] : color;
        var doubled = color == "red" ? "redd" : stem;
        return $@"\b({color}|{stem}ish|{doubled}ish)(-colored)?\b";
    }

    public static WeedFacets Extract(Weed weed)
    {
        var facets = new WeedFacets();
        var sentences = TextUtil.Sentences(weed.Description.Text);

        foreach (var (value, pattern) in GrowthForms)
        {
            var hit = sentences.FirstOrDefault(s => Regex.IsMatch(s, pattern, RegexOptions.IgnoreCase));
            if (hit is not null) facets.GrowthForms.Add(new Facet { Value = value, SourceSentence = hit });
        }

        foreach (var sentence in sentences)
        {
            if (!Regex.IsMatch(sentence, FlowerWords, RegexOptions.IgnoreCase)) continue;
            // Only clauses that mention the flower itself are searched for colour words, so
            // leaf, stem and fruit colours in the same sentence are not picked up.
            foreach (var clause in Regex.Split(sentence, @"[;:]|,\s+(?:and|but|with)\s+|\s+and\s+(?=the\s)|\.\s"))
            {
                if (!Regex.IsMatch(clause, FlowerWords, RegexOptions.IgnoreCase)) continue;
                if (Regex.IsMatch(clause, SubjectNotFlower, RegexOptions.IgnoreCase)) continue;
                foreach (var color in Colors)
                {
                    var hit = Regex.Match(clause, ColorPattern(color), RegexOptions.IgnoreCase);
                    if (!hit.Success) continue;
                    // "greenish-yellow bracts": the colour belongs to the noun right after it.
                    var following = clause[(hit.Index + hit.Length)..];
                    if (Regex.IsMatch(following, @"^(?:[-\s,]|to|or|and|[a-z]+ish|" + string.Join("|", Colors) + @")*\s*" + OtherPartNoun, RegexOptions.IgnoreCase)) continue;
                    if (facets.FlowerColors.Any(f => f.Value == color)) continue;
                    facets.FlowerColors.Add(new Facet { Value = color, SourceSentence = sentence });
                }
            }
        }
        return facets;
    }
}
