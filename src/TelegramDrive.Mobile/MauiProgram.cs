using CommunityToolkit.Maui;
using Microsoft.Extensions.Logging;
using TelegramDrive.Mobile.Services;
using TelegramDrive.Mobile.ViewModels;
using TelegramDrive.Mobile.Views;

namespace TelegramDrive.Mobile;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        MauiAppBuilder builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .UseMauiCommunityToolkit()
            .UseMauiCommunityToolkitMediaElement(isAndroidForegroundServiceEnabled: false)
            .ConfigureFonts(fonts => { });

#if DEBUG
        builder.Logging.AddDebug();
#endif

        MobileServiceLocator.ConfigureMobileCoreServices(builder.Services);

#if ANDROID
        builder.Services.AddSingleton<IAutoBackupScheduler, Platforms.Android.AutoBackupScheduler>();
#endif

        builder.Services.AddSingleton<AppShell>();

        // ViewModels
        builder.Services.AddSingleton<FilesViewModel>();
        builder.Services.AddSingleton<GalleryViewModel>();
        builder.Services.AddSingleton<BackupViewModel>();
        builder.Services.AddSingleton<SettingsViewModel>();
        builder.Services.AddTransient<LoginVaultViewModel>();
        builder.Services.AddTransient<MediaPlayerViewModel>();

        // Pages
        builder.Services.AddTransient<FilesPage>();
        builder.Services.AddTransient<GalleryPage>();
        builder.Services.AddTransient<BackupPage>();
        builder.Services.AddTransient<SettingsPage>();
        builder.Services.AddTransient<LoginVaultPage>();
        builder.Services.AddTransient<MediaPlayerPage>();

        MauiApp app = builder.Build();
        MobileServiceLocator.Initialize(app.Services);
        return app;
    }
}
