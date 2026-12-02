using System.IO;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.DependencyInjection;
using TelegramDrive.Desktop.Cache;
using TelegramDrive.Desktop.Services;
using TelegramDrive.Desktop.Streaming;
using TelegramDrive.Desktop.ViewModels;
using TelegramDrive.Desktop.VirtualDrive;

namespace TelegramDrive.Desktop;

/// <summary>
/// WPF Application entry point handling CLI arguments, DI composition, tray lifecycle, and graceful shutdown.
/// </summary>
public partial class App : System.Windows.Application
{
    private const string GracefulShutdownEventName = "TelegramDrive_GracefulShutdown";

    private ServiceProvider? _serviceProvider;
    private MainWindow? _mainWindow;
    private EventWaitHandle? _shutdownWaitHandle;
    private RegisteredWaitHandle? _shutdownRegistration;
    private int _exitInitiated;
    private int _cleanupStarted;

    protected override async void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(arg => string.Equals(arg, "--unmount-and-exit", StringComparison.OrdinalIgnoreCase)))
        {
            SignalGracefulShutdownAndExit();
            return;
        }

        bool startMinimized = e.Args.Any(arg => string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase));

        try
        {
            var configStore = new WindowsConfigStore();
            AppConfig config = configStore.Load();

            var services = new ServiceCollection();
            ConfigureServices(services, configStore, config);

            _serviceProvider = services.BuildServiceProvider();

            await _serviceProvider.GetRequiredService<IDriveRepository>().InitializeAsync().ConfigureAwait(true);

            var options = _serviceProvider.GetRequiredService<TelegramDriveOptions>();
            options.ApiId = config.ApiId;
            options.ApiHash = config.ApiHash ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(config.DeviceName))
            {
                options.DeviceName = config.DeviceName;
            }

            var diskCache = _serviceProvider.GetRequiredService<ILruDiskCache>();
            diskCache.MaxSizeBytes = config.CacheMaxBytes;

            var themeService = _serviceProvider.GetRequiredService<IThemeService>();
            themeService.ApplyTheme(!string.Equals(config.Theme, "Light", StringComparison.OrdinalIgnoreCase));

            var streamingProxy = _serviceProvider.GetRequiredService<LocalHttpStreamingProxy>();
            await streamingProxy.StartAsync().ConfigureAwait(true);

            var mountManager = _serviceProvider.GetRequiredService<IVirtualDriveMountManager>();
            var rateLimiter = _serviceProvider.GetService<ITelegramRateLimiter>();
            var mainViewModel = _serviceProvider.GetRequiredService<MainViewModel>();
            var trayService = _serviceProvider.GetRequiredService<SystemTrayService>();

            WireTrayEvents(trayService, mountManager, mainViewModel, rateLimiter);
            RegisterGracefulShutdownListener();

            await mainViewModel.RefreshStatusAsync().ConfigureAwait(true);

            _mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
            MainWindow = _mainWindow;

            if (!startMinimized)
            {
                _mainWindow.Show();
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"TelegramDrive başlatılırken bir hata oluştu:\n{ex.Message}",
                "TelegramDrive Hatası",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnSessionEnding(System.Windows.SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        RunCleanupSynchronously();
    }

    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        RunCleanupSynchronously();
        base.OnExit(e);
    }

    private static void ConfigureServices(
        IServiceCollection services,
        WindowsConfigStore configStore,
        AppConfig config)
    {
        services.AddLogging(builder => builder.AddConsole());

        services.AddTelegramDriveCore(options =>
        {
            options.ApiId = config.ApiId;
            options.ApiHash = config.ApiHash ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(config.DeviceName))
            {
                options.DeviceName = config.DeviceName;
            }
        });

        services.AddSingleton(configStore);
        services.AddSingleton<WindowsAutoStartService>();

        services.AddSingleton<ThemeService>();
        services.AddSingleton<IThemeService>(sp => sp.GetRequiredService<ThemeService>());

        services.AddSingleton<SystemTrayService>();

        services.AddSingleton<LruDiskCache>(sp =>
        {
            var opts = sp.GetRequiredService<TelegramDriveOptions>();
            string cacheDir = Path.Combine(opts.DataDirectory, "cache");
            return new LruDiskCache(cacheDir, config.CacheMaxBytes);
        });
        services.AddSingleton<ILruDiskCache>(sp => sp.GetRequiredService<LruDiskCache>());

        services.AddSingleton<LocalHttpStreamingProxy>();

        services.AddSingleton<TelegramDriveFileSystem>();
        services.AddSingleton<VirtualDriveMountManager>();
        services.AddSingleton<IVirtualDriveMountManager>(sp => sp.GetRequiredService<VirtualDriveMountManager>());

        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();
    }

    private void WireTrayEvents(
        SystemTrayService trayService,
        IVirtualDriveMountManager mountManager,
        MainViewModel mainViewModel,
        ITelegramRateLimiter? rateLimiter)
    {
        trayService.UpdateMountStatus(mountManager.IsMounted, mountManager.MountedDriveLetter);

        mountManager.MountStateChanged += (_, isMounted) =>
        {
            Dispatcher.InvokeAsync(() =>
                trayService.UpdateMountStatus(isMounted, mountManager.MountedDriveLetter));
        };

        if (rateLimiter is not null)
        {
            rateLimiter.OnRateLimitStatusChanged += (isPaused, waitSeconds) =>
            {
                Dispatcher.InvokeAsync(() =>
                    trayService.UpdateRateLimitStatus(isPaused, waitSeconds));
            };
        }

        trayService.ShowRequested += (_, _) => Dispatcher.InvokeAsync(ShowMainWindow);
        trayService.ToggleMountRequested += (_, _) =>
            Dispatcher.InvokeAsync(() => { _ = mainViewModel.ToggleMountCommand.ExecuteAsync(null); });
        trayService.SyncRequested += (_, _) =>
            Dispatcher.InvokeAsync(() => { _ = mainViewModel.SyncNowCommand.ExecuteAsync(null); });
        trayService.ExitRequested += (_, _) =>
            Dispatcher.InvokeAsync(() => { _ = RequestGracefulExitAsync(); });
    }

    private void RegisterGracefulShutdownListener()
    {
        _shutdownWaitHandle = new EventWaitHandle(false, EventResetMode.ManualReset, GracefulShutdownEventName);
        _shutdownRegistration = ThreadPool.RegisterWaitForSingleObject(
            _shutdownWaitHandle,
            static (state, _) =>
            {
                if (state is App app)
                {
                    app.Dispatcher.InvokeAsync(() => app.BeginGracefulExit());
                }
            },
            this,
            Timeout.Infinite,
            executeOnlyOnce: true);
    }

    private void SignalGracefulShutdownAndExit()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(GracefulShutdownEventName, out EventWaitHandle? existingHandle))
            {
                using (existingHandle)
                {
                    existingHandle.Set();
                }
            }
        }
        catch
        {
            // Exit with 0 even if no active handle is reachable.
        }

        Shutdown(0);
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            return;
        }

        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }

        if (_mainWindow.WindowState == System.Windows.WindowState.Minimized)
        {
            _mainWindow.WindowState = System.Windows.WindowState.Normal;
        }

        _mainWindow.Activate();
    }

    private void BeginGracefulExit() => _ = RequestGracefulExitAsync();

    private async Task RequestGracefulExitAsync()
    {
        if (Interlocked.Exchange(ref _exitInitiated, 1) != 0)
        {
            return;
        }

        await CleanupRuntimeAsync().ConfigureAwait(true);

        if (_mainWindow is not null)
        {
            _mainWindow.AllowClose = true;
            _mainWindow.Close();
        }

        Shutdown(0);
    }

    private void RunCleanupSynchronously()
    {
        try
        {
            Task.Run(CleanupRuntimeAsync).Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Best-effort cleanup during shutdown.
        }
    }

    private async Task CleanupRuntimeAsync()
    {
        if (Interlocked.Exchange(ref _cleanupStarted, 1) != 0)
        {
            return;
        }

        try
        {
            _shutdownRegistration?.Unregister(null);
            _shutdownRegistration = null;
            _shutdownWaitHandle?.Dispose();
            _shutdownWaitHandle = null;
        }
        catch
        {
        }

        if (_serviceProvider is null)
        {
            return;
        }

        try
        {
            var mountManager = _serviceProvider.GetService<IVirtualDriveMountManager>();
            if (mountManager is not null)
            {
                await mountManager.UnmountAsync().ConfigureAwait(false);
            }
        }
        catch
        {
        }

        try
        {
            var proxy = _serviceProvider.GetService<LocalHttpStreamingProxy>();
            if (proxy is not null)
            {
                await proxy.StopAsync().ConfigureAwait(false);
            }
        }
        catch
        {
        }

        try
        {
            if (_serviceProvider is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                _serviceProvider.Dispose();
            }
        }
        catch
        {
        }
        finally
        {
            _serviceProvider = null;
        }
    }
}
