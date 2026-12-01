using KansasWeedId.Core.Data;
using KansasWeedId.Core.Settings;
using KansasWeedId.Core.Storage;

namespace KansasWeedId.Core.Tests;

/// <summary>A fresh database file in a temp folder, loaded from the repository's data/weeds.json.</summary>
public sealed class TestDatabase : IAsyncDisposable
{
    public sealed class FixedClock : IClock
    {
        public DateTime UtcNow { get; set; } = new(2026, 6, 1, 15, 0, 0, DateTimeKind.Utc);
        public DateTime Today => UtcNow.Date;
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "weedid-db-tests-" + Guid.NewGuid().ToString("N"));

    public AppDatabase Database { get; }
    public FixedClock Clock { get; } = new();
    public string DbPath => Path.Combine(_dir, "weedid.db3");

    public TestDatabase()
    {
        Directory.CreateDirectory(_dir);
        Database = new AppDatabase(DbPath);
    }

    public static string WeedsJsonPath
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "data", "weeds.json"))) dir = dir.Parent;
            return Path.Combine(dir?.FullName ?? throw new FileNotFoundException("data/weeds.json not found"), "data", "weeds.json");
        }
    }

    public Task<ReferenceLoadResult> LoadAsync() => Database.EnsureReferenceDataAsync(new FileWeedDataSource(WeedsJsonPath));

    /// <summary>Reference data that loads itself from the repository's weeds.json on first use.</summary>
    public SqliteReferenceData Reference() => new(Database, new ReferenceDataLoader(Database, new FileWeedDataSource(WeedsJsonPath)));

    public async ValueTask DisposeAsync()
    {
        await Database.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}

public sealed class ReferenceDataTests
{
    [Fact]
    public async Task First_run_loads_weeds_json_and_a_second_run_does_not_reload()
    {
        await using var t = new TestDatabase();
        var first = await t.LoadAsync();
        Assert.True(first.Reloaded);
        Assert.Equal(18, first.Weeds);
        Assert.Equal(111, first.FederalEntries);
        Assert.Equal(60, first.TimingRows);
        Assert.True(first.Names > 500);
        Assert.False(string.IsNullOrEmpty(first.GeneratedUtc));

        var second = await t.LoadAsync();
        Assert.False(second.Reloaded);
        Assert.Equal(first with { Reloaded = false }, second);
    }

    [Fact]
    public async Task A_changed_weeds_json_replaces_reference_data_and_keeps_user_data()
    {
        await using var t = new TestDatabase();
        await t.LoadAsync();
        var sites = new SqliteSiteRepository(t.Database, t.Clock);
        var site = await sites.SaveAsync(new Site { Name = "North pasture" });

        // A smaller file, as if a weed had been withdrawn.
        var data = WeedDataJson.Deserialize(File.ReadAllText(TestDatabase.WeedsJsonPath));
        data.Weeds.RemoveAll(w => w.Id == "kudzu");
        data.Timing.Entries.Clear();
        var changed = Path.Combine(Path.GetDirectoryName(t.DbPath)!, "changed.json");
        File.WriteAllText(changed, WeedDataJson.Serialize(data));

        var result = await t.Database.EnsureReferenceDataAsync(new FileWeedDataSource(changed));
        Assert.True(result.Reloaded);
        Assert.Equal(17, result.Weeds);
        Assert.Equal(0, result.TimingRows);

        var reference = new SqliteReferenceData(t.Database, new ReferenceDataLoader(t.Database, new FileWeedDataSource(changed)));
        Assert.Null(await reference.GetWeedAsync("kudzu"));
        Assert.Empty(await reference.GetTimingAsync("musk-thistle"));
        Assert.Equal("North pasture", (await sites.GetAsync(site.Id))!.Name);
    }

    [Fact]
    public async Task A_broken_or_empty_file_leaves_the_loaded_data_in_place()
    {
        await using var t = new TestDatabase();
        await t.LoadAsync();
        var dir = Path.GetDirectoryName(t.DbPath)!;
        File.WriteAllText(Path.Combine(dir, "bad.json"), "{ not json");
        File.WriteAllText(Path.Combine(dir, "empty.json"), "{ \"weeds\": [] }");

        await Assert.ThrowsAnyAsync<Exception>(() => t.Database.EnsureReferenceDataAsync(new FileWeedDataSource(Path.Combine(dir, "bad.json"))));
        await Assert.ThrowsAsync<InvalidDataException>(() => t.Database.EnsureReferenceDataAsync(new FileWeedDataSource(Path.Combine(dir, "empty.json"))));

        Assert.Equal(18, (await t.Reference().GetWeedSummariesAsync()).Count);
        Assert.False((await t.LoadAsync()).Reloaded);
    }

