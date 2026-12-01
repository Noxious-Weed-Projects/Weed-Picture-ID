using System.Globalization;
using System.Text.Json;
using KansasWeedId.Core.Data;

namespace KansasWeedId.Core.Storage;

// Every screen and service talks to these interfaces, never to SQLite directly, so a later
// version can put a server, sign-in or sync behind them without touching the rest of the app.
// The SQLite implementations prepare themselves: a caller never has to create tables or wait
// for the first-run load before using one.

public sealed record WeedSummary(string Id, string CommonName, string ScientificName, RegulatoryStatus Status, string? County, string? RevisionDate, string? RevisionDateAsPrinted);

public sealed record ReferenceInfo(
    string GeneratedUtc,
    int WeedCount,
    int FederalEntryCount,
    int TimingRowCount,
    IReadOnlyList<string> TaxonomyCitations,
    IReadOnlyList<SourceDocument> Sources,
    TimingSource? TimingSource);

/// <summary>Read-only access to everything that came from the source documents.</summary>
public interface IReferenceData
{
    Task<IReadOnlyList<WeedSummary>> GetWeedSummariesAsync();
    Task<IReadOnlyList<Weed>> GetWeedsAsync();
    Task<Weed?> GetWeedAsync(string id);

    /// <summary>The federal quarantine order with its three lists, or null when it was not imported.</summary>
    Task<FederalQuarantine?> GetFederalAsync();
    Task<FederalEntry?> GetFederalEntryAsync(string id);
    /// <summary>Whole-genus federal entries for a genus name (any case), such as Cuscuta or Striga.</summary>
    Task<IReadOnlyList<FederalEntry>> GetFederalGenusEntriesAsync(string genus);
    /// <summary>True when the order lists this species as an exception to a regulated genus.</summary>
    Task<bool> IsFederalExceptionAsync(string scientificName);

    /// <summary>K-State timing rows for a weed, in the guide's order. Empty when the guide has none.</summary>
    Task<IReadOnlyList<TimingEntry>> GetTimingAsync(string weedId);

    /// <summary>Entries in the name table for a scientific name without author (any case).</summary>
    Task<IReadOnlyList<TaxonName>> FindNamesAsync(string scientificName);

    Task<ReferenceInfo> GetInfoAsync();
}

/// <summary>The line every screen shows to say where its text came from.</summary>
public static class SourceCitation
{
    /// <summary>"Source: KDA Official Control Methods, revised May 20, 2020".</summary>
    public static string For(string sourceTitle, string? revisionDate, string? revisionDateAsPrinted)
    {
        var date = FormatDate(revisionDate);
        if (date is null) return $"Source: {sourceTitle}";
        // A document that prints a date without the word "Revised" is cited as dated, not revised.
        var verb = revisionDateAsPrinted is null || revisionDateAsPrinted.StartsWith("Revised", StringComparison.OrdinalIgnoreCase) ? "revised" : "dated";
        return $"Source: {sourceTitle}, {verb} {date}";
    }

    public static string For(Weed weed) => For(weed.SourceTitle, weed.RevisionDate, weed.RevisionDateAsPrinted);

