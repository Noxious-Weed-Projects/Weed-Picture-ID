using KansasWeedId.Core.Data;
using KansasWeedId.Core.Storage;

namespace KansasWeedId.Core.Identification;

// The identification service returns scientific names for any plant on earth. The matcher looks
// each of the top three up in the name table (accepted names and synonyms from ITIS, USDA PLANTS
// and Pl@ntNet's own species list) and in the federal whole-genus entries, and says which of
// three outcomes applies. It never states an identification as certain.

public enum MatchKind
{
    /// <summary>The name was not found on the regulated lists.</summary>
    None,
    /// <summary>A state noxious or county-option weed.</summary>
    Weed,
    /// <summary>A federal quarantine entry listed by species.</summary>
    Federal,
    /// <summary>Covered by a federal whole-genus entry (Cuscuta, Orobanche, Striga, Aeginetia, Alectra).</summary>
    FederalGenus,
    /// <summary>In a regulated genus, but one of the species the federal order leaves out.</summary>
    FederalException,
}

public sealed record CandidateMatch(
    Candidate Candidate,
    MatchKind Kind,
    string? WeedId = null,
    string? FederalEntryId = null,
    /// <summary>True when the link to the regulated entry is not firm (a broader name, a misapplied name, a species standing for a regulated variety, a genus alone).</summary>
    bool Uncertain = false,
    /// <summary>Why the link is uncertain, or why a species in a regulated genus is not covered.</summary>
    string? Note = null)
{
    public bool IsRegulated => Kind is MatchKind.Weed or MatchKind.Federal or MatchKind.FederalGenus;

    /// <summary>On the federal quarantine list only, not the Kansas noxious weed list.</summary>
    public bool IsFederalOnly => Kind is MatchKind.Federal or MatchKind.FederalGenus;
}

public sealed record MatchResult(IdentificationOutcome Outcome, IReadOnlyList<CandidateMatch> Candidates)
{
    /// <summary>The candidate the outcome rests on: the regulated one for the first two outcomes, the service's best guess for the third.</summary>
    public CandidateMatch? Lead => Outcome == IdentificationOutcome.NotListed
        ? Candidates.FirstOrDefault()
        : Candidates.FirstOrDefault(c => c.IsRegulated && c.Candidate.Score >= WeedMatcher.MinimumScore) ?? Candidates.FirstOrDefault(c => c.IsRegulated);

    public string Headline => OutcomeText.Headline(Outcome);
}

public static class OutcomeText
{
    public const string Regulated = "Regulated weed in Kansas";
    public const string Possible = "Possible match, confirm by description";
    public const string NotListed = "Not on the regulated lists";

    public static string Headline(IdentificationOutcome outcome) => outcome switch
    {
        IdentificationOutcome.Regulated => Regulated,
        IdentificationOutcome.Possible => Possible,
        IdentificationOutcome.NotListed => NotListed,
        _ => "",
    };
}

public sealed class WeedMatcher(IReferenceData reference)
{
    /// <summary>How many of the service's candidates are shown and matched.</summary>
    public const int CandidatesShown = 3;

    /// <summary>
    /// The service's confidence at or above which its first choice, when it is a regulated weed
    /// under a firm name, is reported as "Regulated weed in Kansas". Below it the result is only
    /// "Possible match". This threshold is the app's choice, not Pl@ntNet's or KDA's.
    /// </summary>
    public const double StrongScore = 0.5;

    /// <summary>
    /// A regulated name the service gives less than this much confidence does not raise a
    /// "Possible match": the service lists a second and third choice for every photo, however
    /// unlikely, and warning on all of them would make the warning meaningless. The candidate is
    /// still shown, marked as on the list. Also the app's choice.
    /// </summary>
    public const double MinimumScore = 0.05;

