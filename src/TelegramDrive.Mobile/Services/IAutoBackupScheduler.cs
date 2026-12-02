using TelegramDrive.Mobile.Models;

namespace TelegramDrive.Mobile.Services;

/// <summary>
/// Platform-agnostic contract for scheduling and managing background media backups.
/// </summary>
public interface IAutoBackupScheduler
{
    void SchedulePeriodicBackup(BackupSettings settings);

    void TriggerImmediateBackup(BackupSettings settings);

    void CancelScheduledBackup();
}
