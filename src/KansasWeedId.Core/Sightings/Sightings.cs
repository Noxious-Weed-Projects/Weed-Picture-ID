using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using KansasWeedId.Core.Data;
using KansasWeedId.Core.Identification;
using KansasWeedId.Core.Profiles;
using KansasWeedId.Core.Storage;

namespace KansasWeedId.Core.Sightings;

// Sightings: a plant seen in the field, with photo, GPS point, date, what it was taken to be,
// growth stage and notes. Everything is kept on the device. Nothing is sent anywhere; the only
// way a sighting leaves the device is the CSV export, which the user starts and directs.
//
// Privacy: there is no field for a landowner's name, a parcel number or an address, and the
// screens ask the user not to type them into the notes.

/// <summary>Wording written for the app, not taken from any document.</summary>
public static class SightingText
{
    public const string NotIdentified = "Not identified";

    public const string NotesHint = "Do not enter a landowner's name, a parcel number or an address.";

    public const string OnDeviceOnly = "Sightings are kept on this device only. Nothing is sent anywhere unless you export.";

    public const string ExportNote = "The export contains the GPS point of every sighting. Send it only to people who should have those locations.";

    public const string NotLinked = "Not linked to a regulated list";

    public const string PhotoMatchNote = "From a photo match, which is never certain.";

    public static string Coordinates(double latitude, double longitude, double? accuracyMeters)
    {
        var point = string.Create(CultureInfo.InvariantCulture, $"{latitude:0.00000}, {longitude:0.00000}");
        return accuracyMeters is { } a ? string.Create(CultureInfo.InvariantCulture, $"{point} (within about {Math.Round(a):0} m)") : point;
    }
}

/// <summary>A position from the device.</summary>
public sealed record LocationFix(double Latitude, double Longitude, double? AccuracyMeters);

public enum LocationStatus
{
    Ok,
    /// <summary>The user has not allowed the app to use location.</summary>
    Denied,
    /// <summary>Location is switched off on the device.</summary>
    Off,
    /// <summary>The device has no location hardware the app can use, or gave no position in time.</summary>
    Unavailable,
}

public sealed record LocationResult(LocationStatus Status, LocationFix? Fix)
{
    public string Message => Status switch
    {
        LocationStatus.Ok => "",
        LocationStatus.Denied => "The app is not allowed to use location. Allow it in the device's settings, or type the coordinates.",
        LocationStatus.Off => "Location is switched off on this device. Switch it on, or type the coordinates.",
        _ => "The device did not give a position. Try again in the open, or type the coordinates.",
    };
}

/// <summary>The device's position, behind an interface so the screens can be tested without a device.</summary>
public interface ILocationProvider
{
    /// <summary>True when the app may already read the position without asking the user.</summary>
    Task<bool> IsAllowedAsync();

    /// <summary>Reads the position. Asks the user for permission first only when <paramref name="askPermission"/> is set.</summary>
    Task<LocationResult> GetAsync(bool askPermission, CancellationToken cancellationToken = default);
}

/// <summary>
/// Photos added on a screen and not yet saved with a record. They are listed here so the clean-up
/// of unused photo files leaves them alone until the record is saved or abandoned.
/// </summary>
public sealed class PendingPhotos
{
    private readonly ConcurrentDictionary<string, byte> _names = new(StringComparer.OrdinalIgnoreCase);

    public void Add(string fileName) => _names[fileName] = 0;

    public void Remove(string fileName) => _names.TryRemove(fileName, out _);

    public IReadOnlyCollection<string> Snapshot() => _names.Keys.ToList();
}

