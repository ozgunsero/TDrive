using Microsoft.Extensions.Logging;
using TelegramDrive.Mobile.Services;

namespace TelegramDrive.Mobile;

public partial class App : Application
{
    private readonly AppShell _shell;
    private readonly MobileStreamingProxy _streamingProxy;
    private readonly IMobileVaultSession _vaultSession;
    private readonly IVaultLockManager _lockManager;
    private readonly IMobileThemeService _themeService;
    private readonly ILogger<App> _logger;

    private bool _initialAuthChecked;

    public App(
        AppShell shell,
        MobileStreamingProxy streamingProxy,
        IMobileVaultSession vaultSession,
        IVaultLockManager lockManager,
        IMobileThemeService themeService,
        ILogger<App> logger)
    {
        InitializeComponent();

        _shell = shell;
        _streamingProxy = streamingProxy;
        _vaultSession = vaultSession;
        _lockManager = lockManager;
        _themeService = themeService;
        _logger = logger;

        _themeService.ApplyTheme(_themeService.CurrentTheme);
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        StartProxySafe();

        var window = new Window(_shell);
        if (!_initialAuthChecked)
        {
            _shell.Loaded += OnShellLoadedOnce;
        }

        return window;
    }

    protected override void OnSleep()
    {
        base.OnSleep();
        _lockManager.OnAppBackgrounded();
    }

    protected override async void OnResume()
    {
        base.OnResume();

        if (_lockManager.ShouldLockOnResume())
        {
            _vaultSession.Lock();
            await NavigateToLoginSafeAsync();
        }
    }

    private async void OnShellLoadedOnce(object? sender, EventArgs e)
    {
        _shell.Loaded -= OnShellLoadedOnce;
        if (_initialAuthChecked)
        {
            return;
        }

        _initialAuthChecked = true;
        if (!_vaultSession.IsUnlocked)
        {
            await NavigateToLoginSafeAsync();
        }
    }

    private Task NavigateToLoginSafeAsync()
    {
        return MainThread.InvokeOnMainThreadAsync(async () =>
        {
            try
            {
                string currentLocation = _shell.CurrentState?.Location?.OriginalString ?? string.Empty;
                if (currentLocation.Contains("login", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                await _shell.GoToAsync("login");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to navigate to login route.");
            }
        });
    }

    private void StartProxySafe()
    {
        if (_streamingProxy.IsRunning)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _streamingProxy.StartAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to start loopback HTTP streaming proxy.");
            }
        });
    }
}