    [Fact]
    public async Task Weeds_come_back_exactly_as_the_importer_wrote_them()
    {
        await using var t = new TestDatabase();
        await t.LoadAsync();
        var reference = t.Reference();
        var source = WeedDataJson.Deserialize(File.ReadAllText(TestDatabase.WeedsJsonPath));

        var summaries = await reference.GetWeedSummariesAsync();
        Assert.Equal(source.Weeds.Select(w => w.Id), summaries.Select(s => s.Id));
        Assert.Equal(16, summaries.Count(s => s.Status == RegulatoryStatus.StateNoxious));
        Assert.Equal("Atchison", summaries.Single(s => s.Id == "bull-thistle").County);

        foreach (var expected in source.Weeds)
        {
            var actual = await reference.GetWeedAsync(expected.Id);
            Assert.NotNull(actual);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(expected, WeedDataJson.Compact), System.Text.Json.JsonSerializer.Serialize(actual, WeedDataJson.Compact));
        }
        Assert.Equal(18, (await reference.GetWeedsAsync()).Count);
        Assert.Null(await reference.GetWeedAsync("no-such-weed"));
    }

    [Fact]
    public async Task Federal_order_entries_and_exceptions_are_available_offline()
    {
        await using var t = new TestDatabase();
        await t.LoadAsync();
        var reference = t.Reference();

        var federal = await reference.GetFederalAsync();
        Assert.NotNull(federal);
        Assert.Equal([19, 5, 87], federal.Groups.Select(g => g.Entries.Count));
        Assert.StartsWith("In order to prevent, retard, suppress, and control", federal.MovementProhibitionText);
        Assert.NotEmpty(federal.OrderText);

        var entry = await reference.GetFederalEntryAsync("fed-imperata-cylindrica");
        Assert.Equal(["cogongrass"], entry!.CommonNames);

        var cuscuta = Assert.Single(await reference.GetFederalGenusEntriesAsync("CUSCUTA"));
        Assert.Equal(50, cuscuta.ExcludedSpecies.Count);
        Assert.Single(await reference.GetFederalGenusEntriesAsync("Striga asiatica"));
        Assert.Empty(await reference.GetFederalGenusEntriesAsync("Prosopis")); // listed species by species, not as a genus
        Assert.Empty(await reference.GetFederalGenusEntriesAsync("Helianthus"));

        Assert.True(await reference.IsFederalExceptionAsync("Cuscuta campestris"));
        Assert.True(await reference.IsFederalExceptionAsync("cuscuta campestris"));
        Assert.True(await reference.IsFederalExceptionAsync("Cuscuta indecora var. longisepala")); // a variety of an excepted species
        Assert.True(await reference.IsFederalExceptionAsync("Cuscuta subinclusa"));                // another name of the excepted Cuscuta ceanothi
        Assert.True(await reference.IsFederalExceptionAsync("Orobanche uniflora"));
        Assert.False(await reference.IsFederalExceptionAsync("Cuscuta japonica"));
        Assert.False(await reference.IsFederalExceptionAsync("Prosopis campestris"));
    }

    [Fact]
    public async Task Timing_rows_and_names_are_found_by_weed_and_by_name()
    {
        await using var t = new TestDatabase();
        await t.LoadAsync();
        var reference = t.Reference();

        var musk = await reference.GetTimingAsync("musk-thistle");
        Assert.Equal(14, musk.Count);
        Assert.StartsWith("Apply during rosette stage of growth.", musk[0].Comments);
        Assert.Equal([152, 153], musk.Select(m => m.PrintedPage).Distinct());
        Assert.Equal(5, (await reference.GetTimingAsync("common-teasel")).Count);
        Assert.Equal(5, (await reference.GetTimingAsync("cutleaf-teasel")).Count);
        Assert.Empty(await reference.GetTimingAsync("leafy-spurge"));
        Assert.Empty(await reference.GetTimingAsync("bull-thistle"));

        var hoary = Assert.Single(await reference.FindNamesAsync("Cardaria draba"));
        Assert.Equal(("weed", "hoary-cress", false), (hoary.TargetKind, hoary.TargetId, hoary.Uncertain));
        Assert.True(Assert.Single(await reference.FindNamesAsync("PUERARIA  MONTANA")).Uncertain);
        Assert.Equal("fed-setaria-pumila-subsp-pallidefusca", Assert.Single(await reference.FindNamesAsync("Setaria pumila subsp. pallidefusca")).TargetId);
        Assert.Empty(await reference.FindNamesAsync("Helianthus annuus"));

        var info = await reference.GetInfoAsync();
        Assert.Equal(3, info.TaxonomyCitations.Count);
        Assert.Equal(20, info.Sources.Count);
        Assert.Equal(2, info.TimingSource!.PageOffset);
        Assert.False(string.IsNullOrEmpty(info.GeneratedUtc));
    }
}

public sealed class UserDataTests
{
    private static Treatment NewTreatment(int siteId, string weed, string herbicide, int group, DateTime date) => new()
    {
        SiteId = siteId, WeedId = weed, HerbicideName = herbicide, ActiveKeys = herbicide, Groups = group.ToString(), Date = date, GrowthStage = "rosette",
    };