    /// <summary>Formats the importer's "yyyy-MM-dd" or "yyyy-MM" in the precision the document gives.</summary>
    public static string? FormatDate(string? isoDate)
    {
        if (DateTime.TryParseExact(isoDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return day.ToString("MMMM d, yyyy", CultureInfo.GetCultureInfo("en-US"));
        if (DateTime.TryParseExact(isoDate, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var month))
            return month.ToString("MMMM yyyy", CultureInfo.GetCultureInfo("en-US"));
        return null;
    }
}

/// <summary>Thrown when a save refers to a record that is no longer there (for example it was deleted on another screen).</summary>
public sealed class RecordNotFoundException(string what) : Exception($"{what} no longer exists, so the change could not be saved.");

public interface ISiteRepository
{
    Task<IReadOnlyList<Site>> ListAsync();
    Task<Site?> GetAsync(int id);
    Task<Site> SaveAsync(Site site);
    /// <summary>
    /// Deletes the site with its treatments and their reminders; sightings keep their data and
    /// lose the link. Returns the ids of the reminders removed so their notifications can be cancelled.
    /// </summary>
    Task<IReadOnlyList<int>> DeleteAsync(int id);
}

public interface ITreatmentRepository
{
    Task<IReadOnlyList<Treatment>> ListForSiteAsync(int siteId);
    Task<IReadOnlyList<Treatment>> ListForSiteAndWeedAsync(int siteId, string weedId);
    Task<IReadOnlyList<Treatment>> ListAwaitingFollowUpAsync();
    Task<Treatment?> GetAsync(int id);
    Task<Treatment> SaveAsync(Treatment treatment);
    /// <summary>Deletes the treatment and its reminders; returns the ids of the reminders removed.</summary>
    Task<IReadOnlyList<int>> DeleteAsync(int id);
}

public interface ISightingRepository
{
    Task<IReadOnlyList<Sighting>> ListAsync();
    Task<Sighting?> GetAsync(int id);
    Task<Sighting> SaveAsync(Sighting sighting);
    Task DeleteAsync(int id);
}

public interface IReminderRepository
{
    Task<IReadOnlyList<Reminder>> ListOpenAsync();
    Task<IReadOnlyList<Reminder>> ListForTreatmentAsync(int treatmentId);
    Task<IReadOnlyList<Reminder>> ListForSiteAsync(int siteId);
    Task<Reminder?> GetAsync(int id);
    Task<Reminder> SaveAsync(Reminder reminder);
    Task DeleteAsync(int id);
}

public interface IIdentificationRepository
{
    /// <summary>Newest first.</summary>
    Task<IReadOnlyList<IdentificationRecord>> ListAsync();
    /// <summary>Requests still waiting to be sent, oldest first.</summary>
    Task<IReadOnlyList<IdentificationRecord>> ListWaitingAsync();
    Task<IdentificationRecord?> GetAsync(int id);
    Task<IdentificationRecord> SaveAsync(IdentificationRecord record);
    Task DeleteAsync(int id);
}

public interface IClock
{
    DateTime UtcNow { get; }
    DateTime Today { get; }
}

public sealed class SystemClock : IClock
{
    public DateTime UtcNow => DateTime.UtcNow;
    public DateTime Today => DateTime.Today;
}

// ---------------- SQLite implementations ----------------

public sealed class SqliteReferenceData(AppDatabase database, ReferenceDataLoader loader) : IReferenceData
{
    private static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, WeedDataJson.Compact)!;

    /// <summary>Every query waits for the first-run load, so nothing reads the tables before they are filled.</summary>
    private Task Ready() => loader.EnsureLoadedAsync();

    public async Task<IReadOnlyList<WeedSummary>> GetWeedSummariesAsync()
    {
        await Ready().ConfigureAwait(false);
        var rows = await database.Connection.Table<WeedRow>().OrderBy(r => r.Position).ToListAsync().ConfigureAwait(false);
        return rows.Select(r => new WeedSummary(r.Id, r.CommonName, r.ScientificName, Enum.Parse<RegulatoryStatus>(r.Status), r.County, r.RevisionDate, r.RevisionDateAsPrinted)).ToList();
    }

    public async Task<IReadOnlyList<Weed>> GetWeedsAsync()
    {
        await Ready().ConfigureAwait(false);
        var rows = await database.Connection.Table<WeedRow>().OrderBy(r => r.Position).ToListAsync().ConfigureAwait(false);
        return rows.Select(r => Read<Weed>(r.Json)).ToList();
    }

    public async Task<Weed?> GetWeedAsync(string id)
    {
        await Ready().ConfigureAwait(false);
        var row = await database.Connection.FindAsync<WeedRow>(id).ConfigureAwait(false);
        return row is null ? null : Read<Weed>(row.Json);
    }

    public async Task<FederalQuarantine?> GetFederalAsync()
    {
        await Ready().ConfigureAwait(false);
        var json = await database.GetFederalJsonAsync().ConfigureAwait(false);
        return json is null ? null : Read<FederalQuarantine>(json);
    }

    public async Task<FederalEntry?> GetFederalEntryAsync(string id)
    {
        await Ready().ConfigureAwait(false);
        var row = await database.Connection.FindAsync<FederalEntryRow>(id).ConfigureAwait(false);
        return row is null ? null : Read<FederalEntry>(row.Json);
    }

    public async Task<IReadOnlyList<FederalEntry>> GetFederalGenusEntriesAsync(string genus)
    {
        await Ready().ConfigureAwait(false);
        var key = NameKey.Genus(genus);
        var rows = await database.Connection.Table<FederalEntryRow>().Where(r => r.Genus == key && r.Rank == "genus").ToListAsync().ConfigureAwait(false);
        return rows.OrderBy(r => r.Position).Select(r => Read<FederalEntry>(r.Json)).ToList();
    }

    public async Task<bool> IsFederalExceptionAsync(string scientificName)
    {
        await Ready().ConfigureAwait(false);
        // An excepted species is excepted at any rank below it too.
        var keys = new[] { NameKey.Canonical(scientificName), NameKey.Species(scientificName) }.Where(k => k is not null).Distinct().ToList();
        foreach (var key in keys)
        {
            if (await database.Connection.Table<FederalExclusionRow>().Where(r => r.CanonicalName == key).CountAsync().ConfigureAwait(false) > 0) return true;
        }
        return false;
    }

    public async Task<IReadOnlyList<TimingEntry>> GetTimingAsync(string weedId)
    {
        await Ready().ConfigureAwait(false);
        var links = await database.Connection.Table<TimingWeedRow>().Where(r => r.WeedId == weedId).ToListAsync().ConfigureAwait(false);
        if (links.Count == 0) return [];
        var positions = links.Select(l => l.Position).ToHashSet();
        var rows = await database.Connection.Table<TimingRow>().OrderBy(r => r.Position).ToListAsync().ConfigureAwait(false);
        return rows.Where(r => positions.Contains(r.Position)).Select(r => Read<TimingEntry>(r.Json)).ToList();
    }

    public async Task<IReadOnlyList<TaxonName>> FindNamesAsync(string scientificName)
    {
        await Ready().ConfigureAwait(false);
        var key = NameKey.Canonical(scientificName);
        var rows = await database.Connection.Table<TaxonNameRow>().Where(r => r.CanonicalName == key).ToListAsync().ConfigureAwait(false);
        return rows.Select(r => Read<TaxonName>(r.Json)).ToList();
    }

    public async Task<ReferenceInfo> GetInfoAsync()
    {
        var load = await loader.EnsureLoadedAsync().ConfigureAwait(false);
        var citations = await database.GetCitationsJsonAsync().ConfigureAwait(false);
        var sources = await database.GetSourcesJsonAsync().ConfigureAwait(false);
        var timing = await database.GetTimingSourceJsonAsync().ConfigureAwait(false);
        return new ReferenceInfo(
            load.GeneratedUtc, load.Weeds, load.FederalEntries, load.TimingRows,
            citations is null ? [] : Read<List<string>>(citations),
            sources is null ? [] : Read<List<SourceDocument>>(sources),
            timing is null ? null : Read<TimingSource>(timing));
    }
}

/// <summary>Insert-or-update shared by the user-record repositories.</summary>
internal static class UserRecords
{
    public static async Task SaveAsync<T>(AppDatabase database, IClock clock, T record, string what) where T : UserRecord, new()
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        var now = clock.UtcNow;
        record.UpdatedUtc = now;
        if (record.Id == 0)
        {
            if (record.Uid.Length == 0) record.Uid = Guid.NewGuid().ToString("N");
            if (record.CreatedUtc == default) record.CreatedUtc = now;
            await database.Connection.InsertAsync(record).ConfigureAwait(false);
            return;
        }
        // An update that changes nothing means the record was deleted meanwhile; say so instead of
        // returning as if the edit had been kept.
        if (await database.Connection.UpdateAsync(record).ConfigureAwait(false) == 0) throw new RecordNotFoundException(what);
    }
}

