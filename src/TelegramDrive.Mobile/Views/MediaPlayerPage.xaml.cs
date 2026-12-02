using TelegramDrive.Mobile.ViewModels;

namespace TelegramDrive.Mobile.Views;

/// <summary>
/// In-app media player page rendering video/audio via CommunityToolkit MediaElement and images via Image.
/// </summary>
public partial class MediaPlayerPage : ContentPage
{
    private readonly MediaPlayerViewModel _viewModel;

    public MediaPlayerPage(MediaPlayerViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = _viewModel;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _viewModel.EnsureRateLimiterSubscribed();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _viewModel.CancelPendingOperations();
        CleanupPlayer();
    }

    private void CleanupPlayer()
    {
        try
        {
            Player.Stop();
        }
        catch
        {
            // Ignore stop failures when ExoPlayer/native player is already torn down.
        }

        try
        {
            Player.Source = null;
            Player.Handler?.DisconnectHandler();
        }
        catch
        {
            // Ignore handler disconnect errors during page teardown.
        }
    }
}