    public async Task<MatchResult> MatchAsync(IReadOnlyList<Candidate> candidates)
    {
        // Highest score first; equal scores keep the order the service gave them.
        var top = candidates.Select((c, i) => (c, i)).OrderByDescending(x => x.c.Score).ThenBy(x => x.i).Select(x => x.c).Take(CandidatesShown).ToList();
        var matches = new List<CandidateMatch>();
        foreach (var candidate in top) matches.Add(await MatchOneAsync(candidate).ConfigureAwait(false));

        var first = matches.FirstOrDefault();
        IdentificationOutcome outcome;
        if (first is { IsRegulated: true, Uncertain: false } && first.Candidate.Score >= StrongScore)
            outcome = IdentificationOutcome.Regulated;
        else if (matches.Any(m => m.IsRegulated && m.Candidate.Score >= MinimumScore))
            outcome = IdentificationOutcome.Possible;
        else
            outcome = IdentificationOutcome.NotListed;
        return new MatchResult(outcome, matches);
    }

    private async Task<CandidateMatch> MatchOneAsync(Candidate candidate)
    {
        var canonical = NameKey.Canonical(candidate.ScientificName);
        var words = canonical.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // "Genus a x Genus b" or "Genus a x b": a hybrid formula names two plants, so it is never
        // matched through its first parent.
        var isHybridFormula = words.Length > 3 && Array.IndexOf(words, "x") >= 2;

        // 1. The name itself, then (for a variety or subspecies) the species it belongs to.
        var names = await reference.FindNamesAsync(candidate.ScientificName).ConfigureAwait(false);
        string? viaSpecies = null;
        if (names.Count == 0 && !isHybridFormula && NameKey.Species(candidate.ScientificName) is { } species && species != canonical)
        {
            names = await reference.FindNamesAsync(species).ConfigureAwait(false);
            if (names.Count > 0) viaSpecies = char.ToUpperInvariant(species[0]) + species[1..];
        }

        if (names.Count > 0)
        {
            // A firm link beats an uncertain one; a state or county weed beats a federal entry.
            var name = names.OrderBy(n => n.Uncertain ? 1 : 0).ThenBy(n => n.TargetKind == "weed" ? 0 : 1).First();
            var note = name.Uncertain ? name.Note ?? "The link between this name and the regulated plant is not firm." : null;
            if (viaSpecies is not null && note is null) note = $"Matched through the species {viaSpecies}.";
            return name.TargetKind == "weed"
                ? new CandidateMatch(candidate, MatchKind.Weed, WeedId: name.TargetId, Uncertain: name.Uncertain, Note: note)
                : new CandidateMatch(candidate, MatchKind.Federal, FederalEntryId: name.TargetId, Uncertain: name.Uncertain, Note: note);
        }

        // 2. A federal entry that covers a whole genus, minus the species the order leaves out.
        var genusEntries = await reference.GetFederalGenusEntriesAsync(candidate.ScientificName).ConfigureAwait(false);
        if (genusEntries.Count > 0)
        {
            var entry = genusEntries[0];
            var genusOnly = words.Length < 2 || words[1] is "sp." or "sp" or "spp." or "spp";
            if (genusOnly)
            {
                // Only the genus is known. Where the order leaves species out, the plant may be one of them.
                return new CandidateMatch(candidate, MatchKind.FederalGenus, FederalEntryId: entry.Id, Uncertain: entry.ExcludedSpecies.Count > 0,
                    Note: entry.ExcludedSpecies.Count > 0
                        ? $"Only the genus was identified. The federal quarantine covers {entry.ScientificName} other than {entry.ExcludedSpecies.Count} listed species, and this plant may be one of those."
                        : $"The federal quarantine covers the whole genus {entry.ScientificName}.");
            }
            if (await reference.IsFederalExceptionAsync(candidate.ScientificName).ConfigureAwait(false))
                return new CandidateMatch(candidate, MatchKind.FederalException, FederalEntryId: entry.Id,
                    Note: $"The federal quarantine covers {entry.ScientificName} species other than a listed set, and this species is in that set, so the order does not cover it.");
            return new CandidateMatch(candidate, MatchKind.FederalGenus, FederalEntryId: entry.Id,
                Note: $"The federal quarantine covers the whole genus {entry.ScientificName}" + (entry.ExcludedSpecies.Count > 0 ? ", other than a listed set of species that does not include this one." : "."));
        }

        return new CandidateMatch(candidate, MatchKind.None);
    }
}
