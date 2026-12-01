using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KansasWeedId.Core.Data;
using KansasWeedId.Core.Storage;

namespace KansasWeedId.App.ViewModels;

/// <summary>A row of the weed list. The first row of each group carries the heading of that group.</summary>
public sealed record WeedListItem(string Id, string CommonName, string ScientificName, string StatusText, string? GroupHeading = null)
{
    public bool HasGroupHeading => GroupHeading is not null;

    /// <summary>What a screen reader announces for the row.</summary>
    public override string ToString() => $"{CommonName}, {ScientificName}, {StatusText}";
}

/// <summary>The weed list: state noxious weeds, county-option weeds, and the way into the federal list and the manual key.</summary>
public partial class WeedsViewModel(IReferenceData reference) : ObservableObject
{
    private IReadOnlyList<WeedSummary> _all = [];

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    [ObservableProperty]
    public partial string FederalSummary { get; set; } = "";

    [ObservableProperty]
    public partial string SourceLine { get; set; } = "";

    [ObservableProperty]
    public partial bool NothingFound { get; set; }

    /// <summary>The rows shown. Replaced as a whole when the search changes, so the list updates once.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<WeedListItem> Weeds { get; set; } = [];

    /// <summary>The row just chosen (by tap, click or keyboard). Cleared again once its profile is open.</summary>
    [ObservableProperty]
    public partial WeedListItem? SelectedWeed { get; set; }

    public bool IsLoaded => _all.Count > 0;

    partial void OnSearchTextChanged(string value) => Rebuild();

    partial void OnSelectedWeedChanged(WeedListItem? value)
    {
        if (value is null) return;
        SelectedWeed = null;
        _ = Navigator.GoToAsync($"weed?id={Uri.EscapeDataString(value.Id)}");
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (IsLoading) return;
        IsLoading = true;
        Error = null;
        try
        {
            // The first call loads the bundled data into the database if this is the first run.
            var info = await reference.GetInfoAsync();
            _all = await reference.GetWeedSummariesAsync();
            FederalSummary = info.FederalEntryCount > 0 ? $"{info.FederalEntryCount} entries. Movement is prohibited." : "Not loaded.";
            SourceLine = "Source: KDA Official Control Methods. Works with no signal.";
            Rebuild();
        }
        catch (Exception ex)
        {
            Error = $"The weed data could not be loaded: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void Rebuild()
    {
        var query = SearchText.Trim();
        var shown = query.Length == 0
            ? _all
            : _all.Where(w => w.CommonName.Contains(query, StringComparison.OrdinalIgnoreCase) || w.ScientificName.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        var rows = new List<WeedListItem>();
        Add(rows, "State noxious weeds", shown.Where(w => w.Status == RegulatoryStatus.StateNoxious), _ => "State noxious weed");
        Add(rows, "County-option noxious weeds", shown.Where(w => w.Status == RegulatoryStatus.CountyOption),
            w => string.IsNullOrWhiteSpace(w.County) ? "County option" : $"County option: {w.County} County");
        Weeds = rows;
        NothingFound = _all.Count > 0 && rows.Count == 0;
    }

    private static void Add(List<WeedListItem> rows, string title, IEnumerable<WeedSummary> weeds, Func<WeedSummary, string> status)
    {
        string? heading = title;
        foreach (var w in weeds)
        {
            rows.Add(new WeedListItem(w.Id, w.CommonName, w.ScientificName, status(w), heading));
            heading = null;
        }
    }

    [RelayCommand]
    private static Task OpenFederalAsync() => Navigator.GoToAsync("federal");

    [RelayCommand]
    private static Task OpenKeyAsync() => Navigator.GoToAsync("key");
}

/// <summary>Shell navigation that does nothing, instead of failing, when no Shell is up yet.</summary>
public static class Navigator
{
    public static Task GoToAsync(string route) => Shell.Current is { } shell ? shell.GoToAsync(route) : Task.CompletedTask;
}
