using System.Text.RegularExpressions;
using SQLite;

namespace KansasWeedId.Core.Storage;

// What the user records on the device. Version 1 keeps everything local and has one user.
//
// Privacy: there is deliberately no field for a landowner name, parcel number or address, and the
// app's wording asks the user not to type them into the free-text fields (a site is a label such
// as "North pasture"). Coordinates are kept because the owner wants a GPS point per sighting.
//
// Every record carries a Uid (stable across devices), UpdatedUtc and a nullable OwnerId so that a
// later version can add accounts and sync without re-keying existing data. The integer Id is the
// local key. Rule for future versions: columns added after schema version 1 must be nullable or
// have a default, and go in through a numbered migration in AppDatabase.

/// <summary>SQLite hands dates back without a kind; fields named ...Utc are always UTC.</summary>
internal static class UtcTime
{
    public static DateTime Of(DateTime value) =>
        value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    public static DateTime? Of(DateTime? value) => value is null ? null : Of(value.Value);
}

/// <summary>Fields every user record has.</summary>
public abstract class UserRecord
{
    private DateTime _createdUtc;
    private DateTime _updatedUtc;

    [PrimaryKey, AutoIncrement] public int Id { get; set; }
    /// <summary>Stable identifier assigned on first save; unlike Id it would survive a move to another device.</summary>
    [Indexed] public string Uid { get; set; } = "";
    public DateTime CreatedUtc { get => _createdUtc; set => _createdUtc = UtcTime.Of(value); }
    public DateTime UpdatedUtc { get => _updatedUtc; set => _updatedUtc = UtcTime.Of(value); }
    /// <summary>Unused in version 1 (single local user); reserved for an account id.</summary>
    public string? OwnerId { get; set; }
}

public enum FollowUpResult
{
    NotChecked = 0,
    Good = 1,
    Fair = 2,
    Poor = 3,
}

/// <summary>A place where weeds are treated: a label chosen by the user, with an optional position.</summary>
[Table("Site")]
public sealed class Site : UserRecord
{
    /// <summary>A label for the place, such as "North pasture". Not an owner name, parcel number or address.</summary>
    [NotNull] public string Name { get; set; } = "";
    public string? Notes { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
}

/// <summary>One herbicide treatment at a site, with the result seen at the follow-up check.</summary>
[Table("Treatment")]
public sealed class Treatment : UserRecord
{
    [Indexed] public int SiteId { get; set; }
    /// <summary>Local calendar date of the treatment (time of day is not used).</summary>
    public DateTime Date { get; set; }
    [Indexed, NotNull] public string WeedId { get; set; } = "";
    /// <summary>The weed's common name when the treatment was saved, so the log still reads correctly if the weed list changes.</summary>
    public string? WeedName { get; set; }
    /// <summary>
    /// Herbicide name(s) as the weed's control document prints them, or as the user typed them.
    /// A tank mix or pre-mix lists each herbicide, separated by " + ".
    /// </summary>
    [NotNull] public string HerbicideName { get; set; } = "";
    /// <summary>Product (trade) name, if the user wants to record it. Never used for rotation logic.</summary>
    public string? ProductName { get; set; }
    /// <summary>Keys of the active ingredients used, separated by ';' (a key such as "2,4-d" contains a comma); empty for a product typed by hand.</summary>
    public string ActiveKeys { get; set; } = "";
    /// <summary>Mode-of-action group numbers used, comma separated ("4" or "2,4"). A mix counts as each of its groups.</summary>
    public string Groups { get; set; } = "";
    public string? GrowthStage { get; set; }
    public string? Notes { get; set; }
    /// <summary>Local calendar dates.</summary>
    public DateTime? FollowUpDue { get; set; }
    public DateTime? FollowUpDate { get; set; }
    public FollowUpResult FollowUpResult { get; set; }
    public string? FollowUpNotes { get; set; }

    [Ignore]
    public IReadOnlyList<int> GroupNumbers => ParseGroups(Groups);

    [Ignore]
    public IReadOnlyList<string> ActiveKeyList =>
        ActiveKeys.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static string FormatActiveKeys(IEnumerable<string> keys) =>
        string.Join(";", keys.Select(k => k.Trim().ToLowerInvariant()).Where(k => k.Length > 0).Distinct());

    /// <summary>
    /// Reads group numbers from text such as "4", "2,4", "14, 15" or "2 &amp; 4". Throws when the
    /// text contains anything that is not a group number, so a group is never silently dropped.
    /// </summary>
    public static IReadOnlyList<int> ParseGroups(string? text)
    {
        var result = new List<int>();
        foreach (var token in Regex.Split(text ?? "", @"[\s,;/&+]+").Where(t => t.Length > 0))
        {
            if (!int.TryParse(token, out var group) || group < 0)
                throw new FormatException($"\"{token}\" is not a mode-of-action group number.");
            if (!result.Contains(group)) result.Add(group);
        }
        return result;
    }

