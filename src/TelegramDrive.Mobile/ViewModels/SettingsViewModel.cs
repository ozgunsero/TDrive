using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Domain.ValueObjects;
using TelegramDrive.Mobile.Services;

namespace TelegramDrive.Mobile.ViewModels;

/// <summary>
/// ViewModel for Material 3 theme selection, vault security/auto-lock, thumbnail cache management, and rate-limit diagnostics.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly IMobileThemeService _themeService;
    private readonly IVaultLockManager _lockManager;
    private readonly IMobileVaultSession _vaultSession;
    private readonly IThumbnailCacheService _thumbnailCache;
    private readonly ITelegramRateLimiter _rateLimiter;
    private readonly IAppUpdateService _updateService;
    private readonly ILogger<SettingsViewModel> _logger;

    private AppUpdateInfo? _latestUpdateInfo;
    private bool _isLoading;

    public IReadOnlyList<string> ThemeOptions { get; } =
    [
        MobileThemeService.SystemTheme,
        MobileThemeService.LightTheme,
        MobileThemeService.DarkTheme
    ];

    public IReadOnlyList<int> AutoLockTimeoutOptions { get; } = [0, 1, 5, 15];

    [ObservableProperty]
    private string _selectedTheme = MobileThemeService.SystemTheme;

    [ObservableProperty]
    private bool _isBiometricUnlockEnabled;

    [ObservableProperty]
    private bool _isAutoLockEnabled;

    [ObservableProperty]
    private int _selectedAutoLockMinutes = 5;

    [ObservableProperty]
    private bool _isVaultUnlocked;

    [ObservableProperty]
    private string _vaultStatusText = "Kasa Kilitli";

    [ObservableProperty]
    private string _thumbnailCacheSummary = "Hesaplanıyor...";

    [ObservableProperty]
    private bool _isRateLimited;

    [ObservableProperty]
    private int _rateLimitRemainingSeconds;

    [ObservableProperty]
    private string _rateLimitStatusText = "Normal • Telegram API bağlantısı hazır";

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _currentVersionText = $"v{AppInfo.Current.VersionString}";

    [ObservableProperty]
    private string _updateStatusText = "GitHub (ozgunsero/TDrive) üzerinden güncelleme denetleyin.";

    [ObservableProperty]
    private bool _isUpdateAvailable;

    [ObservableProperty]
    private bool _isDownloadingUpdate;

    [ObservableProperty]
    private double _updateDownloadProgress;

    public SettingsViewModel(
        IMobileThemeService themeService,
        IVaultLockManager lockManager,
        IMobileVaultSession vaultSession,
        IThumbnailCacheService thumbnailCache,
        ITelegramRateLimiter rateLimiter,
        IAppUpdateService updateService,
        ILogger<SettingsViewModel> logger)
    {
        _themeService = themeService;
        _lockManager = lockManager;
        _vaultSession = vaultSession;
        _thumbnailCache = thumbnailCache;
        _rateLimiter = rateLimiter;
        _updateService = updateService;
        _logger = logger;

        _vaultSession.StateChanged += OnVaultStateChanged;
        _rateLimiter.OnRateLimitStatusChanged += OnRateLimitChanged;

        RefreshStatus();
    }

    partial void OnSelectedThemeChanged(string value)
    {
        if (_isLoading || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        _themeService.ApplyTheme(value);
        StatusMessage = $"Tema güncellendi: {FormatThemeDisplay(value)}";
    }

    partial void OnIsBiometricUnlockEnabledChanged(bool value)
    {
        if (_isLoading)
        {
            return;
        }

        _lockManager.IsBiometricUnlockEnabled = value;
        StatusMessage = value
            ? "Biyometrik kilit açma etkinleştirildi."
            : "Biyometrik kilit açma devre dışı bırakıldı.";
    }

    partial void OnIsAutoLockEnabledChanged(bool value)
    {
        if (_isLoading)
        {
            return;
        }

        _lockManager.IsAutoLockEnabled = value;
        StatusMessage = value
            ? $"Otomatik kilitleme etkin ({SelectedAutoLockMinutes} dk)."
            : "Otomatik kilitleme devre dışı.";
    }

    partial void OnSelectedAutoLockMinutesChanged(int value)
    {
        if (_isLoading)
        {
            return;
        }

        int normalized = AutoLockTimeoutOptions.Contains(value) ? value : 5;
        _lockManager.AutoLockTimeoutMinutes = normalized;
        StatusMessage = normalized == 0
            ? "Arka plana geçildiğinde kasa hemen kilitlenecek."
            : $"Otomatik kilit süresi {normalized} dakika olarak ayarlandı.";
    }

    [RelayCommand]
    public void RefreshStatus()
    {
        _isLoading = true;
        try
        {
            SelectedTheme = _themeService.CurrentTheme;
            IsBiometricUnlockEnabled = _lockManager.IsBiometricUnlockEnabled;
            IsAutoLockEnabled = _lockManager.IsAutoLockEnabled;

            int savedTimeout = _lockManager.AutoLockTimeoutMinutes;
            SelectedAutoLockMinutes = AutoLockTimeoutOptions.Contains(savedTimeout) ? savedTimeout : 5;

            UpdateVaultStatus(_vaultSession.IsUnlocked);
            UpdateRateLimitStatus(_rateLimiter.IsPaused, _rateLimiter.RemainingWaitSeconds);
            UpdateThumbnailCacheSummary();
        }
        finally
        {
            _isLoading = false;
        }
    }

    [RelayCommand]
    private void SelectTheme(string? themeName)
    {
        if (!string.IsNullOrWhiteSpace(themeName))
        {
            SelectedTheme = themeName;
        }
    }

    [RelayCommand]
    private void SelectAutoLockTimeout(string? minutesText)
    {
        if (int.TryParse(minutesText, out int minutes) && AutoLockTimeoutOptions.Contains(minutes))
        {
            SelectedAutoLockMinutes = minutes;
        }
    }

    [RelayCommand]
    private async Task ClearThumbnailCacheAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _thumbnailCache.ClearAsync().ConfigureAwait(false);
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                UpdateThumbnailCacheSummary();
                StatusMessage = "Küçük resim önbelleği temizlendi.";
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to clear thumbnail cache.");
            await MainThread.InvokeOnMainThreadAsync(() =>
                StatusMessage = $"Önbellek temizlenemedi: {ex.Message}").ConfigureAwait(false);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task LockVaultAsync()
    {
        try
        {
            _vaultSession.Lock();
            UpdateVaultStatus(false);
            StatusMessage = "Kasa kilitlendi.";

            await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                if (Shell.Current is not null)
                {
                    await Shell.Current.GoToAsync("login");
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to lock vault and navigate to login.");
            StatusMessage = $"Kasa kilitlenirken hata oluştu: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            AppUpdateInfo info = await _updateService
                .CheckForUpdatesAsync(AppInfo.Current.VersionString, ".apk")
                .ConfigureAwait(false);

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                _latestUpdateInfo = info;
                IsUpdateAvailable = info.IsUpdateAvailable;
                UpdateStatusText = info.IsUpdateAvailable
                    ? $"Yeni sürüm mevcut: v{info.LatestVersion}"
                    : info.ReleaseName == "Sürüm Yok"
                        ? info.ReleaseNotes
                        : $"Uygulama güncel (v{info.CurrentVersion}).";
                StatusMessage = UpdateStatusText;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to check GitHub updates.");
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                UpdateStatusText = $"Güncelleme kontrolü başarısız: {ex.Message}";
                StatusMessage = UpdateStatusText;
            }).ConfigureAwait(false);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task DownloadAndInstallUpdateAsync()
    {
        if (IsBusy || _latestUpdateInfo is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_latestUpdateInfo.AssetDownloadUrl))
        {
            try
            {
                await Browser.Default.OpenAsync(_latestUpdateInfo.ReleaseUrl, BrowserLaunchMode.External);
            }
            catch (Exception ex)
            {
                StatusMessage = $"Sürüm sayfası açılamadı: {ex.Message}";
            }
            return;
        }

        IsBusy = true;
        IsDownloadingUpdate = true;
        UpdateDownloadProgress = 0;
        UpdateStatusText = "APK indiriliyor...";

        try
        {
            string fileName = string.IsNullOrWhiteSpace(_latestUpdateInfo.AssetName)
                ? "TelegramDrive-Update.apk"
                : _latestUpdateInfo.AssetName;
            string destPath = Path.Combine(FileSystem.CacheDirectory, fileName);
            var progress = new Progress<double>(ratio =>
                MainThread.BeginInvokeOnMainThread(() => UpdateDownloadProgress = Math.Clamp(ratio, 0.0, 1.0)));

            await _updateService
                .DownloadAssetAsync(_latestUpdateInfo.AssetDownloadUrl, destPath, progress)
                .ConfigureAwait(false);

            await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                UpdateStatusText = "Kurulum açılıyor...";
                try
                {
                    await Launcher.Default.OpenAsync(
                        new OpenFileRequest("TelegramDrive Güncellemesi", new ReadOnlyFile(destPath)));
                    StatusMessage = "APK kurulum ekranı başlatıldı.";
                }
                catch
                {
                    await Browser.Default.OpenAsync(_latestUpdateInfo.ReleaseUrl, BrowserLaunchMode.External);
                    StatusMessage = "Kurulum açılamadı; GitHub sürüm sayfası açıldı.";
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to download APK update.");
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                UpdateStatusText = $"APK indirilemedi: {ex.Message}";
                StatusMessage = UpdateStatusText;
            }).ConfigureAwait(false);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsDownloadingUpdate = false;
                IsBusy = false;
            }).ConfigureAwait(false);
        }
    }

    private void OnVaultStateChanged(object? sender, EventArgs e)
    {
        MainThread.BeginInvokeOnMainThread(() => UpdateVaultStatus(_vaultSession.IsUnlocked));
    }

    private void OnRateLimitChanged(bool isPaused, int remainingSeconds)
    {
        MainThread.BeginInvokeOnMainThread(() => UpdateRateLimitStatus(isPaused, remainingSeconds));
    }

    private void UpdateVaultStatus(bool unlocked)
    {
        IsVaultUnlocked = unlocked;
        VaultStatusText = unlocked ? "Kasa Açık • Zero-Knowledge Oturumu Etkin" : "Kasa Kilitli";
    }

    private void UpdateRateLimitStatus(bool isPaused, int remainingSeconds)
    {
        IsRateLimited = isPaused;
        RateLimitRemainingSeconds = remainingSeconds;
        RateLimitStatusText = isPaused
            ? $"FLOOD_WAIT aktif • {remainingSeconds} sn sonra devam edilecek"
            : "Normal • Telegram API bağlantısı hazır";
    }

    private void UpdateThumbnailCacheSummary()
    {
        try
        {
            string cacheDir = Path.Combine(FileSystem.CacheDirectory, "thumbnails");
            if (!Directory.Exists(cacheDir))
            {
                ThumbnailCacheSummary = "Önbellek boş (0 MB)";
                return;
            }

            long totalBytes = 0;
            int fileCount = 0;
            foreach (FileInfo file in new DirectoryInfo(cacheDir).EnumerateFiles("*.webp", SearchOption.TopDirectoryOnly))
            {
                totalBytes += file.Length;
                fileCount++;
            }

            double mb = totalBytes / (1024.0 * 1024.0);
            ThumbnailCacheSummary = $"{fileCount} küçük resim • {mb:F2} MB / 128 MB";
        }
        catch
        {
            ThumbnailCacheSummary = "Önbellek boyutu okunamadı";
        }
    }

    private static string FormatThemeDisplay(string themeName) => themeName switch
    {
        MobileThemeService.LightTheme => "Açık",
        MobileThemeService.DarkTheme => "Koyu",
        _ => "Sistem"
    };

    public void Dispose()
    {
        _vaultSession.StateChanged -= OnVaultStateChanged;
        _rateLimiter.OnRateLimitStatusChanged -= OnRateLimitChanged;
    }
}
