using System.Net;
using System.Text;
using KansasWeedId.Core.Identification;
using KansasWeedId.Core.Settings;
using KansasWeedId.Core.Storage;

namespace KansasWeedId.Core.Tests;

/// <summary>Answers HTTP requests from a script, and remembers what was asked.</summary>
public sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<(Uri Address, string Body, string? ContentType)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : Encoding.Latin1.GetString(await request.Content.ReadAsByteArrayAsync(cancellationToken));
        Requests.Add((request.RequestUri!, body, request.Content?.Headers.ContentType?.MediaType));
        return respond(request);
    }

    public static HttpResponseMessage Reply(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}

public sealed class PlantNetIdentifierTests
{
    private const string Key = "test-key-not-real";

    private static string Saved(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", name));

    private static PhotoInput Photo(string name = "a.jpg", string organ = "auto", string type = "image/jpeg") =>
        new(name, type, () => Task.FromResult<Stream>(new MemoryStream([1, 2, 3, 4])), organ);

    private static (PlantNetIdentifier Identifier, FakeHttp Http) Build(Func<HttpRequestMessage, HttpResponseMessage> respond, string? key = Key)
    {
        var http = new FakeHttp(respond);
        return (new PlantNetIdentifier(new HttpClient(http), () => Task.FromResult(key)), http);
    }

    [Fact]
    public async Task A_real_saved_reply_is_read_into_candidates()
    {
        // plantnet-200.json is a reply captured from the live service.
        var (identifier, _) = Build(_ => FakeHttp.Reply(HttpStatusCode.OK, Saved("plantnet-200.json")));
        var result = await identifier.IdentifyAsync(new IdentifyRequest([Photo()]));

        Assert.Equal(IdentifyStatus.Success, result.Status);
        Assert.Equal(("plantnet", "k-world-flora", "2026-03-20 (7.5)", 497), (result.Provider, result.Project, result.ModelVersion, result.RemainingRequests));
        Assert.Equal(["Tilia × europaea", "Convolvulus arvensis", "Styrax japonicus"], result.Candidates.Select(c => c.ScientificName));
        var bindweed = result.Candidates[1];
        Assert.Equal(("L.", "Convolvulus", "Convolvulaceae", 0.00629), (bindweed.Authorship, bindweed.Genus, bindweed.Family, bindweed.Score));
        Assert.Equal(["Wild morning glory", "Field bindweed", "Small bindweed"], bindweed.CommonNames);
        Assert.True(result.Candidates[0].Score >= result.Candidates[1].Score);
    }

    [Fact]
    public async Task The_request_is_what_the_plantnet_documentation_asks_for()
    {
        var (identifier, http) = Build(_ => FakeHttp.Reply(HttpStatusCode.OK, Saved("plantnet-200.json")));
        await identifier.IdentifyAsync(new IdentifyRequest([Photo("leaf.jpg", "leaf"), Photo("bloom.png", "flower", "image/png"), Photo("odd.jpg", "petal")], Project: "k-north-central-u-s-a", MaxResults: 3));

        var (address, body, contentType) = Assert.Single(http.Requests);
        Assert.Equal("https://my-api.plantnet.org/v2/identify/k-north-central-u-s-a", address.GetLeftPart(UriPartial.Path));
        Assert.Contains("nb-results=3", address.Query);
        Assert.Contains("lang=en", address.Query);
        Assert.Contains("api-key=" + Key, address.Query);
        Assert.Equal("multipart/form-data", contentType);
        // Three "images" parts, then one "organs" part per photo in the same order; an unknown organ becomes "auto".
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(body, "name=images").Count);
        Assert.Contains("filename=leaf.jpg", body);
        Assert.Contains("image/png", body);
        var organs = System.Text.RegularExpressions.Regex.Matches(body, "name=organs\r\n\r\n(\\w+)").Select(m => m.Groups[1].Value);
        Assert.Equal(["leaf", "flower", "auto"], organs);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, IdentifyStatus.NoMatch, false)]
    [InlineData(HttpStatusCode.Unauthorized, IdentifyStatus.Unauthorized, false)]
    [InlineData(HttpStatusCode.TooManyRequests, IdentifyStatus.QuotaExceeded, true)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, IdentifyStatus.BadImage, false)]
    [InlineData(HttpStatusCode.UnsupportedMediaType, IdentifyStatus.BadImage, false)]
    [InlineData(HttpStatusCode.InternalServerError, IdentifyStatus.ProviderError, true)]
    [InlineData(HttpStatusCode.BadGateway, IdentifyStatus.ProviderError, true)]
    public async Task Each_kind_of_reply_becomes_a_clear_status(HttpStatusCode code, IdentifyStatus expected, bool retryLater)
    {
        var (identifier, _) = Build(_ => FakeHttp.Reply(code, Saved("plantnet-404.json")));
        var result = await identifier.IdentifyAsync(new IdentifyRequest([Photo()]));
        Assert.Equal(expected, result.Status);
        Assert.Equal(retryLater, result.CanRetryLater);
        Assert.Empty(result.Candidates);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
        Assert.DoesNotContain(Key, result.Message);
    }

    [Fact]
    public async Task No_signal_is_reported_as_offline_without_leaking_the_key()
    {
        var (identifier, _) = Build(_ => throw new HttpRequestException($"No such host. (my-api.plantnet.org) api-key={Key}"));
        var result = await identifier.IdentifyAsync(new IdentifyRequest([Photo()]));
        Assert.Equal(IdentifyStatus.Offline, result.Status);
        Assert.True(result.CanRetryLater);
        Assert.DoesNotContain(Key, result.Message);

        var (timedOut, _) = Build(_ => throw new TaskCanceledException("timeout"));
        Assert.Equal(IdentifyStatus.Offline, (await timedOut.IdentifyAsync(new IdentifyRequest([Photo()]))).Status);
    }

    [Fact]
    public async Task Nothing_is_sent_without_a_key_or_with_too_many_photos()
    {
        var (noKey, http1) = Build(_ => FakeHttp.Reply(HttpStatusCode.OK, "{}"), key: null);
        Assert.Equal(IdentifyStatus.NoApiKey, (await noKey.IdentifyAsync(new IdentifyRequest([Photo()]))).Status);
        Assert.Empty(http1.Requests);

        var (identifier, http2) = Build(_ => FakeHttp.Reply(HttpStatusCode.OK, "{}"));
        Assert.Equal(IdentifyStatus.BadImage, (await identifier.IdentifyAsync(new IdentifyRequest(Enumerable.Range(0, 6).Select(i => Photo($"{i}.jpg")).ToList()))).Status);
        Assert.Equal(IdentifyStatus.BadImage, (await identifier.IdentifyAsync(new IdentifyRequest([]))).Status);
        Assert.Empty(http2.Requests);
        Assert.Equal(5, identifier.MaxPhotos);
    }

    [Fact]
    public async Task An_unreadable_or_empty_reply_is_not_treated_as_an_identification()
    {
        var (garbled, _) = Build(_ => FakeHttp.Reply(HttpStatusCode.OK, "<html>gateway</html>"));
        Assert.Equal(IdentifyStatus.ProviderError, (await garbled.IdentifyAsync(new IdentifyRequest([Photo()]))).Status);
        var (empty, _) = Build(_ => FakeHttp.Reply(HttpStatusCode.OK, "{\"results\":[]}"));
        Assert.Equal(IdentifyStatus.NoMatch, (await empty.IdentifyAsync(new IdentifyRequest([Photo()]))).Status);
    }
}