    [Fact]
    public async Task Sites_are_saved_listed_by_name_and_need_a_name()
    {
        await using var t = new TestDatabase();
        await t.Database.EnsureTablesAsync();
        var sites = new SqliteSiteRepository(t.Database, t.Clock);

        var b = await sites.SaveAsync(new Site { Name = "  West ditch ", Latitude = 38.5, Longitude = -99.3 });
        var a = await sites.SaveAsync(new Site { Name = "airport road" });
        Assert.NotEqual(0, a.Id);
        Assert.Equal("West ditch", b.Name);
        Assert.Equal(t.Clock.UtcNow, b.CreatedUtc);
        Assert.Equal(["airport road", "West ditch"], (await sites.ListAsync()).Select(s => s.Name));

        b.Notes = "gate on the south side";
        await sites.SaveAsync(b);
        var reread = await sites.GetAsync(b.Id);
        Assert.Equal(("gate on the south side", 38.5, -99.3), (reread!.Notes, reread.Latitude, reread.Longitude));

        await Assert.ThrowsAsync<ArgumentException>(() => sites.SaveAsync(new Site { Name = "   " }));
    }

    [Fact]
    public async Task Treatments_keep_their_fields_and_list_newest_first()
    {
        await using var t = new TestDatabase();
        await t.Database.EnsureTablesAsync();
        var sites = new SqliteSiteRepository(t.Database, t.Clock);
        var treatments = new SqliteTreatmentRepository(t.Database, t.Clock);
        var site = await sites.SaveAsync(new Site { Name = "North pasture" });

        var first = await treatments.SaveAsync(NewTreatment(site.Id, "musk-thistle", "2,4-D", 4, new DateTime(2026, 4, 20, 9, 30, 0)));
        var second = await treatments.SaveAsync(new Treatment
        {
            SiteId = site.Id, WeedId = "musk-thistle", HerbicideName = " chlorsulfuron ", ActiveKeys = "chlorsulfuron", Groups = "2, 2",
            Date = new DateTime(2026, 5, 28), FollowUpDue = new DateTime(2026, 6, 18), Notes = "windy",
        });
        await treatments.SaveAsync(NewTreatment(site.Id, "field-bindweed", "glyphosate", 9, new DateTime(2026, 5, 1)));

        Assert.Equal(new DateTime(2026, 4, 20), first.Date); // time of day dropped
        Assert.Equal(("chlorsulfuron", "2"), (second.HerbicideName, second.Groups));
        Assert.Equal([2], second.GroupNumbers);

        Assert.Equal(3, (await treatments.ListForSiteAsync(site.Id)).Count);
        var musk = await treatments.ListForSiteAndWeedAsync(site.Id, "musk-thistle");
        Assert.Equal([second.Id, first.Id], musk.Select(x => x.Id));

        second.FollowUpDate = new DateTime(2026, 6, 19);
        second.FollowUpResult = FollowUpResult.Poor;
        second.FollowUpNotes = "regrowth from crowns";
        await treatments.SaveAsync(second);
        var reread = await treatments.GetAsync(second.Id);
        Assert.Equal((FollowUpResult.Poor, "regrowth from crowns", new DateTime(2026, 6, 19)), (reread!.FollowUpResult, reread.FollowUpNotes, reread.FollowUpDate));

        var awaiting = await treatments.ListAwaitingFollowUpAsync();
        Assert.Equal(2, awaiting.Count);
        Assert.DoesNotContain(awaiting, x => x.Id == second.Id);

        var day = new DateTime(2026, 5, 1);
        await Assert.ThrowsAsync<RecordNotFoundException>(() => treatments.SaveAsync(new Treatment { WeedId = "kudzu", HerbicideName = "glyphosate", Date = day }));
        await Assert.ThrowsAsync<RecordNotFoundException>(() => treatments.SaveAsync(new Treatment { SiteId = 9999, WeedId = "kudzu", HerbicideName = "glyphosate", Date = day }));
        await Assert.ThrowsAsync<ArgumentException>(() => treatments.SaveAsync(new Treatment { SiteId = site.Id, HerbicideName = "glyphosate", Date = day }));
        await Assert.ThrowsAsync<ArgumentException>(() => treatments.SaveAsync(new Treatment { SiteId = site.Id, WeedId = "kudzu", HerbicideName = " ", Date = day }));
        await Assert.ThrowsAsync<ArgumentException>(() => treatments.SaveAsync(new Treatment { SiteId = site.Id, WeedId = "kudzu", HerbicideName = "glyphosate" }));
    }

