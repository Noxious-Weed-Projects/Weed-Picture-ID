using System.Globalization;
using KansasWeedId.Core.Data;
using KansasWeedId.Core.Storage;

namespace KansasWeedId.Core.Treatments;

// Rotation: what has been used on one weed at one site, and what that means for the next
// treatment. Herbicide names and group numbers come from the weed's KDA document as printed;
// nothing here adds a herbicide, a group or a rate. The sentences the app writes itself are in
// TreatmentText, so it is always clear which words are the documents' and which are the app's.

/// <summary>Wording written for the app, not taken from any document.</summary>
public static class TreatmentText
{
    public const string SiteNameHint = "A label such as \"North pasture\". Do not enter a landowner's name, a parcel number or an address.";

    public const string NotesHint = "Do not enter a landowner's name, a parcel number or an address.";

    public const string FollowUpIntervalNote = "Choose the date yourself. The documents do not give a follow-up interval; the product label may.";

    public const string GroupNotRecorded = "No mode-of-action group is recorded for this herbicide, so the app cannot check rotation for it. The group number is on the product label.";

    public const string SprayWindowNote = "Pick the date yourself from the timing quoted above and the product label. The app does not work out a date from the guide.";

    public const string PerformanceTitle = "Suspected poor herbicide performance";

    public const string NotADiagnosis = "This is not a diagnosis of herbicide resistance. Poor control also comes from timing, rate and coverage.";

    public const string ContactWeedDirector = "Contact your county weed director about this site before treating again.";

    public const string PerformanceWordingNote = "The notice above is the app's wording. The control-method text below is quoted from the KDA document for this weed. Lines in small type marked \"App note\" are the app's notes about that document.";

    public const string NonChemicalAlwaysAvailable = "The Cultural, Mechanical and Biological tabs of the weed's profile are always available, not only here.";

    public static string Date(DateTime date) => date.ToString("d MMM yyyy", CultureInfo.CurrentCulture);

    public static string GroupList(IEnumerable<int> groups)
    {
        var list = groups.Distinct().Order().Select(g => g.ToString(CultureInfo.InvariantCulture)).ToList();
        return list.Count switch
        {
            0 => "",
            1 => $"Group {list[0]}",
            2 => $"Groups {list[0]} and {list[1]}",
            _ => $"Groups {string.Join(", ", list.Take(list.Count - 1))} and {list[^1]}",
        };
    }

    public static string Result(FollowUpResult result) => result switch
    {
        FollowUpResult.Good => "Good control",
        FollowUpResult.Fair => "Fair control",
        FollowUpResult.Poor => "Poor control",
        _ => "Not checked yet",
    };
}

/// <summary>The documents' sentence about switching modes of action, and which document it is quoted from.</summary>
public sealed record ModeOfActionQuote(string Quote, string Attribution, string SourceLine, bool FromThisWeed);

public enum GroupUse
{
    /// <summary>None of the herbicide's groups has been used on this weed at this site.</summary>
    NotUsed = 0,
    /// <summary>A group was used here before, but not in the most recent treatment.</summary>
    UsedBefore = 1,
    /// <summary>A group is the same as in the most recent treatment.</summary>
    UsedLast = 2,
}

/// <summary>A herbicide from the weed's KDA list, with how its group relates to what was used before.</summary>
public sealed record HerbicideOption(
    string Name, string GroupAsPrinted, IReadOnlyList<int> Groups, string ActiveKey, bool CostShareEligible,
    GroupUse Use, string UseText, string? Note)
{
    public bool IsReuse => Use == GroupUse.UsedLast;
    public bool WasUsedBefore => Use == GroupUse.UsedBefore;
    public bool IsUnused => Use == GroupUse.NotUsed && Groups.Count > 0;
    public bool HasNote => Note is not null;
    public string GroupText => GroupAsPrinted.Length == 0 ? "Group not printed" : $"Group {GroupAsPrinted}";

    public override string ToString() => $"{Name}, {GroupText}. {UseText}";
}

/// <summary>One mode-of-action group and its history on this weed at this site.</summary>
public sealed record GroupHistory(int Group, bool OnWeedList, int Times, DateTime? LastDate, FollowUpResult? LastResult)
{
    public bool Used => Times > 0;
}

