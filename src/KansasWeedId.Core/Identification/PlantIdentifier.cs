using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace KansasWeedId.Core.Identification;

// The identification service sits behind IPlantIdentifier, so Pl@ntNet can be replaced by
// another service (or by the app's own server, with sign-in and usage limits) without touching
// the screens or the matching logic.

/// <summary>One photo of the plant. <see cref="Organ"/> is a hint: leaf, flower, fruit, bark or auto.</summary>
public sealed record PhotoInput(string FileName, string ContentType, Func<Task<Stream>> Open, string Organ = "auto");

public sealed record IdentifyRequest(IReadOnlyList<PhotoInput> Photos, string Project = "all", string Language = "en", int MaxResults = 5);

public enum IdentifyStatus
{
    /// <summary>The service answered with at least one candidate.</summary>
    Success,
    /// <summary>The service answered but did not recognise a plant.</summary>
    NoMatch,
    /// <summary>The service could not be reached. The request can be tried again later.</summary>
    Offline,
    NoApiKey,
    /// <summary>The service refused the key.</summary>
    Unauthorized,
    /// <summary>The day's allowance is used up. The request can be tried again later.</summary>
    QuotaExceeded,
    /// <summary>The service rejected the photos (wrong type or too large).</summary>
    BadImage,
    /// <summary>The service failed. The request can be tried again later.</summary>
    ProviderError,
    /// <summary>The service did not accept a setting (the flora name). The request can be sent again once Settings is corrected.</summary>
    SettingsProblem,
}

/// <summary>One plant the service thinks the photo might show. Score is the service's confidence from 0 to 1.</summary>
public sealed record Candidate(string ScientificName, string? Authorship, string? Genus, string? Family, IReadOnlyList<string> CommonNames, double Score);

public sealed record IdentifyResult(
    IdentifyStatus Status,
    IReadOnlyList<Candidate> Candidates,
    string Provider,
    string? Project = null,
    string? ModelVersion = null,
    int? RemainingRequests = null,
    string? Message = null)
{
    /// <summary>True when sending the same photos again later may succeed without the user changing anything.</summary>
    public bool CanRetryLater => Status is IdentifyStatus.Offline or IdentifyStatus.QuotaExceeded or IdentifyStatus.ProviderError;

    /// <summary>True when the user has to fix something in Settings (the key or the flora) before the photos can be sent.</summary>
    public bool NeedsSettings => Status is IdentifyStatus.NoApiKey or IdentifyStatus.Unauthorized or IdentifyStatus.SettingsProblem;
}

public interface IPlantIdentifier
{
    /// <summary>Short name stored with each result, for example "plantnet".</summary>
    string Name { get; }

    /// <summary>Name shown to the user, for example "Pl@ntNet".</summary>
    string DisplayName { get; }

    /// <summary>How many photos of one plant a single request may carry.</summary>
    int MaxPhotos { get; }

    IReadOnlyList<string> Organs { get; }

