using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KansasWeedId.Core.Data;
using SQLite;

namespace KansasWeedId.Core.Storage;

/// <summary>Where the bundled weeds.json comes from. The app reads it from its package; tests read a file.</summary>
public interface IWeedDataSource
{
    Task<Stream> OpenAsync();
}

public sealed class FileWeedDataSource(string path) : IWeedDataSource
{
    public Task<Stream> OpenAsync() => Task.FromResult<Stream>(File.OpenRead(path));
}

public sealed record ReferenceLoadResult(bool Reloaded, int Weeds, int FederalEntries, int TimingRows, int Names, string GeneratedUtc);

/// <summary>Thrown when the database on the device was written by a newer version of the app than this one.</summary>
public sealed class DatabaseTooNewException(int found, int supported)
    : Exception($"This device's data was saved by a newer version of the app (data version {found}; this version understands {supported}). Update the app to open it.");

/// <summary>
/// The app's one SQLite file. Reference tables are filled from weeds.json on first run and again
/// whenever the bundled file (or the way it is stored) changes; the user's own tables are never
/// touched by that reload.
/// </summary>
public sealed class AppDatabase : IAsyncDisposable
{
    /// <summary>
    /// Version of the user tables. Raise it and add a step to <see cref="Migrate"/> whenever a
    /// user table changes in a way sqlite-net cannot do by itself (it can only add nullable columns).
    /// </summary>
    public const int SchemaVersion = 1;

    /// <summary>
    /// Version of how weeds.json is stored in the reference tables. Raise it whenever Replace,
    /// NameKey or the reference row classes change, so existing installs rebuild their tables
    /// even though weeds.json itself is the same.
    /// </summary>
    private const int LoaderVersion = 2;

    /// <summary>The newest weeds.json layout this version of the app understands.</summary>
    private const int SupportedDataSchema = 1;

    private const string HashKey = "reference.sha256";
    private const string GeneratedKey = "reference.generatedUtc";
    private const string FederalKey = "reference.federal";
    private const string TimingSourceKey = "reference.timingSource";
    private const string CitationsKey = "reference.citations";
    private const string SourcesKey = "reference.sources";
    private const string SchemaKey = "schema.version";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _tablesReady;

    public AppDatabase(string path)
    {
        Path = path;
        // No FullMutex/NoMutex flag: sqlite-net then serialises every call on its own lock, so a
        // reader never sees the reference tables half-replaced by a reload in progress.
        Connection = new SQLiteAsyncConnection(path, SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create);
    }

    public string Path { get; }

    public SQLiteAsyncConnection Connection { get; }

    /// <summary>Creates missing tables and brings an older database up to date. Safe to call many times.</summary>
    public async Task EnsureTablesAsync()
    {
        if (_tablesReady) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_tablesReady) return;
            await Connection.CreateTableAsync<MetaRow>().ConfigureAwait(false);
            var stored = int.TryParse(await GetMetaAsync(SchemaKey).ConfigureAwait(false), out var v) ? v : 0;
            if (stored > SchemaVersion) throw new DatabaseTooNewException(stored, SchemaVersion);

            await Connection.CreateTablesAsync(CreateFlags.None,
                typeof(WeedRow), typeof(FederalEntryRow), typeof(FederalExclusionRow),
                typeof(TaxonNameRow), typeof(TimingRow), typeof(TimingWeedRow)).ConfigureAwait(false);
            await Connection.CreateTablesAsync(CreateFlags.None,
                typeof(Site), typeof(Treatment), typeof(Sighting), typeof(Reminder), typeof(IdentificationRecord)).ConfigureAwait(false);

            if (stored != SchemaVersion)
            {
                await Connection.RunInTransactionAsync(db =>
                {
                    for (var from = stored; from < SchemaVersion; from++) Migrate(db, from);
                    db.InsertOrReplace(new MetaRow { Key = SchemaKey, Value = SchemaVersion.ToString() });
                }).ConfigureAwait(false);
            }
            _tablesReady = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// One step per schema version: <paramref name="fromVersion"/> 0 is a brand-new file. Later
    /// versions add cases here (for example "case 1: db.Execute("ALTER TABLE ...")").
    /// </summary>
    private static void Migrate(SQLiteConnection db, int fromVersion)
    {
        switch (fromVersion)
        {
            case 0:
                break; // new file: the tables were just created in their current form
            default:
                throw new InvalidOperationException($"No migration from data version {fromVersion}.");
        }
    }

