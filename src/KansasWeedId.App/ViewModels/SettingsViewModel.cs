using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KansasWeedId.Core.Settings;

namespace KansasWeedId.App.ViewModels;

public partial class SettingsViewModel(AppSettings settings, KansasWeedId.Core.Storage.IReferenceData reference) : ObservableObject
{
    private bool _loaded;

    /// <summary>What is typed in the key box. The stored key is never shown back in full.</summary>
    [ObservableProperty]
    public partial string ApiKeyInput { get; set; } = "";

    [ObservableProperty]
    public partial string ApiKeyStatus { get; set; } = "";

    [ObservableProperty]
    public partial bool HasApiKey { get; set; }

    [ObservableProperty]
    public partial string PlantNetProject { get; set; } = AppSettings.DefaultPlantNetProject;

    [ObservableProperty]
    public partial bool RemindersEnabled { get; set; }

    [ObservableProperty]
    public partial string FollowUpDays { get; set; } = AppSettings.DefaultFollowUpDays.ToString();

    [ObservableProperty]
    public partial string Message { get; set; } = "";

    /// <summary>The citations of the sources behind the app's data, word for word as the importer recorded them.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<string> DataSources { get; set; } = Array.Empty<string>();

    [ObservableProperty]
    public partial string DataSummary { get; set; } = "";

    /// <summary>
    /// Called each time the page appears. Preferences are read once, so coming back to the tab
    /// does not throw away something typed but not yet saved; the key status is always refreshed.
    /// </summary>
    [RelayCommand]
    public async Task LoadAsync()
    {
        try
        {
            if (!_loaded)
            {
                PlantNetProject = settings.PlantNetProject;
                RemindersEnabled = settings.RemindersEnabled;
                FollowUpDays = settings.FollowUpDays.ToString();
                _loaded = true;
            }
            await RefreshKeyStatusAsync();
            await LoadSourcesAsync();
        }
        catch (Exception ex)
        {
            Message = $"Settings could not be read on this device: {ex.Message}";
        }
    }

    private async Task LoadSourcesAsync()
    {
        try
        {
            var info = await reference.GetInfoAsync();
            var lines = new List<string> { "Kansas Department of Agriculture, Official Control Methods for each listed weed, and the Federal Noxious Weed Quarantine order." };
            if (info.TimingSource is { } timing) lines.Add(timing.Citation ?? timing.Title);
            lines.AddRange(info.TaxonomyCitations);
            DataSources = lines.ToArray();
            DataSummary = $"{info.WeedCount} weeds, {info.FederalEntryCount} federal entries and {info.TimingRowCount} timing rows, read from the documents on {FormatGenerated(info.GeneratedUtc)}.";
        }
        catch (Exception)
        {
            DataSummary = "The weed data could not be read.";
        }
    }

    private static string FormatGenerated(string generatedUtc) =>
        DateTime.TryParse(generatedUtc, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var when)
            ? when.ToLocalTime().ToString("d MMM yyyy", System.Globalization.CultureInfo.CurrentCulture)
            : generatedUtc;

    private async Task RefreshKeyStatusAsync()
    {
        var key = await settings.GetStoredPlantNetApiKeyAsync();
        HasApiKey = key is not null;
        ApiKeyStatus = key is not null
            ? $"A key is stored on this device (ends in …{(key.Length > 4 ? key[^4..] : "****")}). It is used for photo identification."
            : settings.HasBuiltInPlantNetApiKey
                ? "This copy of the app has a Pl@ntNet key built in, so photo identification works without entering one. A key saved here would be used instead."
                : "No key stored. Photo identification needs a Pl@ntNet API key.";
    }

    [RelayCommand]
    public async Task SaveApiKeyAsync()
    {
        if (string.IsNullOrWhiteSpace(ApiKeyInput))
        {
            Message = "Type or paste the key first.";
            return;
        }
        try
        {
            await settings.SetPlantNetApiKeyAsync(ApiKeyInput);
            ApiKeyInput = "";
            Message = "Key saved in this device's secure storage.";
            await RefreshKeyStatusAsync();
        }
        catch (Exception ex)
        {
            // The message never includes the key itself.
            Message = $"The key could not be saved on this device: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task ClearApiKeyAsync()
    {
        try
        {
            await settings.SetPlantNetApiKeyAsync(null);
            ApiKeyInput = "";
            Message = "Key removed from this device.";
            await RefreshKeyStatusAsync();
        }
        catch (Exception ex)
        {
            Message = $"The key could not be removed: {ex.Message}";
        }
    }

    [RelayCommand]
    public void SavePreferences()
    {
        if (!int.TryParse(FollowUpDays, out var days) || days is < 1 or > 365)
        {
            Message = "Enter a number of days from 1 to 365.";
            return;
        }
        try
        {
            settings.PlantNetProject = PlantNetProject;
            settings.RemindersEnabled = RemindersEnabled;
            settings.FollowUpDays = days;
            PlantNetProject = settings.PlantNetProject;
            FollowUpDays = settings.FollowUpDays.ToString();
            Message = "Preferences saved.";
        }
        catch (Exception ex)
        {
            Message = $"Preferences could not be saved: {ex.Message}";
        }
    }
}
