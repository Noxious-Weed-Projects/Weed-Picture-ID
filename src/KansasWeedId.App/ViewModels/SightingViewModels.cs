using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KansasWeedId.App.Services;
using KansasWeedId.Core.Data;
using KansasWeedId.Core.Identification;
using KansasWeedId.Core.Profiles;
using KansasWeedId.Core.Sightings;
using KansasWeedId.Core.Storage;

namespace KansasWeedId.App.ViewModels;

// Sightings: the list with its export, and the screen that records or edits one. The rules
// (what is saved, what the CSV holds, which photos may be deleted) live in KansasWeedId.Core.Sightings.

public sealed record SightingRow(int Id, string Name, string Status, string When, string Where, string? PhotoPath, string? Stage)
{
    public bool HasPhoto => PhotoPath is not null;
    public bool HasStage => !string.IsNullOrWhiteSpace(Stage);
    public string OpenLabel => $"Open sighting of {Name} on {When}";
    public override string ToString() => $"{Name}, {Status}, {When}, {Where}";
}

/// <summary>The Sightings tab: every sighting on the device, newest first, and the export.</summary>
public partial class SightingsViewModel(SightingService service, IReferenceData reference, ISiteRepository sites, IPhotoStore photos, IFileExporter exporter, IClock clock) : ObservableObject
{
    private int _loadNumber;

    public ObservableCollection<SightingRow> Sightings { get; } = [];

    [ObservableProperty]
    public partial bool HasSightings { get; set; }

    [ObservableProperty]
    public partial string CountLine { get; set; } = "";

    [ObservableProperty]
    public partial string Message { get; set; } = "";

