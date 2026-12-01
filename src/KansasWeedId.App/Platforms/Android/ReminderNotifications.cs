using Android.App;
using Android.Content;
using Android.OS;
using AndroidX.Core.App;
using KansasWeedId.Core.Treatments;

namespace KansasWeedId.App;

/// <summary>
/// Local notifications on Android: an alarm per reminder, which posts a notification when it
/// fires. Nothing is sent anywhere. The alarm is inexact (the system may deliver it a little
/// late), which needs no special permission and is enough for a morning reminder.
/// </summary>
public sealed class AndroidNotificationScheduler : INotificationScheduler
{
    public const string ChannelId = "reminders";
    public const string ExtraId = "id";
    public const string ExtraTitle = "title";
    public const string ExtraBody = "body";

    private static Context AppContext => Android.App.Application.Context;

    public bool IsSupported => true;

    public async Task<bool> RequestPermissionAsync()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            var status = await MainThread.InvokeOnMainThreadAsync(Permissions.RequestAsync<Permissions.PostNotifications>);
            if (status != PermissionStatus.Granted) return false;
        }
        return NotificationManagerCompat.From(AppContext)?.AreNotificationsEnabled() == true;
    }

    public Task ScheduleAsync(int id, string title, string body, DateTime dueLocal)
    {
        var context = AppContext;
        if (context.GetSystemService(Context.AlarmService) is not AlarmManager alarms) throw new InvalidOperationException("The device's alarm service is not available.");
        var at = new DateTimeOffset(DateTime.SpecifyKind(dueLocal, DateTimeKind.Local)).ToUnixTimeMilliseconds();
        alarms.SetAndAllowWhileIdle(AlarmType.RtcWakeup, at, Pending(context, id, title, body)!);
        return Task.CompletedTask;
    }

    public Task CancelAsync(int id)
    {
        var context = AppContext;
        if (context.GetSystemService(Context.AlarmService) is AlarmManager alarms && Pending(context, id, "", "") is { } pending) alarms.Cancel(pending);
        NotificationManagerCompat.From(context)?.Cancel(id);
        return Task.CompletedTask;
    }

    /// <summary>The same reminder id always maps to the same pending alarm, so scheduling again replaces it.</summary>
    private static PendingIntent? Pending(Context context, int id, string title, string body)
    {
        var intent = new Intent(context, typeof(ReminderReceiver));
        intent.SetAction("kansasweedid.REMINDER");
        intent.PutExtra(ExtraId, id);
        intent.PutExtra(ExtraTitle, title);
        intent.PutExtra(ExtraBody, body);
        return PendingIntent.GetBroadcast(context, id, intent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
    }

    /// <summary>Posts the notification. False when notifications are switched off for the app.</summary>
    internal static bool Show(Context context, int id, string title, string body)
    {
        var manager = NotificationManagerCompat.From(context);
        if (manager is null || !manager.AreNotificationsEnabled()) return false;

        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            var channel = new NotificationChannel(ChannelId, "Reminders", NotificationImportance.Default)
            {
                Description = "Follow-up checks and spray dates you asked to be reminded of",
            };
            (context.GetSystemService(Context.NotificationService) as NotificationManager)?.CreateNotificationChannel(channel);
        }

        var open = new Intent(context, typeof(MainActivity));
        open.SetFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
        var openApp = PendingIntent.GetActivity(context, id, open, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

        var notification = new NotificationCompat.Builder(context, ChannelId)
            .SetSmallIcon(Android.Resource.Drawable.IcDialogInfo)!
            .SetContentTitle(title)!
            .SetContentText(body)!
            .SetStyle(new NotificationCompat.BigTextStyle().BigText(body))!
            .SetAutoCancel(true)!
            .SetContentIntent(openApp)!
            .Build();
        if (notification is null) return false;
        manager.Notify(id, notification);
        return true;
    }
}

/// <summary>Runs when a reminder's alarm fires and posts its notification.</summary>
[BroadcastReceiver(Enabled = true, Exported = false)]
public class ReminderReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null) return;
        var id = intent.GetIntExtra(AndroidNotificationScheduler.ExtraId, 0);
        try
        {
            var shown = AndroidNotificationScheduler.Show(
                context,
                id,
                intent.GetStringExtra(AndroidNotificationScheduler.ExtraTitle) ?? "Kansas Weed ID reminder",
                intent.GetStringExtra(AndroidNotificationScheduler.ExtraBody) ?? "");
            if (!shown) return; // notifications are off: the reminder shows in the Log tab
        }
        catch (Exception)
        {
            // A reminder that cannot be shown still appears in the app's Log tab.
            return;
        }

        // Note that it was delivered, so a restart does not deliver it a second time.
        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                if (IPlatformApplication.Current?.Services.GetService<ReminderService>() is { } reminders)
                    await reminders.MarkNotifiedAsync(id);
            }
            catch (Exception)
            {
                // At worst the reminder is delivered once more after a restart.
            }
            finally
            {
                pending?.Finish();
            }
        });
    }
}

/// <summary>
/// Android forgets alarms when the device restarts or the app is updated, and an alarm is set for
/// an instant, so a change of time zone or clock moves it off 8:00. This sets the alarms again
/// from the reminders stored in the app.
/// </summary>
[BroadcastReceiver(Enabled = true, Exported = true)]
[IntentFilter([Intent.ActionBootCompleted, Intent.ActionMyPackageReplaced, Intent.ActionTimezoneChanged, Intent.ActionTimeChanged])]
public class RescheduleReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent?.Action is not (Intent.ActionBootCompleted or Intent.ActionMyPackageReplaced or Intent.ActionTimezoneChanged or Intent.ActionTimeChanged)) return;
        // The zone may have changed since .NET last read it.
        TimeZoneInfo.ClearCachedData();
        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                if (IPlatformApplication.Current?.Services.GetService<ReminderService>() is { } reminders)
                    await reminders.RescheduleAllAsync();
            }
            catch (Exception)
            {
                // The reminders are set again the next time the app is opened.
            }
            finally
            {
                pending?.Finish();
            }
        });
    }
}
