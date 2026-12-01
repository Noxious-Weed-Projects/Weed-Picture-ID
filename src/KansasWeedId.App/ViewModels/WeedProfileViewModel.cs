using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KansasWeedId.Core.Data;
using KansasWeedId.Core.Profiles;
using KansasWeedId.Core.Storage;

namespace KansasWeedId.App.ViewModels;

/// <summary>One weed: status, description, prevention, and the four control tabs.</summary>
public partial class WeedProfileViewModel(IReferenceData reference) : ObservableObject, IQueryAttributable
{
    private int _loadNumber;

    [ObservableProperty]
    public partial WeedProfile? Profile { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCultural), nameof(IsMechanical), nameof(IsChemical), nameof(IsBiological), nameof(ShowLabelNotice),
        nameof(CulturalTabLabel), nameof(MechanicalTabLabel), nameof(ChemicalTabLabel), nameof(BiologicalTabLabel))]
    public partial string SelectedTab { get; set; } = "Cultural";

    public bool HasProfile => Profile is not null;
    public bool IsCultural => SelectedTab == "Cultural";
    public bool IsMechanical => SelectedTab == "Mechanical";
    public bool IsChemical => SelectedTab == "Chemical";
    public bool IsBiological => SelectedTab == "Biological";

    /// <summary>The label notice stays on screen for as long as the Chemical tab is open.</summary>
    public bool ShowLabelNotice => HasProfile && IsChemical;

    // What a screen reader says for each tab button, including which one is open.
    public string CulturalTabLabel => TabLabel("Cultural");
    public string MechanicalTabLabel => TabLabel("Mechanical");
    public string ChemicalTabLabel => TabLabel("Chemical");
    public string BiologicalTabLabel => TabLabel("Biological");

    private string TabLabel(string tab) => SelectedTab == tab ? $"{tab} control, selected" : $"{tab} control";

    // Values the page binds to directly, so the XAML stays simple.
    public string Title => Profile?.Weed.CommonName ?? "";
    public string ScientificName => Profile?.Weed.ScientificNameAsPrinted ?? "";
    public string StatusText => Profile is null ? "" : Profile.StatusDetail is null ? Profile.StatusBadge : $"{Profile.StatusBadge}: {Profile.StatusDetail}";
    public string Citation => Profile?.Weed.KarCitation ?? "";
    public bool HasCitation => !string.IsNullOrEmpty(Profile?.Weed.KarCitation);
    public bool HasGeneralNotes => Profile?.GeneralNotes.Count > 0;
    public bool HasLookAlikes => Profile?.LookAlikes.Count > 0;
    public bool HasHerbicides => Profile?.Herbicides.Count > 0;
    public bool HasDocumentTiming => Profile?.DocumentTiming is not null;
    public bool HasGuideTiming => Profile?.Timing.Count > 0;
    public bool HasTimingMessage => Profile?.TimingMessage is not null;
    public bool HasUncoveredHerbicides => Profile?.UncoveredHerbicides is not null;
    public string DescriptionHeading => Heading(w => w.Description, "Description");
    public string PreventionHeading => Heading(w => w.PreventionOfSpread, "Prevention of Spread");
    public string PracticesHeading => Heading(w => w.ControlPractices, "Control Practices");
    public string LabelNotice => AppText.LabelNotice;
    public string RatesNotice => AppText.RatesNotice;
    public string SimilarNamesNotice => AppText.SimilarNames;
    public string DocumentTimingCaption => AppText.DocumentTimingAlsoAbove;

    private string Heading(Func<Weed, SectionText> section, string fallback)
    {
        var printed = Profile is null ? "" : section(Profile.Weed).HeadingAsPrinted;
        return printed.Length == 0 ? fallback : printed;
    }

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("tab", out var tab) && tab is "Cultural" or "Mechanical" or "Chemical" or "Biological") SelectedTab = (string)tab;
        if (query.TryGetValue("id", out var value) && value is string id) _ = LoadAsync(Uri.UnescapeDataString(id));
    }

    public async Task LoadAsync(string id)
    {
        // If two loads overlap, only the latest one may show its result.
        var number = ++_loadNumber;
        IsLoading = true;
        Error = null;
        try
        {
            var weed = await reference.GetWeedAsync(id);
            if (number != _loadNumber) return;
            if (weed is null)
            {
                Profile = null;
                Error = "This weed is not in the loaded data.";
                OnPropertyChanged(string.Empty);
                return;
            }
            var timing = await reference.GetTimingAsync(id);
            var info = await reference.GetInfoAsync();
            var all = await reference.GetWeedSummariesAsync();
            if (number != _loadNumber) return;
            Profile = WeedProfileBuilder.Build(weed, timing, info.TimingSource, all);
            OnPropertyChanged(string.Empty); // every derived value above depends on Profile
        }
        catch (Exception ex)
        {
            if (number != _loadNumber) return;
            Profile = null;
            Error = $"The profile could not be loaded: {ex.Message}";
            OnPropertyChanged(string.Empty);
        }
        finally
        {
            if (number == _loadNumber) IsLoading = false;
        }
    }

    [RelayCommand]
    private void SelectTab(string tab) => SelectedTab = tab;

    /// <summary>Opens a similar-named weed in place of this one, so going back and forth does not pile up pages.</summary>
    [RelayCommand]
    private static Task OpenWeedAsync(LookAlike? weed) =>
        weed is null ? Task.CompletedTask : Navigator.GoToAsync($"../weed?id={Uri.EscapeDataString(weed.WeedId)}");
}