public sealed class WeedMatcherTests
{
    private static Candidate C(string name, double score, params string[] common) =>
        new(name, null, name.Split(' ')[0], null, common, score);

    private static async Task<MatchResult> Match(params Candidate[] candidates)
    {
        await using var t = new TestDatabase();
        return await new WeedMatcher(t.Reference()).MatchAsync(candidates);
    }

    [Fact]
    public async Task A_confident_first_choice_that_is_a_listed_weed_is_reported_as_regulated()
    {
        var result = await Match(C("Carduus nutans", 0.82, "Musk thistle"), C("Cirsium vulgare", 0.07), C("Onopordum acanthium", 0.03));
        Assert.Equal(IdentificationOutcome.Regulated, result.Outcome);
        Assert.Equal("Regulated weed in Kansas", result.Headline);
        Assert.Equal((MatchKind.Weed, "musk-thistle", false), (result.Lead!.Kind, result.Lead.WeedId, result.Lead.Uncertain));
        // The other candidates are matched too: bull thistle is on the list, Scotch thistle is not.
        Assert.Equal([MatchKind.Weed, MatchKind.Weed, MatchKind.None], result.Candidates.Select(c => c.Kind));
        Assert.Equal("bull-thistle", result.Candidates[1].WeedId);
    }

    [Theory]
    [InlineData("Lepidium draba", "hoary-cress")]
    [InlineData("Cardaria draba", "hoary-cress")]
    [InlineData("Rhaponticum repens", "russian-knapweed")]
    [InlineData("Acroptilon repens", "russian-knapweed")]
    [InlineData("Euphorbia esula", "leafy-spurge")]
    [InlineData("Euphorbia virgata", "leafy-spurge")]
    [InlineData("Elymus repens", "quackgrass")]
    [InlineData("Centaurea stoebe", "spotted-knapweed")]
    [InlineData("Bothriochloa bladhii", "caucasian-bluestem")]
    [InlineData("Lonicera maackii", "amur-honeysuckle")]
    [InlineData("LESPEDEZA  CUNEATA", "sericea-lespedeza")]
    public async Task Accepted_names_and_synonyms_reach_the_weed(string name, string weedId)
    {
        var result = await Match(C(name, 0.9));
        Assert.Equal(IdentificationOutcome.Regulated, result.Outcome);
        Assert.Equal(weedId, result.Lead!.WeedId);
    }

    [Fact]
    public async Task A_low_score_or_a_lower_place_is_only_a_possible_match()
    {
        var low = await Match(C("Carduus nutans", 0.31), C("Cirsium altissimum", 0.2));
        Assert.Equal(IdentificationOutcome.Possible, low.Outcome);
        Assert.Equal("Possible match, confirm by description", low.Headline);
        Assert.Equal("musk-thistle", low.Lead!.WeedId);

        var second = await Match(C("Cirsium altissimum", 0.6), C("Cirsium arvense", 0.3), C("Cirsium undulatum", 0.05));
        Assert.Equal(IdentificationOutcome.Possible, second.Outcome);
        Assert.Equal("canada-thistle", second.Lead!.WeedId);
        Assert.Equal(MatchKind.None, second.Candidates[0].Kind);

        // Exactly at the threshold counts as confident; just under does not.
        Assert.Equal(IdentificationOutcome.Regulated, (await Match(C("Carduus nutans", WeedMatcher.StrongScore))).Outcome);
        Assert.Equal(IdentificationOutcome.Possible, (await Match(C("Carduus nutans", WeedMatcher.StrongScore - 0.01))).Outcome);
    }

    [Theory]
    [InlineData("Pueraria montana", "kudzu")]          // species rank; the regulated plant is a variety
    [InlineData("Centaurea maculosa", "spotted-knapweed")] // a misapplied name
    [InlineData("Leuzea repens", "russian-knapweed")]
    public async Task An_uncertain_name_is_never_reported_as_regulated_however_confident_the_service(string name, string weedId)
    {
        var result = await Match(C(name, 0.97));
        Assert.Equal(IdentificationOutcome.Possible, result.Outcome);
        Assert.Equal((weedId, true), (result.Lead!.WeedId, result.Lead.Uncertain));
        Assert.False(string.IsNullOrWhiteSpace(result.Lead.Note));
    }