    [Fact]
    public async Task Deleting_a_site_removes_its_treatments_and_reminders_but_keeps_sightings()
    {
        await using var t = new TestDatabase();
        await t.Database.EnsureTablesAsync();
        var sites = new SqliteSiteRepository(t.Database, t.Clock);
        var treatments = new SqliteTreatmentRepository(t.Database, t.Clock);
        var reminders = new SqliteReminderRepository(t.Database, t.Clock);
        var sightings = new SqliteSightingRepository(t.Database, t.Clock);

        var gone = await sites.SaveAsync(new Site { Name = "Gone" });
        var kept = await sites.SaveAsync(new Site { Name = "Kept" });
        var t1 = await treatments.SaveAsync(NewTreatment(gone.Id, "kudzu", "glyphosate", 9, t.Clock.Today));
        var t2 = await treatments.SaveAsync(NewTreatment(kept.Id, "kudzu", "triclopyr", 4, t.Clock.Today));
        await reminders.SaveAsync(new Reminder { Title = "Check kudzu", TreatmentId = t1.Id, SiteId = gone.Id, DueLocal = t.Clock.Today.AddDays(21) });
        await reminders.SaveAsync(new Reminder { Title = "Check kudzu", TreatmentId = t2.Id, SiteId = kept.Id, DueLocal = t.Clock.Today.AddDays(21) });
        var sighting = await sightings.SaveAsync(new Sighting { WeedId = "kudzu", SiteId = gone.Id, Name = "Kudzu" });

        await sites.DeleteAsync(gone.Id);

        Assert.Equal(["Kept"], (await sites.ListAsync()).Select(s => s.Name));
        Assert.Null(await treatments.GetAsync(t1.Id));
        Assert.NotNull(await treatments.GetAsync(t2.Id));
        Assert.Equal(t2.Id, Assert.Single(await reminders.ListOpenAsync()).TreatmentId);
        var after = await sightings.GetAsync(sighting.Id);
        Assert.Equal(("kudzu", (int?)null), (after!.WeedId, after.SiteId));

        await treatments.DeleteAsync(t2.Id);
        Assert.Empty(await reminders.ListOpenAsync());
    }

    [Fact]
    public async Task Sightings_keep_photos_position_and_notes()
    {
        await using var t = new TestDatabase();
        await t.Database.EnsureTablesAsync();
        var sightings = new SqliteSightingRepository(t.Database, t.Clock);

        var saved = await sightings.SaveAsync(new Sighting
        {
            WeedId = "sericea-lespedeza", Name = "Sericea lespedeza", Latitude = 38.4701, Longitude = -99.3099, AccuracyMeters = 6.5,
            GrowthStage = "flower bud", Notes = "patch about 10 m across", Photos = ["a.jpg", "b.jpg"],
        });
        t.Clock.UtcNow = t.Clock.UtcNow.AddHours(1);
        var later = await sightings.SaveAsync(new Sighting { FederalEntryId = "fed-imperata-cylindrica", Name = "Imperata cylindrica" });

        var list = await sightings.ListAsync();
        Assert.Equal([later.Id, saved.Id], list.Select(s => s.Id));
        var reread = await sightings.GetAsync(saved.Id);
        Assert.Equal(["a.jpg", "b.jpg"], reread!.Photos);
        Assert.Equal((38.4701, -99.3099, 6.5, "flower bud"), (reread.Latitude, reread.Longitude, reread.AccuracyMeters, reread.GrowthStage));
        Assert.Equal(DateTimeKind.Utc, reread.DateUtc.Kind);
        Assert.Empty(later.Photos);

        await sightings.DeleteAsync(saved.Id);
        Assert.Single(await sightings.ListAsync());
    }

    [Fact]
    public async Task Reminders_round_trip_and_list_by_site()
    {
        await using var t = new TestDatabase();
        var reminders = new SqliteReminderRepository(t.Database, t.Clock);

        var late = await reminders.SaveAsync(new Reminder { Kind = ReminderKind.SprayWindow, Title = "Spray window", WeedId = "musk-thistle", SiteId = 3, DueLocal = new DateTime(2026, 9, 15, 8, 0, 0) });
        var soon = await reminders.SaveAsync(new Reminder { Kind = ReminderKind.FollowUpCheck, Title = "Follow-up", TreatmentId = 7, SiteId = 3, DueLocal = new DateTime(2026, 6, 20, 8, 0, 0) });
        Assert.Equal([soon.Id, late.Id], (await reminders.ListOpenAsync()).Select(r => r.Id));
        soon.Done = true;
        await reminders.SaveAsync(soon);
        Assert.Equal([late.Id], (await reminders.ListOpenAsync()).Select(r => r.Id));
        Assert.Equal(soon.Id, Assert.Single(await reminders.ListForTreatmentAsync(7)).Id);
        Assert.Equal(2, (await reminders.ListForSiteAsync(3)).Count);
        var reread = await reminders.GetAsync(late.Id);
        Assert.Equal((ReminderKind.SprayWindow, new DateTime(2026, 9, 15, 8, 0, 0)), (reread!.Kind, reread.DueLocal));
        await Assert.ThrowsAsync<ArgumentException>(() => reminders.SaveAsync(new Reminder { Title = " " }));
    }