    public static string FormatGroups(IEnumerable<int> groups) => string.Join(",", groups.Distinct().Order());
}

/// <summary>What the app concluded about an identification result.</summary>
public enum IdentificationOutcome
{
    None = 0,
    /// <summary>"Regulated weed in Kansas"</summary>
    Regulated = 1,
    /// <summary>"Possible match, confirm by description"</summary>
    Possible = 2,
    /// <summary>"Not on the regulated lists"</summary>
    NotListed = 3,
}

public enum IdentificationStatus
{
    /// <summary>Photos saved, waiting for a connection.</summary>
    Waiting = 0,
    Failed = 1,
    Done = 2,
}

/// <summary>
/// One request to the identification service and its answer. Photos taken with no signal wait
/// here (Status = Waiting) until they can be sent.
/// </summary>
[Table("Identification")]
public sealed class IdentificationRecord : UserRecord
{
    private DateTime? _completedUtc;

    public IdentificationStatus Status { get; set; }
    /// <summary>Photo file names in the app's photo folder, as a JSON array.</summary>
    public string PhotosJson { get; set; } = "[]";
    /// <summary>Organ hint for each photo (leaf, flower, fruit, bark, auto), same order, as a JSON array.</summary>
    public string OrgansJson { get; set; } = "[]";
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    /// <summary>Name of the service that answered (for example "plantnet").</summary>
    public string? Provider { get; set; }
    public string? Project { get; set; }
    public DateTime? CompletedUtc { get => _completedUtc; set => _completedUtc = UtcTime.Of(value); }
    /// <summary>The candidates the service returned (scientific name, score, common names), as JSON.</summary>
    public string? ResultsJson { get; set; }
    public string? BestScientificName { get; set; }
    public double? BestScore { get; set; }
    public IdentificationOutcome Outcome { get; set; }
    public string? MatchedWeedId { get; set; }
    public string? MatchedFederalEntryId { get; set; }
    public string? LastError { get; set; }
    public int Attempts { get; set; }

    [Ignore]
    public IReadOnlyList<string> Photos
    {
        get => StringList.Read(PhotosJson);
        set => PhotosJson = StringList.Write(value);
    }

    [Ignore]
    public IReadOnlyList<string> Organs
    {
        get => StringList.Read(OrgansJson);
        set => OrgansJson = StringList.Write(value);
    }
}

/// <summary>A plant seen in the field: photo, position, date, what it was taken to be.</summary>
[Table("Sighting")]
public sealed class Sighting : UserRecord
{
    private DateTime _dateUtc;

    public DateTime DateUtc { get => _dateUtc; set => _dateUtc = UtcTime.Of(value); }
    /// <summary>Weed id when the sighting is one of the state or county weeds.</summary>
    [Indexed] public string? WeedId { get; set; }
    /// <summary>Federal entry id when the sighting is a federal quarantine species.</summary>
    public string? FederalEntryId { get; set; }
    /// <summary>The name shown to the user when the sighting was saved (also used for plants not on the lists).</summary>
    public string? Name { get; set; }
    /// <summary>Scientific name the identification service gave, when the sighting came from a photo.</summary>
    public string? IdentifiedScientificName { get; set; }
    public double? IdentificationScore { get; set; }
    public IdentificationOutcome Outcome { get; set; }
    public int? IdentificationId { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public double? AccuracyMeters { get; set; }
    public string? GrowthStage { get; set; }
    public string? Notes { get; set; }
    /// <summary>Photo file names in the app's photo folder, as a JSON array.</summary>
    public string PhotosJson { get; set; } = "[]";
    public int? SiteId { get; set; }

    [Ignore]
    public IReadOnlyList<string> Photos
    {
        get => StringList.Read(PhotosJson);
        set => PhotosJson = StringList.Write(value);
    }
}

public enum ReminderKind
{
    FollowUpCheck = 0,
    SprayWindow = 1,
}

/// <summary>
/// A local notification the app has scheduled. Its Id is also the operating system's notification
/// id. Title and Body are shown on the lock screen, so they name the weed and the task only.
/// </summary>
[Table("Reminder")]
public sealed class Reminder : UserRecord
{
    public ReminderKind Kind { get; set; }
    /// <summary>Local date and time the notification fires.</summary>
    public DateTime DueLocal { get; set; }
    [NotNull] public string Title { get; set; } = "";
    public string? Body { get; set; }
    [Indexed] public int? TreatmentId { get; set; }
    public string? WeedId { get; set; }
    [Indexed] public int? SiteId { get; set; }
    public bool Done { get; set; }
    /// <summary>When the notification was posted (or the reminder was first shown as due in the app); null until then.</summary>
    public DateTime? NotifiedUtc { get => _notifiedUtc; set => _notifiedUtc = UtcTime.Of(value); }
    private DateTime? _notifiedUtc;
}

internal static class StringList
{
    public static IReadOnlyList<string> Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (System.Text.Json.JsonException) { return []; }
    }

    public static string Write(IEnumerable<string>? values) => System.Text.Json.JsonSerializer.Serialize(values?.ToList() ?? []);
}