    [Fact]
    public async Task A_plant_that_is_not_listed_says_so_and_shows_what_the_service_thinks()
    {
        var result = await Match(C("Helianthus annuus", 0.93, "Common sunflower"), C("Helianthus petiolaris", 0.04));
        Assert.Equal(IdentificationOutcome.NotListed, result.Outcome);
        Assert.Equal("Not on the regulated lists", result.Headline);
        Assert.Equal("Helianthus annuus", result.Lead!.Candidate.ScientificName);
        Assert.All(result.Candidates, c => Assert.False(c.IsRegulated));

        // Look-alikes that are not on the list stay off it.
        Assert.Equal(IdentificationOutcome.NotListed, (await Match(C("Bothriochloa ischaemum", 0.9), C("Dipsacus sativus", 0.05))).Outcome);
    }

    [Fact]
    public async Task Federal_species_and_whole_genera_are_matched_and_excepted_species_are_not()
    {
        var cogon = await Match(C("Imperata cylindrica", 0.88, "Cogongrass"));
        Assert.Equal(IdentificationOutcome.Regulated, cogon.Outcome);
        Assert.Equal((MatchKind.Federal, "fed-imperata-cylindrica"), (cogon.Lead!.Kind, cogon.Lead.FederalEntryId));

        // Japanese dodder: the whole genus Cuscuta is regulated and this species is not excepted.
        var dodder = await Match(C("Cuscuta japonica", 0.7));
        Assert.Equal(IdentificationOutcome.Regulated, dodder.Outcome);
        Assert.Equal((MatchKind.FederalGenus, "fed-cuscuta"), (dodder.Lead!.Kind, dodder.Lead.FederalEntryId));
        Assert.Contains("whole genus Cuscuta", dodder.Lead.Note);

        // Field dodder is one of the species the order leaves out.
        var field = await Match(C("Cuscuta campestris", 0.9));
        Assert.Equal(IdentificationOutcome.NotListed, field.Outcome);
        Assert.Equal(MatchKind.FederalException, field.Candidates[0].Kind);
        Assert.Contains("does not cover it", field.Candidates[0].Note);
        // So is a species known to ITIS under another name of an excepted one.
        Assert.Equal(MatchKind.FederalException, (await Match(C("Cuscuta subinclusa", 0.9))).Candidates[0].Kind);

        Assert.Equal(MatchKind.FederalGenus, (await Match(C("Striga asiatica", 0.9))).Lead!.Kind);
        // Prosopis is listed species by species, so an unlisted mesquite is not regulated.
        Assert.Equal(IdentificationOutcome.NotListed, (await Match(C("Prosopis glandulosa", 0.9))).Outcome);
        // A federal subspecies returned at species rank is only a possible match.
        Assert.Equal(IdentificationOutcome.Possible, (await Match(C("Setaria pumila", 0.95))).Outcome);
    }

    [Fact]
    public async Task A_variety_of_a_listed_species_is_matched_through_its_species()
    {
        var result = await Match(C("Cirsium arvense var. horridum", 0.8), C("Carduus nutans subsp. made-up", 0.1));
        Assert.Equal("canada-thistle", result.Lead!.WeedId);
        Assert.Equal("musk-thistle", result.Candidates[1].WeedId);
        Assert.Contains("Matched through the species Carduus nutans", result.Candidates[1].Note);
    }

    [Fact]
    public async Task Only_the_top_three_are_shown_and_no_candidates_means_not_listed()
    {
        var many = await Match(C("A b", 0.1), C("C d", 0.5), C("E f", 0.2), C("Carduus nutans", 0.05), C("G h", 0.3));
        Assert.Equal(["C d", "G h", "E f"], many.Candidates.Select(c => c.Candidate.ScientificName));
        Assert.Equal(IdentificationOutcome.NotListed, many.Outcome);

        var none = await Match();
        Assert.Equal(IdentificationOutcome.NotListed, none.Outcome);
        Assert.Null(none.Lead);
    }
}

public sealed class IdentificationServiceTests
{
    private sealed class ScriptedIdentifier : IPlantIdentifier
    {
        public Queue<IdentifyResult> Replies { get; } = new();
        public List<IdentifyRequest> Requests { get; } = [];
        public string Name => "fake";
        public string DisplayName => "Fake";
        public int MaxPhotos => 5;
        public IReadOnlyList<string> Organs => ["auto", "leaf", "flower"];

        public Task<IdentifyResult> IdentifyAsync(IdentifyRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(Replies.Dequeue());
        }
    }

    private sealed class MemoryPhotos : IPhotoStore
    {
        public Dictionary<string, byte[]> Files { get; } = [];
        public Task<string> SaveAsync(Stream photo)
        {
            using var copy = new MemoryStream();
            photo.CopyTo(copy);
            var name = $"{Files.Count + 1}.jpg";
            Files[name] = copy.ToArray();
            return Task.FromResult(name);
        }
        public IReadOnlyList<string> List() => Files.Keys.ToList();
        public Task<Stream> OpenAsync(string fileName) => Task.FromResult<Stream>(new MemoryStream(Files[fileName]));
        public string PathOf(string fileName) => fileName;
        public bool Exists(string fileName) => Files.ContainsKey(fileName);
        public void Delete(string fileName) => Files.Remove(fileName);
    }

    private static IdentifyResult Success(params Candidate[] candidates) => new(IdentifyStatus.Success, candidates, "fake", "all", "v1", 400);