public sealed class SqliteSiteRepository(AppDatabase database, IClock clock) : ISiteRepository
{
    public async Task<IReadOnlyList<Site>> ListAsync()
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        return (await database.Connection.Table<Site>().ToListAsync().ConfigureAwait(false)).OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public async Task<Site?> GetAsync(int id)
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        return await database.Connection.FindAsync<Site>(id).ConfigureAwait(false);
    }

    public async Task<Site> SaveAsync(Site site)
    {
        site.Name = site.Name.Trim();
        if (site.Name.Length == 0) throw new ArgumentException("A site needs a name.", nameof(site));
        await UserRecords.SaveAsync(database, clock, site, "This site").ConfigureAwait(false);
        return site;
    }

    public async Task<IReadOnlyList<int>> DeleteAsync(int id)
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        var removed = new List<int>();
        await database.Connection.RunInTransactionAsync(db =>
        {
            var treatmentIds = db.Table<Treatment>().Where(t => t.SiteId == id).ToList().Select(t => t.Id).ToHashSet();
            foreach (var reminder in db.Table<Reminder>().ToList().Where(r => r.SiteId == id || (r.TreatmentId is { } t && treatmentIds.Contains(t))))
            {
                removed.Add(reminder.Id);
                db.Delete<Reminder>(reminder.Id);
            }
            foreach (var treatmentId in treatmentIds) db.Delete<Treatment>(treatmentId);
            db.Execute("UPDATE Sighting SET SiteId = NULL WHERE SiteId = ?", id);
            db.Delete<Site>(id);
        }).ConfigureAwait(false);
        return removed;
    }
}