    [ObservableProperty]
    public partial string ExportMessage { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NotBusy))]
    public partial bool IsBusy { get; set; }

    public bool NotBusy => !IsBusy;
    public string OnDeviceOnly => SightingText.OnDeviceOnly;
    public string ExportNote => SightingText.ExportNote;

    [RelayCommand]
    public async Task LoadAsync()
    {
        var number = ++_loadNumber;
        try
        {
            var lists = await SightingLists.LoadAsync(reference);
            var rows = (await service.ListAsync()).Select(s => new SightingRow(
                s.Id,
                lists.NameOf(s),
                lists.StatusOf(s),
                s.DateUtc.ToLocalTime().ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture),
                s.Latitude is { } lat && s.Longitude is { } lon ? SightingText.Coordinates(lat, lon, s.AccuracyMeters) : "No GPS point",
                s.Photos.FirstOrDefault(photos.Exists) is { } photo ? photos.PathOf(photo) : null,
                s.GrowthStage)).ToList();

            if (number != _loadNumber) return; // a newer load is on its way
            Sightings.Clear();
            foreach (var row in rows) Sightings.Add(row);
            HasSightings = rows.Count > 0;
            CountLine = rows.Count == 1 ? "1 sighting on this device." : $"{rows.Count} sightings on this device.";
            Message = "";
        }
        catch (Exception ex)
        {
            Message = $"The sightings could not be read: {ex.Message}";
        }
    }

    [RelayCommand]
    private static Task AddAsync() => Navigator.GoToAsync("sighting");

    [RelayCommand]
    private static Task OpenAsync(SightingRow? row) => row is null ? Task.CompletedTask : Navigator.GoToAsync($"sighting?id={row.Id}");

    [RelayCommand]
    private Task ExportCsvAsync() => ExportAsync(withPhotos: false);

    [RelayCommand]
    private Task ExportZipAsync() => ExportAsync(withPhotos: true);

    private static string Done(string where, string message) => where.StartsWith("Export cancelled", StringComparison.Ordinal) ? where : message;

    private async Task ExportAsync(bool withPhotos)
    {
        if (IsBusy) return;
        IsBusy = true;
        ExportMessage = "";
        try
        {
            var all = await service.ListAsync();
            if (all.Count == 0)
            {
                ExportMessage = "There are no sightings to export yet.";
                return;
            }
            var lists = await SightingLists.LoadAsync(reference);
            var siteNames = (await sites.ListAsync()).ToDictionary(s => s.Id, s => s.Name);
            var csv = SightingExport.Csv(all, lists, siteNames);
            var now = clock.UtcNow.ToLocalTime();
            var count = all.Count == 1 ? "1 sighting" : $"{all.Count} sightings";

            if (withPhotos)
            {
                var missing = 0;
                var where = await exporter.ExportAsync(SightingExport.FileName(now, "zip"), async stream => missing = await SightingExport.ZipAsync(stream, csv, all, photos), "Kansas Weed ID sightings");
                ExportMessage = Done(where, $"{count} exported with photos. {where}") + (missing == 0 || where.StartsWith("Export cancelled", StringComparison.Ordinal) ? "" : $" {missing} {(missing == 1 ? "photo is" : "photos are")} no longer on this device and could not be included.");
            }
            else
            {
                var bytes = SightingExport.CsvBytes(csv);
                var where = await exporter.ExportAsync(SightingExport.FileName(now, "csv"), stream => stream.WriteAsync(bytes).AsTask(), "Kansas Weed ID sightings");
                ExportMessage = Done(where, $"{count} exported. {where}");
            }
        }
        catch (Exception ex)
        {
            ExportMessage = $"The export could not be written: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}

public sealed record SightingPhoto(string FileName, string Path)
{
    public string RemoveLabel => "Remove this photo";
}

/// <summary>Record or edit one sighting: photos, GPS point, date, plant, growth stage, notes.</summary>
public partial class SightingViewModel(
    SightingService service, IdentificationService identification, IReferenceData reference, ISiteRepository sites,
    IPhotoStore photoStore, IPhotoPicker picker, ILocationProvider location, PendingPhotos pending, IClock clock) : ObservableObject, IQueryAttributable
{
    private const string NotIdentified = "Not identified yet";
    private const string FederalChoice = "A federal quarantine species (choose below)";
    private const string OtherChoice = "Another plant (name it below)";
    private const string ChooseFederal = "Choose from the federal list";
    private const string NoSite = "No site";

    private int _sightingId;
    private int _identificationId;
    private bool _loaded;
    private bool _filling;
    private Sighting _sighting = new();
    private SightingLists? _lists;
    private IReadOnlyList<(string Text, string Id)> _federal = [];
    private IReadOnlyList<Site> _sites = [];
    private int _locateNumber;
    private readonly List<string> _added = [];
    private readonly List<string> _removed = [];

    public ObservableCollection<SightingPhoto> Photos { get; } = [];

    [ObservableProperty]
    public partial string PageTitle { get; set; } = "New sighting";

    [ObservableProperty]
    public partial IReadOnlyList<string> PlantChoices { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFederalChoice), nameof(IsOtherChoice))]
    public partial string? SelectedPlant { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<string> FederalChoices { get; set; } = [];

    [ObservableProperty]
    public partial string? SelectedFederal { get; set; }

    [ObservableProperty]
    public partial string OtherName { get; set; } = "";

    [ObservableProperty]
    public partial string IdentifiedLine { get; set; } = "";

    [ObservableProperty]
    public partial DateTime? Date { get; set; }

    [ObservableProperty]
    public partial TimeSpan? Time { get; set; }

    [ObservableProperty]
    public partial string Latitude { get; set; } = "";

    [ObservableProperty]
    public partial string Longitude { get; set; } = "";

    [ObservableProperty]
    public partial string AccuracyLine { get; set; } = "";

    [ObservableProperty]
    public partial string LocationMessage { get; set; } = "";

    [ObservableProperty]
    public partial bool IsLocating { get; set; }

    [ObservableProperty]
    public partial string GrowthStage { get; set; } = "";

    [ObservableProperty]
    public partial string Notes { get; set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<string> SiteNames { get; set; } = [];

    [ObservableProperty]
    public partial string? SelectedSite { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = "";

    [ObservableProperty]
    public partial string PhotoMessage { get; set; } = "";

    [ObservableProperty]
    public partial bool IsExisting { get; set; }

    [ObservableProperty]
    public partial bool IsMissing { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAddPhoto))]
    public partial bool IsBusy { get; set; }

    public bool IsFederalChoice => SelectedPlant == FederalChoice;
    public bool IsOtherChoice => SelectedPlant == OtherChoice;
    public bool HasPhotos => Photos.Count > 0;
    public bool CanAddPhoto => !IsBusy && Photos.Count < SightingService.MaxPhotos;
    public string NotesHint => SightingText.NotesHint;
    public string OnDeviceOnly => SightingText.OnDeviceOnly;
    public string PhotoHint => $"Up to {SightingService.MaxPhotos} photos. They are kept in the app on this device.";

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        _sightingId = Query.Int(query, "id");
        _identificationId = Query.Int(query, "identificationId");
    }

    public async Task LoadAsync()
    {
        if (_loaded) return;
        _loaded = true;
        _filling = true;
        try
        {
            _lists = await SightingLists.LoadAsync(reference);
            _sites = await sites.ListAsync();
            var federal = await reference.GetFederalAsync();
            _federal = (federal?.Groups.SelectMany(g => g.Entries) ?? [])
                .Select(e => (Text: e.CommonNames.Count > 0 ? $"{FederalText.DisplayName(e)} ({e.CommonNames[0]})" : FederalText.DisplayName(e), e.Id))
                .GroupBy(x => x.Text).Select(g => g.First())
                .OrderBy(x => x.Text, StringComparer.OrdinalIgnoreCase).ToList();

            PlantChoices = new[] { NotIdentified }.Concat(_lists.Weeds.Select(w => w.CommonName)).Concat(_federal.Count > 0 ? new[] { FederalChoice, OtherChoice } : new[] { OtherChoice }).ToArray();
            FederalChoices = new[] { ChooseFederal }.Concat(_federal.Select(f => f.Text)).ToArray();
            SiteNames = new[] { NoSite }.Concat(_sites.Select(s => s.Name)).ToArray();

            if (_sightingId != 0)
            {
                if (await service.GetAsync(_sightingId) is not { } existing)
                {
                    IsMissing = true;
                    Message = "This sighting is no longer on the device.";
                    return;
                }
                _sighting = existing;
                IsExisting = true;
                PageTitle = "Sighting";
            }
            else if (_identificationId != 0 && await service.FromIdentificationAsync(_identificationId, identification, _lists) is { } fromPhoto)
            {
                _sighting = fromPhoto;
            }
            else
            {
                _sighting = new Sighting { DateUtc = clock.UtcNow };
            }

            var local = _sighting.DateUtc.ToLocalTime();
            Date = local.Date;
            Time = new TimeSpan(local.Hour, local.Minute, 0);
            Latitude = Number(_sighting.Latitude);
            Longitude = Number(_sighting.Longitude);
            AccuracyLine = _sighting.AccuracyMeters is { } a ? $"Position from the device, within about {Math.Round(a):0} m." : "";
            GrowthStage = _sighting.GrowthStage ?? "";
            Notes = _sighting.Notes ?? "";
            SelectedSite = _sites.FirstOrDefault(s => s.Id == _sighting.SiteId)?.Name ?? NoSite;
            foreach (var photo in _sighting.Photos.Where(photoStore.Exists)) Photos.Add(new SightingPhoto(photo, photoStore.PathOf(photo)));
            PhotosChanged();

            if (_lists.Weed(_sighting) is { } weed)
            {
                SelectedPlant = weed.CommonName;
            }
            else if (_lists.Federal(_sighting) is { } entry && _federal.FirstOrDefault(f => f.Id == entry.Id) is { Text: not null } choice)
            {
                SelectedPlant = FederalChoice;
                SelectedFederal = choice.Text;
            }
            else if (!string.IsNullOrWhiteSpace(_sighting.Name))
            {
                SelectedPlant = OtherChoice;
                OtherName = _sighting.Name!;
            }
            else
            {
                SelectedPlant = NotIdentified;
            }
            SelectedFederal ??= ChooseFederal;

            if (_sighting.IdentifiedScientificName is { Length: > 0 } identified)
            {
                var score = _sighting.IdentificationScore is { } s ? $", {IdentificationText.Percent(s)}" : "";
                var outcome = OutcomeText.Headline(_sighting.Outcome);
                IdentifiedLine = $"Photo identification: {identified}{score}{(outcome.Length > 0 ? $". {outcome}" : "")}. {SightingText.PhotoMatchNote}";
            }

            if (!IsExisting && _sighting.Latitude is null)
            {
                if (_identificationId != 0)
                {
                    // The photos may have been taken somewhere else, earlier: the place the device is
                    // in now is not offered as the sighting's point.
                    LocationMessage = "No GPS point was saved with these photos. Choose Use my location only if you are still at the plant, or type the coordinates.";
                }
                else if (await location.IsAllowedAsync())
                {
                    // A blank new sighting takes the position straight away when the app is already allowed
                    // to read it. It never asks for permission on its own; "Use my location" does that.
                    _ = LocateAsync(askPermission: false);
                }
            }
        }
        catch (Exception ex)
        {
            Message = $"The sighting could not be opened: {ex.Message}";
        }
        finally
        {
            _filling = false;
        }
    }

    private static string Number(double? value) => value?.ToString("0.000000", CultureInfo.InvariantCulture) ?? "";

    private void PhotosChanged()
    {
        OnPropertyChanged(nameof(HasPhotos));
        OnPropertyChanged(nameof(CanAddPhoto));
    }

    partial void OnLatitudeChanged(string value) => CoordinatesTyped();

    partial void OnLongitudeChanged(string value) => CoordinatesTyped();

    /// <summary>
    /// Coordinates typed by hand are not a reading from the device: the accuracy no longer applies,
    /// and a position still being read must not replace what was typed.
    /// </summary>
    private void CoordinatesTyped()
    {
        if (_filling) return;
        AccuracyLine = "";
        AbandonLocate();
    }

    private void AbandonLocate()
    {
        _locateNumber++;
        IsLocating = false;
        if (LocationMessage == "Reading the position...") LocationMessage = "";
    }

    [RelayCommand]
    private Task UseLocationAsync() => LocateAsync(askPermission: true);

    private async Task LocateAsync(bool askPermission)
    {
        // Each read has a number; a read that has been overtaken (by typing, clearing or a newer read) is ignored.
        var number = ++_locateNumber;
        IsLocating = true;
        LocationMessage = "Reading the position...";
        try
        {
            var result = await location.GetAsync(askPermission);
            if (number != _locateNumber) return;
            if (result.Fix is { } fix)
            {
                var wasFilling = _filling;
                _filling = true;
                Latitude = Number(fix.Latitude);
                Longitude = Number(fix.Longitude);
                _filling = wasFilling;
                _sighting.AccuracyMeters = fix.AccuracyMeters;
                AccuracyLine = fix.AccuracyMeters is { } a ? $"Position from the device, within about {Math.Round(a):0} m." : "Position from the device.";
                LocationMessage = "";
            }
            else
            {
                // Quietly give up when the position was only tried because it was already allowed.
                LocationMessage = askPermission ? result.Message : "";
            }
        }
        catch (Exception)
        {
            if (number == _locateNumber) LocationMessage = askPermission ? "The device did not give a position. Try again, or type the coordinates." : "";
        }
        finally
        {
            if (number == _locateNumber) IsLocating = false;
        }
    }

    [RelayCommand]
    private void ClearLocation()
    {
        AbandonLocate();
        Latitude = "";
        Longitude = "";
        _sighting.AccuracyMeters = null;
        AccuracyLine = "";
        LocationMessage = "";
    }

    [RelayCommand]
    private Task TakePhotoAsync() => AddPhotosAsync(() => picker.CaptureAsync());

    [RelayCommand]
    private Task ChoosePhotosAsync() => AddPhotosAsync(() => picker.PickAsync(SightingService.MaxPhotos - Photos.Count));

    private async Task AddPhotosAsync(Func<Task<IReadOnlyList<PickedPhoto>>> pick)
    {
        if (!CanAddPhoto) return;
        IsBusy = true;
        PhotoMessage = "";
        try
        {
            var refused = 0;
            foreach (var picked in await pick())
            {
                if (Photos.Count >= SightingService.MaxPhotos) break;
                try
                {
                    await using var stream = await picked.Open();
                    var name = await photoStore.SaveAsync(stream);
                    pending.Add(name); // kept safe from the clean-up of unused photos until the sighting is saved
                    _added.Add(name);
                    Photos.Add(new SightingPhoto(name, photoStore.PathOf(name)));
                }
                catch (NotSupportedException)
                {
                    refused++;
                }
            }
            if (refused > 0) PhotoMessage = refused == 1 ? "One photo was not a JPEG or PNG image and was left out." : $"{refused} photos were not JPEG or PNG images and were left out.";
        }
        catch (Exception ex)
        {
            PhotoMessage = $"The photo could not be added: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            PhotosChanged();
        }
    }

    [RelayCommand]
    private void RemovePhoto(SightingPhoto? photo)
    {
        if (IsBusy || photo is null || !Photos.Remove(photo)) return;
        _removed.Add(photo.FileName); // deleted from the device only once the change is saved
        PhotosChanged();
    }

    private static bool TryCoordinate(string text, double min, double max, out double? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        // A decimal comma is accepted as well as a full stop.
        if (!double.TryParse(text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || number < min || number > max) return false;
        value = number;
        return true;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsBusy || _lists is null) return;
        if (Date is not { } date)
        {
            Message = "Choose the date of the sighting.";
            return;
        }
        if (!TryCoordinate(Latitude, -90, 90, out var latitude) || !TryCoordinate(Longitude, -180, 180, out var longitude))
        {
            Message = "Latitude must be a number from -90 to 90 and longitude from -180 to 180, in decimal degrees (for example 38.52310 and -99.30912).";
            return;
        }
        if (latitude is null != longitude is null)
        {
            Message = "A GPS point needs both latitude and longitude. Fill in both or clear both.";
            return;
        }
        var when = DateTime.SpecifyKind(date.Date + (Time ?? TimeSpan.Zero), DateTimeKind.Local);
        if (when > clock.UtcNow.ToLocalTime().AddMinutes(5))
        {
            Message = "A sighting cannot be dated in the future.";
            return;
        }

        string? weedId = null, federalId = null, name = null;
        if (SelectedPlant == FederalChoice)
        {
            var choice = _federal.FirstOrDefault(f => f.Text == SelectedFederal);
            if (choice.Id is null)
            {
                Message = "Choose the species from the federal list, or pick another answer under Plant.";
                return;
            }
            federalId = choice.Id;
        }
        else if (SelectedPlant == OtherChoice)
        {
            name = OtherName.Trim();
            if (name.Length == 0)
            {
                Message = "Type the plant's name, or choose Not identified yet.";
                return;
            }
        }
        else if (_lists.Weeds.FirstOrDefault(w => w.CommonName == SelectedPlant) is { } weed)
        {
            weedId = weed.Id;
        }

        IsBusy = true;
        try
        {
            _sighting.DateUtc = when.ToUniversalTime();
            _sighting.WeedId = weedId;
            _sighting.FederalEntryId = federalId;
            _sighting.Name = name;
            _sighting.Name = weedId is not null || federalId is not null ? _lists.NameOf(_sighting) : name;
            // The accuracy belongs to a device reading; typed coordinates carry none.
            if (AccuracyLine.Length == 0) _sighting.AccuracyMeters = null;
            _sighting.Latitude = latitude;
            _sighting.Longitude = longitude;
            _sighting.GrowthStage = GrowthStage;
            _sighting.Notes = Notes;
            _sighting.SiteId = _sites.FirstOrDefault(s => s.Name == SelectedSite)?.Id;
            _sighting.Photos = Photos.Select(p => p.FileName).ToList();

            var missing = await service.SaveAsync(_sighting);
            foreach (var added in _added) pending.Remove(added);
            _added.Clear();
            await service.DeleteUnusedPhotosAsync(_removed);
            _removed.Clear();
            if (missing.Count > 0)
                await Dialogs.TellAsync("Photos", missing.Count == 1 ? "One photo was no longer on the device and was left out. The sighting is saved." : $"{missing.Count} photos were no longer on the device and were left out. The sighting is saved.");
            await Navigator.GoToAsync("..");
        }
        catch (Exception ex)
        {
            Message = $"The sighting could not be saved: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (!IsExisting) return;
        if (!await Dialogs.ConfirmAsync("Delete this sighting?", "Its photos are deleted from this device with it, unless an identification still uses them. This cannot be undone.", "Delete")) return;
        try
        {
            await service.DeleteAsync(_sighting.Id);
            await DiscardAsync();
            await Navigator.GoToAsync("..");
        }
        catch (Exception ex)
        {
            Message = $"The sighting could not be deleted: {ex.Message}";
        }
    }

    /// <summary>Called when the screen is left for good without saving: photos added here and never saved are removed.</summary>
    public async Task DiscardAsync()
    {
        if (_added.Count == 0) return;
        var added = _added.ToList();
        _added.Clear();
        foreach (var name in added) pending.Remove(name);
        try
        {
            await service.DeleteUnusedPhotosAsync(added);
        }
        catch (Exception)
        {
            // Left for the clean-up of unused photos.
        }
    }
}
