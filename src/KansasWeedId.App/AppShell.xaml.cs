using KansasWeedId.App.Views;

namespace KansasWeedId.App;

public partial class AppShell : Shell
{
    public AppShell()
    {
        InitializeComponent();

        // Screens reached from the weed list rather than from a tab.
        Routing.RegisterRoute("weed", typeof(WeedProfilePage));
        Routing.RegisterRoute("federal", typeof(FederalListPage));
        Routing.RegisterRoute("federalentry", typeof(FederalEntryPage));
        Routing.RegisterRoute("key", typeof(ManualKeyPage));
        Routing.RegisterRoute("site", typeof(SitePage));
        Routing.RegisterRoute("treatment", typeof(TreatmentPage));
        Routing.RegisterRoute("plan", typeof(PlanPage));
        Routing.RegisterRoute("performance", typeof(PerformancePage));
        Routing.RegisterRoute("sighting", typeof(SightingPage));

#if DEBUG
        // Development aid: open straight on a screen, e.g. KWID_START_ROUTE="weed?id=musk-thistle&tab=Chemical".
        // Not compiled into Release builds.
        if (Environment.GetEnvironmentVariable("KWID_START_ROUTE") is { Length: > 0 } route)
        {
            Dispatcher.Dispatch(async () =>
            {
                await Task.Delay(1500);
                await GoToAsync(route);
            });
        }
#endif
    }
}