    Task<IdentifyResult> IdentifyAsync(IdentifyRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// The Pl@ntNet identification API, version 2: POST /v2/identify/{project} with the photos as
/// multipart form data (documentation: https://my.plantnet.org/doc/api/identify). The API key
/// travels in the query string, so request addresses are never logged or put in messages.
/// </summary>
public sealed class PlantNetIdentifier(HttpClient http, Func<Task<string?>> apiKey) : IPlantIdentifier
{
    public const string BaseAddress = "https://my-api.plantnet.org";

    private static readonly string[] SupportedOrgans = ["auto", "leaf", "flower", "fruit", "bark"];

    public string Name => "plantnet";

    public string DisplayName => "Pl@ntNet";

    public int MaxPhotos => 5;

    public IReadOnlyList<string> Organs => SupportedOrgans;

    public async Task<IdentifyResult> IdentifyAsync(IdentifyRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Photos.Count == 0) return Result(IdentifyStatus.BadImage, "Add at least one photo.");
        if (request.Photos.Count > MaxPhotos) return Result(IdentifyStatus.BadImage, $"Pl@ntNet takes at most {MaxPhotos} photos of one plant.");

        var key = await apiKey().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(key)) return Result(IdentifyStatus.NoApiKey, "No Pl@ntNet API key is set. Add one in Settings.");

        var project = string.IsNullOrWhiteSpace(request.Project) ? "all" : request.Project.Trim();
        var address = $"{BaseAddress}/v2/identify/{Uri.EscapeDataString(project)}"
            + $"?nb-results={Math.Clamp(request.MaxResults, 1, 10).ToString(CultureInfo.InvariantCulture)}"
            + $"&lang={Uri.EscapeDataString(request.Language)}"
            + $"&api-key={Uri.EscapeDataString(key.Trim())}";

        var streams = new List<Stream>();
        try
        {
            using var form = new MultipartFormDataContent();
            foreach (var photo in request.Photos)
            {
                var stream = await photo.Open().ConfigureAwait(false);
                streams.Add(stream);
                var content = new StreamContent(stream);
                content.Headers.ContentType = new MediaTypeHeaderValue(photo.ContentType is "image/png" ? "image/png" : "image/jpeg");
                form.Add(content, "images", photo.FileName);
            }
            // One organ hint per photo, in the same order.
            foreach (var photo in request.Photos)
                form.Add(new StringContent(SupportedOrgans.Contains(photo.Organ) ? photo.Organ : "auto"), "organs");

            using var response = await http.PostAsync(address, form, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return Read(response.StatusCode, body, project);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // No signal, a timeout, a dropped connection, or whatever else a platform's network
            // stack throws when there is no network. The message is fixed text: an exception's own
            // message can contain the request address, which holds the key.
            return Result(IdentifyStatus.Offline, "The identification service could not be reached.", project);
        }
        finally
        {
            foreach (var stream in streams) await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private IdentifyResult Result(IdentifyStatus status, string message, string? project = null) => new(status, [], Name, project, Message: message);

    /// <summary>Turns a Pl@ntNet reply into a result. Public so it can be tested against saved replies.</summary>
    public IdentifyResult Read(HttpStatusCode status, string body, string project)
    {
        switch ((int)status)
        {
            case 200:
                break;
            case 404:
                // "Species not found" means the service saw no plant it recognises: a real answer,
                // not a failure. Any other 404 means the address was wrong, which here can only be
                // the flora name from Settings.
                return ServerMessage(body).Contains("species not found", StringComparison.OrdinalIgnoreCase)
                    ? Result(IdentifyStatus.NoMatch, "Pl@ntNet did not recognise a plant in the photos.", project)
                    : Result(IdentifyStatus.SettingsProblem, $"Pl@ntNet did not accept the flora \"{project}\". Check the Pl@ntNet flora in Settings (\"all\" always works).", project);
            case 401 or 403:
                return Result(IdentifyStatus.Unauthorized, "Pl@ntNet refused the API key. Check the key in Settings.", project);
            case 429:
                return Result(IdentifyStatus.QuotaExceeded, "Today's Pl@ntNet allowance is used up. It resets at midnight UTC.", project);
            case 400 or 413 or 414 or 415:
                return Result(IdentifyStatus.BadImage, "Pl@ntNet could not use these photos (" + ServerMessage(body) + ").", project);
            default:
                return Result(IdentifyStatus.ProviderError, $"Pl@ntNet answered with an error ({(int)status}).", project);
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Result(IdentifyStatus.ProviderError, "Pl@ntNet sent an answer the app could not read.", project);
            var candidates = new List<Candidate>();
            if (root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in results.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("species", out var species) || species.ValueKind != JsonValueKind.Object) continue;
                    var name = Text(species, "scientificNameWithoutAuthor");
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var score = item.TryGetProperty("score", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetDouble(out var value) ? value : 0;
                    var common = species.TryGetProperty("commonNames", out var names) && names.ValueKind == JsonValueKind.Array
                        ? names.EnumerateArray().Select(n => n.GetString()).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!).ToList()
                        : [];
                    candidates.Add(new Candidate(name, Text(species, "scientificNameAuthorship"), Nested(species, "genus"), Nested(species, "family"), common, Math.Clamp(score, 0, 1)));
                }
            }
            var ordered = candidates.OrderByDescending(c => c.Score).ToList();
            int? remaining = root.TryGetProperty("remainingIdentificationRequests", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt32(out var left) ? left : null;
            var used = Text(root, "preferedReferential") ?? project;
            if (ordered.Count == 0) return new IdentifyResult(IdentifyStatus.NoMatch, [], Name, used, Text(root, "version"), remaining, "Pl@ntNet returned no candidates.");
            return new IdentifyResult(IdentifyStatus.Success, ordered, Name, used, Text(root, "version"), remaining);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return Result(IdentifyStatus.ProviderError, "Pl@ntNet sent an answer the app could not read.", project);
        }
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Nested(JsonElement species, string property) =>
        species.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Object ? Text(value, "scientificNameWithoutAuthor") : null;

    private static string ServerMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? Text(doc.RootElement, "message") ?? "no details given" : "no details given";
        }
        catch (JsonException)
        {
            return "no details given";
        }
    }
}