    [Fact]
    public async Task Identification_requests_wait_offline_and_keep_their_results()
    {
        await using var t = new TestDatabase();
        var identifications = new SqliteIdentificationRepository(t.Database, t.Clock);

        var queued = await identifications.SaveAsync(new IdentificationRecord
        {
            Photos = ["leaf|1.jpg", "flower 2.jpg"], Organs = ["leaf", "flower"], Latitude = 38.5, Longitude = -99.3,
        });
        Assert.Equal(t.Clock.UtcNow, queued.CreatedUtc);
        Assert.Equal(IdentificationStatus.Waiting, queued.Status);
        Assert.Equal(queued.Id, Assert.Single(await identifications.ListWaitingAsync()).Id);

        queued.Status = IdentificationStatus.Failed;
        queued.LastError = "no signal";
        queued.Attempts = 2;
        await identifications.SaveAsync(queued);
        Assert.Empty(await identifications.ListWaitingAsync());

        t.Clock.UtcNow = t.Clock.UtcNow.AddMinutes(30);
        queued.Status = IdentificationStatus.Done;
        queued.Provider = "plantnet";
        queued.Project = "all";
        queued.CompletedUtc = t.Clock.UtcNow;
        queued.ResultsJson = "[{\"scientificName\":\"Carduus nutans\",\"score\":0.81}]";
        queued.BestScientificName = "Carduus nutans";
        queued.BestScore = 0.81;
        queued.Outcome = IdentificationOutcome.Regulated;
        queued.MatchedWeedId = "musk-thistle";
        await identifications.SaveAsync(queued);

        var reread = await identifications.GetAsync(queued.Id);
        Assert.NotNull(reread);
        // File names may contain any character, including '|' and spaces.
        Assert.Equal(["leaf|1.jpg", "flower 2.jpg"], reread.Photos);
        Assert.Equal(["leaf", "flower"], reread.Organs);
        Assert.Equal((IdentificationStatus.Done, IdentificationOutcome.Regulated, "musk-thistle", 0.81, "no signal", 2),
            (reread.Status, reread.Outcome, reread.MatchedWeedId, reread.BestScore, reread.LastError, reread.Attempts));
        Assert.Equal((DateTimeKind.Utc, t.Clock.UtcNow), (reread.CompletedUtc!.Value.Kind, reread.CompletedUtc.Value));
        Assert.Contains("Carduus nutans", reread.ResultsJson);

        await Assert.ThrowsAsync<ArgumentException>(() => identifications.SaveAsync(new IdentificationRecord()));
        await Assert.ThrowsAsync<ArgumentException>(() => identifications.SaveAsync(new IdentificationRecord { Photos = ["a.jpg", "b.jpg"], Organs = ["leaf"] }));

        await identifications.DeleteAsync(queued.Id);
        Assert.Empty(await identifications.ListAsync());
    }

    [Fact]
    public async Task User_data_survives_closing_and_reopening_the_database()
    {
        var dir = Path.Combine(Path.GetTempPath(), "weedid-reopen-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "weedid.db3");
        var clock = new SystemClock();
        try
        {
            await using (var db = new AppDatabase(path))
            {
                await db.EnsureTablesAsync();
                await new SqliteSiteRepository(db, clock).SaveAsync(new Site { Name = "Creek bottom" });
            }
            await using (var db = new AppDatabase(path))
            {
                await db.EnsureTablesAsync();
                Assert.Equal("Creek bottom", Assert.Single(await new SqliteSiteRepository(db, clock).ListAsync()).Name);
            }
        }
        finally
        {
                try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}

public sealed class SettingsTests
{
    [Fact]
    public async Task The_api_key_lives_only_in_the_secret_store()
    {
        var store = new InMemorySettingsStore();
        var secrets = new InMemorySecretStore();
        var settings = new AppSettings(store, secrets);

        Assert.Null(await settings.GetPlantNetApiKeyAsync());
        await settings.SetPlantNetApiKeyAsync("  abc123  ");
        Assert.Equal("abc123", await settings.GetPlantNetApiKeyAsync());
        Assert.Equal("abc123", await secrets.GetAsync(AppSettings.PlantNetApiKeyName));
        Assert.Null(store.Get(AppSettings.PlantNetApiKeyName));

        await settings.SetPlantNetApiKeyAsync("");
        Assert.Null(await settings.GetPlantNetApiKeyAsync());
        Assert.Null(await secrets.GetAsync(AppSettings.PlantNetApiKeyName));
    }

    [Fact]
    public void Preferences_have_safe_defaults_and_remember_changes()
    {
        var settings = new AppSettings(new InMemorySettingsStore(), new InMemorySecretStore());
        Assert.Equal("all", settings.PlantNetProject);
        Assert.Equal("plantnet", settings.IdentifierProvider);
        Assert.False(settings.RemindersEnabled);
        Assert.Equal(21, settings.FollowUpDays);

        settings.PlantNetProject = " k-north-central-u-s-a ";
        settings.RemindersEnabled = true;
        settings.FollowUpDays = 5000;
        Assert.Equal("k-north-central-u-s-a", settings.PlantNetProject);
        Assert.True(settings.RemindersEnabled);
        Assert.Equal(365, settings.FollowUpDays);

        settings.PlantNetProject = "";
        Assert.Equal("all", settings.PlantNetProject);
    }
}

/// <summary>Checks added after an independent review of the data layer.</summary>
public sealed class ReviewRegressionTests
{
    [Fact]
    public async Task Repositories_prepare_the_database_themselves()
    {
        // No EnsureTablesAsync and no explicit load: a screen can use any interface first.
        await using var t = new TestDatabase();
        Assert.Empty(await new SqliteSiteRepository(t.Database, t.Clock).ListAsync());
        Assert.Empty(await new SqliteSightingRepository(t.Database, t.Clock).ListAsync());
        Assert.Empty(await new SqliteIdentificationRepository(t.Database, t.Clock).ListWaitingAsync());
        var info = await t.Reference().GetInfoAsync();
        Assert.Equal((18, 111, 60), (info.WeedCount, info.FederalEntryCount, info.TimingRowCount));
        Assert.Equal(18, (await t.Reference().GetWeedSummariesAsync()).Count);
    }

    [Fact]
    public async Task A_reader_never_sees_half_replaced_reference_data()
    {
        await using var t = new TestDatabase();
        await t.LoadAsync();
        var dir = Path.GetDirectoryName(t.DbPath)!;

        // A second valid file with one weed fewer, so every reload really rewrites the tables.
        var data = WeedDataJson.Deserialize(File.ReadAllText(TestDatabase.WeedsJsonPath));
        data.Weeds.RemoveAll(w => w.Id == "kudzu");
        var smaller = Path.Combine(dir, "smaller.json");
        File.WriteAllText(smaller, WeedDataJson.Serialize(data));

        var reference = t.Reference();
        using var stop = new CancellationTokenSource();
        var bad = new System.Collections.Concurrent.ConcurrentBag<string>();
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var count = (await reference.GetWeedSummariesAsync()).Count;
                if (count is not (17 or 18)) bad.Add($"{count} weeds");
                if ((await reference.FindNamesAsync("Cardaria draba")).Count != 1) bad.Add("name missing");
            }
        })).ToList();