public sealed class RotationPlan
{
    public required IReadOnlyList<HerbicideOption> Options { get; init; }
    /// <summary>Every group on the weed's list plus any other group recorded in the log, in number order.</summary>
    public required IReadOnlyList<GroupHistory> Groups { get; init; }
    /// <summary>Groups on the weed's KDA list that have not been used on this weed at this site.</summary>
    public required IReadOnlyList<int> UnusedListedGroups { get; init; }
    public required IReadOnlyList<int> LastGroups { get; init; }
    public DateTime? LastDate { get; init; }
    public required string LastTreatmentLine { get; init; }
    public required string SuggestionLine { get; init; }
    /// <summary>Set when earlier treatments have no group recorded and so could not be counted.</summary>
    public string? UncountedLine { get; init; }
    public ModeOfActionQuote? Advice { get; init; }

    public bool HasHistory => LastDate is not null;
    public bool HasUncounted => UncountedLine is not null;
    public bool HasAdvice => Advice is not null;
}

public static class RotationAdvisor
{
    /// <summary>
    /// Works out the plan for the next treatment of <paramref name="weed"/> from the treatments already
    /// logged for that weed at one site. <paramref name="onDate"/> limits the history to treatments on or
    /// before that date (for an entry dated in the past); <paramref name="excludeTreatmentId"/> leaves out
    /// the treatment being edited.
    /// </summary>
    public static RotationPlan Plan(Weed weed, IReadOnlyList<Treatment> history, IReadOnlyList<Weed> allWeeds, DateTime? onDate = null, int excludeTreatmentId = 0)
    {
        var earlier = history
            .Where(t => t.WeedId == weed.Id && (excludeTreatmentId == 0 || t.Id != excludeTreatmentId) && (onDate is null || t.Date.Date <= onDate.Value.Date))
            .OrderByDescending(t => t.Date).ThenByDescending(t => t.Id)
            .ToList();

        // The most recent treatment is every treatment logged for the latest date (two products
        // applied the same day count together).
        DateTime? lastDate = earlier.Count == 0 ? null : earlier[0].Date.Date;
        var last = earlier.Where(t => t.Date.Date == lastDate).ToList();
        var lastGroups = last.SelectMany(t => t.GroupNumbers).Distinct().Order().ToList();

        var listedGroups = weed.Herbicides.SelectMany(h => h.Groups).Distinct().Order().ToList();
        var usedGroups = earlier.SelectMany(t => t.GroupNumbers).Distinct().ToHashSet();

        var groups = listedGroups.Union(usedGroups).Order().Select(g =>
        {
            var uses = earlier.Where(t => t.GroupNumbers.Contains(g)).ToList();
            return new GroupHistory(g, listedGroups.Contains(g), uses.Count, uses.Count == 0 ? null : uses[0].Date.Date, uses.Count == 0 ? null : uses[0].FollowUpResult);
        }).ToList();

        var unused = listedGroups.Where(g => !usedGroups.Contains(g)).ToList();

        var options = weed.Herbicides.Select(h =>
        {
            var (use, text) = Describe(h.Groups, lastGroups, groups);
            return new HerbicideOption(h.NameAsPrinted, h.GroupAsPrinted, h.Groups, h.ActiveKey, h.CostShareEligible == true, use, text, NoteFor(weed, h));
        }).ToList();

        var uncounted = earlier.Count(t => t.GroupNumbers.Count == 0);
        var uncountedLine = uncounted == 0 ? null
            : uncounted == 1 ? "1 earlier treatment has no group recorded, so it is not counted here."
            : $"{uncounted} earlier treatments have no group recorded, so they are not counted here.";
        var suggestion = Suggestion(weed, listedGroups, unused, earlier.Count > 0);

        return new RotationPlan
        {
            Options = options,
            Groups = groups,
            UnusedListedGroups = unused,
            LastGroups = lastGroups,
            LastDate = lastDate,
            LastTreatmentLine = LastLine(weed, last, lastDate, lastGroups),
            // The caveat travels with the suggestion, so no screen can show one without the other.
            SuggestionLine = uncountedLine is null ? suggestion : $"{suggestion} {uncountedLine}",
            UncountedLine = uncountedLine,
            Advice = AdviceFor(weed, allWeeds),
        };
    }