public sealed class SqliteTreatmentRepository(AppDatabase database, IClock clock) : ITreatmentRepository
{
    private static IReadOnlyList<Treatment> Newest(IEnumerable<Treatment> rows) =>
        rows.OrderByDescending(t => t.Date).ThenByDescending(t => t.Id).ToList();

    public async Task<IReadOnlyList<Treatment>> ListForSiteAsync(int siteId)
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        return Newest(await database.Connection.Table<Treatment>().Where(t => t.SiteId == siteId).ToListAsync().ConfigureAwait(false));
    }

    public async Task<IReadOnlyList<Treatment>> ListForSiteAndWeedAsync(int siteId, string weedId)
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        return Newest(await database.Connection.Table<Treatment>().Where(t => t.SiteId == siteId && t.WeedId == weedId).ToListAsync().ConfigureAwait(false));
    }

    public async Task<IReadOnlyList<Treatment>> ListAwaitingFollowUpAsync()
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        var rows = await database.Connection.Table<Treatment>().Where(t => t.FollowUpResult == FollowUpResult.NotChecked).ToListAsync().ConfigureAwait(false);
        return rows.OrderBy(t => t.FollowUpDue ?? DateTime.MaxValue).ThenBy(t => t.Date).ToList();
    }

    public async Task<Treatment?> GetAsync(int id)
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        return await database.Connection.FindAsync<Treatment>(id).ConfigureAwait(false);
    }

    public async Task<Treatment> SaveAsync(Treatment treatment)
    {
        if (string.IsNullOrWhiteSpace(treatment.WeedId)) throw new ArgumentException("A treatment names the weed treated.", nameof(treatment));
        if (string.IsNullOrWhiteSpace(treatment.HerbicideName)) throw new ArgumentException("A treatment names the herbicide used.", nameof(treatment));
        if (treatment.Date == default) throw new ArgumentException("A treatment needs its date.", nameof(treatment));
        await database.EnsureTablesAsync().ConfigureAwait(false);
        if (treatment.SiteId == 0 || await database.Connection.FindAsync<Site>(treatment.SiteId).ConfigureAwait(false) is null)
            throw new RecordNotFoundException("The site for this treatment");

        // Calendar dates: the date the user picked, whatever time or kind came with it.
        treatment.Date = CalendarDate(treatment.Date);
        treatment.FollowUpDue = treatment.FollowUpDue is { } due ? CalendarDate(due) : null;
        treatment.FollowUpDate = treatment.FollowUpDate is { } done ? CalendarDate(done) : null;
        treatment.HerbicideName = treatment.HerbicideName.Trim();
        treatment.Groups = Treatment.FormatGroups(Treatment.ParseGroups(treatment.Groups)); // throws on anything that is not a group number
        treatment.ActiveKeys = Treatment.FormatActiveKeys(treatment.ActiveKeyList);
        await UserRecords.SaveAsync(database, clock, treatment, "This treatment").ConfigureAwait(false);
        return treatment;
    }

    private static DateTime CalendarDate(DateTime value) =>
        DateTime.SpecifyKind((value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value).Date, DateTimeKind.Unspecified);

    public async Task<IReadOnlyList<int>> DeleteAsync(int id)
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        var removed = new List<int>();
        await database.Connection.RunInTransactionAsync(db =>
        {
            foreach (var reminder in db.Table<Reminder>().Where(r => r.TreatmentId == id).ToList())
            {
                removed.Add(reminder.Id);
                db.Delete<Reminder>(reminder.Id);
            }
            db.Delete<Treatment>(id);
        }).ConfigureAwait(false);
        return removed;
    }
}