        for (var i = 0; i < 8; i++)
            await t.Database.EnsureReferenceDataAsync(new FileWeedDataSource(i % 2 == 0 ? smaller : TestDatabase.WeedsJsonPath));
        stop.Cancel();
        await Task.WhenAll(readers);
        Assert.Empty(bad);
    }

    [Fact]
    public async Task Saving_a_record_that_was_deleted_meanwhile_fails_loudly()
    {
        await using var t = new TestDatabase();
        var sites = new SqliteSiteRepository(t.Database, t.Clock);
        var treatments = new SqliteTreatmentRepository(t.Database, t.Clock);
        var site = await sites.SaveAsync(new Site { Name = "South draw" });
        var treatment = await treatments.SaveAsync(new Treatment { SiteId = site.Id, WeedId = "kudzu", HerbicideName = "glyphosate", Groups = "9", Date = t.Clock.Today });

        await sites.DeleteAsync(site.Id);

        treatment.FollowUpResult = FollowUpResult.Poor;
        await Assert.ThrowsAsync<RecordNotFoundException>(() => treatments.SaveAsync(treatment));
        site.Notes = "edited after delete";
        await Assert.ThrowsAsync<RecordNotFoundException>(() => sites.SaveAsync(site));
        Assert.Empty(await sites.ListAsync());
    }

    [Fact]
    public async Task Deleting_reports_the_reminders_it_removed()
    {
        await using var t = new TestDatabase();
        var sites = new SqliteSiteRepository(t.Database, t.Clock);
        var treatments = new SqliteTreatmentRepository(t.Database, t.Clock);
        var reminders = new SqliteReminderRepository(t.Database, t.Clock);
        var site = await sites.SaveAsync(new Site { Name = "South draw" });
        var a = await treatments.SaveAsync(new Treatment { SiteId = site.Id, WeedId = "kudzu", HerbicideName = "glyphosate", Groups = "9", Date = t.Clock.Today });
        var b = await treatments.SaveAsync(new Treatment { SiteId = site.Id, WeedId = "kudzu", HerbicideName = "triclopyr", Groups = "4", Date = t.Clock.Today });
        var r1 = await reminders.SaveAsync(new Reminder { Title = "Check kudzu", TreatmentId = a.Id, SiteId = site.Id, DueLocal = t.Clock.Today.AddDays(21) });
        var r2 = await reminders.SaveAsync(new Reminder { Title = "Check kudzu", TreatmentId = b.Id, DueLocal = t.Clock.Today.AddDays(21) });
        var r3 = await reminders.SaveAsync(new Reminder { Title = "Spray window", SiteId = site.Id, DueLocal = t.Clock.Today.AddDays(90) });

        Assert.Equal([r1.Id], await treatments.DeleteAsync(a.Id));
        Assert.Equal([r2.Id, r3.Id], (await sites.DeleteAsync(site.Id)).Order());
        Assert.Empty(await reminders.ListOpenAsync());
    }

    [Fact]
    public async Task Records_get_a_stable_uid_and_an_updated_time()
    {
        await using var t = new TestDatabase();
        var sites = new SqliteSiteRepository(t.Database, t.Clock);
        var site = await sites.SaveAsync(new Site { Name = "South draw" });
        Assert.Equal(32, site.Uid.Length);
        Assert.Equal((t.Clock.UtcNow, t.Clock.UtcNow), (site.CreatedUtc, site.UpdatedUtc));
        Assert.Null(site.OwnerId);

        var created = t.Clock.UtcNow;
        t.Clock.UtcNow = created.AddDays(2);
        site.Notes = "gate moved";
        await sites.SaveAsync(site);
        var reread = await sites.GetAsync(site.Id);
        Assert.Equal((site.Uid, created, created.AddDays(2)), (reread!.Uid, reread.CreatedUtc, reread.UpdatedUtc));
        Assert.NotEqual(site.Uid, (await sites.SaveAsync(new Site { Name = "Other" })).Uid);
    }

    [Theory]
    [InlineData("4", "4")]
    [InlineData("4,2", "2,4")]
    [InlineData("14, 15", "14,15")]
    [InlineData("2 & 4", "2,4")]
    [InlineData("2/4;2", "2,4")]
    [InlineData("", "")]
    public void Mode_of_action_groups_are_read_from_the_usual_ways_of_writing_them(string text, string stored) =>
        Assert.Equal(stored, Treatment.FormatGroups(Treatment.ParseGroups(text)));

    [Theory]
    [InlineData("4A")]
    [InlineData("Group 4")]
    [InlineData("junk")]
    public async Task A_group_that_cannot_be_read_is_refused_not_dropped(string text)
    {
        Assert.Throws<FormatException>(() => Treatment.ParseGroups(text));
        await using var t = new TestDatabase();
        var site = await new SqliteSiteRepository(t.Database, t.Clock).SaveAsync(new Site { Name = "South draw" });
        var treatments = new SqliteTreatmentRepository(t.Database, t.Clock);
        await Assert.ThrowsAsync<FormatException>(() => treatments.SaveAsync(new Treatment { SiteId = site.Id, WeedId = "kudzu", HerbicideName = "glyphosate", Groups = text, Date = t.Clock.Today }));
    }

    [Fact]
    public async Task Treatment_dates_are_calendar_dates_and_a_tank_mix_keeps_every_active()
    {
        await using var t = new TestDatabase();
        var site = await new SqliteSiteRepository(t.Database, t.Clock).SaveAsync(new Site { Name = "South draw" });
        var treatments = new SqliteTreatmentRepository(t.Database, t.Clock);
        var saved = await treatments.SaveAsync(new Treatment
        {
            SiteId = site.Id, WeedId = "musk-thistle", WeedName = "Musk thistle", HerbicideName = "picloram + 2,4-D", ProductName = "example product",
            ActiveKeys = "Picloram; 2,4-D", Groups = "4",
            Date = new DateTime(2026, 5, 3, 22, 30, 0, DateTimeKind.Local),
            FollowUpDue = new DateTime(2026, 5, 24, 7, 0, 0, DateTimeKind.Local),
        });
        var reread = await treatments.GetAsync(saved.Id);
        Assert.Equal(new DateTime(2026, 5, 3), reread!.Date);
        Assert.Equal(new DateTime(2026, 5, 24), reread.FollowUpDue);
        Assert.Equal(["picloram", "2,4-d"], reread.ActiveKeyList);
        Assert.Equal(("Musk thistle", "example product", "picloram + 2,4-D"), (reread.WeedName, reread.ProductName, reread.HerbicideName));
    }

    [Theory]
    [InlineData("SETARIA PUMILA SUBSP. PALLIDEFUSCA", "setaria pumila ssp. pallidefusca")]
    [InlineData("Setaria pumila subsp pallidefusca", "setaria pumila ssp. pallidefusca")]
    [InlineData("Setaria pumila\tssp.  pallidefusca ", "setaria pumila ssp. pallidefusca")]
    [InlineData("Elymus ×pseudorepens", "elymus x pseudorepens")]
    [InlineData("Pueraria montana var lobata", "pueraria montana var. lobata")]
    public void Name_keys_ignore_case_spacing_and_rank_spelling(string name, string key) => Assert.Equal(key, NameKey.Canonical(name));

    [Fact]
    public async Task Names_are_found_however_the_caller_writes_them()
    {
        await using var t = new TestDatabase();
        var reference = t.Reference();
        Assert.Equal("fed-setaria-pumila-subsp-pallidefusca", Assert.Single(await reference.FindNamesAsync("SETARIA PUMILA SUBSP. PALLIDEFUSCA")).TargetId);
        Assert.Equal("kudzu", Assert.Single(await reference.FindNamesAsync("Pueraria  montana  var lobata")).TargetId);
        Assert.True(await reference.IsFederalExceptionAsync("CUSCUTA CAMPESTRIS"));
    }

    [Fact]
    public async Task Every_stored_reference_object_matches_weeds_json()
    {
        await using var t = new TestDatabase();
        var reference = t.Reference();
        var source = WeedDataJson.Deserialize(File.ReadAllText(TestDatabase.WeedsJsonPath));
        static string Json<T>(T value) => System.Text.Json.JsonSerializer.Serialize(value, WeedDataJson.Compact);

        Assert.Equal(Json(source.Federal), Json(await reference.GetFederalAsync()));
        foreach (var entry in source.Federal!.Groups.SelectMany(g => g.Entries))
            Assert.Equal(Json(entry), Json(await reference.GetFederalEntryAsync(entry.Id)));
        foreach (var weed in source.Weeds)
        {
            var expected = source.Timing.Entries.Where(e => e.WeedIds.Contains(weed.Id)).ToList();
            Assert.Equal(Json(expected), Json(await reference.GetTimingAsync(weed.Id)));
        }
        foreach (var group in source.Taxonomy.Names.GroupBy(n => n.CanonicalName))
            Assert.Equal(Json(group.ToList()), Json(await reference.FindNamesAsync(group.Key)));
        // Characters outside ASCII survive storage.
        Assert.Contains("½-1-inch", (await reference.GetWeedAsync("musk-thistle"))!.Description.Text);
    }

    [Fact]
    public async Task A_database_from_a_newer_app_version_is_not_opened_or_downgraded()
    {
        var dir = Path.Combine(Path.GetTempPath(), "weedid-newer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "weedid.db3");
        try
        {
            await using (var db = new AppDatabase(path))
            {
                await db.EnsureTablesAsync();
                await db.Connection.ExecuteAsync("UPDATE Meta SET Value = ? WHERE Key = 'schema.version'", (AppDatabase.SchemaVersion + 6).ToString());
            }
            await using (var db = new AppDatabase(path))
            {
                await Assert.ThrowsAsync<DatabaseTooNewException>(() => db.EnsureTablesAsync());
                await Assert.ThrowsAsync<DatabaseTooNewException>(() => new SqliteSiteRepository(db, new SystemClock()).ListAsync());
                Assert.Equal((AppDatabase.SchemaVersion + 6).ToString(), await db.Connection.ExecuteScalarAsync<string>("SELECT Value FROM Meta WHERE Key = 'schema.version'"));
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task An_incomplete_weeds_json_does_not_replace_good_data()
    {
        await using var t = new TestDatabase();
        await t.LoadAsync();
        var dir = Path.GetDirectoryName(t.DbPath)!;
        async Task Rejected(string name, Action<WeedDataFile> change)
        {
            var data = WeedDataJson.Deserialize(File.ReadAllText(TestDatabase.WeedsJsonPath));
            change(data);
            var path = Path.Combine(dir, name);
            File.WriteAllText(path, WeedDataJson.Serialize(data));
            await Assert.ThrowsAsync<InvalidDataException>(() => t.Database.EnsureReferenceDataAsync(new FileWeedDataSource(path)));
        }

        await Rejected("no-names.json", d => d.Taxonomy.Names.Clear());
        await Rejected("future.json", d => d.SchemaVersion = 99);
        await Rejected("duplicate.json", d => d.Weeds.Add(d.Weeds[0]));
        await Rejected("blank-id.json", d => d.Weeds[0].Id = "");
        Assert.Equal(18, (await t.Reference().GetWeedSummariesAsync()).Count);
    }

    [Theory]
    [InlineData("2020-05-20", "Revised May 20, 2020", "Source: KDA Official Control Methods, revised May 20, 2020")]
    [InlineData("2025-04", "Revised April 2025", "Source: KDA Official Control Methods, revised April 2025")]
    [InlineData("2023-04-20", "April 20, 2023", "Source: KDA Official Control Methods, dated April 20, 2023")]
    [InlineData(null, null, "Source: KDA Official Control Methods")]
    public void The_source_line_follows_what_the_document_prints(string? date, string? printed, string expected) =>
        Assert.Equal(expected, SourceCitation.For("KDA Official Control Methods", date, printed));

    [Fact]
    public async Task Weed_summaries_carry_what_a_list_screen_needs_for_its_source_line()
    {
        await using var t = new TestDatabase();
        var summaries = await t.Reference().GetWeedSummariesAsync();
        var bull = summaries.Single(s => s.Id == "bull-thistle");
        Assert.Equal("Source: KDA Official Control Methods, dated April 20, 2023", SourceCitation.For("KDA Official Control Methods", bull.RevisionDate, bull.RevisionDateAsPrinted));
        Assert.All(summaries, s => Assert.NotNull(SourceCitation.FormatDate(s.RevisionDate)));
        Assert.Equal("Source: KDA Official Control Methods, revised April 2025", SourceCitation.For((await t.Reference().GetWeedAsync("hoary-cress"))!));
    }
}
