using KansasWeedId.Core.Data;
using KansasWeedId.Core.Storage;
using KansasWeedId.Core.Treatments;

namespace KansasWeedId.Core.Tests;

/// <summary>The real weed data, loaded once, plus helpers for writing a treatment history.</summary>
public sealed class TreatmentFixture : IAsyncLifetime
{
    private readonly TestDatabase _database = new();

    public IReadOnlyList<Weed> Weeds { get; private set; } = [];

    public Weed Weed(string id) => Weeds.Single(w => w.Id == id);

    public async Task InitializeAsync() => Weeds = await _database.Reference().GetWeedsAsync();

    public async Task DisposeAsync() => await _database.DisposeAsync();

    private int _nextId = 1;

    public Treatment Treated(string weedId, string date, string herbicide, FollowUpResult result = FollowUpResult.NotChecked)
    {
        var weed = Weed(weedId);
        var listed = weed.Herbicides.Single(h => h.NameAsPrinted == herbicide);
        return new Treatment
        {
            Id = _nextId++,
            SiteId = 1,
            WeedId = weedId,
            WeedName = weed.CommonName,
            Date = DateTime.Parse(date, System.Globalization.CultureInfo.InvariantCulture),
            HerbicideName = herbicide,
            ActiveKeys = listed.ActiveKey,
            Groups = Treatment.FormatGroups(listed.Groups),
            FollowUpResult = result,
        };
    }

    public Treatment ByHand(string weedId, string date, string name, string groups, FollowUpResult result = FollowUpResult.NotChecked) => new()
    {
        Id = _nextId++,
        SiteId = 1,
        WeedId = weedId,
        Date = DateTime.Parse(date, System.Globalization.CultureInfo.InvariantCulture),
        HerbicideName = name,
        Groups = groups,
        FollowUpResult = result,
    };
}

public sealed class RotationTests(TreatmentFixture f) : IClassFixture<TreatmentFixture>
{
    private static string Name(Weed weed, int group) => weed.Herbicides.First(h => h.Groups.SequenceEqual([group])).NameAsPrinted;

    [Fact]
    public void With_no_history_nothing_is_flagged_and_the_listed_groups_are_named()
    {
        var weed = f.Weed("field-bindweed");
        var plan = RotationAdvisor.Plan(weed, [], f.Weeds);

        Assert.False(plan.HasHistory);
        Assert.All(plan.Options, o => Assert.Equal(GroupUse.NotUsed, o.Use));
        Assert.Equal(weed.Herbicides.Count, plan.Options.Count);
        Assert.Equal([2, 4, 9, 19, 22], plan.UnusedListedGroups);
        Assert.Contains("No treatment of Field bindweed is logged", plan.LastTreatmentLine);
        Assert.Contains("Groups 2, 4, 9, 19 and 22", plan.SuggestionLine);
    }

    [Fact]
    public void Options_are_the_documents_herbicides_as_printed_and_nothing_else()
    {
        foreach (var weed in f.Weeds)
        {
            var plan = RotationAdvisor.Plan(weed, [], f.Weeds);
            Assert.Equal(weed.Herbicides.Select(h => (h.NameAsPrinted, h.GroupAsPrinted)), plan.Options.Select(o => (o.Name, o.GroupAsPrinted)));
            Assert.Equal(weed.Herbicides.SelectMany(h => h.Groups).Distinct().Order(), plan.Groups.Where(g => g.OnWeedList).Select(g => g.Group));
        }
    }

    [Fact]
    public void The_group_of_the_last_treatment_is_flagged_and_unused_groups_are_suggested()
    {
        var weed = f.Weed("musk-thistle");
        var history = new[]
        {
            f.Treated("musk-thistle", "2025-05-01", Name(weed, 2)),
            f.Treated("musk-thistle", "2026-05-02", Name(weed, 4), FollowUpResult.Fair),
        };
        var plan = RotationAdvisor.Plan(weed, history, f.Weeds);

        Assert.Equal([4], plan.LastGroups);
        Assert.Equal([19], plan.UnusedListedGroups);
        Assert.Contains("not yet used here: Group 19", plan.SuggestionLine);
        Assert.Contains("fair control", plan.LastTreatmentLine);

        Assert.All(plan.Options.Where(o => o.Groups.Contains(4)), o =>
        {
            Assert.True(o.IsReuse);
            Assert.Contains("Same group as your last treatment here (Group 4", o.UseText);
        });
        Assert.All(plan.Options.Where(o => o.Groups.SequenceEqual([2])), o =>
        {
            Assert.Equal(GroupUse.UsedBefore, o.Use);
            Assert.Contains("Group 2 was used here before (1 time", o.UseText);
        });
        Assert.All(plan.Options.Where(o => o.Groups.SequenceEqual([19])), o =>
        {
            Assert.True(o.IsUnused);
            Assert.Contains("Group 19 has not been used here", o.UseText);
        });
    }

