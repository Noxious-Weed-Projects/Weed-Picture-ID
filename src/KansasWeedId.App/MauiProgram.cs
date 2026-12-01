using KansasWeedId.App.Services;
using KansasWeedId.App.ViewModels;
using KansasWeedId.App.Views;
using KansasWeedId.Core.Identification;
using KansasWeedId.Core.Settings;
using KansasWeedId.Core.Sightings;
using KansasWeedId.Core.Storage;
using KansasWeedId.Core.Treatments;
using Microsoft.Extensions.Logging;

namespace KansasWeedId.App;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
            });

        var services = builder.Services;

        // Storage. Everything is on the device in version 1; these registrations are the only
        // place that would change to put a server or an account behind the same interfaces.
        services.AddSingleton(_ => new AppDatabase(Path.Combine(FileSystem.AppDataDirectory, "kansasweedid.db3")));
        services.AddSingleton<IWeedDataSource, PackageWeedDataSource>();
        services.AddSingleton<ReferenceDataLoader>();
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<IReferenceData, SqliteReferenceData>();
        services.AddSingleton<ISiteRepository, SqliteSiteRepository>();
        services.AddSingleton<ITreatmentRepository, SqliteTreatmentRepository>();
        services.AddSingleton<ISightingRepository, SqliteSightingRepository>();
        services.AddSingleton<IReminderRepository, SqliteReminderRepository>();
        services.AddSingleton<IIdentificationRepository, SqliteIdentificationRepository>();

        // Settings.
        services.AddSingleton<ISettingsStore, MauiSettingsStore>();
        services.AddSingleton<ISecretStore, MauiSecretStore>();
        // The key typed into Settings wins; otherwise a personal build uses the key compiled into it (BuildSecrets).
        services.AddSingleton(sp => new AppSettings(sp.GetRequiredService<ISettingsStore>(), sp.GetRequiredService<ISecretStore>(), BuildSecrets.PlantNetApiKey));

        // Identification. IPlantIdentifier is the one place to swap Pl@ntNet for another service or for the app's own server.
        services.AddSingleton(_ =>
        {
#if DEBUG
            // Development aid: KWID_TEST_REPLY=<path to a saved Pl@ntNet reply> answers every request
            // from that file, so the result screen can be checked without a real plant photo.
            // Not compiled into Release builds.
            if (Environment.GetEnvironmentVariable("KWID_TEST_REPLY") is { Length: > 0 } reply && File.Exists(reply))
                return new HttpClient(new CannedReplyHandler(reply));
#endif
            return new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        });
        services.AddSingleton<IPlantIdentifier>(sp =>
        {
            var settings = sp.GetRequiredService<AppSettings>();
            return new PlantNetIdentifier(sp.GetRequiredService<HttpClient>(), settings.GetPlantNetApiKeyAsync);
        });
        services.AddSingleton<WeedMatcher>();
        services.AddSingleton<IPhotoStore>(_ => new FilePhotoStore(Path.Combine(FileSystem.AppDataDirectory, "photos")));
        services.AddSingleton<IPhotoPicker, MauiPhotoPicker>();
        services.AddSingleton<IdentificationService>();

        // Sightings: kept on the device; the position is read only when a sighting asks for it.
        services.AddSingleton<PendingPhotos>();
        services.AddSingleton<SightingService>();
        services.AddSingleton<ILocationProvider, MauiLocationProvider>();
        services.AddSingleton<IFileExporter, MauiFileExporter>();

        // Reminders. Android posts a notification at the due time; the Windows build has no way to
        // post one later, so reminders show in the Log tab there.
#if ANDROID
        services.AddSingleton<INotificationScheduler, AndroidNotificationScheduler>();
#else
        services.AddSingleton<INotificationScheduler, NoNotifications>();
#endif
        services.AddSingleton<ReminderService>();

        // Screens.
        services.AddTransient<IdentifyViewModel>();
        services.AddTransient<IdentifyPage>();
        services.AddTransient<WeedsViewModel>();
        services.AddTransient<WeedsPage>();
        services.AddTransient<WeedProfileViewModel>();
        services.AddTransient<WeedProfilePage>();
        services.AddTransient<FederalListViewModel>();
        services.AddTransient<FederalListPage>();
        services.AddTransient<FederalEntryViewModel>();
        services.AddTransient<FederalEntryPage>();
        services.AddTransient<ManualKeyViewModel>();
        services.AddTransient<ManualKeyPage>();
        services.AddTransient<LogViewModel>();
        services.AddTransient<LogPage>();
        services.AddTransient<SiteViewModel>();
        services.AddTransient<SitePage>();
        services.AddTransient<TreatmentViewModel>();
        services.AddTransient<TreatmentPage>();
        services.AddTransient<PlanViewModel>();
        services.AddTransient<PlanPage>();
        services.AddTransient<PerformanceViewModel>();
        services.AddTransient<PerformancePage>();
        services.AddTransient<SightingsViewModel>();
        services.AddTransient<SightingsPage>();
        services.AddTransient<SightingViewModel>();
        services.AddTransient<SightingPage>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<SettingsPage>();

#if DEBUG
        builder.Logging.AddDebug();
#endif

        return builder.Build();
    }
}
