using System.Text.Json;
using KansasWeedId.Core.Settings;
using KansasWeedId.Core.Storage;

namespace KansasWeedId.Core.Identification;

/// <summary>Where the app keeps the photos it takes. The app stores them in its own folder on the device.</summary>
public interface IPhotoStore
{
    /// <summary>
    /// Copies a photo into the app's folder and returns the file name it was given. Throws
    /// <see cref="NotSupportedException"/> when the file is not a JPEG or PNG image.
    /// </summary>
    Task<string> SaveAsync(Stream photo);

    Task<Stream> OpenAsync(string fileName);

    /// <summary>Full path of a stored photo, for showing it on screen.</summary>
    string PathOf(string fileName);

    bool Exists(string fileName);

    void Delete(string fileName);

    /// <summary>The names of every stored photo.</summary>
    IReadOnlyList<string> List();
}

/// <summary>A photo chosen for identification: its stored file name and an organ hint.</summary>
public sealed record ChosenPhoto(string FileName, string Organ = "auto");

/// <summary>An identification request with what came back, ready to show.</summary>
public sealed record IdentificationView(IdentificationRecord Record, MatchResult? Match, string? Message)
{
    /// <summary>Saved and not yet answered: no signal, allowance used up, a service fault, or a key problem to fix in Settings.</summary>
    public bool IsWaiting => Record.Status == IdentificationStatus.Waiting;

    public bool IsDone => Record.Status == IdentificationStatus.Done;

    /// <summary>The service would not take these photos. The request cannot be sent again as it is.</summary>
    public bool IsRejected => Record.Status == IdentificationStatus.Failed;
}