    [Fact]
    public void Only_the_same_weed_counts_and_other_weeds_at_the_site_are_ignored()
    {
        var weed = f.Weed("musk-thistle");
        var bindweed = f.Weed("field-bindweed");
        var history = new[] { f.Treated("field-bindweed", "2026-05-02", Name(bindweed, 4)) };
        var plan = RotationAdvisor.Plan(weed, history, f.Weeds);

        Assert.False(plan.HasHistory);
        Assert.All(plan.Options, o => Assert.Equal(GroupUse.NotUsed, o.Use));
    }

    [Fact]
    public void A_tank_mix_counts_as_each_of_its_groups()
    {
        var weed = f.Weed("canada-thistle");
        var history = new[] { f.ByHand("canada-thistle", "2026-04-10", "a pre-mix", "2,4") };
        var plan = RotationAdvisor.Plan(weed, history, f.Weeds);

        Assert.Equal([2, 4], plan.LastGroups);
        Assert.Equal([9, 19], plan.UnusedListedGroups);
        Assert.Null(RotationAdvisor.Check([9], plan));
        var warning = RotationAdvisor.Check([4, 9], plan);
        Assert.NotNull(warning);
        Assert.Contains("Same group as your last treatment here (Group 4", warning);
        Assert.Contains("Group 9 has not been used here", warning);
    }

    [Fact]
    public void Two_treatments_on_the_same_day_are_the_last_treatment_together()
    {
        var weed = f.Weed("canada-thistle");
        var history = new[]
        {
            f.Treated("canada-thistle", "2026-04-10", Name(weed, 2)),
            f.Treated("canada-thistle", "2026-04-10", Name(weed, 9)),
        };
        var plan = RotationAdvisor.Plan(weed, history, f.Weeds);
        Assert.Equal([2, 9], plan.LastGroups);
    }

    [Fact]
    public void A_treatment_with_no_group_is_reported_as_not_counted_and_a_group_off_the_list_is_still_tracked()
    {
        var weed = f.Weed("bur-ragweed");
        var history = new[]
        {
            f.ByHand("bur-ragweed", "2026-03-01", "something typed", ""),
            f.ByHand("bur-ragweed", "2026-04-01", "another", "27"),
        };
        var plan = RotationAdvisor.Plan(weed, history, f.Weeds);

        Assert.Equal("1 earlier treatment has no group recorded, so it is not counted here.", plan.UncountedLine);
        // The caveat is part of the suggestion itself, so no screen can show "not yet used" without it.
        Assert.EndsWith(plan.UncountedLine!, plan.SuggestionLine);
        var offList = plan.Groups.Single(g => g.Group == 27);
        Assert.False(offList.OnWeedList);
        Assert.Equal(1, offList.Times);
        Assert.Null(RotationAdvisor.Check([], plan));
        Assert.Contains("Group 27", RotationAdvisor.Check([27], plan));
    }

    [Fact]
    public void Same_day_treatments_with_different_results_are_listed_one_by_one()
    {
        var weed = f.Weed("canada-thistle");
        var a = Name(weed, 2);
        var b = Name(weed, 9);
        var history = new[]
        {
            f.Treated("canada-thistle", "2026-04-10", a, FollowUpResult.Good),
            f.Treated("canada-thistle", "2026-04-10", b),
        };
        var line = RotationAdvisor.Plan(weed, history, f.Weeds).LastTreatmentLine;
        Assert.Contains($"{a}: good control", line);
        Assert.Contains($"{b}: not checked yet", line);

        history[1].FollowUpResult = FollowUpResult.Good;
        Assert.EndsWith("Follow-up: good control.", RotationAdvisor.Plan(weed, history, f.Weeds).LastTreatmentLine);
    }