    private static (IdentificationService Service, ScriptedIdentifier Identifier, MemoryPhotos Photos, SqliteIdentificationRepository Repository, AppSettings Settings) Build(TestDatabase t)
    {
        var identifier = new ScriptedIdentifier();
        var photos = new MemoryPhotos { Files = { ["a.jpg"] = [1], ["b.jpg"] = [2] } };
        var repository = new SqliteIdentificationRepository(t.Database, t.Clock);
        var settings = new AppSettings(new InMemorySettingsStore(), new InMemorySecretStore());
        return (new IdentificationService(identifier, new WeedMatcher(t.Reference()), repository, photos, settings, t.Clock), identifier, photos, repository, settings);
    }

    [Fact]
    public async Task A_successful_identification_is_stored_with_its_outcome()
    {
        await using var t = new TestDatabase();
        var (service, identifier, _, repository, settings) = Build(t);
        settings.PlantNetProject = "k-north-central-u-s-a";
        identifier.Replies.Enqueue(Success(new Candidate("Carduus nutans", "L.", "Carduus", "Asteraceae", ["Musk thistle"], 0.81), new Candidate("Cirsium vulgare", null, null, null, [], 0.1)));

        var view = await service.SubmitAsync([new ChosenPhoto("a.jpg", "flower"), new ChosenPhoto("b.jpg", "leaf")], 38.5, -99.3);

        Assert.Equal(IdentificationOutcome.Regulated, view.Match!.Outcome);
        var request = Assert.Single(identifier.Requests);
        Assert.Equal("k-north-central-u-s-a", request.Project);
        Assert.Equal(["flower", "leaf"], request.Photos.Select(p => p.Organ));

        var stored = Assert.Single(await repository.ListAsync());
        Assert.Equal((IdentificationStatus.Done, IdentificationOutcome.Regulated, "musk-thistle", "Carduus nutans", 0.81, "fake", 1),
            (stored.Status, stored.Outcome, stored.MatchedWeedId, stored.BestScientificName, stored.BestScore, stored.Provider, stored.Attempts));
        Assert.Equal((38.5, -99.3), (stored.Latitude, stored.Longitude));
        Assert.Equal(t.Clock.UtcNow, stored.CompletedUtc);

        // The stored result can be shown again later without calling the service.
        var again = await service.ViewAsync(stored);
        Assert.Equal(IdentificationOutcome.Regulated, again.Match!.Outcome);
        Assert.Equal(["Carduus nutans", "Cirsium vulgare"], again.Match.Candidates.Select(c => c.Candidate.ScientificName));
        Assert.Equal(["Musk thistle"], again.Match.Candidates[0].Candidate.CommonNames);
        Assert.Single(identifier.Requests);
    }

    [Fact]
    public async Task With_no_signal_the_photo_is_queued_and_sent_later()
    {
        await using var t = new TestDatabase();
        var (service, identifier, _, repository, _) = Build(t);
        identifier.Replies.Enqueue(new IdentifyResult(IdentifyStatus.Offline, [], "fake", Message: "The identification service could not be reached."));

        var view = await service.SubmitAsync([new ChosenPhoto("a.jpg")]);
        Assert.True(view.IsWaiting);
        Assert.Null(view.Match);
        Assert.Equal("The identification service could not be reached.", view.Message);
        Assert.Single(await repository.ListWaitingAsync());

        // Still no signal: it stays queued, and the queue stops at the first failure.
        await service.SubmitAsyncQueued(identifier, "b.jpg");
        identifier.Replies.Enqueue(new IdentifyResult(IdentifyStatus.Offline, [], "fake", Message: "offline"));
        var retry = await service.RetryWaitingAsync();
        Assert.Single(retry);
        Assert.Equal(2, (await repository.ListWaitingAsync()).Count);

        // Signal is back: both are sent, oldest first.
        identifier.Replies.Enqueue(Success(new Candidate("Helianthus annuus", null, null, null, [], 0.9)));
        identifier.Replies.Enqueue(Success(new Candidate("Cirsium arvense", null, null, null, [], 0.7)));
        var sent = await service.RetryWaitingAsync();
        Assert.Equal([IdentificationOutcome.NotListed, IdentificationOutcome.Regulated], sent.Select(v => v.Match!.Outcome));
        Assert.Empty(await repository.ListWaitingAsync());
        var first = (await repository.ListAsync()).Single(r => r.Photos[0] == "a.jpg");
        Assert.Equal(3, first.Attempts);
    }

    [Fact]
    public async Task Other_failures_are_recorded_with_what_to_do()
    {
        await using var t = new TestDatabase();
        var (service, identifier, photos, repository, _) = Build(t);

        identifier.Replies.Enqueue(new IdentifyResult(IdentifyStatus.NoMatch, [], "fake", Message: "Pl@ntNet did not recognise a plant in the photos."));
        var noPlant = await service.SubmitAsync([new ChosenPhoto("a.jpg")]);
        Assert.Equal((IdentificationStatus.Done, IdentificationOutcome.None), (noPlant.Record.Status, noPlant.Record.Outcome));
        Assert.Null(noPlant.Match);

        // The service will not take these photos: the request cannot be sent again as it is.
        identifier.Replies.Enqueue(new IdentifyResult(IdentifyStatus.BadImage, [], "fake", Message: "Pl@ntNet could not use these photos."));
        var rejected = await service.SubmitAsync([new ChosenPhoto("a.jpg")]);
        Assert.True(rejected.IsRejected);
        Assert.Empty(await repository.ListWaitingAsync());

        identifier.Replies.Enqueue(new IdentifyResult(IdentifyStatus.QuotaExceeded, [], "fake", Message: "Today's allowance is used up."));
        Assert.True((await service.SubmitAsync([new ChosenPhoto("a.jpg")])).IsWaiting);

        // A queued request whose photo has gone is failed without calling the service.
        var before = identifier.Requests.Count;
        photos.Files.Remove("a.jpg");
        var gone = await service.RetryWaitingAsync();
        Assert.Equal(IdentificationStatus.Failed, Assert.Single(gone).Record.Status);
        Assert.Equal(before, identifier.Requests.Count);

        await Assert.ThrowsAsync<ArgumentException>(() => service.SubmitAsync([]));
        await Assert.ThrowsAsync<ArgumentException>(() => service.SubmitAsync(Enumerable.Range(0, 6).Select(_ => new ChosenPhoto("b.jpg")).ToList()));
        Assert.Equal(3, (await repository.ListAsync()).Count);
    }

