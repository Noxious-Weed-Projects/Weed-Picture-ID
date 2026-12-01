using KansasWeedId.App.ViewModels;

namespace KansasWeedId.App.Views;

public partial class SightingsPage : ContentPage
{
    private readonly SightingsViewModel _viewModel;

    public SightingsPage(SightingsViewModel viewModel)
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

public partial class SightingPage : ContentPage
{
    private readonly SightingViewModel _viewModel;
    private Shell? _shell;

    public SightingPage(SightingViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = _viewModel = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (_shell is null && Shell.Current is { } shell)
        {
            _shell = shell;
            shell.Navigated += OnShellNavigated;
        }
        await _viewModel.LoadAsync();
    }

    /// <summary>
    /// When this screen has been left for good (it is no longer in any tab's navigation stack),
    /// photos added here and never saved are removed. Going to the camera and back, or looking at
    /// another tab, does not count.
    /// </summary>
    private async void OnShellNavigated(object? sender, ShellNavigatedEventArgs e)
    {
        if (_shell is null) return;
        // Switching to another tab leaves this screen open in its own tab: nothing is discarded.
        if (e.Source is ShellNavigationSource.ShellSectionChanged or ShellNavigationSource.ShellItemChanged or ShellNavigationSource.ShellContentChanged) return;
        if (_shell.Items.SelectMany(item => item.Items).Any(section => section.Stack.Contains(this))) return;
        _shell.Navigated -= OnShellNavigated;
        _shell = null;
        try
        {
            await _viewModel.DiscardAsync();
        }
        catch (Exception)
        {
            // Left for the clean-up of unused photos.
        }
    }
}