    [Fact]
    public void A_weed_with_one_listed_group_is_said_to_offer_no_other_group()
    {
        var weed = f.Weed("spotted-knapweed");
        var plan = RotationAdvisor.Plan(weed, [f.Treated("spotted-knapweed", "2026-04-01", weed.Herbicides[0].NameAsPrinted)], f.Weeds);
        Assert.Contains("one mode-of-action group (Group 4)", plan.SuggestionLine);
        Assert.Empty(plan.UnusedListedGroups);
        Assert.All(plan.Options, o => Assert.True(o.IsReuse));
    }

    [Fact]
    public void Editing_a_treatment_leaves_itself_and_later_treatments_out_of_the_check()
    {
        var weed = f.Weed("musk-thistle");
        var first = f.Treated("musk-thistle", "2025-05-01", Name(weed, 2));
        var second = f.Treated("musk-thistle", "2026-05-02", Name(weed, 4));
        var history = new[] { first, second };

        var editingFirst = RotationAdvisor.Plan(weed, history, f.Weeds, first.Date, first.Id);
        Assert.False(editingFirst.HasHistory);

        var editingSecond = RotationAdvisor.Plan(weed, history, f.Weeds, second.Date, second.Id);
        Assert.Equal([2], editingSecond.LastGroups);
    }

    [Fact]
    public void The_switching_sentence_is_quoted_verbatim_and_says_which_document_it_is_from()
    {
        var bindweed = f.Weed("field-bindweed");
        var own = RotationAdvisor.AdviceFor(bindweed, f.Weeds);
        Assert.NotNull(own);
        Assert.True(own.FromThisWeed);
        Assert.Equal(bindweed.ModeOfActionAdvice, own.Quote);
        Assert.Contains(own.Quote, bindweed.ChemicalControl.Text.ReplaceLineEndings(" "));
        Assert.Equal("From the KDA document for Field bindweed.", own.Attribution);
        Assert.StartsWith("Source: KDA Official Control Methods, revised", own.SourceLine);

        var thistle = f.Weed("musk-thistle");
        Assert.Null(thistle.ModeOfActionAdvice);
        var borrowed = RotationAdvisor.AdviceFor(thistle, f.Weeds);
        Assert.NotNull(borrowed);
        Assert.False(borrowed.FromThisWeed);
        var source = f.Weeds.First(w => w.ModeOfActionAdvice is not null);
        Assert.Equal(source.ModeOfActionAdvice, borrowed.Quote);
        Assert.Contains($"from the KDA document for {source.CommonName}", borrowed.Attribution);
        Assert.Contains("The document for Musk thistle does not include it", borrowed.Attribution);
        Assert.Equal(SourceCitation.For(source), borrowed.SourceLine);
    }