public sealed class SqliteSightingRepository(AppDatabase database, IClock clock) : ISightingRepository
{
    public async Task<IReadOnlyList<Sighting>> ListAsync()
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        return (await database.Connection.Table<Sighting>().ToListAsync().ConfigureAwait(false)).OrderByDescending(s => s.DateUtc).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<Sighting?> GetAsync(int id)
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        return await database.Connection.FindAsync<Sighting>(id).ConfigureAwait(false);
    }

    public async Task<Sighting> SaveAsync(Sighting sighting)
    {
        if (sighting.DateUtc == default) sighting.DateUtc = clock.UtcNow;
        await UserRecords.SaveAsync(database, clock, sighting, "This sighting").ConfigureAwait(false);
        return sighting;
    }

    public async Task DeleteAsync(int id)
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        await database.Connection.DeleteAsync<Sighting>(id).ConfigureAwait(false);
    }
}

public sealed class SqliteReminderRepository(AppDatabase database, IClock clock) : IReminderRepository
{
    public async Task<IReadOnlyList<Reminder>> ListOpenAsync()
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        return (await database.Connection.Table<Reminder>().Where(r => r.Done == false).ToListAsync().ConfigureAwait(false)).OrderBy(r => r.DueLocal).ToList();
    }

    public async Task<IReadOnlyList<Reminder>> ListForTreatmentAsync(int treatmentId)
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        return await database.Connection.Table<Reminder>().Where(r => r.TreatmentId == treatmentId).ToListAsync().ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Reminder>> ListForSiteAsync(int siteId)
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        return await database.Connection.Table<Reminder>().Where(r => r.SiteId == siteId).ToListAsync().ConfigureAwait(false);
    }

    public async Task<Reminder?> GetAsync(int id)
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        return await database.Connection.FindAsync<Reminder>(id).ConfigureAwait(false);
    }

    public async Task<Reminder> SaveAsync(Reminder reminder)
    {
        if (string.IsNullOrWhiteSpace(reminder.Title)) throw new ArgumentException("A reminder needs a title.", nameof(reminder));
        await UserRecords.SaveAsync(database, clock, reminder, "This reminder").ConfigureAwait(false);
        return reminder;
    }

    public async Task DeleteAsync(int id)
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        await database.Connection.DeleteAsync<Reminder>(id).ConfigureAwait(false);
    }
}

public sealed class SqliteIdentificationRepository(AppDatabase database, IClock clock) : IIdentificationRepository
{
    public async Task<IReadOnlyList<IdentificationRecord>> ListAsync()
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        return (await database.Connection.Table<IdentificationRecord>().ToListAsync().ConfigureAwait(false)).OrderByDescending(r => r.CreatedUtc).ThenByDescending(r => r.Id).ToList();
    }

    public async Task<IReadOnlyList<IdentificationRecord>> ListWaitingAsync()
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        var rows = await database.Connection.Table<IdentificationRecord>().Where(r => r.Status == IdentificationStatus.Waiting).ToListAsync().ConfigureAwait(false);
        return rows.OrderBy(r => r.CreatedUtc).ThenBy(r => r.Id).ToList();
    }

    public async Task<IdentificationRecord?> GetAsync(int id)
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        return await database.Connection.FindAsync<IdentificationRecord>(id).ConfigureAwait(false);
    }

    public async Task<IdentificationRecord> SaveAsync(IdentificationRecord record)
    {
        if (record.Photos.Count == 0) throw new ArgumentException("An identification needs at least one photo.", nameof(record));
        if (record.Organs.Count != 0 && record.Organs.Count != record.Photos.Count)
            throw new ArgumentException("There must be one organ hint per photo.", nameof(record));
        await UserRecords.SaveAsync(database, clock, record, "This identification").ConfigureAwait(false);
        return record;
    }

    public async Task DeleteAsync(int id)
    {
        await database.EnsureTablesAsync().ConfigureAwait(false);
        await database.Connection.DeleteAsync<IdentificationRecord>(id).ConfigureAwait(false);
    }
}
