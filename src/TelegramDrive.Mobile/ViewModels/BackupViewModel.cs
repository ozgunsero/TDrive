using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Mobile.Models;
using TelegramDrive.Mobile.Services;

namespace TelegramDrive.Mobile.ViewModels;

/// <summary>
/// ViewModel configuring Android WorkManager periodic background backup rules,
/// folder selections, live queue progress, and Telegram FLOOD_WAIT status.
/// </summary>
public sealed partial class BackupViewModel : ObservableObject
{
    private static readonly (string Display, string RelativePath)[] DefaultFolders =
    [
        ("Kamera (DCIM/Camera)", "DCIM/Camera"),
        ("Ekran Görüntüleri (Pictures/Screenshots)", "Pictures/Screenshots"),
        ("WhatsApp Görseller", "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Images"),
        ("WhatsApp Videolar", "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Video")
    ];

    private readonly IBackupSettingsStore _settingsStore;
    private readonly IAutoBackupScheduler _scheduler;
    private readonly IMobileVaultSession _vaultSession;
    private readonly ITelegramRateLimiter _rateLimiter;
    private readonly ILogger<BackupViewModel> _logger;
    private readonly SemaphoreSlim _persistLock = new(1, 1);

    private bool _isLoading;
    private bool _isActivated;

    public ObservableCollection<BackupFolderOption> Folders { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScheduleToggleText))]
    [NotifyPropertyChangedFor(nameof(ScheduleBadgeText))]
    private bool _isEnabled;

    [ObservableProperty]
    private bool _requireWifi = true;

    [ObservableProperty]
    private bool _requireCharging = true;

    [ObservableProperty]
    private bool _requireBatteryAbove20 = true;

    [ObservableProperty]
    private int _intervalHours = 6;

    [ObservableProperty]
    private string _targetRootFolder = "MobileBackup";

    [ObservableProperty]
    private string _lastBackupSummary = "Henüz yedekleme kaydı yok.";

    [ObservableProperty]
    private string _statusMessage = "Ayarları düzenleyip zamanlamayı başlatabilirsiniz.";

    [ObservableProperty]
    private bool _isBackupRunning;

    [ObservableProperty]
    private double _queueProgress;

    [ObservableProperty]
    private string _queueProgressText = string.Empty;

    [ObservableProperty]
    private bool _isRateLimited;

    [ObservableProperty]
    private int _rateLimitWaitSeconds;

    [ObservableProperty]
    private string _rateLimitBannerText = string.Empty;

    public string ScheduleToggleText => IsEnabled
        ? "Otomatik Yedeklemeyi Durdur"
        : "Otomatik Yedeklemeyi Başlat";

    public string ScheduleBadgeText => IsEnabled ? "Aktif" : "Pasif";

    public BackupViewModel(
        IBackupSettingsStore settingsStore,
        IAutoBackupScheduler scheduler,
        IMobileVaultSession vaultSession,
        ITelegramRateLimiter rateLimiter,
        ILogger<BackupViewModel> logger)
    {
        _settingsStore = settingsStore;
        _scheduler = scheduler;
        _vaultSession = vaultSession;
        _rateLimiter = rateLimiter;
        _logger = logger;
    }

    public void Activate()
    {
        if (_isActivated)
        {
            return;
        }

        _isActivated = true;
        _rateLimiter.OnRateLimitStatusChanged += OnRateLimitStatusChanged;
        BackupProgressNotifier.ProgressChanged += OnBackupProgressChanged;

        ApplyRateLimitState(_rateLimiter.IsPaused, _rateLimiter.RemainingWaitSeconds);
        ApplyProgressSnapshot(BackupProgressNotifier.Current);
    }

    public void Deactivate()
    {
        if (!_isActivated)
        {
            return;
        }

        _isActivated = false;
        _rateLimiter.OnRateLimitStatusChanged -= OnRateLimitStatusChanged;
        BackupProgressNotifier.ProgressChanged -= OnBackupProgressChanged;
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        BackupSettings settings = await _settingsStore.LoadAsync().ConfigureAwait(false);

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            _isLoading = true;
            try
            {
                IsEnabled = settings.IsEnabled;
                RequireWifi = settings.RequireWifi;
                RequireCharging = settings.RequireCharging;
                RequireBatteryAbove20 = settings.RequireBatteryAbove20;
                IntervalHours = Math.Clamp(settings.IntervalHours, 1, 24);
                TargetRootFolder = string.IsNullOrWhiteSpace(settings.TargetRootFolder)
                    ? "MobileBackup"
                    : settings.TargetRootFolder;

                DetachFolderListeners();
                Folders.Clear();

                var selectedSet = new HashSet<string>(settings.SelectedFolders, StringComparer.OrdinalIgnoreCase);
                foreach ((string display, string path) in DefaultFolders)
                {
                    var option = new BackupFolderOption(display, path, selectedSet.Contains(path));
                    option.PropertyChanged += OnFolderOptionPropertyChanged;
                    Folders.Add(option);
                }

                LastBackupSummary = settings.LastBackupUtc.HasValue
                    ? $"Son yedekleme: {settings.LastBackupUtc.Value.LocalDateTime:dd.MM.yyyy HH:mm} • {settings.LastUploadedCount} yüklendi, {settings.LastSkippedCount} atlandı"
                    : "Henüz yedekleme kaydı yok.";

                if (!string.IsNullOrWhiteSpace(settings.LastStatusMessage))
                {
                    StatusMessage = settings.LastStatusMessage;
                }

                ApplyRateLimitState(_rateLimiter.IsPaused, _rateLimiter.RemainingWaitSeconds);
                ApplyProgressSnapshot(BackupProgressNotifier.Current);
            }
            finally
            {
                _isLoading = false;
            }
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task ToggleScheduleAsync()
    {
        try
        {
            IsEnabled = !IsEnabled;
            await PersistSettingsAndApplyScheduleAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to toggle backup schedule.");
            StatusMessage = $"Zamanlama hatası: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SaveAndScheduleAsync()
    {
        try
        {
            await PersistSettingsAndApplyScheduleAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save and schedule backup.");
            StatusMessage = $"Zamanlama hatası: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task BackupNowAsync()
    {
        if (!_vaultSession.IsUnlocked && !await _vaultSession.TryAutoUnlockAsync().ConfigureAwait(false))
        {
            StatusMessage = "Anlık yedekleme için önce kasa kilidini açın (Galeri sekmesi).";
            return;
        }

        try
        {
            BackupSettings settings = await BuildSettingsAsync().ConfigureAwait(false);
            await SaveSettingsSerializedAsync(settings).ConfigureAwait(false);
            _scheduler.TriggerImmediateBackup(settings);
            StatusMessage = "Anlık yedekleme WorkManager kuyruğuna eklendi.";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enqueue immediate backup.");
            StatusMessage = $"Yedekleme başlatılamadı: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task CancelBackupAsync()
    {
        try
        {
            IsEnabled = false;
            BackupSettings settings = await BuildSettingsAsync().ConfigureAwait(false);
            settings.IsEnabled = false;
            await SaveSettingsSerializedAsync(settings).ConfigureAwait(false);
            _scheduler.CancelScheduledBackup();
            StatusMessage = "Zamanlanmış arka plan yedeklemesi durduruldu.";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to cancel backup.");
            StatusMessage = $"İptal hatası: {ex.Message}";
        }
    }

    partial void OnRequireWifiChanged(bool value) => QueueAutoPersist();

    partial void OnRequireChargingChanged(bool value) => QueueAutoPersist();

    partial void OnRequireBatteryAbove20Changed(bool value) => QueueAutoPersist();

    private void OnFolderOptionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(BackupFolderOption.IsSelected), StringComparison.Ordinal))
        {
            QueueAutoPersist();
        }
    }

    private void QueueAutoPersist()
    {
        if (_isLoading)
        {
            return;
        }

        _ = PersistOnChangeAsync();
    }

    private async Task PersistOnChangeAsync()
    {
        try
        {
            BackupSettings settings = await BuildSettingsAsync().ConfigureAwait(false);
            await SaveSettingsSerializedAsync(settings).ConfigureAwait(false);

            if (settings.IsEnabled)
            {
                _scheduler.SchedulePeriodicBackup(settings);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to auto-save backup settings.");
        }
    }

    private async Task PersistSettingsAndApplyScheduleAsync()
    {
        BackupSettings settings = await BuildSettingsAsync().ConfigureAwait(false);
        await SaveSettingsSerializedAsync(settings).ConfigureAwait(false);

        if (settings.IsEnabled)
        {
            _scheduler.SchedulePeriodicBackup(settings);
            var activeConstraints = new List<string>();
            if (settings.RequireWifi)
            {
                activeConstraints.Add("Wi-Fi");
            }

            if (settings.RequireCharging)
            {
                activeConstraints.Add("şarjda");
            }

            if (settings.RequireBatteryAbove20)
            {
                activeConstraints.Add("pil >= %20");
            }

            string constraintSuffix = activeConstraints.Count > 0
                ? $" ({string.Join(", ", activeConstraints)})"
                : string.Empty;
            StatusMessage = $"Otomatik yedekleme zamanlandı: Her {settings.IntervalHours} saatte bir{constraintSuffix}.";
        }
        else
        {
            _scheduler.CancelScheduledBackup();
            StatusMessage = "Ayarlar kaydedildi, zamanlanmış yedekleme devre dışı.";
        }
    }

    private async Task SaveSettingsSerializedAsync(BackupSettings settings)
    {
        await _persistLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _settingsStore.SaveAsync(settings).ConfigureAwait(false);
        }
        finally
        {
            _persistLock.Release();
        }
    }

    private async Task<BackupSettings> BuildSettingsAsync()
    {
        BackupSettings existing = await _settingsStore.LoadAsync().ConfigureAwait(false);
        return new BackupSettings
        {
            IsEnabled = IsEnabled,
            RequireWifi = RequireWifi,
            RequireCharging = RequireCharging,
            RequireBatteryAbove20 = RequireBatteryAbove20,
            IntervalHours = Math.Clamp(IntervalHours, 1, 24),
            TargetRootFolder = string.IsNullOrWhiteSpace(TargetRootFolder) ? "MobileBackup" : TargetRootFolder.Trim(),
            SelectedFolders = Folders.Where(f => f.IsSelected).Select(f => f.RelativePath).ToList(),
            LastBackupUtc = existing.LastBackupUtc,
            LastUploadedCount = existing.LastUploadedCount,
            LastSkippedCount = existing.LastSkippedCount,
            LastStatusMessage = existing.LastStatusMessage
        };
    }

    private void DetachFolderListeners()
    {
        foreach (BackupFolderOption folder in Folders)
        {
            folder.PropertyChanged -= OnFolderOptionPropertyChanged;
        }
    }

    private void OnRateLimitStatusChanged(bool isPaused, int waitSeconds)
    {
        MainThread.BeginInvokeOnMainThread(() => ApplyRateLimitState(isPaused, waitSeconds));
    }

    private void OnBackupProgressChanged(BackupProgressSnapshot snapshot)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            ApplyProgressSnapshot(snapshot);
            if (!snapshot.IsRunning)
            {
                _ = RefreshTelemetryAfterRunAsync();
            }
        });
    }

    private async Task RefreshTelemetryAfterRunAsync()
    {
        try
        {
            BackupSettings settings = await _settingsStore.LoadAsync().ConfigureAwait(false);
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                LastBackupSummary = settings.LastBackupUtc.HasValue
                    ? $"Son yedekleme: {settings.LastBackupUtc.Value.LocalDateTime:dd.MM.yyyy HH:mm} • {settings.LastUploadedCount} yüklendi, {settings.LastSkippedCount} atlandı"
                    : "Henüz yedekleme kaydı yok.";

                if (!string.IsNullOrWhiteSpace(settings.LastStatusMessage))
                {
                    StatusMessage = settings.LastStatusMessage;
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to refresh backup telemetry after run.");
        }
    }

    private void ApplyRateLimitState(bool isPaused, int waitSeconds)
    {
        IsRateLimited = isPaused && waitSeconds > 0;
        RateLimitWaitSeconds = Math.Max(0, waitSeconds);
        RateLimitBannerText = IsRateLimited
            ? $"Telegram hız sınırı (FLOOD_WAIT_{RateLimitWaitSeconds}): {RateLimitWaitSeconds} sn bekleniyor..."
            : string.Empty;
    }

    private void ApplyProgressSnapshot(BackupProgressSnapshot snapshot)
    {
        IsBackupRunning = snapshot.IsRunning;

        if (!snapshot.IsRunning)
        {
            QueueProgress = 0;
            QueueProgressText = string.Empty;
            return;
        }

        if (snapshot.Total > 0)
        {
            QueueProgress = Math.Clamp((double)snapshot.Current / snapshot.Total, 0, 1);
            QueueProgressText = string.IsNullOrWhiteSpace(snapshot.ActiveFileName)
                ? $"{snapshot.Current} / {snapshot.Total} dosya işleniyor"
                : $"{snapshot.Current} / {snapshot.Total} • {snapshot.ActiveFileName}";
        }
        else
        {
            QueueProgress = 0;
            QueueProgressText = string.IsNullOrWhiteSpace(snapshot.ActiveFileName)
                ? "Dosyalar hazırlanıyor..."
                : snapshot.ActiveFileName;
        }
    }
}