/// <summary>What the lists say about the plant a sighting names.</summary>
public sealed record SightingLists(IReadOnlyList<WeedSummary> Weeds, IReadOnlyDictionary<string, FederalEntry> FederalEntries)
{
    public static async Task<SightingLists> LoadAsync(IReferenceData reference)
    {
        var weeds = await reference.GetWeedSummariesAsync().ConfigureAwait(false);
        var federal = await reference.GetFederalAsync().ConfigureAwait(false);
        var entries = federal?.Groups.SelectMany(g => g.Entries).GroupBy(e => e.Id).ToDictionary(g => g.Key, g => g.First()) ?? [];
        return new SightingLists(weeds, entries);
    }

    public WeedSummary? Weed(Sighting sighting) => sighting.WeedId is null ? null : Weeds.FirstOrDefault(w => w.Id == sighting.WeedId);

    public FederalEntry? Federal(Sighting sighting) => sighting.FederalEntryId is not null && FederalEntries.TryGetValue(sighting.FederalEntryId, out var e) ? e : null;

    /// <summary>The name shown for a sighting: what was saved with it, else the list's name, else "Not identified".</summary>
    public string NameOf(Sighting sighting)
    {
        if (!string.IsNullOrWhiteSpace(sighting.Name)) return sighting.Name!;
        if (Weed(sighting) is { } weed) return weed.CommonName;
        if (Federal(sighting) is { } entry) return FederalText.DisplayName(entry);
        return SightingText.NotIdentified;
    }

    public string ScientificNameOf(Sighting sighting) =>
        Weed(sighting)?.ScientificName ?? (Federal(sighting) is { } entry ? FederalText.DisplayName(entry) : "");

    /// <summary>"State noxious weed", "County-option noxious weed (Atchison County)", "Federal quarantine", or that the sighting names no listed plant.</summary>
    public string StatusOf(Sighting sighting)
    {
        if (Weed(sighting) is { } weed)
        {
            return weed.Status switch
            {
                RegulatoryStatus.StateNoxious => "State noxious weed",
                RegulatoryStatus.CountyOption => string.IsNullOrWhiteSpace(weed.County) ? "County-option noxious weed" : $"County-option noxious weed ({weed.County} County)",
                _ => "Federal quarantine",
            };
        }
        if (Federal(sighting) is not null) return "Federal quarantine";
        // A weed or entry id that is no longer in the loaded documents is not passed off as listed.
        if (sighting.WeedId is not null || sighting.FederalEntryId is not null) return "No longer in the loaded lists";
        return string.IsNullOrWhiteSpace(sighting.Name) ? SightingText.NotIdentified : SightingText.NotLinked;
    }
}

public sealed class SightingService(ISightingRepository sightings, IIdentificationRepository identifications, IPhotoStore photos, IClock clock)
{
    public const int MaxPhotos = 5;

    public Task<IReadOnlyList<Sighting>> ListAsync() => sightings.ListAsync();

    public Task<Sighting?> GetAsync(int id) => sightings.GetAsync(id);

    /// <summary>
    /// Saves a sighting. A position must be a real one (both coordinates, in range); photos that
    /// are no longer on the device are left out, and the names of those are returned.
    /// </summary>
    public async Task<IReadOnlyList<string>> SaveAsync(Sighting sighting)
    {
        if (sighting.Latitude is null != sighting.Longitude is null)
            throw new ArgumentException("A GPS point needs both latitude and longitude.", nameof(sighting));
        if (sighting.Latitude is { } latitude && (double.IsNaN(latitude) || latitude is < -90 or > 90))
            throw new ArgumentException("Latitude must be between -90 and 90.", nameof(sighting));
        if (sighting.Longitude is { } longitude && (double.IsNaN(longitude) || longitude is < -180 or > 180))
            throw new ArgumentException("Longitude must be between -180 and 180.", nameof(sighting));
        if (sighting.Latitude is null) sighting.AccuracyMeters = null;
        if (sighting.DateUtc != default && sighting.DateUtc > clock.UtcNow.AddMinutes(5))
            throw new ArgumentException("A sighting cannot be dated in the future.", nameof(sighting));

        var missing = sighting.Photos.Where(p => !photos.Exists(p)).ToList();
        if (missing.Count > 0) sighting.Photos = sighting.Photos.Where(photos.Exists).ToList();
        sighting.Name = string.IsNullOrWhiteSpace(sighting.Name) ? null : sighting.Name.Trim();
        sighting.GrowthStage = string.IsNullOrWhiteSpace(sighting.GrowthStage) ? null : sighting.GrowthStage.Trim();
        sighting.Notes = string.IsNullOrWhiteSpace(sighting.Notes) ? null : sighting.Notes.Trim();
        await sightings.SaveAsync(sighting).ConfigureAwait(false);
        return missing;
    }