    /// <summary>
    /// The warning for a choice of groups (a listed herbicide, a tank mix, or one typed by hand):
    /// null when none of the groups has been used on this weed at this site.
    /// </summary>
    public static string? Check(IReadOnlyList<int> chosenGroups, RotationPlan plan)
    {
        if (chosenGroups.Count == 0) return null;
        var (use, text) = Describe(chosenGroups, plan.LastGroups, plan.Groups);
        return use == GroupUse.NotUsed ? null : text;
    }

    public static GroupUse UseOf(IReadOnlyList<int> chosenGroups, RotationPlan plan) => Describe(chosenGroups, plan.LastGroups, plan.Groups).Use;

    private static (GroupUse Use, string Text) Describe(IReadOnlyList<int> groups, IReadOnlyList<int> lastGroups, IReadOnlyList<GroupHistory> history)
    {
        if (groups.Count == 0) return (GroupUse.NotUsed, "The document prints no group number for this herbicide, so rotation cannot be checked.");

        var same = groups.Where(lastGroups.Contains).Distinct().Order().ToList();
        var before = groups.Where(g => !lastGroups.Contains(g) && history.Any(h => h.Group == g && h.Used)).Distinct().Order().ToList();
        var parts = new List<string>();
        if (same.Count > 0)
        {
            var date = history.First(h => h.Group == same[0]).LastDate;
            parts.Add($"Same group as your last treatment here ({TreatmentText.GroupList(same)}{(date is { } d ? ", " + TreatmentText.Date(d) : "")}).");
        }
        foreach (var g in before)
        {
            var h = history.First(x => x.Group == g);
            parts.Add($"Group {g} was used here before ({h.Times} {(h.Times == 1 ? "time" : "times")}, last on {TreatmentText.Date(h.LastDate!.Value)}).");
        }
        if (parts.Count == 0)
            return (GroupUse.NotUsed, $"{TreatmentText.GroupList(groups)} {(groups.Distinct().Count() == 1 ? "has" : "have")} not been used here on this weed.");

        var fresh = groups.Where(g => !same.Contains(g) && !before.Contains(g)).Distinct().Order().ToList();
        if (fresh.Count > 0) parts.Add($"{TreatmentText.GroupList(fresh)} {(fresh.Count == 1 ? "has" : "have")} not been used here.");
        return (same.Count > 0 ? GroupUse.UsedLast : GroupUse.UsedBefore, string.Join(" ", parts));
    }

    private static string LastLine(Weed weed, IReadOnlyList<Treatment> last, DateTime? lastDate, IReadOnlyList<int> lastGroups)
    {
        if (lastDate is null) return $"No treatment of {weed.CommonName} is logged for this site yet.";
        var names = string.Join(" and ", last.Select(t => t.HerbicideName).Distinct());
        var groups = lastGroups.Count == 0 ? "no group recorded" : TreatmentText.GroupList(lastGroups);
        static string Lower(FollowUpResult r) => TreatmentText.Result(r).ToLower(CultureInfo.CurrentCulture);
        // Several treatments on the day with different results are listed one by one, never merged into one result.
        var followUp = last.Select(t => t.FollowUpResult).Distinct().Count() == 1
            ? Lower(last[0].FollowUpResult)
            : string.Join("; ", last.Select(t => $"{t.HerbicideName}: {Lower(t.FollowUpResult)}"));
        return $"Last treatment here: {names} ({groups}) on {TreatmentText.Date(lastDate.Value)}. Follow-up: {followUp}.";
    }

    private static string Suggestion(Weed weed, IReadOnlyList<int> listed, IReadOnlyList<int> unused, bool anyHistory)
    {
        if (listed.Count == 0) return "This weed's KDA document prints no mode-of-action groups.";
        if (listed.Count == 1)
            return $"This weed's KDA list has one mode-of-action group (Group {listed[0]}), so it offers no other group to rotate to.";
        if (!anyHistory) return $"This weed's KDA list has {TreatmentText.GroupList(listed)}.";
        return unused.Count == 0
            ? $"Every group on this weed's KDA list ({TreatmentText.GroupList(listed)}) has been used here."
            : $"On this weed's KDA list and not yet used here: {TreatmentText.GroupList(unused)}.";
    }

    /// <summary>A note recorded against the document that names this herbicide (for example a group that looks misprinted).</summary>
    public static string? NoteFor(Weed weed, Herbicide herbicide)
    {
        var notes = weed.SourceNotes.Where(n => n.Note.Contains(herbicide.NameAsPrinted, StringComparison.OrdinalIgnoreCase) && n.Note.Contains("group", StringComparison.OrdinalIgnoreCase)).Select(n => n.Note).ToList();
        return notes.Count == 0 ? null : string.Join("\n\n", notes);
    }

