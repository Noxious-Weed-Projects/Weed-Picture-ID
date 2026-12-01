using Microsoft.Extensions.DependencyInjection;

namespace KansasWeedId.App;

public partial class App : Application
{
	public App()
	{
		InitializeComponent();
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
		// The system forgets scheduled notifications when the device restarts; set the open ones again.
		_ = Task.Run(async () =>
		{
			try
			{
				if (IPlatformApplication.Current?.Services.GetService<KansasWeedId.Core.Treatments.ReminderService>() is { } reminders)
					await reminders.RescheduleAllAsync();
			}
			catch (Exception)
			{
				// Reminders still show in the Log tab.
			}
		});
		return new Window(new AppShell());
	}
}