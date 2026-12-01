using System.IO.Compression;
using System.Text;
using KansasWeedId.Core.Identification;
using KansasWeedId.Core.Settings;
using KansasWeedId.Core.Sightings;
using KansasWeedId.Core.Storage;

namespace KansasWeedId.Core.Tests;

public sealed class SightingTests
{
    private sealed class OneAnswer(Candidate[] candidates) : IPlantIdentifier
    {
        public string Name => "fake";
        public string DisplayName => "Fake";
        public int MaxPhotos => 5;
        public IReadOnlyList<string> Organs => ["auto"];

        public Task<IdentifyResult> IdentifyAsync(IdentifyRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new IdentifyResult(IdentifyStatus.Success, candidates, "fake", "all"));
    }

    private sealed class Rig : IAsyncDisposable
    {
        public TestDatabase Db { get; } = new();
        public FilePhotoStore Photos { get; }
        public SqliteSightingRepository Sightings { get; }
        public SqliteIdentificationRepository Identifications { get; }
        public SightingService Service { get; }

        public Rig()
        {
            Photos = new FilePhotoStore(Path.Combine(Path.GetDirectoryName(Db.DbPath)!, "photos"));
            Sightings = new SqliteSightingRepository(Db.Database, Db.Clock);
            Identifications = new SqliteIdentificationRepository(Db.Database, Db.Clock);
            Service = new SightingService(Sightings, Identifications, Photos, Db.Clock);
        }

        public Task<string> PhotoAsync() => Photos.SaveAsync(new MemoryStream(TestImages.Jpeg()));

        public Task<SightingLists> ListsAsync() => SightingLists.LoadAsync(Db.Reference());

        public IdentificationService Identifier(params Candidate[] candidates) =>
            new(new OneAnswer(candidates), new WeedMatcher(Db.Reference()), Identifications, Photos, new AppSettings(new InMemorySettingsStore(), new InMemorySecretStore()), Db.Clock);

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private static Candidate C(string name, double score) => new(name, null, null, null, [], score);

