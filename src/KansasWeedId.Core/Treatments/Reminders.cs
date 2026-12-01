using KansasWeedId.Core.Storage;

namespace KansasWeedId.Core.Treatments;

// Reminders are optional. Each is a row in the Reminder table, shown in the app's Log tab when
// due, and (where the device supports it and the user allows it) also a local notification.
// Nothing leaves the device.

/// <summary>The operating system's local notifications, behind an interface so the rest can be tested without a device.</summary>
public interface INotificationScheduler
{
    /// <summary>False where the app cannot post a notification at a later time (the Windows build).</summary>
    bool IsSupported { get; }

    /// <summary>Asks the user to allow notifications if needed. False when they are not allowed.</summary>
    Task<bool> RequestPermissionAsync();

    /// <summary>Schedules (or replaces) the notification with this id.</summary>
    Task ScheduleAsync(int id, string title, string body, DateTime dueLocal);

    Task CancelAsync(int id);
}

/// <summary>For devices and tests with no notifications: reminders then show in the app only.</summary>
public sealed class NoNotifications : INotificationScheduler
{
    public bool IsSupported => false;
    public Task<bool> RequestPermissionAsync() => Task.FromResult(false);
    public Task ScheduleAsync(int id, string title, string body, DateTime dueLocal) => Task.CompletedTask;
    public Task CancelAsync(int id) => Task.CompletedTask;
}

/// <summary>What happened when a reminder was set.</summary>
public sealed record ReminderOutcome(Reminder? Reminder, bool NotificationScheduled, string Message);

public sealed class ReminderService(IReminderRepository reminders, INotificationScheduler scheduler, IClock clock)
{
    /// <summary>Hour of the day (local time) at which a reminder for a date fires.</summary>
    public const int HourOfDay = 8;

    public const string ShownInAppOnly = "It will show in the Log tab when due.";

    private DateTime NowLocal => clock.UtcNow.ToLocalTime();

    public static DateTime DueTime(DateTime date) => DateTime.SpecifyKind(date.Date.AddHours(HourOfDay), DateTimeKind.Unspecified);

    public bool NotificationsSupported => scheduler.IsSupported;

    /// <summary>
    /// Makes the follow-up reminder for a treatment match the treatment: one open reminder when
    /// <paramref name="remind"/> is set, the follow-up date is known and no result is recorded yet;
    /// none otherwise.
    /// </summary>
    public async Task<ReminderOutcome> SyncFollowUpAsync(Treatment treatment, bool remind)
    {
        if (treatment.Id == 0) throw new ArgumentException("Save the treatment before setting its reminder.", nameof(treatment));
        var existing = (await reminders.ListForTreatmentAsync(treatment.Id).ConfigureAwait(false)).Where(r => r.Kind == ReminderKind.FollowUpCheck).ToList();
        var wanted = remind && treatment.FollowUpDue is not null && treatment.FollowUpResult == FollowUpResult.NotChecked;

        if (!wanted)
        {
            foreach (var old in existing) await DeleteAsync(old.Id).ConfigureAwait(false);
            return new ReminderOutcome(null, false, existing.Count > 0 ? "The follow-up reminder was removed." : "");
        }

        var reminder = existing.FirstOrDefault(r => !r.Done) ?? new Reminder { Kind = ReminderKind.FollowUpCheck, TreatmentId = treatment.Id };
        foreach (var extra in existing.Where(r => !ReferenceEquals(r, reminder))) await DeleteAsync(extra.Id).ConfigureAwait(false);

        var weed = string.IsNullOrWhiteSpace(treatment.WeedName) ? "the weed" : treatment.WeedName!;
        var due = DueTime(treatment.FollowUpDue!.Value);
        if (reminder.DueLocal != due) reminder.NotifiedUtc = null; // a moved reminder notifies again
        reminder.DueLocal = due;
        reminder.Title = $"Follow-up check: {weed}";
        // Shown on the lock screen: the weed and the task only, no site name.
        reminder.Body = $"Check the {weed} treated on {TreatmentText.Date(treatment.Date)} and record the result in the log.";
        reminder.WeedId = treatment.WeedId;
        reminder.SiteId = treatment.SiteId;
        reminder.Done = false;
        return await SaveAndScheduleAsync(reminder).ConfigureAwait(false);
    }

    /// <summary>Adds a reminder for a spray date the user picked.</summary>
    public async Task<ReminderOutcome> AddSprayWindowAsync(string weedId, string weedName, int? siteId, DateTime date)
    {
        var reminder = new Reminder
        {
            Kind = ReminderKind.SprayWindow,
            WeedId = weedId,
            SiteId = siteId,
            DueLocal = DueTime(date),
            Title = $"Spray date you set: {weedName}",
            Body = "Check the timing in the app and the product label before treating. The label is the law.",
        };
        return await SaveAndScheduleAsync(reminder).ConfigureAwait(false);
    }

