using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QRCoder;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Domain.Enums;
using TelegramDrive.Core.Domain.ValueObjects;
using TelegramDrive.Desktop.Cache;
using TelegramDrive.Desktop.Services;
using TelegramDrive.Desktop.Streaming;
using TelegramDrive.Desktop.VirtualDrive;

namespace TelegramDrive.Desktop.ViewModels;

/// <summary>
/// Main application ViewModel driving Dashboard, Transfers, Account/Vault, and Settings tabs.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private const int MaxTransferHistoryCount = 100;
    private const long BytesPerGigabyte = 1024L * 1024L * 1024L;

    private readonly IDriveService _driveService;
    private readonly ITelegramTransport _transport;
    private readonly ITransferQueue _transferQueue;
    private readonly IVirtualDriveMountManager _mountManager;
    private readonly ILruDiskCache _cache;
    private readonly LocalHttpStreamingProxy _streamingProxy;
    private readonly WindowsConfigStore _configStore;
    private readonly WindowsAutoStartService _autoStartService;
    private readonly IThemeService _themeService;
    private readonly TelegramDriveOptions _options;
    private readonly ITelegramRateLimiter? _rateLimiter;
    private readonly IAppUpdateService? _updateService;
    private readonly Action<Action> _dispatch;
    private AppUpdateInfo? _latestUpdateInfo;
    private CancellationTokenSource? _autoSyncCts;
    private bool _disposed;

    [ObservableProperty]
    private int _selectedTabIndex;

    [ObservableProperty]
    private bool _isMounted;

    [ObservableProperty]
    private string _mountStatusText = "Bağlı Değil";

    [ObservableProperty]
    private string _selectedDriveLetter = "T";

    [ObservableProperty]
    private string _currentUploadSpeedText = "0 B/s";

    [ObservableProperty]
    private string _currentDownloadSpeedText = "0 B/s";

    [ObservableProperty]
    private string _cacheUsageText = "0 B / 10 GB";

    [ObservableProperty]
    private double _cacheUsagePercent;

    [ObservableProperty]
    private string _streamingProxyStatus = "Kapalı";

    [ObservableProperty]
    private string _statusMessage = "Hazır";

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isWinFspInstalled;

    [ObservableProperty]
    private bool _isAuthenticated;

    [ObservableProperty]
    private bool _isVaultUnlocked;

    [ObservableProperty]
    private int _pendingTransfersCount;

    [ObservableProperty]
    private string _floodWaitText = string.Empty;

    [ObservableProperty]
    private bool _isRateLimited;

    [ObservableProperty]
    private int _apiId;

    [ObservableProperty]
    private string _apiHash = string.Empty;

    [ObservableProperty]
    private string _phoneNumber = string.Empty;

    [ObservableProperty]
    private string _verificationCode = string.Empty;

    [ObservableProperty]
    private string _twoFactorPassword = string.Empty;

    [ObservableProperty]
    private string _vaultPassphrase = string.Empty;

    [ObservableProperty]
    private AuthState _authState = AuthState.NotAuthenticated;

    [ObservableProperty]
    private string _authStateText = "Oturum Açılmadı";

    [ObservableProperty]
    private string? _qrLoginUrl;

    [ObservableProperty]
    private byte[]? _qrCodePngBytes;

    [ObservableProperty]
    private double _cacheMaxSizeGb = 10.0;

    [ObservableProperty]
    private bool _startWithWindows;

    [ObservableProperty]
    private bool _isDarkTheme = true;

    [ObservableProperty]
    private string _deviceName = Environment.MachineName;

    [ObservableProperty]
    private string _currentVersionText = $"v{GetCurrentVersionString()}";

    [ObservableProperty]
    private string _updateStatusText = "Güncelleme kontrol edilmedi.";

    [ObservableProperty]
    private bool _isUpdateAvailable;

    [ObservableProperty]
    private bool _isDownloadingUpdate;

    [ObservableProperty]
    private double _updateDownloadProgress;

    public IReadOnlyList<string> AvailableDriveLetters { get; } =
        Enumerable.Range('D', 'Z' - 'D' + 1).Select(c => ((char)c).ToString()).ToArray();

    public ObservableCollection<TransferItemViewModel> Transfers { get; } = [];

    public MainViewModel(
        IDriveService driveService,
        ITelegramTransport transport,
        ITransferQueue transferQueue,
        IVirtualDriveMountManager mountManager,
        ILruDiskCache cache,
        LocalHttpStreamingProxy streamingProxy,
        WindowsConfigStore configStore,
        WindowsAutoStartService autoStartService,
        IThemeService themeService,
        TelegramDriveOptions options,
        Action<Action>? dispatch = null,
        ITelegramRateLimiter? rateLimiter = null,
        IAppUpdateService? updateService = null)
    {
        _driveService = driveService ?? throw new ArgumentNullException(nameof(driveService));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _transferQueue = transferQueue ?? throw new ArgumentNullException(nameof(transferQueue));
        _mountManager = mountManager ?? throw new ArgumentNullException(nameof(mountManager));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _streamingProxy = streamingProxy ?? throw new ArgumentNullException(nameof(streamingProxy));
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _autoStartService = autoStartService ?? throw new ArgumentNullException(nameof(autoStartService));
        _themeService = themeService ?? throw new ArgumentNullException(nameof(themeService));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _rateLimiter = rateLimiter;
        _updateService = updateService;

        _dispatch = dispatch ?? (action =>
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                dispatcher.Invoke(action);
            }
        });

        LoadFromConfig();

        _transferQueue.ProgressChanged += OnTransferProgressChanged;
        _mountManager.MountStateChanged += OnMountStateChanged;
        if (_rateLimiter is not null)
        {
            _rateLimiter.OnRateLimitStatusChanged += OnRateLimitStatusChanged;
        }

        IsWinFspInstalled = _mountManager.IsWinFspInstalled;
        IsVaultUnlocked = _driveService.IsUnlocked;
        UpdateMountState(_mountManager.IsMounted, _mountManager.MountedDriveLetter);
        RefreshMetrics();
    }

    /// <summary>
    /// Refreshes asynchronous transport authentication state and runtime metrics.
    /// </summary>
    public async Task RefreshStatusAsync(CancellationToken ct = default)
    {
        try
        {
            bool authenticated = await _transport.IsAuthenticatedAsync(ct).ConfigureAwait(false);
            _dispatch(() =>
            {
                UpdateAuthState(authenticated ? AuthState.Authenticated : AuthState.NotAuthenticated);
                IsWinFspInstalled = _mountManager.IsWinFspInstalled;
                IsVaultUnlocked = _driveService.IsUnlocked;
                UpdateMountState(_mountManager.IsMounted, _mountManager.MountedDriveLetter);
                RefreshMetrics();
            });
        }
        catch (Exception ex)
        {
            _dispatch(() => StatusMessage = $"Durum yenilenemedi: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task ToggleMountAsync()
    {
        await RunOperationAsync(async () =>
        {
            if (_mountManager.IsMounted)
            {
                await _mountManager.UnmountAsync().ConfigureAwait(false);
                _dispatch(() =>
                {
                    UpdateMountState(false, null);
                    StatusMessage = "Sürücü bağlantısı kesildi.";
                });
            }
            else
            {
                string driveLetter = NormalizeDriveLetter(SelectedDriveLetter);
                await _mountManager.MountAsync(driveLetter).ConfigureAwait(false);
                _dispatch(() =>
                {
                    SelectedDriveLetter = driveLetter;
                    UpdateMountState(_mountManager.IsMounted, _mountManager.MountedDriveLetter ?? driveLetter);
                    StatusMessage = _driveService.IsUnlocked
                        ? $"Sürücü {driveLetter}:\\ konumuna bağlandı."
                        : $"Sürücü {driveLetter}:\\ konumuna bağlandı (Yazma ve senkronizasyon için Hesap/Kasa sekmesinden kasa kilidini açın).";
                });
            }
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private void OpenDrive()
    {
        if (!_mountManager.IsMounted)
        {
            StatusMessage = "Sürücü bağlı değil.";
            return;
        }

        string letter = NormalizeDriveLetter(_mountManager.MountedDriveLetter ?? SelectedDriveLetter);
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"{letter}:\\")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Sürücü açılamadı: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SyncNowAsync()
    {
        await RunOperationAsync(async () =>
        {
            int applied = await _driveService.SyncNowAsync().ConfigureAwait(false);
            _dispatch(() =>
            {
                RefreshMetrics();
                StatusMessage = $"Senkronizasyon tamamlandı ({applied} değişiklik uygulandı).";
            });
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private void ToggleTheme()
    {
        IsDarkTheme = !IsDarkTheme;
        _themeService.ApplyTheme(IsDarkTheme);

        AppConfig config = _configStore.Load();
        config.Theme = IsDarkTheme ? "Dark" : "Light";
        _configStore.Save(config);

        StatusMessage = IsDarkTheme ? "Koyu tema etkinleştirildi." : "Açık tema etkinleştirildi.";
    }

    [RelayCommand]
    private async Task ClearCacheAsync()
    {
        await RunOperationAsync(async () =>
        {
            await _cache.ClearAsync().ConfigureAwait(false);
            _dispatch(() =>
            {
                RefreshMetrics();
                StatusMessage = "Yerel önbellek temizlendi.";
            });
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private void SaveSettings()
    {
        try
        {
            string normalizedDrive = NormalizeDriveLetter(SelectedDriveLetter);
            SelectedDriveLetter = normalizedDrive;

            long maxCacheBytes = Math.Max(0L, (long)Math.Round(CacheMaxSizeGb * BytesPerGigabyte));
            _cache.MaxSizeBytes = maxCacheBytes;

            if (!string.IsNullOrWhiteSpace(DeviceName))
            {
                _options.DeviceName = DeviceName.Trim();
            }

            AppConfig config = _configStore.Load();
            ApplyApiCredentialsToOptions();
            config.ApiId = ApiId;
            config.ApiHash = ApiHash;
            config.DriveLetter = normalizedDrive;
            config.CacheMaxBytes = maxCacheBytes;
            config.StartWithWindows = StartWithWindows;
            config.Theme = IsDarkTheme ? "Dark" : "Light";
            config.DeviceName = _options.DeviceName;

            _configStore.Save(config);
            _autoStartService.SetEnabled(StartWithWindows);
            _themeService.ApplyTheme(IsDarkTheme);

            RefreshMetrics();
            StatusMessage = "Ayarlar kaydedildi.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Ayarlar kaydedilemedi: {ex.Message}";
        }
    }

    [RelayCommand]
    private void SaveApiCredentials()
    {
        if (ApiId <= 0 || string.IsNullOrWhiteSpace(ApiHash))
        {
            StatusMessage = "Geçerli bir API ID ve API Hash girin.";
            return;
        }

        try
        {
            ApplyApiCredentialsToOptions();

            AppConfig config = _configStore.Load();
            config.ApiId = _options.ApiId;
            config.ApiHash = _options.ApiHash;
            _configStore.Save(config);

            StatusMessage = "Telegram API kimlik bilgileri kaydedildi.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"API bilgileri kaydedilemedi: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SendPhoneCodeAsync()
    {
        if (string.IsNullOrWhiteSpace(PhoneNumber))
        {
            StatusMessage = "Telefon numarası girin.";
            return;
        }

        await RunOperationAsync(async () =>
        {
            ApplyApiCredentialsToOptions();
            AuthState next = await _transport.LoginWithPhoneAsync(PhoneNumber.Trim()).ConfigureAwait(false);
            _dispatch(() =>
            {
                UpdateAuthState(next);
                StatusMessage = $"Telefon girişi durumu: {AuthStateText}";
            });
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task VerifyCodeAsync()
    {
        if (string.IsNullOrWhiteSpace(VerificationCode))
        {
            StatusMessage = "Doğrulama kodunu girin.";
            return;
        }

        await RunOperationAsync(async () =>
        {
            AuthState next = await _transport.SubmitVerificationCodeAsync(VerificationCode.Trim()).ConfigureAwait(false);
            _dispatch(() =>
            {
                UpdateAuthState(next);
                if (next == AuthState.Authenticated)
                {
                    VerificationCode = string.Empty;
                }

                StatusMessage = $"Doğrulama durumu: {AuthStateText}";
            });
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task VerifyTwoFactorAsync()
    {
        if (string.IsNullOrEmpty(TwoFactorPassword))
        {
            StatusMessage = "2FA şifresini girin.";
            return;
        }

        await RunOperationAsync(async () =>
        {
            AuthState next = await _transport.SubmitTwoFactorPasswordAsync(TwoFactorPassword).ConfigureAwait(false);
            _dispatch(() =>
            {
                UpdateAuthState(next);
                TwoFactorPassword = string.Empty;
                StatusMessage = $"2FA durumu: {AuthStateText}";
            });
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task StartQrLoginAsync()
    {
        await RunOperationAsync(async () =>
        {
            ApplyApiCredentialsToOptions();
            QrLoginToken token = await _transport.ExportQrLoginTokenAsync().ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(token.LoginUrl))
            {
                bool authenticated = await _transport.IsAuthenticatedAsync().ConfigureAwait(false);
                _dispatch(() =>
                {
                    QrLoginUrl = null;
                    QrCodePngBytes = null;
                    UpdateAuthState(authenticated ? AuthState.Authenticated : AuthState.NotAuthenticated);
                    StatusMessage = authenticated
                        ? "Telegram oturumu zaten açık."
                        : "QR giriş belirteci alınamadı.";
                });
                return;
            }

            byte[] pngBytes = GenerateQrPngBytes(token.LoginUrl);
            _dispatch(() =>
            {
                QrLoginUrl = token.LoginUrl;
                QrCodePngBytes = pngBytes;
                UpdateAuthState(AuthState.AwaitingQrScan);
                StatusMessage = "QR kodu Telegram uygulamasından okutun.";
            });
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task UnlockVaultAsync()
    {
        if (string.IsNullOrEmpty(VaultPassphrase))
        {
            StatusMessage = "Kasa parolasını girin.";
            return;
        }

        await RunOperationAsync(async () =>
        {
            await _driveService.InitializeVaultAsync(VaultPassphrase).ConfigureAwait(false);
            StartAutoSyncLoop();
            _dispatch(() =>
            {
                IsVaultUnlocked = _driveService.IsUnlocked;
                VaultPassphrase = string.Empty;
                RefreshMetrics();
                StatusMessage = "Şifreli kasa kilidi açıldı.";
            });
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (_updateService is null)
        {
            UpdateStatusText = "Güncelleme servisi kullanılamıyor.";
            return;
        }

        await RunOperationAsync(async () =>
        {
            AppUpdateInfo info = await _updateService
                .CheckForUpdatesAsync(GetCurrentVersionString(), "Setup_x64.exe")
                .ConfigureAwait(false);

            _dispatch(() =>
            {
                _latestUpdateInfo = info;
                IsUpdateAvailable = info.IsUpdateAvailable;
                UpdateStatusText = info.IsUpdateAvailable
                    ? $"Yeni sürüm mevcut: v{info.LatestVersion}"
                    : info.ReleaseName == "Sürüm Yok"
                        ? info.ReleaseNotes
                        : $"Uygulama güncel (v{info.CurrentVersion}).";
                StatusMessage = UpdateStatusText;
            });
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task DownloadAndInstallUpdateAsync()
    {
        if (_updateService is null || _latestUpdateInfo is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_latestUpdateInfo.AssetDownloadUrl))
        {
            try
            {
                Process.Start(new ProcessStartInfo(_latestUpdateInfo.ReleaseUrl) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                StatusMessage = $"Sürüm sayfası açılamadı: {ex.Message}";
            }
            return;
        }

        await RunOperationAsync(async () =>
        {
            _dispatch(() =>
            {
                IsDownloadingUpdate = true;
                UpdateDownloadProgress = 0;
                UpdateStatusText = "Güncelleme indiriliyor...";
            });

            try
            {
                string fileName = string.IsNullOrWhiteSpace(_latestUpdateInfo.AssetName)
                    ? "TelegramDrive_Setup_x64.exe"
                    : _latestUpdateInfo.AssetName;
                string destPath = Path.Combine(Path.GetTempPath(), fileName);
                var progress = new Progress<double>(ratio =>
                    _dispatch(() => UpdateDownloadProgress = Math.Round(ratio * 100.0, 1)));

                await _updateService
                    .DownloadAssetAsync(_latestUpdateInfo.AssetDownloadUrl, destPath, progress)
                    .ConfigureAwait(false);

                _dispatch(() => UpdateStatusText = "Kurulum başlatılıyor...");
                Process.Start(new ProcessStartInfo(destPath) { UseShellExecute = true });
                _dispatch(() => StatusMessage = $"Güncelleme indirildi ve kurulum başlatıldı: {fileName}");
            }
            finally
            {
                _dispatch(() => IsDownloadingUpdate = false);
            }
        }).ConfigureAwait(false);
    }

    private static string GetCurrentVersionString()
    {
        Version? version = Assembly.GetEntryAssembly()?.GetName().Version
            ?? typeof(MainViewModel).Assembly.GetName().Version;
        if (version is null)
        {
            return "1.0.0";
        }

        int build = Math.Max(0, version.Build);
        return $"{version.Major}.{version.Minor}.{build}";
    }

    [RelayCommand]
    private void SelectTab(object? tabIndex)
    {
        if (tabIndex is int intIndex)
        {
            SelectedTabIndex = intIndex;
        }
        else if (tabIndex is string str && int.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            SelectedTabIndex = parsed;
        }
    }

    public void RefreshMetrics()
    {
        long currentCache = _cache.CurrentSizeBytes;
        long maxCache = _cache.MaxSizeBytes;

        CacheUsageText = $"{TransferItemViewModel.FormatBytes(currentCache)} / {TransferItemViewModel.FormatBytes(maxCache)}";
        CacheUsagePercent = maxCache > 0
            ? Math.Clamp((double)currentCache / maxCache * 100.0, 0.0, 100.0)
            : 0.0;

        StreamingProxyStatus = _streamingProxy.IsRunning
            ? $"Çalışıyor (127.0.0.1:{_streamingProxy.Port})"
            : "Kapalı";

        PendingTransfersCount = _transferQueue.PendingCount;

        DateTimeOffset? floodWait = _transferQueue.FloodWaitUntilUtc;
        if (floodWait.HasValue && floodWait.Value > DateTimeOffset.UtcNow)
        {
            TimeSpan remaining = floodWait.Value - DateTimeOffset.UtcNow;
            FloodWaitText = $"FloodWait: {Math.Ceiling(remaining.TotalSeconds)} sn bekleniyor";
        }
        else
        {
            FloodWaitText = string.Empty;
        }

        UpdateAggregateSpeeds();
        IsVaultUnlocked = _driveService.IsUnlocked;
        IsWinFspInstalled = _mountManager.IsWinFspInstalled;
    }

    private void LoadFromConfig()
    {
        AppConfig config = _configStore.Load();

        ApiId = config.ApiId > 0 ? config.ApiId : _options.ApiId;
        ApiHash = !string.IsNullOrWhiteSpace(config.ApiHash) ? config.ApiHash : _options.ApiHash;
        SelectedDriveLetter = NormalizeDriveLetter(config.DriveLetter);
        CacheMaxSizeGb = config.CacheMaxBytes > 0
            ? Math.Round((double)config.CacheMaxBytes / BytesPerGigabyte, 2)
            : 0.0;
        StartWithWindows = config.StartWithWindows || _autoStartService.IsEnabled();
        IsDarkTheme = !string.Equals(config.Theme, "Light", StringComparison.OrdinalIgnoreCase);
        DeviceName = !string.IsNullOrWhiteSpace(config.DeviceName) ? config.DeviceName : _options.DeviceName;
    }

    private void ApplyApiCredentialsToOptions()
    {
        if (ApiId > 0)
        {
            _options.ApiId = ApiId;
        }

        if (!string.IsNullOrWhiteSpace(ApiHash))
        {
            _options.ApiHash = ApiHash.Trim();
        }
    }

    private void OnTransferProgressChanged(object? sender, TransferProgress e)
    {
        _dispatch(() =>
        {
            TransferItemViewModel? existing = Transfers.FirstOrDefault(t => t.TransferId == e.TransferId);
            if (existing is not null)
            {
                existing.UpdateFrom(e);
            }
            else
            {
                Transfers.Insert(0, new TransferItemViewModel(e));
                while (Transfers.Count > MaxTransferHistoryCount)
                {
                    Transfers.RemoveAt(Transfers.Count - 1);
                }
            }

            RefreshMetrics();
        });
    }

    private void OnMountStateChanged(object? sender, bool mounted)
    {
        _dispatch(() => UpdateMountState(mounted, _mountManager.MountedDriveLetter));
    }

    private void UpdateMountState(bool mounted, string? driveLetter)
    {
        IsMounted = mounted;
        if (mounted)
        {
            string letter = NormalizeDriveLetter(driveLetter ?? SelectedDriveLetter);
            MountStatusText = $"Bağlı ({letter}:\\)";
        }
        else
        {
            MountStatusText = "Bağlı Değil";
        }
    }

    private void UpdateAuthState(AuthState state)
    {
        AuthState = state;
        IsAuthenticated = state == AuthState.Authenticated;
        AuthStateText = state switch
        {
            AuthState.Authenticated => "Bağlı ve Doğrulandı",
            AuthState.AwaitingVerificationCode => "Doğrulama Kodu Bekleniyor",
            AuthState.AwaitingTwoFactorPassword => "İki Adımlı Şifre (2FA) Bekleniyor",
            AuthState.AwaitingQrScan => "QR Kod Taraması Bekleniyor",
            _ => "Oturum Açılmadı"
        };

        if (state == AuthState.Authenticated)
        {
            QrCodePngBytes = null;
            QrLoginUrl = null;
        }
    }

    private void UpdateAggregateSpeeds()
    {
        double uploadBps = 0;
        double downloadBps = 0;

        foreach (TransferItemViewModel item in Transfers)
        {
            if (IsTerminalStatus(item.Status) || (item.TotalBytes > 0 && item.BytesTransferred >= item.TotalBytes))
            {
                continue;
            }

            if (item.Direction == TransferDirection.Upload)
            {
                uploadBps += item.BytesPerSecond;
            }
            else
            {
                downloadBps += item.BytesPerSecond;
            }
        }

        CurrentUploadSpeedText = $"{TransferItemViewModel.FormatBytes(uploadBps)}/s";
        CurrentDownloadSpeedText = $"{TransferItemViewModel.FormatBytes(downloadBps)}/s";
    }

    private static bool IsTerminalStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return false;
        }

        return status.Contains("Completed", StringComparison.OrdinalIgnoreCase)
            || status.Contains("Failed", StringComparison.OrdinalIgnoreCase)
            || status.Contains("Cancel", StringComparison.OrdinalIgnoreCase)
            || status.Contains("Tamam", StringComparison.OrdinalIgnoreCase)
            || status.Contains("Hata", StringComparison.OrdinalIgnoreCase);
    }

    private async Task RunOperationAsync(Func<Task> action)
    {
        _dispatch(() => IsBusy = true);
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _dispatch(() => StatusMessage = $"Hata: {ex.Message}");
        }
        finally
        {
            _dispatch(() =>
            {
                IsBusy = false;
                RefreshMetrics();
            });
        }
    }

    private static byte[] GenerateQrPngBytes(string payload)
    {
        using var generator = new QRCodeGenerator();
        using QRCodeData qrData = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.Q);
        using var pngQr = new PngByteQRCode(qrData);
        return pngQr.GetGraphic(8);
    }

    private static string NormalizeDriveLetter(string? letter)
    {
        if (string.IsNullOrWhiteSpace(letter))
        {
            return "T";
        }

        string cleaned = letter.Trim().TrimEnd(':', '\\');
        if (cleaned.Length == 0)
        {
            return "T";
        }

        char ch = char.ToUpperInvariant(cleaned[0]);
        return ch is >= 'A' and <= 'Z' ? ch.ToString() : "T";
    }

    private void OnRateLimitStatusChanged(bool isPaused, int waitSeconds)
    {
        _dispatch(() =>
        {
            IsRateLimited = isPaused;
            if (isPaused)
            {
                FloodWaitText = $"Telegram hız sınırı: {waitSeconds} sn sonra devam edilecek...";
            }
            else
            {
                FloodWaitText = string.Empty;
                StatusMessage = "Telegram hız sınırı sona erdi, işlemler devam ediyor.";
            }
        });
    }

    private void StartAutoSyncLoop()
    {
        _autoSyncCts?.Cancel();
        _autoSyncCts?.Dispose();

        var cts = new CancellationTokenSource();
        _autoSyncCts = cts;
        CancellationToken token = cts.Token;

        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            try
            {
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    if (!_driveService.IsUnlocked || IsBusy || IsRateLimited)
                    {
                        continue;
                    }

                    try
                    {
                        int applied = await _driveService.SyncNowAsync(token).ConfigureAwait(false);
                        if (applied > 0)
                        {
                            _dispatch(() =>
                            {
                                RefreshMetrics();
                                StatusMessage = $"Otomatik senkronizasyon: {applied} değişiklik alındı.";
                            });
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        break;
                    }
                    catch
                    {
                        // Background sync failures must not block or crash the UI.
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on disposal/reset.
            }
        }, CancellationToken.None);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _autoSyncCts?.Cancel();
        _autoSyncCts?.Dispose();
        _autoSyncCts = null;
        _transferQueue.ProgressChanged -= OnTransferProgressChanged;
        _mountManager.MountStateChanged -= OnMountStateChanged;
        if (_rateLimiter is not null)
        {
            _rateLimiter.OnRateLimitStatusChanged -= OnRateLimitStatusChanged;
        }
    }
}
