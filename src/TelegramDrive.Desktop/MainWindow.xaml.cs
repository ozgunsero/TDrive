using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using TelegramDrive.Desktop.ViewModels;

namespace TelegramDrive.Desktop;

/// <summary>
/// Main application window with tray-minimize behavior and QR image rendering.
/// </summary>
public partial class MainWindow : System.Windows.Window
{
    private readonly MainViewModel _viewModel;

    public bool AllowClose { get; set; }

    public MainWindow(MainViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();

        DataContext = _viewModel;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        UpdateQrImage(_viewModel.QrCodePngBytes);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        base.OnClosing(e);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.QrCodePngBytes))
        {
            Dispatcher.InvokeAsync(() => UpdateQrImage(_viewModel.QrCodePngBytes));
        }
        else if (e.PropertyName == nameof(MainViewModel.TwoFactorPassword) &&
                 string.IsNullOrEmpty(_viewModel.TwoFactorPassword) &&
                 !string.IsNullOrEmpty(TwoFactorPasswordBox.Password))
        {
            Dispatcher.InvokeAsync(() => TwoFactorPasswordBox.Clear());
        }
        else if (e.PropertyName == nameof(MainViewModel.VaultPassphrase) &&
                 string.IsNullOrEmpty(_viewModel.VaultPassphrase) &&
                 !string.IsNullOrEmpty(VaultPassphraseBox.Password))
        {
            Dispatcher.InvokeAsync(() => VaultPassphraseBox.Clear());
        }
    }

    private void UpdateQrImage(byte[]? pngBytes)
    {
        if (pngBytes is null || pngBytes.Length == 0)
        {
            QrCodeImage.Source = null;
            QrCodeBorder.Visibility = Visibility.Collapsed;
            return;
        }

        using var ms = new MemoryStream(pngBytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = ms;
        bitmap.EndInit();
        bitmap.Freeze();

        QrCodeImage.Source = bitmap;
        QrCodeBorder.Visibility = Visibility.Visible;
    }

    private void TwoFactorPasswordBox_OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        _viewModel.TwoFactorPassword = TwoFactorPasswordBox.Password;
    }

    private void VaultPassphraseBox_OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        _viewModel.VaultPassphrase = VaultPassphraseBox.Password;
    }
}