    [Fact]
    public void A_note_about_a_printed_group_is_shown_with_that_herbicide()
    {
        var plan = RotationAdvisor.Plan(f.Weed("johnsongrass"), [], f.Weeds);
        var primisulfuron = plan.Options.Single(o => o.Name.Contains("primisulfuron", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("1", primisulfuron.GroupAsPrinted); // kept as printed
        Assert.NotNull(primisulfuron.Note);
        Assert.Contains("Kept as printed", primisulfuron.Note);
        Assert.All(plan.Options.Where(o => o != primisulfuron), o => Assert.Null(o.Note));

        // The same note is available for a treatment's herbicides, wherever the group is relied on.
        var weed = f.Weed("johnsongrass");
        Assert.Equal(primisulfuron.Note, RotationAdvisor.NotesFor(weed, [primisulfuron.ActiveKey]));
        Assert.Null(RotationAdvisor.NotesFor(weed, weed.Herbicides.Where(h => h.ActiveKey != primisulfuron.ActiveKey).Select(h => h.ActiveKey)));
    }
}

public sealed class PerformanceTests(TreatmentFixture f) : IClassFixture<TreatmentFixture>
{
    private static string Name(Weed weed, int group) => weed.Herbicides.First(h => h.Groups.SequenceEqual([group])).NameAsPrinted;

    [Fact]
    public void Nothing_is_shown_without_a_poor_follow_up()
    {
        var weed = f.Weed("hoary-cress"); // groups 2 and 4
        var history = new[]
        {
            f.Treated("hoary-cress", "2025-05-01", Name(weed, 2), FollowUpResult.Good),
            f.Treated("hoary-cress", "2026-05-01", Name(weed, 4), FollowUpResult.Fair),
        };
        var finding = PerformanceReview.Evaluate(weed, history);
        Assert.False(finding.Triggered);
        Assert.Null(finding.Reason);
        Assert.True(finding.EveryListedGroupTried);
    }

    [Fact]
    public void One_poor_result_with_one_group_does_not_trigger_while_other_listed_groups_are_untried()
    {
        var weed = f.Weed("musk-thistle"); // 2, 4, 19
        var finding = PerformanceReview.Evaluate(weed, [f.Treated("musk-thistle", "2026-05-01", Name(weed, 4), FollowUpResult.Poor)]);
        Assert.False(finding.Triggered);
        Assert.Equal([4], finding.PoorGroups);
    }

    [Fact]
    public void Poor_control_with_two_different_groups_triggers_the_plan()
    {
        var weed = f.Weed("musk-thistle");
        var history = new[]
        {
            f.Treated("musk-thistle", "2025-05-01", Name(weed, 4), FollowUpResult.Poor),
            f.Treated("musk-thistle", "2026-05-01", Name(weed, 2), FollowUpResult.Poor),
        };
        var finding = PerformanceReview.Evaluate(weed, history);
        Assert.True(finding.Triggered);
        Assert.Equal([2, 4], finding.PoorGroups);
        Assert.Contains("2 different mode-of-action groups (Groups 2 and 4)", finding.Reason);
        Assert.DoesNotContain("resist", finding.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Null(finding.GroupCaveat);
    }

    [Fact]
    public void One_poor_tank_mix_is_one_failed_treatment_and_does_not_count_as_two_groups()
    {
        var weed = f.Weed("musk-thistle"); // 2, 4, 19
        var mix = f.ByHand("musk-thistle", "2026-05-01", "a pre-mix", "2,4", FollowUpResult.Poor);
        var finding = PerformanceReview.Evaluate(weed, [mix]);
        Assert.False(finding.Triggered);
        Assert.Equal([2, 4], finding.PoorGroups);

        // A second poor treatment with a different group set does.
        var second = f.Treated("musk-thistle", "2026-09-01", Name(weed, 19), FollowUpResult.Poor);
        Assert.True(PerformanceReview.Evaluate(weed, [mix, second]).Triggered);

        // A poor mix that covers the weed's whole list falls under "every listed group tried".
        var cress = f.Weed("hoary-cress"); // 2 and 4
        var covered = PerformanceReview.Evaluate(cress, [f.ByHand("hoary-cress", "2026-05-01", "a pre-mix", "2,4", FollowUpResult.Poor)]);
        Assert.True(covered.Triggered);
        Assert.Contains("Every group on this weed's KDA list", covered.Reason);
    }

    [Fact]
    public void A_printed_group_that_the_notes_question_is_counted_as_printed_and_carries_its_note()
    {
        var weed = f.Weed("johnsongrass");
        var primisulfuron = weed.Herbicides.Single(h => h.NameAsPrinted.Contains("primisulfuron", StringComparison.OrdinalIgnoreCase));
        var other = weed.Herbicides.First(h => h.Groups.SequenceEqual([2]));
        var history = new[]
        {
            f.Treated("johnsongrass", "2025-06-01", other.NameAsPrinted, FollowUpResult.Poor),
            f.Treated("johnsongrass", "2026-06-01", primisulfuron.NameAsPrinted, FollowUpResult.Poor),
        };
        var finding = PerformanceReview.Evaluate(weed, history);
        Assert.True(finding.Triggered);
        Assert.Equal([1, 2], finding.PoorGroups); // as printed
        Assert.NotNull(finding.GroupCaveat);
        Assert.Contains("Kept as printed", finding.GroupCaveat);
    }

    [Fact]
    public void Two_poor_results_with_the_same_group_do_not_count_as_two_groups()
    {
        var weed = f.Weed("musk-thistle");
        var history = new[]
        {
            f.Treated("musk-thistle", "2025-05-01", Name(weed, 4), FollowUpResult.Poor),
            f.Treated("musk-thistle", "2026-05-01", Name(weed, 4), FollowUpResult.Poor),
        };
        Assert.False(PerformanceReview.Evaluate(weed, history).Triggered);
    }

    [Fact]
    public void Every_listed_group_tried_with_a_poor_result_triggers_the_plan()
    {
        var weed = f.Weed("hoary-cress");
        var history = new[]
        {
            f.Treated("hoary-cress", "2025-05-01", Name(weed, 2), FollowUpResult.Good),
            f.Treated("hoary-cress", "2026-05-01", Name(weed, 4), FollowUpResult.Poor),
        };
        var finding = PerformanceReview.Evaluate(weed, history);
        Assert.True(finding.Triggered);
        Assert.Contains("Every group on this weed's KDA list (Groups 2 and 4) has been tried here", finding.Reason);
    }

    [Fact]
    public void A_weed_with_a_single_listed_group_triggers_after_one_poor_result()
    {
        var weed = f.Weed("bur-ragweed"); // group 4 only
        var finding = PerformanceReview.Evaluate(weed, [f.Treated("bur-ragweed", "2026-05-01", weed.Herbicides[0].NameAsPrinted, FollowUpResult.Poor)]);
        Assert.True(finding.Triggered);
        Assert.Contains("The only group on this weed's KDA list (Group 4)", finding.Reason);
    }

    [Fact]
    public void Treatments_of_other_weeds_do_not_count()
    {
        var weed = f.Weed("musk-thistle");
        var bindweed = f.Weed("field-bindweed");
        var history = new[]
        {
            f.Treated("musk-thistle", "2025-05-01", Name(weed, 4), FollowUpResult.Poor),
            f.Treated("field-bindweed", "2026-05-01", Name(bindweed, 2), FollowUpResult.Poor),
        };
        Assert.False(PerformanceReview.Evaluate(weed, history).Triggered);
    }

    [Fact]
    public void The_apps_own_wording_never_calls_it_resistance_as_a_diagnosis()
    {
        Assert.Equal("Suspected poor herbicide performance", TreatmentText.PerformanceTitle);
        Assert.Contains("not a diagnosis of herbicide resistance", TreatmentText.NotADiagnosis);
        Assert.Contains("timing, rate and coverage", TreatmentText.NotADiagnosis);
        Assert.Contains("county weed director", TreatmentText.ContactWeedDirector);
    }

    [Fact]
    public void Every_weed_has_the_sections_the_plan_shows()
    {
        // The plan shows the cultural, mechanical and biological sections in full; none may be silently missing.
        foreach (var weed in f.Weeds)
        {
            Assert.False(string.IsNullOrWhiteSpace(weed.CulturalControl.Text), weed.Id);
            Assert.False(string.IsNullOrWhiteSpace(weed.MechanicalControl.Text), weed.Id);
            Assert.False(string.IsNullOrWhiteSpace(weed.BiologicalControl.Text), weed.Id);
        }
    }
}

public sealed class ReminderTests
{
    private sealed class FakeScheduler : INotificationScheduler
    {
        public bool IsSupported { get; set; } = true;
        public bool Allowed { get; set; } = true;
        public bool Fails { get; set; }
        public Dictionary<int, (string Title, string Body, DateTime Due)> Scheduled { get; } = [];
        public List<int> Cancelled { get; } = [];

        public Task<bool> RequestPermissionAsync() => Task.FromResult(Allowed);

        public Task ScheduleAsync(int id, string title, string body, DateTime dueLocal)
        {
            if (Fails) throw new InvalidOperationException("no alarm service");
            Scheduled[id] = (title, body, dueLocal);
            return Task.CompletedTask;
        }

        public Task CancelAsync(int id)
        {
            Cancelled.Add(id);
            Scheduled.Remove(id);
            return Task.CompletedTask;
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        public TestDatabase Db { get; } = new();
        public FakeScheduler Scheduler { get; } = new();
        public SqliteSiteRepository Sites { get; }
        public SqliteTreatmentRepository Treatments { get; }
        public SqliteReminderRepository Reminders { get; }
        public ReminderService Service { get; }

        public Rig()
        {
            Sites = new SqliteSiteRepository(Db.Database, Db.Clock);
            Treatments = new SqliteTreatmentRepository(Db.Database, Db.Clock);
            Reminders = new SqliteReminderRepository(Db.Database, Db.Clock);
            Service = new ReminderService(Reminders, Scheduler, Db.Clock);
        }

        /// <summary>Local "now" as the service sees it.</summary>
        public DateTime Now => Db.Clock.UtcNow.ToLocalTime();

        public async Task<Treatment> TreatmentAsync(int followUpInDays = 21)
        {
            var site = await Sites.SaveAsync(new Site { Name = "North pasture" });
            return await Treatments.SaveAsync(new Treatment
            {
                SiteId = site.Id,
                WeedId = "musk-thistle",
                WeedName = "Musk thistle",
                Date = Now.Date,
                HerbicideName = "2,4-D",
                Groups = "4",
                FollowUpDue = Now.Date.AddDays(followUpInDays),
            });
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    [Fact]
    public async Task A_follow_up_reminder_is_saved_and_scheduled_for_eight_on_the_follow_up_date()
    {
        await using var rig = new Rig();
        var t = await rig.TreatmentAsync();

        var outcome = await rig.Service.SyncFollowUpAsync(t, remind: true);

        Assert.True(outcome.NotificationScheduled);
        var reminder = Assert.Single(await rig.Reminders.ListOpenAsync());
        Assert.Equal(ReminderKind.FollowUpCheck, reminder.Kind);
        Assert.Equal(t.Id, reminder.TreatmentId);
        Assert.Equal(t.FollowUpDue!.Value.AddHours(8), reminder.DueLocal);
        Assert.Equal("Follow-up check: Musk thistle", reminder.Title);
        var scheduled = rig.Scheduler.Scheduled[reminder.Id];
        Assert.Equal(reminder.DueLocal, scheduled.Due);
        // What reaches the lock screen names the weed and the task, never the site.
        Assert.DoesNotContain("North pasture", scheduled.Title + scheduled.Body);
        Assert.True(await rig.Service.HasOpenFollowUpAsync(t.Id));
    }

    [Fact]
    public async Task Syncing_again_moves_the_one_reminder_instead_of_adding_another()
    {
        await using var rig = new Rig();
        var t = await rig.TreatmentAsync();
        await rig.Service.SyncFollowUpAsync(t, remind: true);

        t.FollowUpDue = t.FollowUpDue!.Value.AddDays(7);
        await rig.Treatments.SaveAsync(t);
        await rig.Service.SyncFollowUpAsync(t, remind: true);

        var reminder = Assert.Single(await rig.Reminders.ListOpenAsync());
        Assert.Equal(t.FollowUpDue.Value.AddHours(8), reminder.DueLocal);
        Assert.Equal(reminder.DueLocal, Assert.Single(rig.Scheduler.Scheduled).Value.Due);
    }

    [Fact]
    public async Task Recording_a_result_or_turning_the_reminder_off_removes_it_and_cancels_the_notification()
    {
        await using var rig = new Rig();
        var t = await rig.TreatmentAsync();
        var first = (await rig.Service.SyncFollowUpAsync(t, remind: true)).Reminder!;

        t.FollowUpResult = FollowUpResult.Good;
        await rig.Treatments.SaveAsync(t);
        var outcome = await rig.Service.SyncFollowUpAsync(t, remind: true);

        Assert.Null(outcome.Reminder);
        Assert.Empty(await rig.Reminders.ListOpenAsync());
        Assert.Empty(rig.Scheduler.Scheduled);
        Assert.Contains(first.Id, rig.Scheduler.Cancelled);

        t.FollowUpResult = FollowUpResult.NotChecked;
        await rig.Service.SyncFollowUpAsync(t, remind: true);
        Assert.Single(await rig.Reminders.ListOpenAsync());
        await rig.Service.SyncFollowUpAsync(t, remind: false);
        Assert.Empty(await rig.Reminders.ListOpenAsync());
    }

    [Fact]
    public async Task No_reminder_is_made_without_a_follow_up_date()
    {
        await using var rig = new Rig();
        var t = await rig.TreatmentAsync();
        t.FollowUpDue = null;
        await rig.Treatments.SaveAsync(t);

        var outcome = await rig.Service.SyncFollowUpAsync(t, remind: true);
        Assert.Null(outcome.Reminder);
        Assert.Empty(await rig.Reminders.ListOpenAsync());
    }

    [Fact]
    public async Task When_notifications_are_refused_or_unsupported_the_reminder_is_still_kept_for_the_log()
    {
        await using var rig = new Rig();
        var t = await rig.TreatmentAsync();

        rig.Scheduler.Allowed = false;
        var refused = await rig.Service.SyncFollowUpAsync(t, remind: true);
        Assert.False(refused.NotificationScheduled);
        Assert.Contains("Notifications are not allowed", refused.Message);
        Assert.Single(await rig.Reminders.ListOpenAsync());
        // The alarm is set all the same, so the reminder arrives if notifications are allowed later.
        Assert.Single(rig.Scheduler.Scheduled);
        rig.Scheduler.Scheduled.Clear();

        rig.Scheduler.IsSupported = false;
        var unsupported = await rig.Service.SyncFollowUpAsync(t, remind: true);
        Assert.False(unsupported.NotificationScheduled);
        Assert.Contains("Log tab", unsupported.Message);

        rig.Scheduler.IsSupported = true;
        rig.Scheduler.Allowed = true;
        rig.Scheduler.Fails = true;
        var failed = await rig.Service.SyncFollowUpAsync(t, remind: true);
        Assert.False(failed.NotificationScheduled);
        Assert.Single(await rig.Reminders.ListOpenAsync());
    }

    [Fact]
    public async Task A_reminder_whose_time_has_passed_is_due_in_the_app_and_is_not_scheduled()
    {
        await using var rig = new Rig();
        var t = await rig.TreatmentAsync(followUpInDays: -1);

        var outcome = await rig.Service.SyncFollowUpAsync(t, remind: true);

        Assert.False(outcome.NotificationScheduled);
        Assert.Empty(rig.Scheduler.Scheduled);
        Assert.True(rig.Service.IsDue(outcome.Reminder!));
        // It was on screen as due from the start, so a restart does not notify for it.
        Assert.NotNull(outcome.Reminder!.NotifiedUtc);
        Assert.Equal(0, await rig.Service.RescheduleAllAsync());
    }

    [Fact]
    public async Task A_reminder_missed_while_the_device_was_off_is_delivered_once_after_the_restart()
    {
        await using var rig = new Rig();
        var reminder = (await rig.Service.AddSprayWindowAsync("musk-thistle", "Musk thistle", null, rig.Now.Date.AddDays(2))).Reminder!;
        rig.Scheduler.Scheduled.Clear();            // the device restarts and the alarm is lost ...
        rig.Db.Clock.UtcNow = rig.Db.Clock.UtcNow.AddDays(3); // ... and comes back after the reminder's time

        Assert.Equal(1, await rig.Service.RescheduleAllAsync());
        var due = rig.Scheduler.Scheduled[reminder.Id].Due;
        Assert.InRange(due, rig.Now, rig.Now.AddMinutes(1));

        await rig.Service.MarkNotifiedAsync(reminder.Id); // the notification was posted
        rig.Scheduler.Scheduled.Clear();
        Assert.Equal(0, await rig.Service.RescheduleAllAsync());
        Assert.Single(await rig.Service.ListOpenAsync());  // still open in the Log tab until marked done
    }

    [Fact]
    public async Task Moving_a_follow_up_date_lets_the_reminder_notify_again()
    {
        await using var rig = new Rig();
        var t = await rig.TreatmentAsync();
        var reminder = (await rig.Service.SyncFollowUpAsync(t, remind: true)).Reminder!;
        await rig.Service.MarkNotifiedAsync(reminder.Id);
        Assert.NotNull((await rig.Reminders.GetAsync(reminder.Id))!.NotifiedUtc);

        t.FollowUpDue = t.FollowUpDue!.Value.AddDays(14);
        await rig.Treatments.SaveAsync(t);
        await rig.Service.SyncFollowUpAsync(t, remind: true);

        Assert.Null((await rig.Reminders.GetAsync(reminder.Id))!.NotifiedUtc);
    }

    [Fact]
    public async Task The_same_spray_date_reminder_is_recognised_so_it_is_not_added_twice()
    {
        await using var rig = new Rig();
        var date = rig.Now.Date.AddDays(5);
        Assert.False(await rig.Service.HasSprayWindowAsync("kudzu", 7, date));
        await rig.Service.AddSprayWindowAsync("kudzu", "Kudzu", 7, date);
        Assert.True(await rig.Service.HasSprayWindowAsync("kudzu", 7, date));
        Assert.False(await rig.Service.HasSprayWindowAsync("kudzu", 7, date.AddDays(1)));
        Assert.False(await rig.Service.HasSprayWindowAsync("kudzu", 8, date));
        Assert.False(await rig.Service.HasSprayWindowAsync("musk-thistle", 7, date));
    }

    [Fact]
    public async Task A_spray_date_reminder_carries_the_label_notice_and_no_date_worked_out_by_the_app()
    {
        await using var rig = new Rig();
        var date = rig.Now.Date.AddDays(10);

        var outcome = await rig.Service.AddSprayWindowAsync("musk-thistle", "Musk thistle", null, date);

        var reminder = outcome.Reminder!;
        Assert.Equal(ReminderKind.SprayWindow, reminder.Kind);
        Assert.Equal(date.AddHours(8), reminder.DueLocal);
        Assert.Equal("Spray date you set: Musk thistle", reminder.Title);
        Assert.Contains("product label", reminder.Body);
        Assert.True(outcome.NotificationScheduled);
        Assert.False(rig.Service.IsDue(reminder));
    }

    [Fact]
    public async Task Done_and_delete_cancel_the_notification()
    {
        await using var rig = new Rig();
        var a = (await rig.Service.AddSprayWindowAsync("musk-thistle", "Musk thistle", null, rig.Now.Date.AddDays(3))).Reminder!;
        var b = (await rig.Service.AddSprayWindowAsync("kudzu", "Kudzu", null, rig.Now.Date.AddDays(4))).Reminder!;

        await rig.Service.CompleteAsync(a.Id);
        Assert.Equal([b.Id], (await rig.Service.ListOpenAsync()).Select(r => r.Id));
        Assert.True((await rig.Reminders.GetAsync(a.Id))!.Done);

        await rig.Service.DeleteAsync(b.Id);
        Assert.Null(await rig.Reminders.GetAsync(b.Id));
        Assert.Empty(rig.Scheduler.Scheduled);
    }

    [Fact]
    public async Task Deleting_a_treatment_or_site_hands_back_the_reminders_to_cancel()
    {
        await using var rig = new Rig();
        var t = await rig.TreatmentAsync();
        var reminder = (await rig.Service.SyncFollowUpAsync(t, remind: true)).Reminder!;

        var removed = await rig.Treatments.DeleteAsync(t.Id);
        await rig.Service.CancelNotificationsAsync(removed);

        Assert.Equal([reminder.Id], removed);
        Assert.Empty(rig.Scheduler.Scheduled);
        Assert.Empty(await rig.Reminders.ListOpenAsync());
    }

    [Fact]
    public async Task After_a_restart_only_open_future_reminders_are_scheduled_again()
    {
        await using var rig = new Rig();
        var future = (await rig.Service.AddSprayWindowAsync("musk-thistle", "Musk thistle", null, rig.Now.Date.AddDays(3))).Reminder!;
        var done = (await rig.Service.AddSprayWindowAsync("kudzu", "Kudzu", null, rig.Now.Date.AddDays(4))).Reminder!;
        await rig.Service.CompleteAsync(done.Id);
        await rig.Service.AddSprayWindowAsync("kudzu", "Kudzu", null, rig.Now.Date.AddDays(-2));
        rig.Scheduler.Scheduled.Clear(); // as after a device restart

        var count = await rig.Service.RescheduleAllAsync();

        // The one saved after its time was shown in the app from the start and is not scheduled.
        Assert.Equal(1, count);
        Assert.Equal([future.Id], rig.Scheduler.Scheduled.Keys);

        rig.Scheduler.Scheduled.Clear();
        rig.Scheduler.IsSupported = false;
        Assert.Equal(0, await rig.Service.RescheduleAllAsync());
    }
}