/// <summary>
/// Runs an identification from start to finish: records the request, sends the photos, matches
/// the answer against the regulated lists and stores the result. With no signal, or with a key
/// problem, the request stays in the queue and is sent later; nothing is lost.
/// </summary>
public sealed class IdentificationService(
    IPlantIdentifier identifier,
    WeedMatcher matcher,
    IIdentificationRepository repository,
    IPhotoStore photos,
    AppSettings settings,
    IClock clock)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    // One request at a time, so a retry of the queue can never send a request that is already on its way.
    private readonly SemaphoreSlim _sending = new(1, 1);

    public IPlantIdentifier Identifier => identifier;

    /// <summary>Requests saved and not yet answered, oldest first.</summary>
    public Task<IReadOnlyList<IdentificationRecord>> WaitingAsync() => repository.ListWaitingAsync();

    /// <summary>Every stored request, newest first.</summary>
    public Task<IReadOnlyList<IdentificationRecord>> HistoryAsync() => repository.ListAsync();

    /// <summary>Saves the request and tries it at once. If it cannot be answered now it stays queued.</summary>
    public async Task<IdentificationView> SubmitAsync(IReadOnlyList<ChosenPhoto> chosen, double? latitude = null, double? longitude = null, CancellationToken cancellationToken = default)
    {
        if (chosen.Count == 0) throw new ArgumentException("Add at least one photo.", nameof(chosen));
        if (chosen.Count > identifier.MaxPhotos) throw new ArgumentException($"At most {identifier.MaxPhotos} photos of one plant.", nameof(chosen));

        var record = await repository.SaveAsync(new IdentificationRecord
        {
            Status = IdentificationStatus.Waiting,
            Photos = chosen.Select(c => c.FileName).ToList(),
            Organs = chosen.Select(c => c.Organ).ToList(),
            Latitude = latitude,
            Longitude = longitude,
        }).ConfigureAwait(false);
        return await TryAsync(record, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends every queued request, oldest first. Stops when something affects them all (no signal,
    /// allowance used up, a key problem); a fault with one request does not hold up the rest.
    /// </summary>
    public async Task<IReadOnlyList<IdentificationView>> RetryWaitingAsync(CancellationToken cancellationToken = default)
    {
        var done = new List<IdentificationView>();
        foreach (var queued in await repository.ListWaitingAsync().ConfigureAwait(false))
        {
            // Read again: it may have been answered or removed since the list was made.
            var record = await repository.GetAsync(queued.Id).ConfigureAwait(false);
            if (record is null || record.Status != IdentificationStatus.Waiting) continue;
            var (view, stopQueue) = await TryCoreAsync(record, cancellationToken).ConfigureAwait(false);
            done.Add(view);
            if (stopQueue) break;
        }
        return done;
    }

    /// <summary>Sends one request and records the outcome.</summary>
    public async Task<IdentificationView> TryAsync(IdentificationRecord record, CancellationToken cancellationToken = default) =>
        (await TryCoreAsync(record, cancellationToken).ConfigureAwait(false)).View;

    private async Task<(IdentificationView View, bool StopQueue)> TryCoreAsync(IdentificationRecord record, CancellationToken cancellationToken)
    {
        await _sending.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var missing = record.Photos.Where(p => !photos.Exists(p)).ToList();
            if (missing.Count > 0)
            {
                record.Status = IdentificationStatus.Failed;
                record.LastError = "The photos for this request are no longer on the device.";
                await repository.SaveAsync(record).ConfigureAwait(false);
                return (new IdentificationView(record, null, record.LastError), false);
            }

            var organs = record.Organs;
            var inputs = record.Photos.Select((file, i) => new PhotoInput(
                file,
                file.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg",
                () => photos.OpenAsync(file),
                i < organs.Count ? organs[i] : "auto")).ToList();

            IdentifyResult result;
            try
            {
                result = await identifier.IdentifyAsync(new IdentifyRequest(inputs, settings.PlantNetProject), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw; // nothing was recorded as sent; the request is still queued
            }
            catch (Exception)
            {
                // An identifier should report failures as a status. If one throws anyway, the request stays queued.
                result = new IdentifyResult(IdentifyStatus.Offline, [], identifier.Name, Message: "The identification service could not be reached.");
            }

            record.Attempts++;
            record.Provider = result.Provider;
            record.Project = result.Project;

            MatchResult? match = null;
            var stopQueue = false;
            switch (result.Status)
            {
                case IdentifyStatus.Success:
                    match = await matcher.MatchAsync(result.Candidates).ConfigureAwait(false);
                    record.Status = IdentificationStatus.Done;
                    record.CompletedUtc = clock.UtcNow;
                    // Exactly the candidates that were matched and shown, so the stored result can be shown again as it was.
                    record.ResultsJson = JsonSerializer.Serialize(match.Candidates.Select(c => c.Candidate), Json);
                    record.Outcome = match.Outcome;
                    var lead = match.Lead;
                    record.BestScientificName = lead?.Candidate.ScientificName;
                    record.BestScore = lead?.Candidate.Score;
                    record.MatchedWeedId = match.Outcome == IdentificationOutcome.NotListed ? null : lead?.WeedId;
                    record.MatchedFederalEntryId = match.Outcome == IdentificationOutcome.NotListed ? null : lead?.FederalEntryId;
                    record.LastError = null;
                    break;

                case IdentifyStatus.NoMatch:
                    // The service answered: it saw no plant it knows. That is a finished result, not a failure.
                    record.Status = IdentificationStatus.Done;
                    record.CompletedUtc = clock.UtcNow;
                    record.ResultsJson = "[]";
                    record.Outcome = IdentificationOutcome.None;
                    record.LastError = result.Message;
                    break;

                case IdentifyStatus.BadImage:
                    // The service will not take these photos however often they are sent.
                    record.Status = IdentificationStatus.Failed;
                    record.LastError = result.Message;
                    break;

                case IdentifyStatus.ProviderError:
                    // A fault with this request; it stays queued and the next one is still tried.
                    record.Status = IdentificationStatus.Waiting;
                    record.LastError = result.Message;
                    break;

                default:
                    // No signal, allowance used up, or a key or settings problem: the request stays
                    // queued, and nothing else in the queue can succeed until that is put right.
                    record.Status = IdentificationStatus.Waiting;
                    record.LastError = result.Message;
                    stopQueue = true;
                    break;
            }

            await repository.SaveAsync(record).ConfigureAwait(false);
            return (new IdentificationView(record, match, result.Message), stopQueue);
        }
        finally
        {
            _sending.Release();
        }
    }

    /// <summary>Rebuilds the view of a finished request from what was stored, matching again against the current lists.</summary>
    public async Task<IdentificationView> ViewAsync(IdentificationRecord record)
    {
        if (record.Status != IdentificationStatus.Done || string.IsNullOrWhiteSpace(record.ResultsJson))
            return new IdentificationView(record, null, record.LastError);
        var candidates = ReadCandidates(record.ResultsJson);
        if (candidates.Count == 0) return new IdentificationView(record, null, record.LastError);
        return new IdentificationView(record, await matcher.MatchAsync(candidates).ConfigureAwait(false), record.LastError);
    }

    public static IReadOnlyList<Candidate> ReadCandidates(string json)
    {
        try { return JsonSerializer.Deserialize<List<Candidate>>(json, Json) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>Removes a request and its photos, except photos something else still uses (a sighting).</summary>
    public async Task DeleteAsync(IdentificationRecord record, IReadOnlyCollection<string> photosStillInUse)
    {
        await _sending.WaitAsync().ConfigureAwait(false);
        try
        {
            await repository.DeleteAsync(record.Id).ConfigureAwait(false);
            foreach (var photo in record.Photos.Where(p => !photosStillInUse.Contains(p))) photos.Delete(photo);
        }
        finally
        {
            _sending.Release();
        }
    }

    /// <summary>
    /// Deletes photo files nothing refers to any more: photos added but never sent, left behind
    /// when the app was closed. <paramref name="alsoInUse"/> lists photos used elsewhere (sightings,
    /// or photos chosen on screen and not yet sent). Returns how many files were removed.
    /// </summary>
    public async Task<int> SweepOrphanPhotosAsync(IReadOnlyCollection<string> alsoInUse)
    {
        var used = (await repository.ListAsync().ConfigureAwait(false)).SelectMany(r => r.Photos).Concat(alsoInUse).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removed = 0;
        foreach (var file in photos.List().Where(f => !used.Contains(f)))
        {
            photos.Delete(file);
            removed++;
        }
        return removed;
    }
}
