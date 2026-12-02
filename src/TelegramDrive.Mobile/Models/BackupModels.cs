using CommunityToolkit.Mvvm.ComponentModel;

namespace TelegramDrive.Mobile.Models;

/// <summary>
/// Selectable local Android directory entry for automated cloud backup.
/// </summary>
public sealed partial class BackupFolderOption : ObservableObject
{
    public string DisplayName { get; }

    public string RelativePath { get; }

    [ObservableProperty]
    private bool _isSelected;

    public BackupFolderOption(string displayName, string relativePath, bool isSelected)
    {
        DisplayName = displayName;
        RelativePath = relativePath;
        _isSelected = isSelected;
    }
}

/// <summary>
/// Persisted configuration and status telemetry for Android WorkManager auto-backup.
/// </summary>
public sealed class BackupSettings
{
    public bool IsEnabled { get; set; }

    public bool RequireWifi { get; set; } = true;

    public bool RequireCharging { get; set; } = true;

    public bool RequireBatteryAbove20 { get; set; } = true;

    public int IntervalHours { get; set; } = 6;

    public string TargetRootFolder { get; set; } = "MobileBackup";

    public List<string> SelectedFolders { get; set; } =
    [
        "DCIM/Camera",
        "Pictures/Screenshots",
        "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Images",
        "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Video"
    ];

    public DateTimeOffset? LastBackupUtc { get; set; }

    public int LastUploadedCount { get; set; }

    public int LastSkippedCount { get; set; }

    public string? LastStatusMessage { get; set; }
}

/// <summary>
/// Snapshot of the active background backup queue for live UI updates.
/// </summary>
public sealed record BackupProgressSnapshot(
    bool IsRunning,
    int Current,
    int Total,
    string ActiveFileName,
    bool IsRateLimited,
    int WaitSeconds)
{
    public static BackupProgressSnapshot Idle { get; } = new(false, 0, 0, string.Empty, false, 0);
}

/// <summary>
/// In-process progress bus connecting Android background backup workers to the MAUI BackupViewModel.
/// </summary>
public static class BackupProgressNotifier
{
    private static readonly object SyncRoot = new();
    private static BackupProgressSnapshot _current = BackupProgressSnapshot.Idle;

    public static event Action<BackupProgressSnapshot>? ProgressChanged;

    public static BackupProgressSnapshot Current
    {
        get
        {
            lock (SyncRoot)
            {
                return _current;
            }
        }
    }

    public static void Update(
        bool isRunning,
        int current,
        int total,
        string activeFileName,
        bool isRateLimited,
        int waitSeconds)
    {
        var snapshot = new BackupProgressSnapshot(
            isRunning,
            Math.Max(0, current),
            Math.Max(0, total),
            activeFileName ?? string.Empty,
            isRateLimited,
            Math.Max(0, waitSeconds));

        lock (SyncRoot)
        {
            _current = snapshot;
        }

        ProgressChanged?.Invoke(snapshot);
    }

    public static void Reset()
    {
        lock (SyncRoot)
        {
            _current = BackupProgressSnapshot.Idle;
        }

        ProgressChanged?.Invoke(BackupProgressSnapshot.Idle);
    }
}
