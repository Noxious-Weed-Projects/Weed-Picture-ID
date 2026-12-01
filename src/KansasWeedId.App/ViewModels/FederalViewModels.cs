using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KansasWeedId.Core.Data;
using KansasWeedId.Core.Profiles;
using KansasWeedId.Core.Storage;

namespace KansasWeedId.App.ViewModels;

/// <summary>A row of the federal list. The first row of each group carries the heading of that group.</summary>
public sealed record FederalListItem(string Id, string Name, string CommonNames, string RankText, string? GroupHeading = null)
{
    public bool HasGroupHeading => GroupHeading is not null;

    /// <summary>What a screen reader announces for the row.</summary>
    public override string ToString() => CommonNames.Length == 0 ? $"{Name}, {RankText}" : $"{Name}, {CommonNames}, {RankText}";
}

/// <summary>The Federal Noxious Weed Quarantine list. These species have no control tabs: the order prohibits moving them.</summary>
public partial class FederalListViewModel(IReferenceData reference) : ObservableObject
{
    private FederalQuarantine? _federal;

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    [ObservableProperty]
    public partial string Prohibition { get; set; } = "";

    [ObservableProperty]
    public partial string SourceLine { get; set; } = "";

    [ObservableProperty]
    public partial bool NothingFound { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<FederalListItem> Entries { get; set; } = [];

    [ObservableProperty]
    public partial FederalListItem? SelectedEntry { get; set; }

    public string NoControlMethods => AppText.FederalNoControlMethods;
    public string ReportAdvice => AppText.FederalReport;

    partial void OnSearchTextChanged(string value) => Rebuild();

    partial void OnSelectedEntryChanged(FederalListItem? value)
    {
        if (value is null) return;
        SelectedEntry = null;
        _ = Navigator.GoToAsync($"federalentry?id={Uri.EscapeDataString(value.Id)}");
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (_federal is not null || IsLoading) return;
        IsLoading = true;
        Error = null;
        try
        {
            _federal = await reference.GetFederalAsync();
            if (_federal is null)
            {
                Error = "The federal quarantine list is not in the loaded data.";
                return;
            }
            Prohibition = _federal.MovementProhibitionText;
            SourceLine = FederalText.SourceLine(_federal);
            Rebuild();
        }
        catch (Exception ex)
        {
            Error = $"The federal list could not be loaded: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void Rebuild()
    {
        if (_federal is null) return;
        var query = SearchText.Trim();
        var rows = new List<FederalListItem>();
        foreach (var group in _federal.Groups)
        {
            var items = group.Entries
                .Where(e => query.Length == 0
                    || e.ScientificName.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || e.CommonNames.Any(c => c.Contains(query, StringComparison.OrdinalIgnoreCase)))
                .Select(e => new FederalListItem(e.Id, FederalText.DisplayName(e), string.Join(", ", e.CommonNames), FederalText.RankText(e)))
                .ToList();
            for (var i = 0; i < items.Count; i++)
                rows.Add(i == 0 ? items[i] with { GroupHeading = $"{FederalText.GroupTitle(group)} ({items.Count})" } : items[i]);
        }
        Entries = rows;
        NothingFound = rows.Count == 0;
    }
}

/// <summary>One federal quarantine entry: what it is, the movement prohibition, and reporting advice. No control methods.</summary>
public partial class FederalEntryViewModel(IReferenceData reference) : ObservableObject, IQueryAttributable
{
    [ObservableProperty]
    public partial FederalEntry? Entry { get; set; }

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    public partial string Prohibition { get; set; } = "";

    [ObservableProperty]
    public partial string RegulatedArticles { get; set; } = "";

    [ObservableProperty]
    public partial string SourceLine { get; set; } = "";

    [ObservableProperty]
    public partial string GroupTitle { get; set; } = "";

    public ObservableCollection<string> Letterhead { get; } = [];
    public ObservableCollection<string> Exceptions { get; } = [];

    public bool HasEntry => Entry is not null;
    public string Title => Entry is null ? "" : FederalText.DisplayName(Entry);
    public string AsPrinted => Entry?.AsPrinted ?? "";
    public string CommonNames => Entry is null || Entry.CommonNames.Count == 0 ? "" : string.Join(", ", Entry.CommonNames);
    public bool HasCommonNames => Entry?.CommonNames.Count > 0;
    public string RankText => Entry is null ? "" : FederalText.RankText(Entry);
    public bool HasExceptions => Exceptions.Count > 0;
    public bool HasLetterhead => Letterhead.Count > 0;
    public string ExceptionsHeading => Entry is null ? "" : FederalText.ExceptionsHeading(Entry);
    public string NoControlMethods => AppText.FederalNoControlMethods;
    public string ReportAdvice => AppText.FederalReport;
    public string LetterheadCaption => AppText.FederalLetterhead;

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("id", out var value) && value is string id) _ = LoadAsync(Uri.UnescapeDataString(id));
    }

    public async Task LoadAsync(string id)
    {
        try
        {
            var federal = await reference.GetFederalAsync();
            var entry = await reference.GetFederalEntryAsync(id);
            if (federal is null || entry is null)
            {
                Error = "This entry is not in the loaded data.";
                return;
            }
            Prohibition = federal.MovementProhibitionText;
            RegulatedArticles = federal.RegulatedArticlesText ?? "";
            SourceLine = FederalText.SourceLine(federal);
            GroupTitle = federal.Groups.Where(g => g.Entries.Any(e => e.Id == id)).Select(FederalText.GroupTitle).FirstOrDefault() ?? "";
            Letterhead.Clear();
            foreach (var line in FederalText.Letterhead(federal)) Letterhead.Add(line);
            Exceptions.Clear();
            foreach (var excluded in entry.ExcludedSpecies) Exceptions.Add(excluded.Authority is null ? excluded.ScientificName : $"{excluded.ScientificName} {excluded.Authority}");
            Entry = entry;
            OnPropertyChanged(string.Empty);
        }
        catch (Exception ex)
        {
            Error = $"The entry could not be loaded: {ex.Message}";
        }
    }
}
