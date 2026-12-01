using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KansasWeedId.App.Services;
using KansasWeedId.Core.Identification;
using KansasWeedId.Core.Profiles;
using KansasWeedId.Core.Storage;

namespace KansasWeedId.App.ViewModels;

/// <summary>A photo chosen for the current identification.</summary>
public partial class PhotoItem(string fileName, string path) : ObservableObject
{
    public string FileName { get; } = fileName;
    public string Path { get; } = path;

    [ObservableProperty]
    public partial string Organ { get; set; } = "auto";
}

/// <summary>One of the service's top three choices, with what it is in terms of the lists.</summary>
public sealed record CandidateRow(
    string ScientificName, string CommonNames, string Score, string Status, string? Note,
    bool IsRegulated, string? WeedId, string? FederalEntryId, string OpenLabel)
{
    public bool HasCommonNames => CommonNames.Length > 0;
    public bool HasNote => !string.IsNullOrEmpty(Note);
    public bool CanOpen => WeedId is not null || FederalEntryId is not null;

    public override string ToString() => $"{ScientificName}, {Score}, {Status}";
}

/// <summary>A stored identification in the list of earlier ones.</summary>
public sealed record HistoryRow(int Id, string When, string Summary, string State, bool CanView)
{
    public string ViewLabel => $"Show result from {When}";
    public string DeleteLabel => $"Delete identification from {When}";

    public override string ToString() => $"{When}, {Summary}, {State}";
}