    [Fact]
    public async Task Deleting_a_request_removes_its_photos_unless_a_sighting_uses_them()
    {
        await using var t = new TestDatabase();
        var (service, identifier, photos, repository, _) = Build(t);
        identifier.Replies.Enqueue(Success(new Candidate("Helianthus annuus", null, null, null, [], 0.9)));
        var view = await service.SubmitAsync([new ChosenPhoto("a.jpg"), new ChosenPhoto("b.jpg")]);

        await service.DeleteAsync(view.Record, photosStillInUse: ["b.jpg"]);
        Assert.Empty(await repository.ListAsync());
        Assert.Equal(["b.jpg"], photos.Files.Keys);
    }
}

internal static class IdentificationServiceTestExtensions
{
    /// <summary>Queues one more request while the scripted service is still offline.</summary>
    public static async Task SubmitAsyncQueued(this IdentificationService service, IPlantIdentifier identifier, string photo)
    {
        if (identifier is not null && identifier.GetType().GetProperty("Replies")?.GetValue(identifier) is Queue<IdentifyResult> replies)
            replies.Enqueue(new IdentifyResult(IdentifyStatus.Offline, [], "fake", Message: "offline"));
        await service.SubmitAsync([new ChosenPhoto(photo)]);
    }
}

public sealed class BuiltInKeyTests
{
    [Fact]
    public async Task A_key_typed_in_settings_wins_over_the_one_built_into_the_app()
    {
        var secrets = new InMemorySecretStore();
        var settings = new AppSettings(new InMemorySettingsStore(), secrets, builtInPlantNetApiKey: " built-in ");
        Assert.True(settings.HasBuiltInPlantNetApiKey);
        Assert.Equal("built-in", await settings.GetPlantNetApiKeyAsync());
        Assert.Null(await settings.GetStoredPlantNetApiKeyAsync());

        await settings.SetPlantNetApiKeyAsync("typed");
        Assert.Equal("typed", await settings.GetPlantNetApiKeyAsync());
        await settings.SetPlantNetApiKeyAsync(null);
        Assert.Equal("built-in", await settings.GetPlantNetApiKeyAsync());

        var none = new AppSettings(new InMemorySettingsStore(), new InMemorySecretStore(), builtInPlantNetApiKey: "  ");
        Assert.False(none.HasBuiltInPlantNetApiKey);
        Assert.Null(await none.GetPlantNetApiKeyAsync());
    }
}

/// <summary>Checks added after an independent review of photo identification.</summary>
public sealed class IdentificationReviewTests
{
    private sealed class Scripted(params Func<IdentifyResult>[] replies) : IPlantIdentifier
    {
        private readonly Queue<Func<IdentifyResult>> _replies = new(replies);
        public int Calls { get; private set; }
        public string Name => "fake";
        public string DisplayName => "Fake";
        public int MaxPhotos => 5;
        public IReadOnlyList<string> Organs => ["auto"];
        public void Then(Func<IdentifyResult> reply) => _replies.Enqueue(reply);

        public Task<IdentifyResult> IdentifyAsync(IdentifyRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(_replies.Dequeue()());
        }
    }

    private static IdentifyResult Reply(IdentifyStatus status, string message = "message") => new(status, [], "fake", Message: message);

    private static IdentifyResult Found(string name, double score = 0.9) => new(IdentifyStatus.Success, [new Candidate(name, null, null, null, [], score)], "fake", "all");

    private static Candidate C(string name, double score) => new(name, null, null, null, [], score);

    private static (IdentificationService Service, SqliteIdentificationRepository Repository, FilePhotoStore Photos, string[] Files) Build(TestDatabase t, IPlantIdentifier identifier, int photoCount = 3)
    {
        var dir = Path.Combine(Path.GetDirectoryName(t.DbPath)!, "photos");
        var photos = new FilePhotoStore(dir);
        var files = Enumerable.Range(0, photoCount).Select(_ => photos.SaveAsync(new MemoryStream(TestImages.Jpeg())).GetAwaiter().GetResult()).ToArray();
        var repository = new SqliteIdentificationRepository(t.Database, t.Clock);
        var service = new IdentificationService(identifier, new WeedMatcher(t.Reference()), repository, photos, new AppSettings(new InMemorySettingsStore(), new InMemorySecretStore()), t.Clock);
        return (service, repository, photos, files);
    }

    [Fact]
    public async Task A_refused_key_keeps_every_photo_queued_until_the_key_is_fixed()
    {
        await using var t = new TestDatabase();
        var identifier = new Scripted(() => Reply(IdentifyStatus.Offline), () => Reply(IdentifyStatus.Offline), () => Reply(IdentifyStatus.Offline));
        var (service, repository, _, files) = Build(t, identifier);
        foreach (var file in files) await service.SubmitAsync([new ChosenPhoto(file)]);
        Assert.Equal(3, (await repository.ListWaitingAsync()).Count);

        // Back in signal, but the key saved in Settings is wrong. Only the first request is tried; none is lost.
        identifier.Then(() => Reply(IdentifyStatus.Unauthorized, "Pl@ntNet refused the API key. Check the key in Settings."));
        var refused = await service.RetryWaitingAsync();
        Assert.True(Assert.Single(refused).IsWaiting);
        Assert.Contains("Settings", refused[0].Message);
        Assert.Equal(3, (await repository.ListWaitingAsync()).Count);
        Assert.DoesNotContain(await repository.ListAsync(), r => r.Status == IdentificationStatus.Failed);

        // The key is corrected: all three are sent.
        identifier.Then(() => Found("Carduus nutans"));
        identifier.Then(() => Found("Helianthus annuus"));
        identifier.Then(() => Found("Cirsium arvense"));
        var sent = await service.RetryWaitingAsync();
        Assert.Equal(3, sent.Count(v => v.IsDone));
        Assert.Empty(await repository.ListWaitingAsync());

        // The same holds for a missing key and for a flora name the service does not accept.
        Assert.True(Reply(IdentifyStatus.NoApiKey).NeedsSettings);
        Assert.True(Reply(IdentifyStatus.SettingsProblem).NeedsSettings);
        Assert.False(Reply(IdentifyStatus.Offline).NeedsSettings);
    }