    private static List<string[]> ParseCsv(string csv)
    {
        // A small reader for the tests: quoted cells, doubled quotes, line breaks inside quotes.
        var rows = new List<string[]>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < csv.Length; i++)
        {
            var c = csv[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < csv.Length && csv[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else cell.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { row.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n')
            {
                row.Add(cell.ToString()); cell.Clear();
                rows.Add([.. row]); row.Clear();
                i++;
            }
            else cell.Append(c);
        }
        return rows;
    }

    [Fact]
    public async Task A_sighting_keeps_photo_point_date_weed_stage_and_notes()
    {
        await using var rig = new Rig();
        var photo = await rig.PhotoAsync();
        var when = rig.Db.Clock.UtcNow.AddHours(-2);
        var sighting = new Sighting
        {
            DateUtc = when, WeedId = "musk-thistle", Name = "Musk thistle", Latitude = 38.5231, Longitude = -99.30912, AccuracyMeters = 7.6,
            GrowthStage = " rosette ", Notes = " along the fence ", Photos = [photo],
        };

        Assert.Empty(await rig.Service.SaveAsync(sighting));

        var stored = Assert.Single(await rig.Service.ListAsync());
        Assert.Equal(when, stored.DateUtc);
        Assert.Equal("musk-thistle", stored.WeedId);
        Assert.Equal(38.5231, stored.Latitude);
        Assert.Equal(-99.30912, stored.Longitude);
        Assert.Equal(7.6, stored.AccuracyMeters);
        Assert.Equal("rosette", stored.GrowthStage);
        Assert.Equal("along the fence", stored.Notes);
        Assert.Equal([photo], stored.Photos);
        Assert.False(string.IsNullOrEmpty(stored.Uid));
    }

    [Fact]
    public void The_sighting_record_has_no_place_for_an_owner_parcel_or_address()
    {
        var names = typeof(Sighting).GetProperties().Select(p => p.Name.ToLowerInvariant()).ToList();
        Assert.DoesNotContain(names, n => n.Contains("owner") && n != "ownerid"); // OwnerId is the app account, unused in version 1
        Assert.DoesNotContain(names, n => n.Contains("parcel") || n.Contains("address") || n.Contains("landowner") || n.Contains("phone"));
        Assert.DoesNotContain(SightingExport.Columns, c => c.Contains("owner", StringComparison.OrdinalIgnoreCase) || c.Contains("parcel", StringComparison.OrdinalIgnoreCase) || c.Contains("address", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(91.0, 0.0)]
    [InlineData(-90.5, 0.0)]
    [InlineData(10.0, 181.0)]
    [InlineData(10.0, null)]
    [InlineData(null, -99.0)]
    [InlineData(double.NaN, 5.0)]
    public async Task A_position_must_be_a_whole_point_in_range(double? latitude, double? longitude)
    {
        await using var rig = new Rig();
        await Assert.ThrowsAsync<ArgumentException>(() => rig.Service.SaveAsync(new Sighting { Latitude = latitude, Longitude = longitude }));
        Assert.Empty(await rig.Service.ListAsync());
    }

    [Fact]
    public async Task A_sighting_without_a_point_keeps_no_accuracy_and_cannot_be_dated_in_the_future()
    {
        await using var rig = new Rig();
        var noPoint = new Sighting { AccuracyMeters = 12 };
        await rig.Service.SaveAsync(noPoint);
        Assert.Null(noPoint.AccuracyMeters);
        Assert.Equal(rig.Db.Clock.UtcNow, noPoint.DateUtc); // dated now when no date was given

        await Assert.ThrowsAsync<ArgumentException>(() => rig.Service.SaveAsync(new Sighting { DateUtc = rig.Db.Clock.UtcNow.AddDays(1) }));
    }

    [Fact]
    public async Task Photos_that_are_gone_are_left_out_and_reported()
    {
        await using var rig = new Rig();
        var kept = await rig.PhotoAsync();
        var sighting = new Sighting { Photos = [kept, "20260101-000000-deadbeef.jpg"] };

        var missing = await rig.Service.SaveAsync(sighting);

        Assert.Equal(["20260101-000000-deadbeef.jpg"], missing);
        Assert.Equal([kept], (await rig.Service.GetAsync(sighting.Id))!.Photos);
    }

    [Fact]
    public async Task Deleting_a_sighting_deletes_its_photos_unless_something_else_still_uses_them()
    {
        await using var rig = new Rig();
        var own = await rig.PhotoAsync();
        var sharedWithSighting = await rig.PhotoAsync();
        var sharedWithIdentification = await rig.PhotoAsync();
        var a = new Sighting { Photos = [own, sharedWithSighting, sharedWithIdentification] };
        var b = new Sighting { Photos = [sharedWithSighting] };
        await rig.Service.SaveAsync(a);
        await rig.Service.SaveAsync(b);
        await rig.Identifications.SaveAsync(new IdentificationRecord { Photos = [sharedWithIdentification], Organs = ["auto"] });

        await rig.Service.DeleteAsync(a.Id);

        Assert.False(rig.Photos.Exists(own));
        Assert.True(rig.Photos.Exists(sharedWithSighting));
        Assert.True(rig.Photos.Exists(sharedWithIdentification));
        Assert.Equal([b.Id], (await rig.Service.ListAsync()).Select(s => s.Id));
    }

    [Fact]
    public async Task A_regulated_photo_result_becomes_a_sighting_of_that_weed_with_its_photos()
    {
        await using var rig = new Rig();
        var identification = rig.Identifier(C("Carduus nutans", 0.82), C("Cirsium vulgare", 0.07));
        var photo = await rig.PhotoAsync();
        var view = await identification.SubmitAsync([new ChosenPhoto(photo)], 38.5, -99.3);
        Assert.Equal(IdentificationOutcome.Regulated, view.Match!.Outcome);

        var draft = await rig.Service.FromIdentificationAsync(view.Record.Id, identification, await rig.ListsAsync());

        Assert.NotNull(draft);
        Assert.Equal(0, draft.Id); // not saved until the user saves it
        Assert.Equal("musk-thistle", draft.WeedId);
        Assert.Equal("Musk thistle", draft.Name);
        Assert.Equal("Carduus nutans", draft.IdentifiedScientificName);
        Assert.Equal(0.82, draft.IdentificationScore);
        Assert.Equal(IdentificationOutcome.Regulated, draft.Outcome);
        Assert.Equal(view.Record.Id, draft.IdentificationId);
        Assert.Equal([photo], draft.Photos);
        Assert.Equal(38.5, draft.Latitude);
        Assert.Empty(await rig.Service.ListAsync());
    }

    [Fact]
    public async Task The_name_and_score_on_a_sighting_are_those_of_the_candidate_the_outcome_rests_on()
    {
        await using var rig = new Rig();
        // A plant that is not listed comes first; the regulated one is second.
        var identification = rig.Identifier(C("Helianthus annuus", 0.60), C("Carduus nutans", 0.30));
        var view = await identification.SubmitAsync([new ChosenPhoto(await rig.PhotoAsync())]);
        Assert.Equal(IdentificationOutcome.Possible, view.Match!.Outcome);

        var draft = await rig.Service.FromIdentificationAsync(view.Record.Id, identification, await rig.ListsAsync());

        Assert.Equal("musk-thistle", draft!.WeedId);
        Assert.Equal("Carduus nutans", draft.IdentifiedScientificName);
        Assert.Equal(0.30, draft.IdentificationScore);
        Assert.Equal(IdentificationOutcome.Possible, draft.Outcome);
        Assert.Null(draft.Latitude); // an identification made without a position gives the sighting none
    }

    [Fact]
    public async Task A_result_that_is_not_on_the_lists_keeps_the_services_name_and_links_to_no_list_entry()
    {
        await using var rig = new Rig();
        var identification = rig.Identifier(C("Helianthus annuus", 0.91));
        var view = await identification.SubmitAsync([new ChosenPhoto(await rig.PhotoAsync())]);
        var lists = await rig.ListsAsync();

        var draft = await rig.Service.FromIdentificationAsync(view.Record.Id, identification, lists);

        Assert.NotNull(draft);
        Assert.Null(draft.WeedId);
        Assert.Null(draft.FederalEntryId);
        Assert.Equal("Helianthus annuus", draft.Name);
        Assert.Equal(IdentificationOutcome.NotListed, draft.Outcome);
        Assert.Equal(SightingText.NotLinked, lists.StatusOf(draft));

        Assert.Null(await rig.Service.FromIdentificationAsync(987654, identification, lists));
    }

    [Fact]
    public async Task List_status_comes_from_the_loaded_lists_and_never_claims_more_than_they_say()
    {
        await using var rig = new Rig();
        var lists = await rig.ListsAsync();
        var federal = lists.FederalEntries.Values.First(e => e.Rank == "genus");

        Assert.Equal("State noxious weed", lists.StatusOf(new Sighting { WeedId = "musk-thistle" }));
        Assert.Equal("County-option noxious weed (Atchison County)", lists.StatusOf(new Sighting { WeedId = "bull-thistle" }));
        Assert.Equal("Federal quarantine", lists.StatusOf(new Sighting { FederalEntryId = federal.Id }));
        Assert.Equal(federal.ScientificName + " spp.", lists.NameOf(new Sighting { FederalEntryId = federal.Id }));
        Assert.Equal(SightingText.NotLinked, lists.StatusOf(new Sighting { Name = "Sunflower" }));
        Assert.Equal(SightingText.NotIdentified, lists.StatusOf(new Sighting()));
        Assert.Equal(SightingText.NotIdentified, lists.NameOf(new Sighting()));
        Assert.Equal("No longer in the loaded lists", lists.StatusOf(new Sighting { WeedId = "withdrawn-weed", Name = "Old name" }));
        Assert.Equal("Old name", lists.NameOf(new Sighting { WeedId = "withdrawn-weed", Name = "Old name" }));
        Assert.Equal("Carduus nutans", lists.ScientificNameOf(new Sighting { WeedId = "musk-thistle" }));
    }

    [Fact]
    public async Task The_csv_has_one_row_per_sighting_with_every_field_and_reads_back_exactly()
    {
        await using var rig = new Rig();
        var lists = await rig.ListsAsync();
        var when = new DateTime(2026, 5, 14, 15, 30, 0, DateTimeKind.Utc);
        var listed = new Sighting
        {
            Uid = "uid-1", DateUtc = when, WeedId = "musk-thistle", Name = "Musk thistle", IdentifiedScientificName = "Carduus nutans",
            IdentificationScore = 0.824, Outcome = IdentificationOutcome.Regulated, Latitude = 38.5231, Longitude = -99.30912, AccuracyMeters = 7.6,
            GrowthStage = "rosette", Notes = "By the gate, \"north\" side\nsecond line", SiteId = 4, Photos = ["a.jpg", "b.jpg"],
        };
        var bare = new Sighting { Uid = "uid-2", DateUtc = when.AddDays(-1) };

        var csv = SightingExport.Csv([listed, bare], lists, new Dictionary<int, string> { [4] = "North pasture" });
        var rows = ParseCsv(csv);

        Assert.Equal(3, rows.Count);
        Assert.Equal(SightingExport.Columns, rows[0]);
        Assert.All(rows, r => Assert.Equal(SightingExport.Columns.Count, r.Length));
        string Cell(int row, string column) => rows[row][SightingExport.Columns.ToList().IndexOf(column)];

        var local = when.ToLocalTime();
        Assert.Equal(local.ToString("yyyy-MM-dd"), Cell(1, "Date"));
        Assert.Equal(local.ToString("HH:mm"), Cell(1, "Time"));
        Assert.Equal("2026-05-14T15:30:00Z", Cell(1, "Recorded (UTC)"));
        Assert.Equal("Musk thistle", Cell(1, "Plant"));
        Assert.Equal("Carduus nutans", Cell(1, "Scientific name on the list"));
        Assert.Equal("State noxious weed", Cell(1, "List status"));
        Assert.Equal("Regulated weed in Kansas", Cell(1, "Photo identification result"));
        Assert.Equal("Carduus nutans", Cell(1, "Identified as"));
        Assert.Equal("82", Cell(1, "Confidence (%)"));
        // The same rule as on screen: halves round up, and it never reads 100.
        Assert.Equal(83, IdentificationText.PercentNumber(0.825));
        Assert.Equal(99, IdentificationText.PercentNumber(0.999));
        Assert.Equal(99, IdentificationText.PercentNumber(1.0));
        Assert.Equal(0, IdentificationText.PercentNumber(0.0));
        Assert.Equal("38.523100", Cell(1, "Latitude"));
        Assert.Equal("-99.309120", Cell(1, "Longitude"));
        Assert.Equal("8", Cell(1, "Accuracy (m)"));
        Assert.Equal("rosette", Cell(1, "Growth stage"));
        Assert.Equal("By the gate, \"north\" side\nsecond line", Cell(1, "Notes"));
        Assert.Equal("North pasture", Cell(1, "Site"));
        Assert.Equal("a.jpg; b.jpg", Cell(1, "Photos"));
        Assert.Equal("uid-1", Cell(1, "Record id"));

        Assert.Equal(SightingText.NotIdentified, Cell(2, "Plant"));
        Assert.Equal(SightingText.NotIdentified, Cell(2, "List status"));
        Assert.All(new[] { "Latitude", "Longitude", "Accuracy (m)", "Notes", "Site", "Photos", "Confidence (%)", "Photo identification result" }, c => Assert.Equal("", Cell(2, c)));
    }

    [Fact]
    public async Task Csv_numbers_use_a_full_stop_whatever_the_devices_language()
    {
        await using var rig = new Rig();
        var lists = await rig.ListsAsync();
        var before = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            var csv = SightingExport.Csv([new Sighting { Uid = "u", DateUtc = DateTime.UtcNow, Latitude = 38.5, Longitude = -99.25, IdentificationScore = 0.5 }], lists, new Dictionary<int, string>());
            Assert.Contains(",38.500000,-99.250000,", csv);
            Assert.DoesNotContain("38,5", csv);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData("=HYPERLINK(\"http://x\")")]
    [InlineData("+1+1")]
    [InlineData("-2+3")]
    [InlineData("@SUM(A1)")]
    public async Task Text_typed_by_the_user_cannot_be_read_as_a_spreadsheet_formula(string typed)
    {
        await using var rig = new Rig();
        var lists = await rig.ListsAsync();
        var csv = SightingExport.Csv([new Sighting { Uid = "u", DateUtc = DateTime.UtcNow, Name = typed, Notes = typed, GrowthStage = typed, Latitude = -1.5, Longitude = -2.5 }], lists, new Dictionary<int, string> { });
        var row = ParseCsv(csv)[1];
        var columns = SightingExport.Columns.ToList();

        Assert.Equal("'" + typed, row[columns.IndexOf("Plant")]);
        Assert.Equal("'" + typed, row[columns.IndexOf("Notes")]);
        Assert.Equal("'" + typed, row[columns.IndexOf("Growth stage")]);
        // Negative coordinates are numbers and stay numbers.
        Assert.Equal("-1.500000", row[columns.IndexOf("Latitude")]);
        Assert.Equal("-2.500000", row[columns.IndexOf("Longitude")]);
    }

    [Fact]
    public void The_csv_file_is_utf8_with_a_byte_order_mark_and_has_a_dated_name()
    {
        var bytes = SightingExport.CsvBytes("Plant\r\nBlé\r\n");
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes.Take(3));
        Assert.Equal("Plant\r\nBlé\r\n", Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
        Assert.Equal("kansas-weed-sightings-20260514-0930.csv", SightingExport.FileName(new DateTime(2026, 5, 14, 9, 30, 0), "csv"));
    }

    [Fact]
    public async Task The_zip_holds_the_csv_and_each_photo_once_and_counts_missing_ones()
    {
        await using var rig = new Rig();
        var lists = await rig.ListsAsync();
        var a = await rig.PhotoAsync();
        var b = await rig.PhotoAsync();
        var sightings = new[]
        {
            new Sighting { Uid = "1", DateUtc = DateTime.UtcNow, Photos = [a, b] },
            new Sighting { Uid = "2", DateUtc = DateTime.UtcNow, Photos = [a, "gone.jpg"] },
        };
        var csv = SightingExport.Csv(sightings, lists, new Dictionary<int, string>());

        using var target = new MemoryStream();
        var missing = await SightingExport.ZipAsync(target, csv, sightings, rig.Photos);

        Assert.Equal(1, missing);
        target.Position = 0;
        using var archive = new ZipArchive(target, ZipArchiveMode.Read);
        Assert.Equal(new[] { "photos/" + a, "photos/" + b, "sightings.csv" }.Order(), archive.Entries.Select(e => e.FullName).Order());
        using var reader = new StreamReader(archive.GetEntry("sightings.csv")!.Open());
        Assert.Equal(csv, await reader.ReadToEndAsync());
        Assert.True(archive.GetEntry("photos/" + a)!.Length > 0);
    }

    [Fact]
    public void Photos_on_an_unsaved_screen_are_listed_until_released()
    {
        var pending = new PendingPhotos();
        pending.Add("a.jpg");
        pending.Add("A.JPG");
        pending.Add("b.jpg");
        Assert.Equal(2, pending.Snapshot().Count);
        pending.Remove("a.jpg");
        Assert.Equal(["b.jpg"], pending.Snapshot());
    }
}

public sealed class CountyOptionWordingTests
{
    private static CandidateMatch Weed(string name, double score) => new(new Candidate(name, null, null, null, [], score), MatchKind.Weed, WeedId: "bull-thistle");

    [Fact]
    public void A_county_option_weed_is_said_to_be_one_with_its_county_under_the_fixed_headline()
    {
        var lead = Weed("Cirsium vulgare", 0.8);
        var result = new MatchResult(IdentificationOutcome.Regulated, [lead]);

        Assert.Equal("Regulated weed in Kansas", result.Headline); // the three headlines never change
        var county = IdentificationText.Explain(result, "Pl@ntNet", _ => "Bull thistle", _ => "Atchison");
        Assert.Contains("the county-option noxious weed list (Atchison County), not the statewide noxious weed list", county);
        Assert.Contains("as Bull thistle", county);
        Assert.Equal("County-option noxious weed (Atchison County): Bull thistle", IdentificationText.StatusOf(lead, "Bull thistle", "Atchison"));
        Assert.Equal("County-option noxious weed: Bull thistle", IdentificationText.StatusOf(lead, "Bull thistle", ""));

        // A state noxious weed keeps the plain wording.
        var state = IdentificationText.Explain(result, "Pl@ntNet", _ => "Musk thistle", _ => null);
        Assert.Contains("which is on the Kansas list as Musk thistle", state);
        Assert.Equal("On the Kansas list: Musk thistle", IdentificationText.StatusOf(lead, "Musk thistle"));
    }
}
