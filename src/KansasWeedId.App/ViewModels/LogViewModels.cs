using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KansasWeedId.Core.Data;
using KansasWeedId.Core.Profiles;
using KansasWeedId.Core.Settings;
using KansasWeedId.Core.Storage;
using KansasWeedId.Core.Treatments;

namespace KansasWeedId.App.ViewModels;

// The treatment log: sites, the treatments at each site, the plan for the next treatment, the
// "suspected poor herbicide performance" plan, and reminders. The rules live in
// KansasWeedId.Core.Treatments; these classes only put them on screen.

internal static class Query
{
    public static int Int(IDictionary<string, object> query, string key) =>
        query.TryGetValue(key, out var value) && int.TryParse(value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;

    public static string? Text(IDictionary<string, object> query, string key) =>
        query.TryGetValue(key, out var value) && value?.ToString() is { Length: > 0 } text ? Uri.UnescapeDataString(text) : null;
}

internal static class Dialogs
{
    public static Task<bool> ConfirmAsync(string title, string message, string accept) =>
        Shell.Current is { } shell ? shell.DisplayAlertAsync(title, message, accept, "Cancel") : Task.FromResult(false);

    public static Task TellAsync(string title, string message) =>
        Shell.Current is { } shell ? shell.DisplayAlertAsync(title, message, "OK") : Task.CompletedTask;
}

public sealed record SiteRow(int Id, string Name, string Summary)
{
    public string OpenLabel => $"Open {Name}";
    public override string ToString() => $"{Name}, {Summary}";
}

public sealed record DueCheckRow(int TreatmentId, int SiteId, string Title, string Detail)
{
    public override string ToString() => $"{Title}. {Detail}";
}

public sealed record ReminderRow(int Id, string Title, string When, bool IsDue, int? TreatmentId, int? SiteId, string? WeedId)
{
    public bool CanOpen => TreatmentId is not null || (SiteId is not null && WeedId is not null);
    public string DoneLabel => $"Mark done: {Title}";
    public string DeleteLabel => $"Delete reminder: {Title}";
    public override string ToString() => $"{Title}, {When}";
}

/// <summary>The Log tab: follow-up checks that are due, reminders, and the list of sites.</summary>
public partial class LogViewModel(ISiteRepository sites, ITreatmentRepository treatments, ReminderService reminders, IClock clock) : ObservableObject
{
    public ObservableCollection<SiteRow> Sites { get; } = [];
    public ObservableCollection<DueCheckRow> DueChecks { get; } = [];
    public ObservableCollection<ReminderRow> Reminders { get; } = [];

    [ObservableProperty]
    public partial string NewSiteName { get; set; } = "";

    [ObservableProperty]
    public partial string Message { get; set; } = "";

    [ObservableProperty]
    public partial bool HasSites { get; set; }

    [ObservableProperty]
    public partial bool HasDueChecks { get; set; }

    [ObservableProperty]
    public partial bool HasReminders { get; set; }

    public string SiteNameHint => TreatmentText.SiteNameHint;
    public string NotificationNote => reminders.NotificationsSupported
        ? "Reminders also arrive as notifications if you allow them."
        : "On this device reminders show here only; the app cannot post a notification later.";

    private int _loadNumber;