    private async Task<ReminderOutcome> SaveAndScheduleAsync(Reminder reminder)
    {
        var passed = reminder.DueLocal <= NowLocal;
        // Saved after its time: it is on screen in the Log tab straight away, so no notification is owed for it.
        if (passed) reminder.NotifiedUtc ??= clock.UtcNow;
        await reminders.SaveAsync(reminder).ConfigureAwait(false);
        var when = $"{TreatmentText.Date(reminder.DueLocal)} at {HourOfDay}:00";

        if (passed)
        {
            await CancelQuietlyAsync(reminder.Id).ConfigureAwait(false);
            return new ReminderOutcome(reminder, false, $"Reminder saved. Its time ({when}) has already passed, so it shows in the Log tab now.");
        }
        if (!scheduler.IsSupported)
            return new ReminderOutcome(reminder, false, $"Reminder saved for {when}. This device does not give the app notifications. {ShownInAppOnly}");

        try
        {
            // Scheduled either way: if notifications are allowed later (in the system settings), the
            // reminder then arrives without having to be saved again. Nothing is shown while they are off.
            var allowed = await scheduler.RequestPermissionAsync().ConfigureAwait(false);
            await scheduler.ScheduleAsync(reminder.Id, reminder.Title, reminder.Body ?? "", reminder.DueLocal).ConfigureAwait(false);
            return allowed
                ? new ReminderOutcome(reminder, true, $"Reminder set for {when}.")
                : new ReminderOutcome(reminder, false, $"Reminder saved for {when}. Notifications are not allowed for this app. {ShownInAppOnly}");
        }
        catch (Exception)
        {
            return new ReminderOutcome(reminder, false, $"Reminder saved for {when}, but the notification could not be scheduled. {ShownInAppOnly}");
        }
    }

    /// <summary>Open reminders, earliest first.</summary>
    public Task<IReadOnlyList<Reminder>> ListOpenAsync() => reminders.ListOpenAsync();

    public bool IsDue(Reminder reminder) => !reminder.Done && reminder.DueLocal <= NowLocal;

    public async Task<bool> HasOpenFollowUpAsync(int treatmentId) =>
        (await reminders.ListForTreatmentAsync(treatmentId).ConfigureAwait(false)).Any(r => r.Kind == ReminderKind.FollowUpCheck && !r.Done);

    public async Task CompleteAsync(int id)
    {
        if (await reminders.GetAsync(id).ConfigureAwait(false) is not { } reminder) return;
        reminder.Done = true;
        await reminders.SaveAsync(reminder).ConfigureAwait(false);
        await CancelQuietlyAsync(id).ConfigureAwait(false);
    }

    public async Task DeleteAsync(int id)
    {
        await reminders.DeleteAsync(id).ConfigureAwait(false);
        await CancelQuietlyAsync(id).ConfigureAwait(false);
    }

    /// <summary>Cancels the notifications of reminders that were deleted together with their treatment or site.</summary>
    public async Task CancelNotificationsAsync(IEnumerable<int> reminderIds)
    {
        foreach (var id in reminderIds) await CancelQuietlyAsync(id).ConfigureAwait(false);
    }

    /// <summary>
    /// Schedules every open reminder that is still in the future again. Run when the app starts and
    /// after the device restarts, because the system forgets scheduled notifications then.
    /// Returns how many were scheduled.
    /// </summary>
    public async Task<int> RescheduleAllAsync()
    {
        if (!scheduler.IsSupported) return 0;
        var count = 0;
        var now = NowLocal;
        foreach (var reminder in await reminders.ListOpenAsync().ConfigureAwait(false))
        {
            // A reminder whose time passed while the device was off (or the app was stopped) and
            // that never notified is delivered now, once.
            if (reminder.DueLocal <= now && reminder.NotifiedUtc is not null) continue;
            try
            {
                var at = reminder.DueLocal <= now ? now.AddSeconds(MissedDelaySeconds) : reminder.DueLocal;
                await scheduler.ScheduleAsync(reminder.Id, reminder.Title, reminder.Body ?? "", at).ConfigureAwait(false);
                count++;
            }
            catch (Exception)
            {
                // One reminder that cannot be scheduled must not stop the rest; it still shows in the app.
            }
        }
        return count;
    }

    /// <summary>Seconds after a restart at which a missed reminder is delivered.</summary>
    public const int MissedDelaySeconds = 10;

    /// <summary>Records that the notification for a reminder was posted, so it is not posted again after a restart.</summary>
    public async Task MarkNotifiedAsync(int id)
    {
        if (await reminders.GetAsync(id).ConfigureAwait(false) is not { NotifiedUtc: null } reminder) return;
        reminder.NotifiedUtc = clock.UtcNow;
        await reminders.SaveAsync(reminder).ConfigureAwait(false);
    }

    /// <summary>True when an open spray-date reminder for this weed, site and date already exists.</summary>
    public async Task<bool> HasSprayWindowAsync(string weedId, int? siteId, DateTime date) =>
        (await reminders.ListOpenAsync().ConfigureAwait(false)).Any(r => r.Kind == ReminderKind.SprayWindow && r.WeedId == weedId && r.SiteId == siteId && r.DueLocal == DueTime(date));

    private async Task CancelQuietlyAsync(int id)
    {
        try { await scheduler.CancelAsync(id).ConfigureAwait(false); }
        catch (Exception) { /* nothing was scheduled, or the system refused: the row is the record */ }
    }
}
