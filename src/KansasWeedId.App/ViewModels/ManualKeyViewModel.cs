using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KansasWeedId.Core.Data;
using KansasWeedId.Core.Profiles;
using KansasWeedId.Core.Storage;

namespace KansasWeedId.App.ViewModels;

public sealed record KeyResultItem(string Id, string CommonName, string ScientificName, string Evidence, string NotStated, bool HasNotStated)
{
    public string OpenLabel => $"Open {CommonName}";

    /// <summary>What a screen reader announces for the row.</summary>
    public override string ToString() => $"{CommonName}, {ScientificName}";
}

/// <summary>
/// The manual key: narrow the weed list by growth form, flower colour and flowering month, using
/// only what the Description sections say. For use with no signal or a poor photo.
/// </summary>
public partial class ManualKeyViewModel(IReferenceData reference) : ObservableObject
{
    private const string Any = "Any";
    private IReadOnlyList<Weed> _weeds = [];

    public ObservableCollection<string> GrowthForms { get; } = [];
    public ObservableCollection<string> FlowerColors { get; } = [];
    public ObservableCollection<string> Months { get; } = [];
    public ObservableCollection<KeyResultItem> Matches { get; } = [];
    public ObservableCollection<KeyResultItem> Possible { get; } = [];
    public ObservableCollection<KeyResultItem> RuledOut { get; } = [];

    [ObservableProperty]
    public partial string SelectedGrowthForm { get; set; } = Any;

    [ObservableProperty]
    public partial string SelectedFlowerColor { get; set; } = Any;

    [ObservableProperty]
    public partial string SelectedMonth { get; set; } = Any;

    [ObservableProperty]
    public partial string Summary { get; set; } = "";

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    public partial bool HasMatches { get; set; }

    [ObservableProperty]
    public partial bool HasPossible { get; set; }

    [ObservableProperty]
    public partial bool HasRuledOut { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RuledOutButtonText))]
    public partial bool ShowRuledOut { get; set; }

    public string RuledOutButtonText => ShowRuledOut ? "Hide the weeds ruled out" : $"Show the {RuledOut.Count} weeds ruled out, and why";

    public string NarrowsOnlyNotice => AppText.KeyNarrowsOnly;

    partial void OnSelectedGrowthFormChanged(string value) => Apply();
    partial void OnSelectedFlowerColorChanged(string value) => Apply();
    partial void OnSelectedMonthChanged(string value) => Apply();

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (_weeds.Count > 0) return;
        try
        {
            _weeds = await reference.GetWeedsAsync();
            var options = ManualKey.Options(_weeds);
            Fill(GrowthForms, options.GrowthForms);
            Fill(FlowerColors, options.FlowerColors);
            Fill(Months, Enumerable.Range(1, 12).Select(ManualKey.MonthName));
            // Filling a picker's list clears its selection, so "Any" is chosen again afterwards.
            SelectedGrowthForm = null!;
            SelectedFlowerColor = null!;
            SelectedMonth = null!;
            Clear();
            Apply();
        }
        catch (Exception ex)
        {
            Error = $"The key could not be loaded: {ex.Message}";
        }
    }

    private static void Fill(ObservableCollection<string> target, IEnumerable<string> values)
    {
        target.Clear();
        target.Add(Any);
        foreach (var value in values) target.Add(value);
    }

    [RelayCommand]
    private void Clear()
    {
        SelectedGrowthForm = Any;
        SelectedFlowerColor = Any;
        SelectedMonth = Any;
    }

    [RelayCommand]
    private void ToggleRuledOut() => ShowRuledOut = !ShowRuledOut;

    private void Apply()
    {
        if (_weeds.Count == 0) return;
        // A picker hands back null while its list is being rebuilt.
        var month = Months.IndexOf(SelectedMonth ?? Any);
        var choices = new KeyChoices(
            SelectedGrowthForm is null or Any ? null : SelectedGrowthForm,
            SelectedFlowerColor is null or Any ? null : SelectedFlowerColor,
            month > 0 ? month : null);
        var result = ManualKey.Filter(_weeds, choices);

        Replace(Matches, result.Matches, "The document says: ");
        Replace(Possible, result.Possible, "The document says: ");
        Replace(RuledOut, result.RuledOut, "Ruled out because the document says: ");
        HasMatches = Matches.Count > 0;
        HasPossible = Possible.Count > 0;
        HasRuledOut = RuledOut.Count > 0;
        if (!HasRuledOut) ShowRuledOut = false;
        OnPropertyChanged(nameof(RuledOutButtonText));
        Summary = choices.IsEmpty
            ? $"All {result.Matches.Count} weeds. Choose what you can see to narrow the list."
            : $"{result.Matches.Count} match what the documents say. {result.Possible.Count} cannot be ruled out. {result.RuledOut.Count} are ruled out.";
    }

    private static void Replace(ObservableCollection<KeyResultItem> target, IReadOnlyList<KeyMatch> matches, string evidencePrefix)
    {
        target.Clear();
        foreach (var match in matches)
        {
            target.Add(new KeyResultItem(
                match.Weed.Id,
                match.Weed.CommonName,
                match.Weed.ScientificName,
                match.Evidence.Count == 0 ? "" : evidencePrefix + string.Join(" ", match.Evidence),
                match.NotStated.Count == 0 ? "" : "The document does not say: " + string.Join("; ", match.NotStated) + ".",
                match.NotStated.Count > 0));
        }
    }

    [RelayCommand]
    private static Task OpenWeedAsync(KeyResultItem? item) =>
        item is null ? Task.CompletedTask : Navigator.GoToAsync($"weed?id={Uri.EscapeDataString(item.Id)}");
}
