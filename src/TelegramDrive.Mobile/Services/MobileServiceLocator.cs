using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.DependencyInjection;

namespace TelegramDrive.Mobile.Services;

/// <summary>
/// Provides access to the mobile DI container for Android OS components (WorkManager, DocumentsProvider).
/// </summary>
public static class MobileServiceLocator
{
    private static readonly object SyncRoot = new();
    private static IServiceProvider? _services;

    public static void Initialize(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        lock (SyncRoot)
        {
            _services = services;
        }
    }

    public static IServiceProvider GetServices()
    {
        lock (SyncRoot)
        {
            if (_services is not null)
            {
                return _services;
            }

            if (IPlatformApplication.Current?.Services is { } platformServices)
            {
                _services = platformServices;
                return _services;
            }

            var collection = new ServiceCollection();
            collection.AddLogging();
            ConfigureMobileCoreServices(collection);
            _services = collection.BuildServiceProvider();
            return _services;
        }
    }

    public static void ConfigureMobileCoreServices(IServiceCollection services)
    {
        services.AddTelegramDriveCore(ConfigureOptions);
        services.AddSingleton<IMobileVaultSession, MobileVaultSession>();
        services.AddSingleton<IBackupSettingsStore, FileBackupSettingsStore>();
        services.AddSingleton<IThumbnailCacheService, MobileThumbnailCache>();
        services.AddSingleton<MobileStreamingProxy>();
        services.AddSingleton<IOfflinePinService, OfflinePinService>();
        services.AddSingleton<IVaultLockManager, VaultLockManager>();
        services.AddSingleton<IMobileThemeService, MobileThemeService>();
        services.AddSingleton<MobileConfigImportService>();

#if ANDROID
        services.AddSingleton<IBiometricAuthService, Platforms.Android.AndroidBiometricAuthService>();
#endif
    }

    public static void ConfigureOptions(TelegramDriveOptions options)
    {
        string appData = FileSystem.AppDataDirectory;
        Directory.CreateDirectory(appData);

        options.DataDirectory = appData;
        options.DatabasePath = Path.Combine(appData, "telegramdrive.db");
        options.DeviceName = DeviceInfo.Current.Name;

        // Read optional user-configured API credentials from Preferences.
        int apiId = Preferences.Default.Get("telegram_api_id", 0);
        string apiHash = Preferences.Default.Get("telegram_api_hash", string.Empty);
        if (apiId > 0 && !string.IsNullOrWhiteSpace(apiHash))
        {
            options.ApiId = apiId;
            options.ApiHash = apiHash;
        }
    }
}