    /// <summary>Deletes a sighting and those of its photos that nothing else uses.</summary>
    public async Task DeleteAsync(int id)
    {
        if (await sightings.GetAsync(id).ConfigureAwait(false) is not { } sighting) return;
        await sightings.DeleteAsync(id).ConfigureAwait(false);
        await DeleteUnusedPhotosAsync(sighting.Photos).ConfigureAwait(false);
    }

    /// <summary>Deletes the given photo files unless a sighting or an identification still refers to them.</summary>
    public async Task DeleteUnusedPhotosAsync(IEnumerable<string> candidates)
    {
        var used = (await sightings.ListAsync().ConfigureAwait(false)).SelectMany(s => s.Photos)
            .Concat((await identifications.ListAsync().ConfigureAwait(false)).SelectMany(r => r.Photos))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var photo in candidates.Where(p => !used.Contains(p))) photos.Delete(photo);
    }

    /// <summary>
    /// A new, unsaved sighting filled in from a finished photo identification: its photos, the
    /// service's best name and score, the outcome, and the regulated plant the outcome rests on.
    /// Null when the identification is gone or has no answer.
    /// </summary>
    public async Task<Sighting?> FromIdentificationAsync(int identificationId, IdentificationService service, SightingLists lists)
    {
        if (await identifications.GetAsync(identificationId).ConfigureAwait(false) is not { Status: IdentificationStatus.Done } record) return null;
        var view = await service.ViewAsync(record).ConfigureAwait(false);
        var sighting = new Sighting
        {
            DateUtc = record.CreatedUtc,
            IdentificationId = record.Id,
            // Name, score and outcome all describe the same candidate: the one the outcome rests on.
            IdentifiedScientificName = view.Match?.Lead?.Candidate.ScientificName ?? record.BestScientificName,
            IdentificationScore = view.Match?.Lead?.Candidate.Score ?? record.BestScore,
            Outcome = view.Match?.Outcome ?? record.Outcome,
            Latitude = record.Latitude,
            Longitude = record.Longitude,
            Photos = record.Photos.Where(photos.Exists).Take(MaxPhotos).ToList(),
        };

        // Only a regulated lead links the sighting to a list entry; "not on the lists" keeps the service's name.
        if (view.Match is { Outcome: IdentificationOutcome.Regulated or IdentificationOutcome.Possible, Lead: { } lead })
        {
            if (lead.WeedId is { } weedId && lists.Weeds.Any(w => w.Id == weedId)) sighting.WeedId = weedId;
            else if (lead.FederalEntryId is { } entryId && lists.FederalEntries.ContainsKey(entryId)) sighting.FederalEntryId = entryId;
        }
        sighting.Name = sighting.WeedId is not null || sighting.FederalEntryId is not null
            ? lists.NameOf(sighting)
            : sighting.IdentifiedScientificName;
        return sighting;
    }
}

/// <summary>The CSV export of sightings, and the zip that carries the photos with it.</summary>
public static class SightingExport
{
    public static readonly IReadOnlyList<string> Columns =
    [
        "Date", "Time", "Recorded (UTC)", "Plant", "Scientific name on the list", "List status",
        "Photo identification result", "Identified as", "Confidence (%)",
        "Latitude", "Longitude", "Accuracy (m)", "Growth stage", "Notes", "Site", "Photos", "Record id",
    ];