    /// <summary>The group notes for the listed herbicides with these keys (those of a treatment), or null when there are none.</summary>
    public static string? NotesFor(Weed weed, IEnumerable<string> activeKeys)
    {
        var keys = activeKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var notes = weed.Herbicides.Where(h => keys.Contains(h.ActiveKey)).Select(h => NoteFor(weed, h)).Where(n => n is not null).Distinct().ToList();
        return notes.Count == 0 ? null : string.Join("\n\n", notes);
    }

    /// <summary>
    /// The sentence recommending switching modes of action: this weed's own when its document has one,
    /// otherwise the sentence from another KDA document, said to be from that document.
    /// </summary>
    public static ModeOfActionQuote? AdviceFor(Weed weed, IReadOnlyList<Weed> allWeeds)
    {
        if (!string.IsNullOrWhiteSpace(weed.ModeOfActionAdvice))
            return new ModeOfActionQuote(weed.ModeOfActionAdvice!, $"From the KDA document for {weed.CommonName}.", SourceCitation.For(weed), true);
        var other = allWeeds.FirstOrDefault(w => !string.IsNullOrWhiteSpace(w.ModeOfActionAdvice));
        return other is null ? null : new ModeOfActionQuote(
            other.ModeOfActionAdvice!,
            $"This sentence is from the KDA document for {other.CommonName}. The document for {weed.CommonName} does not include it.",
            SourceCitation.For(other), false);
    }
}

/// <summary>Whether the follow-up results for one weed at one site call for the "suspected poor herbicide performance" plan.</summary>
public sealed record PerformanceFinding(bool Triggered, string? Reason, IReadOnlyList<int> PoorGroups, bool EveryListedGroupTried, string? GroupCaveat = null)
{
    public bool HasGroupCaveat => GroupCaveat is not null;
}

public static class PerformanceReview
{
    /// <summary>
    /// The plan is shown when two or more treatments with different mode-of-action groups had
    /// poor control at follow-up, or when every group on the weed's KDA list has been tried and at
    /// least one follow-up recorded poor control. One poor tank mix is one failed treatment, not
    /// two. It never says why control was poor.
    /// </summary>
    public static PerformanceFinding Evaluate(Weed weed, IReadOnlyList<Treatment> history)
    {
        var own = history.Where(t => t.WeedId == weed.Id).ToList();
        var poor = own.Where(t => t.FollowUpResult == FollowUpResult.Poor).ToList();
        var poorGroups = poor.SelectMany(t => t.GroupNumbers).Distinct().Order().ToList();
        var listed = weed.Herbicides.SelectMany(h => h.Groups).Distinct().ToList();
        var tried = own.SelectMany(t => t.GroupNumbers).Distinct().ToHashSet();
        var everyTried = listed.Count > 0 && listed.All(tried.Contains);

        // A printed group that the document's notes say may be a misprint is still used as printed, with the note shown.
        var caveat = RotationAdvisor.NotesFor(weed, poor.SelectMany(t => t.ActiveKeyList));

        var poorSets = poor.Where(t => t.GroupNumbers.Count > 0).Select(t => string.Join(",", t.GroupNumbers.Order())).Distinct().Count();
        if (poorGroups.Count >= 2 && poorSets >= 2)
            return new PerformanceFinding(true, $"Follow-up checks at this site recorded poor control of {weed.CommonName} after treatments with {poorGroups.Count} different mode-of-action groups ({TreatmentText.GroupList(poorGroups)}).", poorGroups, everyTried, caveat);

        if (everyTried && poor.Count > 0)
        {
            var groups = listed.Count == 1
                ? $"The only group on this weed's KDA list (Group {listed[0]}) has been used here"
                : $"Every group on this weed's KDA list ({TreatmentText.GroupList(listed)}) has been tried here";
            return new PerformanceFinding(true, $"{groups}, and {(poor.Count == 1 ? "a follow-up check" : $"{poor.Count} follow-up checks")} recorded poor control of {weed.CommonName}.", poorGroups, true, caveat);
        }

        return new PerformanceFinding(false, null, poorGroups, everyTried);
    }
}