    /// <summary>Loads weeds.json into the reference tables if it has not been loaded yet or has changed.</summary>
    public async Task<ReferenceLoadResult> EnsureReferenceDataAsync(IWeedDataSource source)
    {
        await EnsureTablesAsync().ConfigureAwait(false);

        byte[] bytes;
        await using (var stream = await source.OpenAsync().ConfigureAwait(false))
        using (var buffer = new MemoryStream())
        {
            await stream.CopyToAsync(buffer).ConfigureAwait(false);
            bytes = buffer.ToArray();
        }
        var hash = $"v{LoaderVersion}:{Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()}";

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (await GetMetaAsync(HashKey).ConfigureAwait(false) == hash)
                return await DescribeAsync(reloaded: false).ConfigureAwait(false);

            var json = Encoding.UTF8.GetString(bytes).TrimStart('﻿');
            var data = WeedDataJson.Deserialize(json);
            Validate(data);

            // One transaction: either the whole new set is in place or the old one is untouched.
            await Connection.RunInTransactionAsync(db => Replace(db, data, hash)).ConfigureAwait(false);
            return await DescribeAsync(reloaded: true).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Refuses a file that would replace good data with something obviously incomplete.</summary>
    private static void Validate(WeedDataFile data)
    {
        if (data.SchemaVersion > SupportedDataSchema)
            throw new InvalidDataException($"weeds.json uses layout {data.SchemaVersion}; this version of the app understands layout {SupportedDataSchema}. The weed data was not replaced.");
        if (data.Weeds.Count == 0)
            throw new InvalidDataException("weeds.json contains no weeds. The weed data was not replaced.");
        if (data.Weeds.Any(w => string.IsNullOrWhiteSpace(w.Id) || string.IsNullOrWhiteSpace(w.CommonName)))
            throw new InvalidDataException("weeds.json contains a weed with no id or name. The weed data was not replaced.");
        if (data.Weeds.Select(w => w.Id).Distinct().Count() != data.Weeds.Count)
            throw new InvalidDataException("weeds.json contains two weeds with the same id. The weed data was not replaced.");
        if (data.Taxonomy.Names.Count == 0)
            throw new InvalidDataException("weeds.json contains no names for matching identification results. The weed data was not replaced.");
    }

    private static void Replace(SQLiteConnection db, WeedDataFile data, string hash)
    {
        db.DeleteAll<WeedRow>();
        db.DeleteAll<FederalEntryRow>();
        db.DeleteAll<FederalExclusionRow>();
        db.DeleteAll<TaxonNameRow>();
        db.DeleteAll<TimingRow>();
        db.DeleteAll<TimingWeedRow>();

        var options = WeedDataJson.Compact;
        var position = 0;
        db.InsertAll(data.Weeds.Select(w => new WeedRow
        {
            Id = w.Id, Position = position++, CommonName = w.CommonName, ScientificName = w.ScientificName,
            Status = w.Status.ToString(), County = w.County, RevisionDate = w.RevisionDate, RevisionDateAsPrinted = w.RevisionDateAsPrinted,
            Json = JsonSerializer.Serialize(w, options),
        }), runInTransaction: false);

        if (data.Federal is { } federal)
        {
            position = 0;
            foreach (var group in federal.Groups)
            {
                foreach (var entry in group.Entries)
                {
                    db.Insert(new FederalEntryRow
                    {
                        Id = entry.Id, Position = position++, GroupKey = group.Key, Rank = entry.Rank, ScientificName = entry.ScientificName,
                        Genus = NameKey.Genus(entry.ScientificName), Json = JsonSerializer.Serialize(entry, options),
                    });
                    foreach (var excluded in entry.ExcludedSpecies)
                    {
                        foreach (var name in excluded.OtherNames.Prepend(excluded.ScientificName).Select(NameKey.Canonical).Distinct())
                            db.Insert(new FederalExclusionRow { CanonicalName = name, EntryId = entry.Id, PrintedName = excluded.ScientificName });
                    }
                }
            }
        }

        // Keyed with the app's own rule, so a lookup and the stored key can never disagree.
        db.InsertAll(data.Taxonomy.Names.Select(n => new TaxonNameRow { CanonicalName = NameKey.Canonical(n.CanonicalName), Json = JsonSerializer.Serialize(n, options) }), runInTransaction: false);

        position = 0;
        foreach (var entry in data.Timing.Entries)
        {
            db.Insert(new TimingRow { Position = position, Json = JsonSerializer.Serialize(entry, options) });
            foreach (var weedId in entry.WeedIds.Distinct())
                db.Insert(new TimingWeedRow { WeedId = weedId, Position = position });
            position++;
        }

        void Meta(string key, string? value) => db.InsertOrReplace(new MetaRow { Key = key, Value = value });
        Meta(FederalKey, data.Federal is null ? null : JsonSerializer.Serialize(data.Federal, options));
        Meta(TimingSourceKey, data.Timing.Source is null ? null : JsonSerializer.Serialize(data.Timing.Source, options));
        Meta(CitationsKey, JsonSerializer.Serialize(data.Taxonomy.Citations, options));
        Meta(SourcesKey, JsonSerializer.Serialize(data.Sources, options));
        Meta(GeneratedKey, data.GeneratedUtc);
        Meta(HashKey, hash);
    }

    private async Task<ReferenceLoadResult> DescribeAsync(bool reloaded) => new(
        reloaded,
        await Connection.Table<WeedRow>().CountAsync().ConfigureAwait(false),
        await Connection.Table<FederalEntryRow>().CountAsync().ConfigureAwait(false),
        await Connection.Table<TimingRow>().CountAsync().ConfigureAwait(false),
        await Connection.Table<TaxonNameRow>().CountAsync().ConfigureAwait(false),
        await GetMetaAsync(GeneratedKey).ConfigureAwait(false) ?? "");

    internal async Task<string?> GetMetaAsync(string key) =>
        (await Connection.FindAsync<MetaRow>(key).ConfigureAwait(false))?.Value;

    internal Task<string?> GetFederalJsonAsync() => GetMetaAsync(FederalKey);
    internal Task<string?> GetTimingSourceJsonAsync() => GetMetaAsync(TimingSourceKey);
    internal Task<string?> GetCitationsJsonAsync() => GetMetaAsync(CitationsKey);
    internal Task<string?> GetSourcesJsonAsync() => GetMetaAsync(SourcesKey);
    internal Task<string?> GetGeneratedUtcAsync() => GetMetaAsync(GeneratedKey);

    public async ValueTask DisposeAsync()
    {
        // Wait for a load in progress before closing the file under it.
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Connection.CloseAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>Name keys shared by the stored reference tables and the lookups made against them.</summary>
public static partial class NameKey
{
    [GeneratedRegex(@"[\s ]+")]
    private static partial Regex Whitespace();

    /// <summary>
    /// Lower-case name without author, any whitespace collapsed; "subsp.", "subsp" and "ssp" are
    /// all written "ssp." and the hybrid sign is written "x".
    /// </summary>
    public static string Canonical(string name)
    {
        var tokens = Whitespace().Split(name.Replace("×", " x ").ToLowerInvariant()).Where(t => t.Length > 0)
            .Select(t => t switch
            {
                "subsp." or "subsp" or "ssp" => "ssp.",
                "var" => "var.",
                _ => t,
            });
        return string.Join(' ', tokens);
    }

    public static string Genus(string name)
    {
        var canonical = Canonical(name);
        var space = canonical.IndexOf(' ');
        return space < 0 ? canonical : canonical[..space];
    }

    /// <summary>"genus epithet" from a longer name, or null when the name is a genus alone.</summary>
    public static string? Species(string name)
    {
        var parts = Canonical(name).Split(' ');
        if (parts.Length < 2) return null;
        return parts[1] == "x" && parts.Length >= 3 ? $"{parts[0]} x {parts[2]}" : $"{parts[0]} {parts[1]}";
    }
}