    [Fact]
    public async Task One_request_the_service_keeps_failing_on_does_not_hold_up_the_rest()
    {
        await using var t = new TestDatabase();
        var identifier = new Scripted(() => Reply(IdentifyStatus.Offline), () => Reply(IdentifyStatus.Offline));
        var (service, repository, _, files) = Build(t, identifier, 2);
        await service.SubmitAsync([new ChosenPhoto(files[0])]);
        await service.SubmitAsync([new ChosenPhoto(files[1])]);

        identifier.Then(() => Reply(IdentifyStatus.ProviderError, "Pl@ntNet answered with an error (500)."));
        identifier.Then(() => Found("Carduus nutans"));
        var views = await service.RetryWaitingAsync();
        Assert.Equal([true, false], views.Select(v => v.IsWaiting));
        Assert.Equal(files[0], Assert.Single(await repository.ListWaitingAsync()).Photos[0]);
    }

    [Fact]
    public async Task An_identifier_that_throws_leaves_the_request_queued_and_is_not_sent_twice()
    {
        await using var t = new TestDatabase();
        var identifier = new Scripted(() => throw new InvalidOperationException("WebException: no network"));
        var (service, repository, _, files) = Build(t, identifier, 1);

        var view = await service.SubmitAsync([new ChosenPhoto(files[0])]);
        Assert.True(view.IsWaiting);
        Assert.Equal("The identification service could not be reached.", view.Message);
        Assert.Single(await repository.ListAsync());

        identifier.Then(() => Found("Carduus nutans"));
        Assert.True(Assert.Single(await service.RetryWaitingAsync()).IsDone);
        Assert.Equal(2, identifier.Calls);
        Assert.Empty(await service.RetryWaitingAsync());
    }

    [Fact]
    public async Task The_network_layer_never_lets_an_exception_or_the_key_escape()
    {
        foreach (var failure in new Exception[] { new System.Net.WebException("api-key=SECRET"), new InvalidOperationException("api-key=SECRET"), new ObjectDisposedException("x"), new UriFormatException("https://host/?api-key=SECRET") })
        {
            var http = new FakeHttp(_ => throw failure);
            var identifier = new PlantNetIdentifier(new HttpClient(http), () => Task.FromResult<string?>("SECRET"));
            var result = await identifier.IdentifyAsync(new IdentifyRequest([new PhotoInput("a.jpg", "image/jpeg", () => Task.FromResult<Stream>(new MemoryStream([1])))]));
            Assert.Equal(IdentifyStatus.Offline, result.Status);
            Assert.DoesNotContain("SECRET", result.Message);
        }

        // A caller's own cancellation is still passed on.
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var slow = new PlantNetIdentifier(new HttpClient(new FakeHttp(_ => throw new TaskCanceledException())), () => Task.FromResult<string?>("k"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow.IdentifyAsync(new IdentifyRequest([new PhotoInput("a.jpg", "image/jpeg", () => Task.FromResult<Stream>(new MemoryStream([1])))]), cancelled.Token));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("{\"results\":[{\"score\":\"high\",\"species\":\"x\"},7,null]}")]
    public void A_reply_of_an_unexpected_shape_is_an_error_or_no_match_never_a_crash(string body)
    {
        var identifier = new PlantNetIdentifier(new HttpClient(), () => Task.FromResult<string?>("k"));
        var result = identifier.Read(System.Net.HttpStatusCode.OK, body, "all");
        Assert.Contains(result.Status, new[] { IdentifyStatus.ProviderError, IdentifyStatus.NoMatch });
        Assert.Empty(result.Candidates);
    }

    [Fact]
    public void A_404_is_no_plant_only_when_the_service_says_species_not_found()
    {
        var identifier = new PlantNetIdentifier(new HttpClient(), () => Task.FromResult<string?>("k"));
        var saved = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "plantnet-404.json"));
        Assert.Equal(IdentifyStatus.NoMatch, identifier.Read(System.Net.HttpStatusCode.NotFound, saved, "all").Status);