    public static string FileName(DateTime localNow, string extension) =>
        string.Create(CultureInfo.InvariantCulture, $"kansas-weed-sightings-{localNow:yyyyMMdd-HHmm}.{extension}");

    /// <summary>
    /// One row per sighting, newest first as given. Numbers use a full stop as the decimal mark
    /// whatever the device's language. Text the user typed cannot be read as a formula by a
    /// spreadsheet: a cell starting with =, +, - or @ is given a leading apostrophe.
    /// </summary>
    public static string Csv(IEnumerable<Sighting> sightings, SightingLists lists, IReadOnlyDictionary<int, string> siteNames)
    {
        var inv = CultureInfo.InvariantCulture;
        var text = new StringBuilder();
        text.Append(string.Join(",", Columns.Select(c => Cell(c, false)))).Append("\r\n");
        foreach (var s in sightings)
        {
            var local = s.DateUtc.ToLocalTime();
            var cells = new[]
            {
                Cell(local.ToString("yyyy-MM-dd", inv), false),
                Cell(local.ToString("HH:mm", inv), false),
                Cell(s.DateUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", inv), false),
                Cell(lists.NameOf(s), true),
                Cell(lists.ScientificNameOf(s), true),
                Cell(lists.StatusOf(s), false),
                Cell(OutcomeText.Headline(s.Outcome), false),
                Cell(s.IdentifiedScientificName ?? "", true),
                Cell(s.IdentificationScore is { } score ? IdentificationText.PercentNumber(score).ToString(inv) : "", false),
                Cell(s.Latitude?.ToString("0.000000", inv) ?? "", false),
                Cell(s.Longitude?.ToString("0.000000", inv) ?? "", false),
                Cell(s.AccuracyMeters is { } a ? Math.Round(a).ToString("0", inv) : "", false),
                Cell(s.GrowthStage ?? "", true),
                Cell(s.Notes ?? "", true),
                Cell(s.SiteId is { } siteId && siteNames.TryGetValue(siteId, out var site) ? site : "", true),
                Cell(string.Join("; ", s.Photos), true),
                Cell(s.Uid, false),
            };
            text.Append(string.Join(",", cells)).Append("\r\n");
        }
        return text.ToString();
    }

    /// <summary>The CSV as a file's bytes: UTF-8 with a byte-order mark, so a spreadsheet reads accents correctly.</summary>
    public static byte[] CsvBytes(string csv) => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(csv)];

    private static string Cell(string value, bool userText)
    {
        if (userText && value.Length > 0 && (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')) value = "'" + value;
        return value.IndexOfAny([',', '"', '\r', '\n']) >= 0 || value != value.Trim() ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }

    /// <summary>
    /// Writes a zip holding sightings.csv and a photos folder with every photo the rows name that
    /// is still on the device. It is written straight to <paramref name="target"/>, one photo at a
    /// time, so the size of the export is not limited by memory. Returns how many named photos were missing.
    /// </summary>
    public static async Task<int> ZipAsync(Stream target, string csv, IEnumerable<Sighting> sightings, IPhotoStore photos)
    {
        var missing = 0;
        using (var zip = new ZipArchive(target, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("sightings.csv", CompressionLevel.Optimal);
            await using (var stream = entry.Open()) await stream.WriteAsync(CsvBytes(csv)).ConfigureAwait(false);

            foreach (var name in sightings.SelectMany(s => s.Photos).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!photos.Exists(name))
                {
                    missing++;
                    continue;
                }
                // Photos are already compressed; storing them keeps the export quick on a phone.
                var photo = zip.CreateEntry("photos/" + Path.GetFileName(name), CompressionLevel.NoCompression);
                await using var entryStream = photo.Open();
                await using var source = await photos.OpenAsync(name).ConfigureAwait(false);
                await source.CopyToAsync(entryStream).ConfigureAwait(false);
            }
        }
        return missing;
    }
}
