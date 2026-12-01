using KansasWeedId.App.ViewModels;

namespace KansasWeedId.App.Views;

// Code-behind for the treatment log screens. Each page connects its view model and asks it to
// load when the page appears, so a list is fresh after coming back from an edit.

public partial class LogPage : ContentPage
{
    private readonly LogViewModel _viewModel;

    public LogPage(LogViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = _viewModel = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await _viewModel.LoadAsync();
    }
}

public partial class SitePage : ContentPage
{
    private readonly SiteViewModel _viewModel;

    public SitePage(SiteViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = _viewModel = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await _viewModel.LoadAsync();
    }
}

public partial class TreatmentPage : ContentPage
{
    private readonly TreatmentViewModel _viewModel;

    public TreatmentPage(TreatmentViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = _viewModel = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await _viewModel.LoadAsync();
    }
}

public partial class PlanPage : ContentPage
{
    private readonly PlanViewModel _viewModel;

    public PlanPage(PlanViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = _viewModel = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await _viewModel.LoadAsync();
    }
}

public partial class PerformancePage : ContentPage
{
    public PerformancePage(PerformanceViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}