        var wrongFlora = identifier.Read(System.Net.HttpStatusCode.NotFound, "{\"statusCode\":404,\"error\":\"Not Found\",\"message\":\"Project not found\"}", "k-kansas");
        Assert.Equal(IdentifyStatus.SettingsProblem, wrongFlora.Status);
        Assert.Contains("k-kansas", wrongFlora.Message);
        Assert.Equal(IdentifyStatus.SettingsProblem, identifier.Read(System.Net.HttpStatusCode.NotFound, "<html>", "x").Status);
        Assert.Equal(IdentifyStatus.Unauthorized, identifier.Read(System.Net.HttpStatusCode.Forbidden, "{}", "all").Status);
        Assert.Equal(IdentifyStatus.BadImage, identifier.Read(System.Net.HttpStatusCode.BadRequest, "{\"message\":\"bad\"}", "all").Status);
    }

    [Fact]
    public async Task The_saved_live_reply_for_a_non_plant_picture_is_not_a_possible_match()
    {
        // The live service put field bindweed second at 0.6% for a drawing. That is too little to warn on.
        await using var t = new TestDatabase();
        var identifier = new PlantNetIdentifier(new HttpClient(), () => Task.FromResult<string?>("k"));
        var reply = identifier.Read(System.Net.HttpStatusCode.OK, File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "plantnet-200.json")), "all");
        var result = await new WeedMatcher(t.Reference()).MatchAsync(reply.Candidates);

        Assert.Equal(IdentificationOutcome.NotListed, result.Outcome);
        // The bindweed row is still shown as on the list; it just does not raise the warning.
        Assert.Equal("field-bindweed", result.Candidates[1].WeedId);
        var text = IdentificationText.Explain(result, "Pl@ntNet", _ => "Field bindweed");
        Assert.Contains("A listed plant appears lower down at under 1%", text);
    }

    [Fact]
    public async Task A_listed_name_needs_some_weight_before_it_raises_a_possible_match()
    {
        await using var t = new TestDatabase();
        var matcher = new WeedMatcher(t.Reference());
        Assert.Equal(IdentificationOutcome.NotListed, (await matcher.MatchAsync([C("Helianthus annuus", 0.99), C("Zea mays", 0.005), C("Cirsium arvense", 0.0001)])).Outcome);
        Assert.Equal(IdentificationOutcome.NotListed, (await matcher.MatchAsync([C("Helianthus annuus", 0.9), C("Cirsium arvense", WeedMatcher.MinimumScore - 0.001)])).Outcome);
        var possible = await matcher.MatchAsync([C("Helianthus annuus", 0.9), C("Carduus nutans", 0.001), C("Cirsium arvense", WeedMatcher.MinimumScore)]);
        Assert.Equal(IdentificationOutcome.Possible, possible.Outcome);
        Assert.Equal("canada-thistle", possible.Lead!.WeedId); // the one with weight, not the one at 0.1%
        // Equal scores keep the service's order.
        Assert.Equal(["B b", "A a"], (await matcher.MatchAsync([C("B b", 0.4), C("A a", 0.4)])).Candidates.Select(c => c.Candidate.ScientificName));
    }

    [Theory]
    [InlineData("Neltuma pallida", "fed-prosopis-pallida")]
    [InlineData("Neltuma ruscifolia", "fed-prosopis-ruscifolia")]
    [InlineData("Strombocarpa strombulifera", "fed-prosopis-strombulifera")]
    [InlineData("Rumex hypogaeus", "fed-emex-australis")]
    [InlineData("Pentanema britannica", "fed-inula-britannica")]
    [InlineData("Caroxylon vermiculatum", "fed-salsola-vermiculata")]
    public async Task Federal_plants_are_found_under_the_names_plantnet_files_them_under(string name, string entryId)
    {
        await using var t = new TestDatabase();
        var result = await new WeedMatcher(t.Reference()).MatchAsync([C(name, 0.9)]);
        Assert.Equal(IdentificationOutcome.Regulated, result.Outcome);
        Assert.Equal((MatchKind.Federal, entryId), (result.Lead!.Kind, result.Lead.FederalEntryId));
    }

    [Theory]
    [InlineData("Neltuma velutina")]      // velvet mesquite: only grouped with a federal entry by a broader name
    [InlineData("Prosopis velutina")]
    [InlineData("Cenchrus clandestinus")]
    public async Task A_broader_name_is_only_a_possible_match(string name)
    {
        await using var t = new TestDatabase();
        var result = await new WeedMatcher(t.Reference()).MatchAsync([C(name, 0.97)]);
        Assert.Equal(IdentificationOutcome.Possible, result.Outcome);
        Assert.True(result.Lead!.Uncertain);
    }

    [Theory]
    [InlineData("Sagittaria latifolia")]  // a common native arrowhead that ITIS lumps with a federal entry and USDA PLANTS keeps apart
    [InlineData("Setaria parviflora")]    // a native grass Pl@ntNet's search returned for a federal entry ITIS names differently
    public async Task A_name_the_sources_disagree_about_is_not_linked_at_all(string name)
    {
        await using var t = new TestDatabase();
        Assert.Equal(IdentificationOutcome.NotListed, (await new WeedMatcher(t.Reference()).MatchAsync([C(name, 0.97)])).Outcome);
    }

    [Fact]
    public async Task A_genus_alone_or_a_hybrid_formula_is_never_a_firm_match()
    {
        await using var t = new TestDatabase();
        var matcher = new WeedMatcher(t.Reference());

        // Only "Cuscuta" was identified: most dodders are excepted, so this cannot be firm.
        foreach (var name in new[] { "Cuscuta", "Cuscuta sp.", "Orobanche" })
        {
            var genus = await matcher.MatchAsync([C(name, 0.95)]);
            Assert.Equal(IdentificationOutcome.Possible, genus.Outcome);
            Assert.Contains("Only the genus was identified", genus.Lead!.Note);
        }
        // Striga has no excepted species, so the genus alone is enough.
        Assert.Equal(IdentificationOutcome.Regulated, (await matcher.MatchAsync([C("Striga", 0.95)])).Outcome);

        // A hybrid formula is not matched through its first parent.
        Assert.Equal(IdentificationOutcome.NotListed, (await matcher.MatchAsync([C("Cirsium arvense × Cirsium palustre", 0.9)])).Outcome);
        // An excepted dodder stays excepted when a variety is named.
        Assert.Equal(MatchKind.FederalException, (await matcher.MatchAsync([C("Cuscuta campestris var. made-up", 0.9)])).Candidates[0].Kind);
    }

    [Fact]
    public async Task The_wording_never_claims_certainty_and_names_the_list()
    {
        Assert.Equal("over 99%", IdentificationText.Percent(1.0));
        Assert.Equal("over 99%", IdentificationText.Percent(0.996));
        Assert.Equal("99%", IdentificationText.Percent(0.99));
        Assert.Equal("82%", IdentificationText.Percent(0.8213));
        Assert.Equal("under 1%", IdentificationText.Percent(0.004));
        Assert.Equal("0%", IdentificationText.Percent(0));

        await using var t = new TestDatabase();
        var matcher = new WeedMatcher(t.Reference());
        string Explain(MatchResult r, string name) => IdentificationText.Explain(r, "Pl@ntNet", _ => name);

        var musk = await matcher.MatchAsync([C("Carduus nutans", 1.0)]);
        Assert.Equal("Pl@ntNet's first choice is Carduus nutans (over 99%), which is on the Kansas list as Musk thistle.", Explain(musk, "Musk thistle"));

        var cogon = await matcher.MatchAsync([C("Imperata cylindrica", 0.88)]);
        Assert.Contains("on the federal quarantine list (not the Kansas noxious weed list) as Imperata cylindrica.", Explain(cogon, "Imperata cylindrica"));
        Assert.DoesNotContain("..", Explain(await matcher.MatchAsync([C("Cuscuta japonica", 0.7)]), "Cuscuta spp."));

        var sunflower = await matcher.MatchAsync([C("Helianthus annuus", 0.93)]);
        var notListed = Explain(sunflower, "x");
        Assert.StartsWith("None of the names in Pl@ntNet's choice was found on the Kansas or federal lists", notListed);
        Assert.DoesNotContain("top 1 choices", notListed);
        Assert.Equal("Name not found on the regulated lists", IdentificationText.StatusOf(sunflower.Candidates[0], null));

        // The cautions say what the outcome does not prove.
        Assert.Contains("never certain", IdentificationText.NeverCertain);
        Assert.Contains("does not prove", IdentificationText.NotListedCaution);
        Assert.Contains("matched by scientific name", IdentificationText.NotListedCaution);
        Assert.Contains("not the Kansas noxious weed list", IdentificationText.FederalCaution);
        foreach (var text in new[] { OutcomeText.Regulated, OutcomeText.Possible, OutcomeText.NotListed, Explain(musk, "Musk thistle"), notListed })
            Assert.DoesNotMatch(@"\b(certain(ly)?|definitely|confirmed|100%)\b", text.Replace("never certain", ""));
    }

    [Fact]
    public async Task Photos_must_be_real_jpeg_or_png_files_and_stay_inside_the_photo_folder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "weedid-photos-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FilePhotoStore(dir);
            var jpg = await store.SaveAsync(new MemoryStream(TestImages.Jpeg()));
            var png = await store.SaveAsync(new MemoryStream(TestImages.Png()));
            Assert.EndsWith(".jpg", jpg);
            Assert.EndsWith(".png", png);
            Assert.NotEqual(jpg, await store.SaveAsync(new MemoryStream(TestImages.Jpeg())));
            Assert.Equal(3, store.List().Count);

            // A HEIC or WebP file renamed to .jpg, or anything that is not an image, is refused when it is added.
            await Assert.ThrowsAsync<NotSupportedException>(() => store.SaveAsync(new MemoryStream("RIFFxxxxWEBP"u8.ToArray())));
            await Assert.ThrowsAsync<NotSupportedException>(() => store.SaveAsync(new MemoryStream([0, 0, 0, 0x18, 0x66, 0x74, 0x79, 0x70, 0x68, 0x65, 0x69, 0x63])));
            await Assert.ThrowsAsync<NotSupportedException>(() => store.SaveAsync(new MemoryStream()));
            Assert.Equal(3, store.List().Count);

            // A stored name can never reach outside the folder.
            Assert.Equal(Path.Combine(dir, "x.jpg"), store.PathOf(Path.Combine("..", "..", "x.jpg")));
            Assert.False(store.Exists("../" + Path.GetFileName(dir) + "/" + jpg + "/.."));
            store.Delete(jpg);
            store.Delete("not-there.jpg");
            Assert.False(store.Exists(jpg));
            await using (var opened = await store.OpenAsync(png)) Assert.True(opened.Length > 8);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Photos_nothing_refers_to_are_swept_and_photos_in_use_are_kept()
    {
        await using var t = new TestDatabase();
        var identifier = new Scripted(() => Found("Carduus nutans"));
        var (service, _, photos, files) = Build(t, identifier, 4);
        await service.SubmitAsync([new ChosenPhoto(files[0])]);

        // files[1] is on screen but not yet sent; files[2] belongs to a sighting; files[3] was left behind.
        Assert.Equal(1, await service.SweepOrphanPhotosAsync([files[1], files[2]]));
        Assert.Equal(files.Take(3).Order(), photos.List().Order());
    }

    [Fact]
    public async Task What_is_stored_is_what_was_shown()
    {
        await using var t = new TestDatabase();
        // A service that does not sort its results: the listed weed is fourth in its list but second by score.
        var unsorted = new IdentifyResult(IdentifyStatus.Success, [C("A a", 0.1), C("B b", 0.6), C("C c", 0.05), C("Carduus nutans", 0.2)], "fake", "all");
        var identifier = new Scripted(() => unsorted);
        var (service, repository, _, files) = Build(t, identifier, 1);

        var view = await service.SubmitAsync([new ChosenPhoto(files[0])]);
        Assert.Equal(IdentificationOutcome.Possible, view.Match!.Outcome);
        var again = await service.ViewAsync((await repository.GetAsync(view.Record.Id))!);
        Assert.Equal(view.Match.Outcome, again.Match!.Outcome);
        Assert.Equal(view.Match.Candidates.Select(c => c.Candidate.ScientificName), again.Match.Candidates.Select(c => c.Candidate.ScientificName));
        Assert.Equal("musk-thistle", view.Record.MatchedWeedId);
    }
}
