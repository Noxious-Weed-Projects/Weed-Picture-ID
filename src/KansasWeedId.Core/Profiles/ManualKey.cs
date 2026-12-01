using KansasWeedId.Core.Data;

namespace KansasWeedId.Core.Profiles;

// The manual key: narrowing the weed list by growth form, flower colour and month when there is
// no signal or the photo is poor. It uses only what the Description sections say.
//
// Three outcomes for each weed:
//   Matches   - the document states every fact chosen.
//   Possible  - the document is silent on something chosen, so the weed cannot be ruled out.
//   RuledOut  - the document states something different. The sentence is shown, so the user can
//               see why and catch a mismatch of words (a "pink" thistle the document calls "purple").

public sealed record KeyChoices(string? GrowthForm = null, string? FlowerColor = null, int? Month = null)
{
    public bool IsEmpty => GrowthForm is null && FlowerColor is null && Month is null;
}

public sealed record KeyOptions(IReadOnlyList<string> GrowthForms, IReadOnlyList<string> FlowerColors);

public sealed record KeyMatch(
    Weed Weed,
    /// <summary>The Description sentences the outcome rests on, verbatim.</summary>
    IReadOnlyList<string> Evidence,
    /// <summary>What was asked for that this weed's document does not state.</summary>
    IReadOnlyList<string> NotStated);

public sealed record KeyResult(IReadOnlyList<KeyMatch> Matches, IReadOnlyList<KeyMatch> Possible, IReadOnlyList<KeyMatch> RuledOut);

public static class ManualKey
{
    private static readonly string[] MonthNames =
        ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];

    public static string MonthName(int month) => MonthNames[month - 1];

    /// <summary>The growth forms and flower colours that at least one document states.</summary>
    public static KeyOptions Options(IEnumerable<Weed> weeds)
    {
        var list = weeds.ToList();
        return new KeyOptions(
            list.SelectMany(w => w.Facets.GrowthForms).Select(f => f.Value).Distinct().Order(StringComparer.Ordinal).ToList(),
            list.SelectMany(w => w.Facets.FlowerColors).Select(f => f.Value).Distinct().Order(StringComparer.Ordinal).ToList());
    }

    public static KeyResult Filter(IEnumerable<Weed> weeds, KeyChoices choices)
    {
        var matches = new List<KeyMatch>();
        var possible = new List<KeyMatch>();
        var ruledOut = new List<KeyMatch>();
        foreach (var weed in weeds)
        {
            var evidence = new List<string>();
            var notStated = new List<string>();
            var against = new List<string>();

            if (choices.GrowthForm is { } form)
            {
                if (weed.Facets.GrowthForms.Count == 0) notStated.Add("growth form");
                else if (weed.Facets.GrowthForms.FirstOrDefault(f => f.Value == form) is { } hit) Add(evidence, hit.SourceSentence);
                else foreach (var f in weed.Facets.GrowthForms) Add(against, f.SourceSentence);
            }

            if (choices.FlowerColor is { } color)
            {
                if (weed.Facets.FlowerColors.Count == 0) notStated.Add("flower colour");
                else if (weed.Facets.FlowerColors.FirstOrDefault(f => f.Value == color) is { } hit) Add(evidence, hit.SourceSentence);
                else foreach (var f in weed.Facets.FlowerColors) Add(against, f.SourceSentence);
            }

            if (choices.Month is { } month)
            {
                switch (Flowering(weed, month))
                {
                    case MonthFit.Stated: Add(evidence, weed.FloweringText!); break;
                    case MonthFit.Outside: Add(against, weed.FloweringText!); break;
                    case MonthFit.NoRange: notStated.Add("flowering months"); break;
                    case MonthFit.OpenEnded:
                        Add(evidence, weed.FloweringText!);
                        notStated.Add($"whether it still flowers in {MonthName(month)} (the document gives no month for the end of flowering)");
                        break;
                    case MonthFit.Occasional:
                        Add(evidence, weed.FloweringText!);
                        notStated.Add($"usual flowering in {MonthName(month)} (the document says {weed.Flowering!.QualifierAsPrinted!.Trim('(', ')')})");
                        break;
                }
            }

            if (against.Count > 0) ruledOut.Add(new KeyMatch(weed, against, notStated));
            else (notStated.Count == 0 ? matches : possible).Add(new KeyMatch(weed, evidence, notStated));
        }
        return new KeyResult(matches, possible, ruledOut);
    }

    private static void Add(List<string> sentences, string sentence)
    {
        if (!sentences.Contains(sentence)) sentences.Add(sentence);
    }

    public enum MonthFit
    {
        /// <summary>The month is inside the range the document prints.</summary>
        Stated,
        /// <summary>The month is outside the range the document prints.</summary>
        Outside,
        /// <summary>The document gives no flowering months.</summary>
        NoRange,
        /// <summary>After the start of a range that ends "until frost" or has no printed end.</summary>
        OpenEnded,
        /// <summary>After the printed range, which carries an aside such as "(occasionally until frost)".</summary>
        Occasional,
    }

    /// <summary>
    /// How a month sits against the flowering range the document prints. "Frost" is not a month,
    /// so a month after the start of an "until frost" range is neither confirmed nor ruled out.
    /// </summary>
    public static MonthFit Flowering(Weed weed, int month)
    {
        var range = weed.Flowering;
        if (range?.StartMonth is not { } start || weed.FloweringText is null) return MonthFit.NoRange;

        if (range.UntilFrost || range.EndMonth is null)
            return month == start ? MonthFit.Stated : month > start ? MonthFit.OpenEnded : MonthFit.Outside;

        var end = range.EndMonth.Value;
        var inside = start <= end ? month >= start && month <= end : month >= start || month <= end;
        if (inside) return MonthFit.Stated;
        var untilFrostAside = range.QualifierAsPrinted is { } aside && aside.Contains("until frost", StringComparison.OrdinalIgnoreCase);
        return untilFrostAside && start <= end && month > end ? MonthFit.Occasional : MonthFit.Outside;
    }
}
