using KansasWeedId.App.ViewModels;

namespace KansasWeedId.App.Views;

// Code-behind for the weed, federal and key screens. Each page only connects its view model;
// the logic lives in the view models and in KansasWeedId.Core.

public partial class IdentifyPage : ContentPage
{
    private readonly IdentifyViewModel _viewModel;

    public IdentifyPage(IdentifyViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = _viewModel = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await _viewModel.LoadAsync();
#if DEBUG
        // Development aid: KWID_TEST_PHOTO=<path to an image> adds that photo and identifies it.
        // Not compiled into Release builds.
        if (!_testPhotoUsed && Environment.GetEnvironmentVariable("KWID_TEST_PHOTO") is { Length: > 0 } path && File.Exists(path))
        {
            _testPhotoUsed = true;
            await _viewModel.IdentifyFileAsync(path);
        }
#endif
    }

#if DEBUG
    private bool _testPhotoUsed;
#endif
}

public partial class WeedsPage : ContentPage
{
    private readonly WeedsViewModel _viewModel;

    public WeedsPage(WeedsViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = _viewModel = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (!_viewModel.IsLoaded) await _viewModel.LoadAsync();
    }
}

public partial class WeedProfilePage : ContentPage
{
    public WeedProfilePage(WeedProfileViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }

    /// <summary>Jumps past the description to the control tabs, which sit several screens down on a phone.</summary>
    private async void OnGoToControl(object? sender, EventArgs e)
    {
        try
        {
            await Scroller.ScrollToAsync(Tabs, ScrollToPosition.Start, animated: false);
        }
        catch (Exception)
        {
            // Scrolling is a convenience; the tabs are still reachable by hand.
        }
    }
}

public partial class FederalListPage : ContentPage
{
    private readonly FederalListViewModel _viewModel;

    public FederalListPage(FederalListViewModel viewModel)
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

public partial class FederalEntryPage : ContentPage
{
    public FederalEntryPage(FederalEntryViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}

public partial class ManualKeyPage : ContentPage
{
    private readonly ManualKeyViewModel _viewModel;

    public ManualKeyPage(ManualKeyViewModel viewModel)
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