    [RelayCommand]
    public async Task LoadAsync()
    {
        // Everything is read first and the lists are swapped in one go afterwards, so two loads
        // that overlap cannot each add their rows.
        var number = ++_loadNumber;
        try
        {
            var allSites = await sites.ListAsync();
            var names = allSites.ToDictionary(s => s.Id, s => s.Name);

            var siteRows = new List<SiteRow>();
            foreach (var site in allSites)
            {
                var log = await treatments.ListForSiteAsync(site.Id);
                var summary = log.Count == 0 ? "No treatments logged"
                    : $"{log.Count} {(log.Count == 1 ? "treatment" : "treatments")}, last on {TreatmentText.Date(log[0].Date)}";
                siteRows.Add(new SiteRow(site.Id, site.Name, summary));
            }

            var checkRows = new List<DueCheckRow>();
            foreach (var t in (await treatments.ListAwaitingFollowUpAsync()).Where(t => t.FollowUpDue is { } due && due.Date <= clock.Today))
            {
                checkRows.Add(new DueCheckRow(t.Id, t.SiteId,
                    $"{t.WeedName ?? t.WeedId} at {names.GetValueOrDefault(t.SiteId, "a deleted site")}",
                    $"Treated {TreatmentText.Date(t.Date)} with {t.HerbicideName}. Check due {TreatmentText.Date(t.FollowUpDue!.Value)}."));
            }

            var reminderRows = new List<ReminderRow>();
            foreach (var r in await reminders.ListOpenAsync())
            {
                var due = reminders.IsDue(r);
                // A follow-up reminder that is due is already in the list of checks above.
                if (due && r.Kind == ReminderKind.FollowUpCheck) continue;
                var where = r.SiteId is { } siteId && names.TryGetValue(siteId, out var name) ? $" ({name})" : "";
                reminderRows.Add(new ReminderRow(r.Id, r.Title + where, (due ? "Due since " : "Set for ") + TreatmentText.Date(r.DueLocal), due, r.TreatmentId, r.SiteId, r.WeedId));
            }

            if (number != _loadNumber) return; // a newer load is on its way
            Sites.Clear();
            foreach (var row in siteRows) Sites.Add(row);
            DueChecks.Clear();
            foreach (var row in checkRows) DueChecks.Add(row);
            Reminders.Clear();
            foreach (var row in reminderRows) Reminders.Add(row);
            HasSites = Sites.Count > 0;
            HasDueChecks = DueChecks.Count > 0;
            HasReminders = Reminders.Count > 0;
        }
        catch (Exception ex)
        {
            Message = $"The log could not be read: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task AddSiteAsync()
    {
        var name = NewSiteName.Trim();
        if (name.Length == 0)
        {
            Message = "Type a name for the site first.";
            return;
        }
        try
        {
            var site = await sites.SaveAsync(new Site { Name = name });
            NewSiteName = "";
            Message = "";
            await Navigator.GoToAsync($"site?id={site.Id}");
        }
        catch (Exception ex)
        {
            Message = $"The site could not be saved: {ex.Message}";
        }
    }

    [RelayCommand]
    private static Task OpenSiteAsync(SiteRow? row) => row is null ? Task.CompletedTask : Navigator.GoToAsync($"site?id={row.Id}");

    [RelayCommand]
    private static Task OpenCheckAsync(DueCheckRow? row) => row is null ? Task.CompletedTask : Navigator.GoToAsync($"treatment?siteId={row.SiteId}&id={row.TreatmentId}");

    [RelayCommand]
    private static Task OpenReminderAsync(ReminderRow? row)
    {
        if (row is null) return Task.CompletedTask;
        if (row.TreatmentId is { } treatmentId && row.SiteId is { } site) return Navigator.GoToAsync($"treatment?siteId={site}&id={treatmentId}");
        if (row.SiteId is { } siteId && row.WeedId is { } weedId) return Navigator.GoToAsync($"plan?siteId={siteId}&weedId={Uri.EscapeDataString(weedId)}");
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task ReminderDoneAsync(ReminderRow? row)
    {
        if (row is null) return;
        try
        {
            await reminders.CompleteAsync(row.Id);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Message = $"The reminder could not be changed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DeleteReminderAsync(ReminderRow? row)
    {
        if (row is null) return;
        try
        {
            await reminders.DeleteAsync(row.Id);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Message = $"The reminder could not be deleted: {ex.Message}";
        }
    }
}

public sealed record TreatmentRow(int Id, string Date, string Weed, string Herbicide, string Groups, string? Stage, string Result, bool IsPoor)
{
    public bool HasStage => !string.IsNullOrWhiteSpace(Stage);
    public string OpenLabel => $"Open treatment of {Weed} on {Date}";
    public override string ToString() => $"{Date}, {Weed}, {Herbicide}, {Groups}, {Result}";
}

public sealed record SiteWeedRow(string WeedId, string Weed, string LastLine, string Suggestion, bool PoorPerformance, string? Reason)
{
    public string PlanLabel => $"Plan next treatment of {Weed}";
    public string PerformanceLabel => $"Open the plan for {Weed}";
}

/// <summary>One site: its name, the weeds treated there, and every treatment logged.</summary>
public partial class SiteViewModel(ISiteRepository sites, ITreatmentRepository treatments, IReferenceData reference, ReminderService reminders) : ObservableObject, IQueryAttributable
{
    private int _siteId;

    public ObservableCollection<TreatmentRow> Treatments { get; } = [];
    public ObservableCollection<SiteWeedRow> Weeds { get; } = [];

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string Notes { get; set; } = "";

    [ObservableProperty]
    public partial string Message { get; set; } = "";

    [ObservableProperty]
    public partial bool HasTreatments { get; set; }

    [ObservableProperty]
    public partial bool IsMissing { get; set; }

    public string SiteNameHint => TreatmentText.SiteNameHint;
    public string NotesHint => TreatmentText.NotesHint;
    public string LabelNotice => AppText.LabelNotice;
    public string PerformanceTitle => TreatmentText.PerformanceTitle;

    // The name and notes as last read from or written to the log, to tell an unsaved edit from a stale value.
    private bool _detailsLoaded;
    private string _loadedName = "";
    private string _loadedNotes = "";

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        var id = Query.Int(query, "id");
        if (id != 0) _siteId = id;
    }

    public async Task LoadAsync()
    {
        try
        {
            var site = await sites.GetAsync(_siteId);
            IsMissing = site is null;
            if (site is null)
            {
                Message = "This site is no longer in the log.";
                return;
            }
            // Coming back from another screen must not throw away a name or note typed but not yet saved.
            if (!_detailsLoaded || Name == _loadedName) Name = site.Name;
            if (!_detailsLoaded || Notes == _loadedNotes) Notes = site.Notes ?? "";
            _loadedName = site.Name;
            _loadedNotes = site.Notes ?? "";
            _detailsLoaded = true;

            var log = await treatments.ListForSiteAsync(_siteId);
            var allWeeds = await reference.GetWeedsAsync();

            var treatmentRows = log.Select(t => new TreatmentRow(t.Id, TreatmentText.Date(t.Date), t.WeedName ?? t.WeedId, t.HerbicideName,
                t.GroupNumbers.Count == 0 ? "Group not recorded" : TreatmentText.GroupList(t.GroupNumbers),
                t.GrowthStage, FollowUpLine(t), t.FollowUpResult == FollowUpResult.Poor)).ToList();

            var weedRows = new List<SiteWeedRow>();
            foreach (var weedId in log.Select(t => t.WeedId).Distinct())
            {
                var weed = allWeeds.FirstOrDefault(w => w.Id == weedId);
                if (weed is null) continue; // the weed is no longer in the loaded documents; its treatments stay in the list below
                var plan = RotationAdvisor.Plan(weed, log, allWeeds);
                var finding = PerformanceReview.Evaluate(weed, log);
                weedRows.Add(new SiteWeedRow(weed.Id, weed.CommonName, plan.LastTreatmentLine, plan.SuggestionLine, finding.Triggered, finding.Reason));
            }

            // Filled in one go after everything is read, so overlapping loads cannot double the rows.
            Treatments.Clear();
            foreach (var row in treatmentRows) Treatments.Add(row);
            Weeds.Clear();
            foreach (var row in weedRows) Weeds.Add(row);
            HasTreatments = Treatments.Count > 0;
        }
        catch (Exception ex)
        {
            Message = $"The site could not be read: {ex.Message}";
        }
    }

    private static string FollowUpLine(Treatment t) => t.FollowUpResult != FollowUpResult.NotChecked
        ? $"{TreatmentText.Result(t.FollowUpResult)}{(t.FollowUpDate is { } d ? " on " + TreatmentText.Date(d) : "")}"
        : t.FollowUpDue is { } due ? $"Follow-up due {TreatmentText.Date(due)}" : "No follow-up date set";

    [RelayCommand]
    private async Task SaveAsync()
    {
        try
        {
            if (await sites.GetAsync(_siteId) is not { } site) return;
            if (Name.Trim().Length == 0)
            {
                Message = "A site needs a name.";
                return;
            }
            site.Name = Name;
            site.Notes = string.IsNullOrWhiteSpace(Notes) ? null : Notes.Trim();
            await sites.SaveAsync(site);
            Name = _loadedName = site.Name;
            Notes = _loadedNotes = site.Notes ?? "";
            Message = "Site details saved.";
        }
        catch (Exception ex)
        {
            Message = $"The site could not be saved: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        var count = Treatments.Count;
        var what = count == 0 ? "This site has no treatments." : $"Its {count} {(count == 1 ? "treatment" : "treatments")} and their reminders are deleted with it.";
        if (!await Dialogs.ConfirmAsync($"Delete {Name}?", $"{what} This cannot be undone.", "Delete")) return;
        try
        {
            await reminders.CancelNotificationsAsync(await sites.DeleteAsync(_siteId));
            await Navigator.GoToAsync("..");
        }
        catch (Exception ex)
        {
            Message = $"The site could not be deleted: {ex.Message}";
        }
    }

    [RelayCommand]
    private Task RecordAsync() => Navigator.GoToAsync($"treatment?siteId={_siteId}");

    [RelayCommand]
    private Task PlanAsync(SiteWeedRow? row) =>
        Navigator.GoToAsync(row is null ? $"plan?siteId={_siteId}" : $"plan?siteId={_siteId}&weedId={Uri.EscapeDataString(row.WeedId)}");

    [RelayCommand]
    private Task OpenPerformanceAsync(SiteWeedRow? row) =>
        row is null ? Task.CompletedTask : Navigator.GoToAsync($"performance?siteId={_siteId}&weedId={Uri.EscapeDataString(row.WeedId)}");

    [RelayCommand]
    private Task OpenTreatmentAsync(TreatmentRow? row) =>
        row is null ? Task.CompletedTask : Navigator.GoToAsync($"treatment?siteId={_siteId}&id={row.Id}");
}

/// <summary>A herbicide chosen for the treatment being recorded.</summary>
public sealed record ChosenHerbicide(string Name, IReadOnlyList<int> Groups, string ActiveKey, bool Listed)
{
    public string GroupText => Groups.Count == 0 ? "Group not recorded" : TreatmentText.GroupList(Groups);
    public string RemoveLabel => $"Remove {Name}";
    public override string ToString() => $"{Name}, {GroupText}";
}

/// <summary>Record or edit one treatment, with the rotation check and the follow-up result.</summary>
public partial class TreatmentViewModel(ISiteRepository sites, ITreatmentRepository treatments, IReferenceData reference, ReminderService reminders, AppSettings settings, IClock clock) : ObservableObject, IQueryAttributable
{
    private const string ChooseWeed = "Choose a weed";
    private const string ChooseHerbicide = "Choose from this weed's KDA list";

    private int _siteId;
    private int _treatmentId;
    private string? _startWeedId;
    private string? _startActiveKey;
    private bool _loaded;
    private bool _filling;
    private Treatment? _editing;
    private IReadOnlyList<WeedSummary> _weeds = [];
    private IReadOnlyList<Weed> _allWeeds = [];
    private IReadOnlyList<Treatment> _siteLog = [];
    private Weed? _weed;
    private RotationPlan? _plan;
    private bool _followUpDueEdited;
    private bool _movingFollowUp;

    public ObservableCollection<ChosenHerbicide> Chosen { get; } = [];
    public IReadOnlyList<string> Results { get; } = new[] { "Not checked yet", "Good control", "Fair control", "Poor control" };

    [ObservableProperty]
    public partial string PageTitle { get; set; } = "Record a treatment";

    [ObservableProperty]
    public partial string SiteName { get; set; } = "";

    [ObservableProperty]
    public partial DateTime? Date { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<string> WeedNames { get; set; } = [];

    [ObservableProperty]
    public partial string? SelectedWeed { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<string> HerbicideNames { get; set; } = [];

    [ObservableProperty]
    public partial string? SelectedHerbicide { get; set; }

    [ObservableProperty]
    public partial string OtherName { get; set; } = "";

    [ObservableProperty]
    public partial string OtherGroups { get; set; } = "";

    [ObservableProperty]
    public partial string ProductName { get; set; } = "";

    [ObservableProperty]
    public partial string GrowthStage { get; set; } = "";

    [ObservableProperty]
    public partial string Notes { get; set; } = "";

    [ObservableProperty]
    public partial bool HasFollowUpDue { get; set; } = true;

    [ObservableProperty]
    public partial DateTime? FollowUpDue { get; set; }

    [ObservableProperty]
    public partial bool Remind { get; set; }

    [ObservableProperty]
    public partial string SelectedResult { get; set; } = "Not checked yet";

    [ObservableProperty]
    public partial DateTime? FollowUpDate { get; set; }

    [ObservableProperty]
    public partial string FollowUpNotes { get; set; } = "";

    [ObservableProperty]
    public partial string RotationLine { get; set; } = "";

    [ObservableProperty]
    public partial string RotationWarning { get; set; } = "";

    [ObservableProperty]
    public partial string SuggestionLine { get; set; } = "";

    [ObservableProperty]
    public partial string GroupNote { get; set; } = "";

    [ObservableProperty]
    public partial string AdviceQuote { get; set; } = "";

    [ObservableProperty]
    public partial string AdviceAttribution { get; set; } = "";

    [ObservableProperty]
    public partial string Message { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowForm))]
    public partial bool HasWeed { get; set; }

    /// <summary>The treatment being edited names a weed that is no longer in the loaded documents.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowForm), nameof(CanChooseWeed))]
    public partial bool WeedMissing { get; set; }

    [ObservableProperty]
    public partial string MissingWeedLine { get; set; } = "";

    /// <summary>A note recorded against the document about a chosen herbicide's printed group.</summary>
    [ObservableProperty]
    public partial string HerbicideNote { get; set; } = "";

    /// <summary>Shown beside the "add this herbicide" button, where the user is looking.</summary>
    [ObservableProperty]
    public partial string OtherMessage { get; set; } = "";

    public bool ShowForm => HasWeed || WeedMissing;
    public bool CanChooseWeed => !WeedMissing;

    [ObservableProperty]
    public partial bool HasChosen { get; set; }

    [ObservableProperty]
    public partial bool IsExisting { get; set; }

    [ObservableProperty]
    public partial bool HasResult { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    public string LabelNotice => AppText.LabelNotice;
    public string NotesHint => TreatmentText.NotesHint;
    public string FollowUpNote => $"Filled in from the number of days in Settings ({settings.FollowUpDays}); change it to suit. The documents do not give a follow-up interval; the product label may.";
    public string ReminderNote => reminders.NotificationsSupported
        ? "A notification at 8:00 on the follow-up date, if you allow notifications."
        : "On this device the reminder shows in the Log tab only.";

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        _siteId = Query.Int(query, "siteId");
        _treatmentId = Query.Int(query, "id");
        _startWeedId = Query.Text(query, "weedId");
        _startActiveKey = Query.Text(query, "herbicide");
    }

    public async Task LoadAsync()
    {
        if (_loaded) return;
        _loaded = true;
        _filling = true;
        try
        {
            var site = await sites.GetAsync(_siteId);
            if (site is null)
            {
                Message = "The site for this treatment is no longer in the log.";
                return;
            }
            SiteName = site.Name;
            _weeds = await reference.GetWeedSummariesAsync();
            _allWeeds = await reference.GetWeedsAsync();
            _siteLog = await treatments.ListForSiteAsync(_siteId);
            WeedNames = new[] { ChooseWeed }.Concat(_weeds.Select(w => w.CommonName)).ToArray();

            _editing = _treatmentId == 0 ? null : await treatments.GetAsync(_treatmentId);
            if (_treatmentId != 0 && _editing is null)
            {
                Message = "This treatment is no longer in the log.";
                return;
            }

            if (_editing is { } t)
            {
                IsExisting = true;
                PageTitle = "Treatment";
                Date = t.Date;
                ProductName = t.ProductName ?? "";
                GrowthStage = t.GrowthStage ?? "";
                Notes = t.Notes ?? "";
                HasFollowUpDue = t.FollowUpDue is not null;
                FollowUpDue = t.FollowUpDue ?? t.Date.AddDays(settings.FollowUpDays);
                Remind = await reminders.HasOpenFollowUpAsync(t.Id);
                SelectedResult = Results[(int)t.FollowUpResult];
                FollowUpDate = t.FollowUpDate;
                FollowUpNotes = t.FollowUpNotes ?? "";
                await SetWeedAsync(t.WeedId);
                SelectedWeed = _weed?.CommonName ?? ChooseWeed;
                if (_weed is null)
                {
                    // Kept exactly as logged; the follow-up result can still be recorded.
                    WeedMissing = true;
                    MissingWeedLine = $"Weed: {t.WeedName ?? t.WeedId}. This weed is no longer in the loaded KDA documents, so the rotation check is not available. The treatment is shown as it was saved; you can still record the follow-up result.";
                }
                // The herbicides as saved: names and groups are kept exactly as they were logged.
                var names = t.HerbicideName.Split(" + ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var keys = t.ActiveKeyList;
                if (_weed is not null && names.Length == keys.Count && names.All(n => _weed.Herbicides.Any(h => h.NameAsPrinted == n)))
                {
                    foreach (var name in names)
                    {
                        var h = _weed.Herbicides.First(x => x.NameAsPrinted == name);
                        Chosen.Add(new ChosenHerbicide(h.NameAsPrinted, h.Groups, h.ActiveKey, true));
                    }
                    // Groups edited by hand later would differ from the list; the saved groups win.
                    if (!Chosen.SelectMany(c => c.Groups).Distinct().Order().SequenceEqual(t.GroupNumbers.Order()))
                    {
                        Chosen.Clear();
                        Chosen.Add(new ChosenHerbicide(t.HerbicideName, t.GroupNumbers, "", false));
                    }
                }
                else
                {
                    Chosen.Add(new ChosenHerbicide(t.HerbicideName, t.GroupNumbers, "", false));
                }
            }
            else
            {
                Date = clock.Today;
                FollowUpDue = clock.Today.AddDays(settings.FollowUpDays);
                Remind = settings.RemindersEnabled;
                SelectedWeed = ChooseWeed;
                if (_startWeedId is not null && _weeds.FirstOrDefault(w => w.Id == _startWeedId) is { } start)
                {
                    await SetWeedAsync(start.Id);
                    SelectedWeed = start.CommonName;
                    if (_startActiveKey is not null && _weed?.Herbicides.FirstOrDefault(h => h.ActiveKey == _startActiveKey) is { } h)
                        Chosen.Add(new ChosenHerbicide(h.NameAsPrinted, h.Groups, h.ActiveKey, true));
                }
            }
            Refresh();
        }
        catch (Exception ex)
        {
            Message = $"The treatment could not be opened: {ex.Message}";
        }
        finally
        {
            _filling = false;
        }
    }

    partial void OnSelectedWeedChanged(string? value)
    {
        if (_filling || value is null) return;
        _ = ChangeWeedAsync(value);
    }

    private async Task ChangeWeedAsync(string name)
    {
        try
        {
            var id = _weeds.FirstOrDefault(w => w.CommonName == name)?.Id;
            if (id == _weed?.Id) return;
            // Herbicides belong to a weed's list, so a change of weed starts the choice again.
            Chosen.Clear();
            await SetWeedAsync(id);
            Refresh();
        }
        catch (Exception ex)
        {
            Message = $"The weed's herbicide list could not be read: {ex.Message}";
        }
    }

    private async Task SetWeedAsync(string? weedId)
    {
        _weed = weedId is null ? null : _allWeeds.FirstOrDefault(w => w.Id == weedId) ?? await reference.GetWeedAsync(weedId);
        HasWeed = _weed is not null;
        var wasFilling = _filling;
        _filling = true;
        HerbicideNames = _weed is null ? Array.Empty<string>() : new[] { ChooseHerbicide }.Concat(_weed.Herbicides.Select(OptionText)).ToArray();
        SelectedHerbicide = _weed is null ? null : ChooseHerbicide;
        _filling = wasFilling;
    }

    private static string OptionText(Herbicide h) => h.GroupAsPrinted.Length == 0 ? h.NameAsPrinted : $"{h.NameAsPrinted} (Group {h.GroupAsPrinted})";

    partial void OnSelectedHerbicideChanged(string? value)
    {
        if (_filling || value is null || value == ChooseHerbicide || _weed is null) return;
        if (_weed.Herbicides.FirstOrDefault(h => OptionText(h) == value) is { } herbicide && Chosen.All(c => c.ActiveKey != herbicide.ActiveKey || !c.Listed))
            Chosen.Add(new ChosenHerbicide(herbicide.NameAsPrinted, herbicide.Groups, herbicide.ActiveKey, true));
        _filling = true;
        SelectedHerbicide = ChooseHerbicide;
        _filling = false;
        Refresh();
    }

    partial void OnDateChanged(DateTime? value)
    {
        if (_filling) return;
        // A new entry's follow-up date moves with the treatment date until a result is recorded.
        // ... unless the user has already chosen a follow-up date of their own.
        if (!IsExisting && !_followUpDueEdited && value is { } date)
        {
            _movingFollowUp = true;
            try { FollowUpDue = date.AddDays(settings.FollowUpDays); }
            finally { _movingFollowUp = false; }
        }
        Refresh();
    }

    partial void OnFollowUpDueChanged(DateTime? value)
    {
        if (!_filling && !_movingFollowUp) _followUpDueEdited = true;
    }

    partial void OnSelectedResultChanged(string value)
    {
        HasResult = value != Results[0];
        if (_filling) return;
        if (HasResult && FollowUpDate is null) FollowUpDate = clock.Today;
    }

    [RelayCommand]
    private void AddOther()
    {
        var name = OtherName.Trim();
        if (name.Length == 0)
        {
            OtherMessage = "Type the herbicide's name as printed on the product label.";
            return;
        }
        IReadOnlyList<int> groups;
        try
        {
            groups = Treatment.ParseGroups(OtherGroups);
        }
        catch (FormatException)
        {
            OtherMessage = "Type the mode-of-action group as a number from the product label, such as 4, or 2, 4 for a mix.";
            return;
        }
        Chosen.Add(new ChosenHerbicide(name, groups, "", false));
        OtherName = "";
        OtherGroups = "";
        OtherMessage = "";
        Message = "";
        Refresh();
    }

    [RelayCommand]
    private void Remove(ChosenHerbicide? item)
    {
        if (item is null || !Chosen.Remove(item)) return;
        Refresh();
    }

    /// <summary>Works the rotation check out again for the weed, date and herbicides now on screen.</summary>
    private void Refresh()
    {
        HasChosen = Chosen.Count > 0;
        if (_weed is null)
        {
            _plan = null;
            RotationLine = RotationWarning = SuggestionLine = GroupNote = AdviceQuote = AdviceAttribution = HerbicideNote = "";
            return;
        }
        _plan = RotationAdvisor.Plan(_weed, _siteLog, _allWeeds, Date ?? clock.Today, _treatmentId);
        RotationLine = _plan.LastTreatmentLine;
        SuggestionLine = _plan.SuggestionLine;
        AdviceQuote = _plan.Advice?.Quote ?? "";
        AdviceAttribution = _plan.Advice is { } a ? $"{a.Attribution} {a.SourceLine}" : "";
        var groups = Chosen.SelectMany(c => c.Groups).Distinct().Order().ToList();
        RotationWarning = RotationAdvisor.Check(groups, _plan) ?? "";
        GroupNote = Chosen.Any(c => c.Groups.Count == 0) ? TreatmentText.GroupNotRecorded : "";
        // Shown whether or not there is a reuse warning: the printed group is what the check relies on.
        HerbicideNote = RotationAdvisor.NotesFor(_weed, Chosen.Where(c => c.Listed).Select(c => c.ActiveKey)) ?? "";
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsBusy) return;
        if (_weed is null && !(WeedMissing && _editing is not null))
        {
            Message = "Choose the weed that was treated.";
            return;
        }
        if (Chosen.Count == 0)
        {
            Message = "Choose the herbicide that was used.";
            return;
        }
        if (Date is not { } date)
        {
            Message = "Choose the date of the treatment.";
            return;
        }
        if (date.Date > clock.Today)
        {
            Message = "The log records treatments that have been made. To plan ahead, use Plan next treatment on the site's screen.";
            return;
        }
        var result = (FollowUpResult)Math.Max(0, Results.ToList().IndexOf(SelectedResult));
        if (HasFollowUpDue && FollowUpDue is { } dueDate && dueDate.Date < date.Date)
        {
            Message = "The follow-up date is before the treatment date.";
            return;
        }
        if (result != FollowUpResult.NotChecked && FollowUpDate is { } checkedDate && (checkedDate.Date < date.Date || checkedDate.Date > clock.Today))
        {
            Message = "The date checked must be on or after the treatment date and not in the future.";
            return;
        }
        IsBusy = true;
        try
        {
            var t = _editing ?? new Treatment { SiteId = _siteId };
            t.Date = date;
            if (_weed is not null)
            {
                t.WeedId = _weed.Id;
                t.WeedName = _weed.CommonName;
            }
            t.HerbicideName = string.Join(" + ", Chosen.Select(c => c.Name));
            // A record whose weed has left the loaded data keeps the active-ingredient keys it was saved with.
            if (!WeedMissing) t.ActiveKeys = Chosen.All(c => c.Listed) ? Treatment.FormatActiveKeys(Chosen.Select(c => c.ActiveKey)) : "";
            t.Groups = Treatment.FormatGroups(Chosen.SelectMany(c => c.Groups));
            t.ProductName = Blank(ProductName);
            t.GrowthStage = Blank(GrowthStage);
            t.Notes = Blank(Notes);
            t.FollowUpDue = HasFollowUpDue ? FollowUpDue : null;
            t.FollowUpResult = result;
            t.FollowUpDate = result == FollowUpResult.NotChecked ? null : FollowUpDate ?? clock.Today;
            t.FollowUpNotes = Blank(FollowUpNotes);
            await treatments.SaveAsync(t);
            _editing = t;
            _treatmentId = t.Id;

            var outcome = await reminders.SyncFollowUpAsync(t, Remind && HasFollowUpDue);
            if (outcome.Reminder is not null && !outcome.NotificationScheduled) await Dialogs.TellAsync("Reminder", outcome.Message);

            // If this result brings the site to the point where the plan applies, say so before going back.
            var finding = _weed is null ? null : PerformanceReview.Evaluate(_weed, await treatments.ListForSiteAsync(_siteId));
            if (_weed is not null && finding is { Triggered: true } && result == FollowUpResult.Poor)
            {
                await Navigator.GoToAsync($"../performance?siteId={_siteId}&weedId={Uri.EscapeDataString(_weed.Id)}");
                return;
            }
            await Navigator.GoToAsync("..");
        }
        catch (Exception ex)
        {
            Message = $"The treatment could not be saved: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string? Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (_editing is null) return;
        if (!await Dialogs.ConfirmAsync("Delete this treatment?", "Its follow-up result and reminder are deleted with it. This cannot be undone.", "Delete")) return;
        try
        {
            await reminders.CancelNotificationsAsync(await treatments.DeleteAsync(_editing.Id));
            await Navigator.GoToAsync("..");
        }
        catch (Exception ex)
        {
            Message = $"The treatment could not be deleted: {ex.Message}";
        }
    }
}

public sealed record PlanOption(HerbicideOption Option)
{
    public string Name => Option.Name;
    public string GroupText => Option.GroupText;
    public string UseText => Option.UseText;
    public bool IsReuse => Option.IsReuse;
    public bool WasUsedBefore => Option.WasUsedBefore;
    public bool IsUnused => Option.IsUnused;
    public string? Note => Option.Note;
    public bool HasNote => Option.HasNote;
    public string CostShare => Option.CostShareEligible ? "On the KDA cost-share list" : "";
    public string RecordLabel => $"Record a treatment with {Option.Name}";
    public override string ToString() => Option.ToString();
}

/// <summary>Plan the next treatment of a weed at a site: what was used, what has not been, and the timing on file.</summary>
public partial class PlanViewModel(ISiteRepository sites, ITreatmentRepository treatments, IReferenceData reference, ReminderService reminders, IClock clock) : ObservableObject, IQueryAttributable
{
    private const string ChooseWeed = "Choose a weed";

    private int _siteId;
    private string? _startWeedId;
    private bool _loaded;
    private bool _filling;
    private IReadOnlyList<WeedSummary> _weeds = [];
    private IReadOnlyList<Weed> _allWeeds = [];
    private Weed? _weed;

    public ObservableCollection<PlanOption> Options { get; } = [];
    public ObservableCollection<TimingLine> Timing { get; } = [];

    [ObservableProperty]
    public partial string SiteName { get; set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<string> WeedNames { get; set; } = [];

    [ObservableProperty]
    public partial string? SelectedWeed { get; set; }

    [ObservableProperty]
    public partial bool HasWeed { get; set; }

    [ObservableProperty]
    public partial string LastLine { get; set; } = "";

    [ObservableProperty]
    public partial string SuggestionLine { get; set; } = "";

    [ObservableProperty]
    public partial string UncountedLine { get; set; } = "";

    [ObservableProperty]
    public partial string AdviceQuote { get; set; } = "";

    [ObservableProperty]
    public partial string AdviceAttribution { get; set; } = "";

    [ObservableProperty]
    public partial string ListSource { get; set; } = "";

    [ObservableProperty]
    public partial bool PoorPerformance { get; set; }

    [ObservableProperty]
    public partial string PerformanceReason { get; set; } = "";

    [ObservableProperty]
    public partial string PerformanceCaveat { get; set; } = "";

    [ObservableProperty]
    public partial string DocumentTiming { get; set; } = "";

    [ObservableProperty]
    public partial string TimingMessage { get; set; } = "";

    [ObservableProperty]
    public partial string UncoveredHerbicides { get; set; } = "";

    [ObservableProperty]
    public partial string TimingSource { get; set; } = "";

    [ObservableProperty]
    public partial bool HasTiming { get; set; }

    [ObservableProperty]
    public partial DateTime? SprayDate { get; set; }

    /// <summary>Shown under the reminder button, where the user is looking.</summary>
    [ObservableProperty]
    public partial string SprayMessage { get; set; } = "";

    [ObservableProperty]
    public partial string Message { get; set; } = "";

    public string LabelNotice => AppText.LabelNotice;
    public string RatesNotice => AppText.RatesNotice;
    public string SprayWindowNote => TreatmentText.SprayWindowNote;
    public string PerformanceTitle => TreatmentText.PerformanceTitle;

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        _siteId = Query.Int(query, "siteId");
        _startWeedId = Query.Text(query, "weedId");
    }

    public async Task LoadAsync()
    {
        try
        {
            if (!_loaded)
            {
                _loaded = true;
                _filling = true;
                var site = await sites.GetAsync(_siteId);
                if (site is null)
                {
                    Message = "This site is no longer in the log.";
                    return;
                }
                SiteName = site.Name;
                _weeds = await reference.GetWeedSummariesAsync();
                _allWeeds = await reference.GetWeedsAsync();
                WeedNames = new[] { ChooseWeed }.Concat(_weeds.Select(w => w.CommonName)).ToArray();
                SprayDate = clock.Today.AddDays(1);
                var start = _startWeedId is null ? null : _weeds.FirstOrDefault(w => w.Id == _startWeedId);
                SelectedWeed = start?.CommonName ?? ChooseWeed;
                _weed = start is null ? null : _allWeeds.FirstOrDefault(w => w.Id == start.Id);
            }
            await ShowAsync(); // again each time the page appears, so a treatment just recorded is counted
        }
        catch (Exception ex)
        {
            Message = $"The plan could not be worked out: {ex.Message}";
        }
        finally
        {
            _filling = false;
        }
    }

    partial void OnSelectedWeedChanged(string? value)
    {
        if (_filling || value is null) return;
        var id = _weeds.FirstOrDefault(w => w.CommonName == value)?.Id;
        if (id == _weed?.Id) return;
        _weed = id is null ? null : _allWeeds.FirstOrDefault(w => w.Id == id);
        Message = "";
        SprayMessage = "";
        _ = ShowSafelyAsync();
    }

    private async Task ShowSafelyAsync()
    {
        try
        {
            await ShowAsync();
        }
        catch (Exception ex)
        {
            Message = $"The plan could not be worked out: {ex.Message}";
        }
    }

    private async Task ShowAsync()
    {
        var weed = _weed;
        Options.Clear();
        Timing.Clear();
        HasWeed = weed is not null;
        if (weed is null) return;

        var log = await treatments.ListForSiteAndWeedAsync(_siteId, weed.Id);
        var timing = await reference.GetTimingAsync(weed.Id);
        var info = await reference.GetInfoAsync();
        if (!ReferenceEquals(weed, _weed)) return; // another weed was chosen meanwhile

        var plan = RotationAdvisor.Plan(weed, log, _allWeeds);
        foreach (var option in plan.Options) Options.Add(new PlanOption(option));
        LastLine = plan.LastTreatmentLine;
        SuggestionLine = plan.SuggestionLine;
        UncountedLine = plan.UncountedLine ?? "";
        AdviceQuote = plan.Advice?.Quote ?? "";
        AdviceAttribution = plan.Advice is { } a ? $"{a.Attribution} {a.SourceLine}" : "";
        ListSource = SourceCitation.For(weed);

        var finding = PerformanceReview.Evaluate(weed, log);
        PoorPerformance = finding.Triggered;
        PerformanceReason = finding.Reason ?? "";
        PerformanceCaveat = finding.GroupCaveat ?? "";

        var profile = WeedProfileBuilder.Build(weed, timing, info.TimingSource, _weeds);
        foreach (var line in profile.Timing) Timing.Add(line);
        DocumentTiming = profile.DocumentTiming ?? "";
        TimingMessage = profile.TimingMessage ?? "";
        UncoveredHerbicides = profile.UncoveredHerbicides ?? "";
        TimingSource = profile.TimingSourceLine ?? "";
        HasTiming = profile.Timing.Count > 0 || profile.DocumentTiming is not null;
    }

    [RelayCommand]
    private Task RecordAsync(PlanOption? option)
    {
        if (_weed is null) return Task.CompletedTask;
        var route = $"treatment?siteId={_siteId}&weedId={Uri.EscapeDataString(_weed.Id)}";
        if (option is not null) route += $"&herbicide={Uri.EscapeDataString(option.Option.ActiveKey)}";
        return Navigator.GoToAsync(route);
    }

    [RelayCommand]
    private Task OpenPerformanceAsync() =>
        _weed is null ? Task.CompletedTask : Navigator.GoToAsync($"performance?siteId={_siteId}&weedId={Uri.EscapeDataString(_weed.Id)}");

    [RelayCommand]
    private Task OpenProfileAsync() =>
        _weed is null ? Task.CompletedTask : Navigator.GoToAsync($"weed?id={Uri.EscapeDataString(_weed.Id)}&tab=Chemical");

    [RelayCommand]
    private async Task AddSprayReminderAsync()
    {
        if (_weed is null || !HasTiming) return;
        if (SprayDate is not { } date || date.Date < clock.Today)
        {
            SprayMessage = "Choose a date from today onward for the reminder.";
            return;
        }
        try
        {
            if (await reminders.HasSprayWindowAsync(_weed.Id, _siteId, date))
            {
                SprayMessage = $"A reminder for {_weed.CommonName} on {TreatmentText.Date(date)} is already set. It is listed in the Log tab.";
                return;
            }
            var outcome = await reminders.AddSprayWindowAsync(_weed.Id, _weed.CommonName, _siteId, date);
            SprayMessage = outcome.Message;
        }
        catch (Exception ex)
        {
            SprayMessage = $"The reminder could not be saved: {ex.Message}";
        }
    }
}

public sealed record PlanSection(string Heading, IReadOnlyList<DocParagraph> Paragraphs, string? Empty)
{
    public bool IsEmpty => Paragraphs.Count == 0;
}

/// <summary>
/// The "Suspected poor herbicide performance" plan: why it is shown, the prompt to contact the
/// county weed director, the document's rule on combining methods, and the weed's full cultural,
/// mechanical and biological sections.
/// </summary>
public partial class PerformanceViewModel(ISiteRepository sites, ITreatmentRepository treatments, IReferenceData reference) : ObservableObject, IQueryAttributable
{
    private int _siteId;
    private string? _weedId;

    public ObservableCollection<PlanSection> Sections { get; } = [];

    [ObservableProperty]
    public partial string Heading { get; set; } = "";

    [ObservableProperty]
    public partial string Reason { get; set; } = "";

    [ObservableProperty]
    public partial bool Triggered { get; set; }

    [ObservableProperty]
    public partial string CombiningRule { get; set; } = "";

    /// <summary>Said when the document has no sentence on combining methods; its Control Practices section is then shown in full.</summary>
    [ObservableProperty]
    public partial string NoCombiningRule { get; set; } = "";

    /// <summary>A note recorded against the document about a printed group that the reason above counts.</summary>
    [ObservableProperty]
    public partial string GroupCaveat { get; set; } = "";

    [ObservableProperty]
    public partial string SourceLine { get; set; } = "";

    [ObservableProperty]
    public partial string Message { get; set; } = "";

    [ObservableProperty]
    public partial bool IsLoaded { get; set; }

    public string Title => TreatmentText.PerformanceTitle;
    public string NotADiagnosis => TreatmentText.NotADiagnosis;
    public string Contact => TreatmentText.ContactWeedDirector;
    public string WordingNote => TreatmentText.PerformanceWordingNote;
    public string AlwaysAvailable => TreatmentText.NonChemicalAlwaysAvailable;
    public string LabelNotice => AppText.LabelNotice;

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        _siteId = Query.Int(query, "siteId");
        _weedId = Query.Text(query, "weedId");
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            var weed = _weedId is null ? null : await reference.GetWeedAsync(_weedId);
            var site = await sites.GetAsync(_siteId);
            if (weed is null || site is null)
            {
                Message = "This plan can no longer be shown: the site or the weed is not in the log.";
                return;
            }
            var finding = PerformanceReview.Evaluate(weed, await treatments.ListForSiteAndWeedAsync(_siteId, weed.Id));
            Triggered = finding.Triggered;
            Heading = $"{weed.CommonName} at {site.Name}";
            Reason = finding.Reason ?? $"The follow-up results logged for {weed.CommonName} at this site do not currently call for this plan. The sections below are shown for reference.";
            GroupCaveat = finding.GroupCaveat ?? "";
            CombiningRule = weed.CombiningMethodsRule ?? "";

            var profile = WeedProfileBuilder.Build(weed, [], null, await reference.GetWeedSummariesAsync());
            Sections.Clear();
            if (weed.CombiningMethodsRule is null)
            {
                // No single sentence to quote: the document's whole Control Practices section is shown
                // instead, so whatever it says about using the methods is on screen.
                NoCombiningRule = profile.ControlPractices.Count > 0
                    ? $"The KDA document for {weed.CommonName} has no single sentence on combining methods. Its Control Practices section is quoted in full below."
                    : $"The KDA document for {weed.CommonName} has no rule on combining methods.";
                if (profile.ControlPractices.Count > 0)
                    Sections.Add(Section(weed.ControlPractices, "Control Practices", profile.ControlPractices, weed));
            }
            else
            {
                NoCombiningRule = "";
            }
            Sections.Add(Section(weed.CulturalControl, "Cultural Control", profile.CulturalControl, weed));
            Sections.Add(Section(weed.MechanicalControl, "Mechanical Control", profile.MechanicalControl, weed));
            // Biological agents are listed in the document's order, one per line, between its paragraphs:
            // the scientific name, then the common name where the document gives one, as two columns.
            var biological = profile.BiologicalControl.Select(b => b.IsAgentList
                ? new DocParagraph(string.Join("\n", b.Agents.Select(a => a.CommonName is null ? a.ScientificName : $"{a.ScientificName}    {a.CommonName}")))
                : new DocParagraph(b.Paragraph ?? "", b.Note)).ToList();
            Sections.Add(Section(weed.BiologicalControl, "Biological Control", biological, weed));
            SourceLine = profile.SourceLine;
            IsLoaded = true;
        }
        catch (Exception ex)
        {
            Message = $"The plan could not be shown: {ex.Message}";
        }
    }

    private static PlanSection Section(SectionText section, string fallback, IReadOnlyList<DocParagraph> paragraphs, Weed weed) =>
        new(section.HeadingAsPrinted.Length == 0 ? fallback : section.HeadingAsPrinted, paragraphs,
            paragraphs.Count == 0 ? $"The KDA document for {weed.CommonName} has no text in this section." : null);

    [RelayCommand]
    private Task OpenProfileAsync() =>
        _weedId is null ? Task.CompletedTask : Navigator.GoToAsync($"weed?id={Uri.EscapeDataString(_weedId)}&tab=Cultural");
}
