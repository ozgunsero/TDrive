using TelegramDrive.Mobile.ViewModels;

namespace TelegramDrive.Mobile.Views;

public partial class GalleryPage : ContentPage
{
    private readonly GalleryViewModel _viewModel;
    private bool _initialized;

    public GalleryPage(GalleryViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = _viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        try
        {
            if (!_initialized)
            {
                _initialized = true;
                await _viewModel.InitializeAsync();
                return;
            }

            await _viewModel.RefreshPinnedStatesAsync();
        }
        catch
        {
            // ViewModel handles status messaging on failures.
        }
    }

    private async void OnMediaSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is CollectionView cv && e.CurrentSelection.FirstOrDefault() is GalleryTileItem item)
        {
            cv.SelectedItem = null;
            await _viewModel.OpenMediaCommand.ExecuteAsync(item);
        }
    }
}