/// <summary>
/// Identify by photo: take or choose up to five photos of one plant, send them to the
/// identification service, and show which of the three outcomes applies. With no signal the
/// photos wait in a queue; every earlier identification stays in a list.
/// </summary>
public partial class IdentifyViewModel(IdentificationService service, IPhotoStore photoStore, IPhotoPicker picker, IReferenceData reference, ISightingRepository sightings, KansasWeedId.Core.Sightings.PendingPhotos pending) : ObservableObject
{
    public ObservableCollection<PhotoItem> Photos { get; } = [];
    public ObservableCollection<CandidateRow> Candidates { get; } = [];
    public ObservableCollection<DocParagraph> Description { get; } = [];
    public ObservableCollection<HistoryRow> History { get; } = [];
    public IReadOnlyList<string> Organs => service.Identifier.Organs;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanIdentify), nameof(CanAddPhoto), nameof(NotBusy))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = "";

    [ObservableProperty]
    public partial bool HasResult { get; set; }

    [ObservableProperty]
    public partial string Headline { get; set; } = "";

    [ObservableProperty]
    public partial string Explanation { get; set; } = "";

    [ObservableProperty]
    public partial string Caution { get; set; } = "";

    /// <summary>Picks the colour of the result banner.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRegulated), nameof(IsPossible), nameof(IsNotListed))]
    public partial IdentificationOutcome Outcome { get; set; }

    [ObservableProperty]
    public partial string DescriptionHeading { get; set; } = "";

    [ObservableProperty]
    public partial string DescriptionSource { get; set; } = "";

    [ObservableProperty]
    public partial bool HasDescription { get; set; }

    [ObservableProperty]
    public partial string LookAlikeWarning { get; set; } = "";

    [ObservableProperty]
    public partial string? LeadPhoto { get; set; }

    [ObservableProperty]
    public partial int WaitingCount { get; set; }

    [ObservableProperty]
    public partial string ServiceLine { get; set; } = "";

    [ObservableProperty]
    public partial bool HasHistory { get; set; }

    public bool IsRegulated => Outcome == IdentificationOutcome.Regulated;
    public bool IsPossible => Outcome == IdentificationOutcome.Possible;
    public bool IsNotListed => Outcome == IdentificationOutcome.NotListed;
    public bool NotBusy => !IsBusy;
    public bool HasPhotos => Photos.Count > 0;
    public bool CanAddPhoto => !IsBusy && Photos.Count < service.Identifier.MaxPhotos;
    public bool CanIdentify => Photos.Count > 0 && !IsBusy;
    public bool HasWaiting => WaitingCount > 0;
    public string WaitingText => WaitingCount == 1 ? "1 identification is waiting to be sent." : $"{WaitingCount} identifications are waiting to be sent.";
    public string PhotoHint => $"Up to {service.Identifier.MaxPhotos} photos of the same plant: a leaf, a flower, the whole plant. Sharp, close and well lit works best.";

    partial void OnWaitingCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasWaiting));
        OnPropertyChanged(nameof(WaitingText));
    }

    private void PhotosChanged()
    {
        OnPropertyChanged(nameof(HasPhotos));
        OnPropertyChanged(nameof(CanAddPhoto));
        OnPropertyChanged(nameof(CanIdentify));
    }

    private bool _swept;

    [RelayCommand]
    public async Task LoadAsync()
    {
        try
        {
            if (!_swept)
            {
                // Photos added but never sent, left behind when the app was last closed.
                _swept = true;
                await service.SweepOrphanPhotosAsync(await PhotosInUseElsewhereAsync());
            }
            await RefreshListsAsync();
        }
        catch (Exception ex)
        {
            Message = $"The stored identifications could not be read: {ex.Message}";
        }
    }

    /// <summary>Photos that must not be deleted: those of sightings, and those on screen waiting to be sent.</summary>
    private async Task<IReadOnlyCollection<string>> PhotosInUseElsewhereAsync()
    {
        var used = (await sightings.ListAsync()).SelectMany(s => s.Photos).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var photo in Photos) used.Add(photo.FileName);
        foreach (var photo in pending.Snapshot()) used.Add(photo); // added to a sighting that is not saved yet
        return used;
    }

    private async Task RefreshListsAsync()
    {
        var all = await service.HistoryAsync();
        WaitingCount = all.Count(r => r.Status == IdentificationStatus.Waiting);
        History.Clear();
        _historyTotal = all.Count;
        foreach (var record in all.Take(ShowAllHistory ? int.MaxValue : HistoryShown))
        {
            var when = record.CreatedUtc.ToLocalTime().ToString("d MMM, HH:mm");
            var (summary, state) = record.Status switch
            {
                IdentificationStatus.Done when record.Outcome == IdentificationOutcome.None => ("No plant recognised", "Finished"),
                IdentificationStatus.Done => ($"{OutcomeText.Headline(record.Outcome)}: {record.BestScientificName}", "Finished"),
                IdentificationStatus.Waiting => (record.LastError is { Length: > 0 } e ? e : "Not sent yet", "Waiting to be sent"),
                _ => (record.LastError ?? "Could not be sent", "Not accepted by the service"),
            };
            History.Add(new HistoryRow(record.Id, when, summary, state, record.Status == IdentificationStatus.Done && record.Outcome != IdentificationOutcome.None));
        }
        HasHistory = History.Count > 0;
        HasMoreHistory = !ShowAllHistory && _historyTotal > HistoryShown;
        HistoryNote = HasMoreHistory
            ? $"The {HistoryShown} most recent of {_historyTotal} are listed. Deleting one removes its photos from this device."
            : "Deleting one removes its photos from this device.";
    }

    private const int HistoryShown = 20;
    private int _historyTotal;

    [ObservableProperty]
    public partial bool ShowAllHistory { get; set; }

    [ObservableProperty]
    public partial bool HasMoreHistory { get; set; }

    [ObservableProperty]
    public partial string HistoryNote { get; set; } = "";

    [RelayCommand]
    private async Task ShowAllHistoryListAsync()
    {
        ShowAllHistory = true;
        try
        {
            await RefreshListsAsync();
        }
        catch (Exception ex)
        {
            Message = $"The stored identifications could not be read: {ex.Message}";
        }
    }

    [RelayCommand]
    private Task TakePhotoAsync() => AddAsync(() => picker.CaptureAsync());

    [RelayCommand]
    private Task ChoosePhotosAsync() => AddAsync(() => picker.PickAsync(service.Identifier.MaxPhotos - Photos.Count));

    private async Task AddAsync(Func<Task<IReadOnlyList<PickedPhoto>>> pick)
    {
        if (IsBusy) return;
        if (!CanAddPhoto)
        {
            Message = $"{service.Identifier.DisplayName} takes at most {service.Identifier.MaxPhotos} photos of one plant.";
            return;
        }
        try
        {
            Message = "";
            var refused = 0;
            foreach (var picked in await pick())
            {
                if (Photos.Count >= service.Identifier.MaxPhotos) break;
                try
                {
                    await using var stream = await picked.Open();
                    var name = await photoStore.SaveAsync(stream);
                    // A new plant: the previous result no longer belongs on screen.
                    if (Photos.Count == 0) ClearResult();
                    Photos.Add(new PhotoItem(name, photoStore.PathOf(name)));
                    PhotosChanged();
                }
                catch (NotSupportedException)
                {
                    refused++;
                }
            }
            if (refused > 0)
                Message = refused == 1 ? "One photo was not a JPEG or PNG image and was left out. Choose another photo." : $"{refused} photos were not JPEG or PNG images and were left out.";
        }
        catch (Exception ex)
        {
            Message = $"The photo could not be added: {ex.Message}";
        }
    }

    /// <summary>Adds a photo from a file and identifies it (used by the development start-up aid).</summary>
    public async Task IdentifyFileAsync(string path)
    {
        await AddAsync(() => Task.FromResult<IReadOnlyList<PickedPhoto>>(new[] { new PickedPhoto(() => Task.FromResult<Stream>(File.OpenRead(path))) }));
        await IdentifyAsync();
    }

    [RelayCommand]
    private void RemovePhoto(PhotoItem? photo)
    {
        if (IsBusy || photo is null || !Photos.Remove(photo)) return;
        photoStore.Delete(photo.FileName);
        PhotosChanged();
    }

    [RelayCommand]
    private void StartOver()
    {
        if (IsBusy) return;
        // Photos still listed here were never sent; photos already sent belong to their stored identification.
        foreach (var photo in Photos) photoStore.Delete(photo.FileName);
        Photos.Clear();
        PhotosChanged();
        ClearResult();
        Message = "";
    }

    /// <summary>The stored identification whose result is on screen, so it can be saved as a sighting.</summary>
    private int _shownRecordId;

    [RelayCommand]
    private Task SaveAsSightingAsync() =>
        _shownRecordId == 0 ? Task.CompletedTask : Navigator.GoToAsync($"sighting?identificationId={_shownRecordId}");

    private void ClearResult()
    {
        _shownRecordId = 0;
        HasResult = false;
        Candidates.Clear();
        Description.Clear();
        HasDescription = false;
        LookAlikeWarning = "";
        Explanation = "";
        Caution = "";
        Headline = "";
        ServiceLine = "";
        LeadPhoto = null;
    }

    [RelayCommand]
    private async Task IdentifyAsync()
    {
        if (!CanIdentify) return;
        IsBusy = true;
        Message = "";
        ClearResult();
        try
        {
            var chosen = Photos.Select(p => new ChosenPhoto(p.FileName, p.Organ)).ToList();
            var lead = Photos[0].Path;
            var view = await service.SubmitAsync(chosen);
            if (view.IsRejected)
            {
                // The service would not take these photos. They stay on screen so one can be swapped
                // and the plant tried again; the rejected request itself is not kept.
                await service.DeleteAsync(view.Record, chosen.Select(c => c.FileName).ToList());
                Message = (view.Message ?? "The service did not accept these photos.") + " Remove or replace a photo and try again.";
            }
            else
            {
                // Sent or queued: the photos now belong to the stored request, and the next plant starts empty.
                Photos.Clear();
                PhotosChanged();
                await ShowAsync(view, lead);
            }
            await RefreshListsAsync();
        }
        catch (Exception)
        {
            // Fixed wording: an error's own text is not shown, since it could carry the request address.
            Message = "The identification could not be run. Your photos are still here; try again.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SendWaitingAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        Message = "";
        try
        {
            var sent = await service.RetryWaitingAsync();
            await RefreshListsAsync();
            var done = sent.Where(v => v.IsDone).ToList();
            var blocked = sent.FirstOrDefault(v => v.IsWaiting);
            if (done.Count > 0)
            {
                // The newest answer is shown; every answer is in the list of earlier identifications below.
                var last = done[^1];
                await ShowAsync(last, last.Record.Photos.Count > 0 ? photoStore.PathOf(last.Record.Photos[0]) : null);
            }
            Message = (done.Count, blocked) switch
            {
                (0, null) => "Nothing was waiting.",
                (0, not null) => blocked.Message is { Length: > 0 } m ? $"{m} {WaitingText}" : $"Still not sent. {WaitingText}",
                (_, null) => $"{done.Count} sent. Each result is in the list of earlier identifications below.",
                _ => $"{done.Count} sent; each result is in the list below. {WaitingText} {blocked!.Message}",
            };
        }
        catch (Exception)
        {
            Message = "The waiting photos could not be sent. They are still saved.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ShowHistoryAsync(HistoryRow? row)
    {
        if (row is null || IsBusy) return;
        try
        {
            var record = (await service.HistoryAsync()).FirstOrDefault(r => r.Id == row.Id);
            if (record is null) return;
            Message = "";
            var view = await service.ViewAsync(record);
            await ShowAsync(view, record.Photos.Count > 0 && photoStore.Exists(record.Photos[0]) ? photoStore.PathOf(record.Photos[0]) : null);
        }
        catch (Exception ex)
        {
            Message = $"That result could not be shown: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DeleteHistoryAsync(HistoryRow? row)
    {
        if (row is null || IsBusy) return;
        try
        {
            var record = (await service.HistoryAsync()).FirstOrDefault(r => r.Id == row.Id);
            if (record is null) return;
            await service.DeleteAsync(record, await PhotosInUseElsewhereAsync());
            ClearResult();
            await RefreshListsAsync();
        }
        catch (Exception ex)
        {
            Message = $"That identification could not be deleted: {ex.Message}";
        }
    }

    private async Task ShowAsync(IdentificationView view, string? photoPath)
    {
        ClearResult();
        if (view.IsWaiting)
        {
            // No signal, allowance used up, or a key problem: the request stays queued.
            Message = view.Message is { Length: > 0 } m && !m.Contains("could not be reached")
                ? $"{m} The photos are saved and can be sent later with Send waiting photos."
                : IdentificationText.Queued;
            return;
        }
        if (view.Match is null)
        {
            Message = view.Message ?? "The identification did not return a result.";
            return;
        }

        var match = view.Match;
        var names = new Dictionary<CandidateMatch, string?>();
        var counties = new Dictionary<CandidateMatch, string?>();
        var summaries = await reference.GetWeedSummariesAsync();
        foreach (var c in match.Candidates)
        {
            names[c] = await RegulatedNameAsync(c);
            // A county-option weed is said to be one, with its county, wherever the result names it.
            counties[c] = c.WeedId is { } id && summaries.FirstOrDefault(w => w.Id == id) is { Status: KansasWeedId.Core.Data.RegulatoryStatus.CountyOption } w ? w.County ?? "" : null;
        }

        LeadPhoto = photoPath;
        Outcome = match.Outcome;
        Headline = match.Headline;
        Explanation = IdentificationText.Explain(match, service.Identifier.DisplayName, c => names.GetValueOrDefault(c), c => counties.GetValueOrDefault(c));
        Caution = match.Outcome == IdentificationOutcome.NotListed
            ? IdentificationText.NotListedCaution
            : match.Lead is { IsFederalOnly: true } ? IdentificationText.FederalCaution : IdentificationText.NeverCertain;
        ServiceLine = $"Identified by {service.Identifier.DisplayName}" + (view.Record.Project is { Length: > 0 } p ? $" (flora: {p})" : "") + ".";

        foreach (var c in match.Candidates)
        {
            Candidates.Add(new CandidateRow(
                c.Candidate.ScientificName,
                string.Join(", ", c.Candidate.CommonNames.Take(3)),
                IdentificationText.Percent(c.Candidate.Score),
                IdentificationText.StatusOf(c, names[c], counties[c]),
                c.Note,
                c.IsRegulated,
                c.WeedId,
                c.Kind == MatchKind.Weed ? null : c.FederalEntryId,
                c.WeedId is not null ? $"Open {names[c] ?? "profile"}" : "Open the federal entry"));
        }

        // The document's own Description beside the photo, so the match can be confirmed by eye.
        if (match.Lead is { WeedId: { } weedId } && match.Outcome != IdentificationOutcome.NotListed && await reference.GetWeedAsync(weedId) is { } weed)
        {
            var all = await reference.GetWeedSummariesAsync();
            var profile = WeedProfileBuilder.Build(weed, [], null, all);
            foreach (var paragraph in profile.Description) Description.Add(paragraph);
            DescriptionHeading = $"Description of {weed.CommonName} from the KDA document";
            DescriptionSource = profile.SourceLine;
            HasDescription = Description.Count > 0;
            var others = profile.LookAlikes.Select(l => l.CommonName).ToList();
            if (others.Count > 0)
                LookAlikeWarning = $"Compare with {JoinNames(others)} before deciding: {(others.Count == 1 ? "it is" : "they are")} on the list too and {(others.Count == 1 ? "has a similar name" : "have similar names")}. (This grouping is the app's, not from the documents.)";
        }
        _shownRecordId = view.Record.Id;
        HasResult = true;
    }

    private static string JoinNames(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "",
        1 => names[0],
        _ => string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1],
    };

    private async Task<string?> RegulatedNameAsync(CandidateMatch match)
    {
        if (match.WeedId is { } weedId) return (await reference.GetWeedSummariesAsync()).FirstOrDefault(w => w.Id == weedId)?.CommonName;
        if (match.FederalEntryId is { } entryId && await reference.GetFederalEntryAsync(entryId) is { } entry) return FederalText.DisplayName(entry);
        return null;
    }

    [RelayCommand]
    private static Task OpenCandidateAsync(CandidateRow? row)
    {
        if (row?.WeedId is { } weedId) return Navigator.GoToAsync($"weed?id={Uri.EscapeDataString(weedId)}");
        if (row?.FederalEntryId is { } entryId) return Navigator.GoToAsync($"federalentry?id={Uri.EscapeDataString(entryId)}");
        return Task.CompletedTask;
    }

    [RelayCommand]
    private static Task OpenKeyAsync() => Navigator.GoToAsync("key");
}
