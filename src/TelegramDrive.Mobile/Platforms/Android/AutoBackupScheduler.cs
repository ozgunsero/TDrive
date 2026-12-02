using AndroidX.Work;
using TelegramDrive.Mobile.Models;
using TelegramDrive.Mobile.Services;
using Application = Android.App.Application;

namespace TelegramDrive.Mobile.Platforms.Android;

/// <summary>
/// Schedules and controls periodic and on-demand AutoBackupWorker tasks via AndroidX WorkManager.
/// </summary>
public sealed class AutoBackupScheduler : IAutoBackupScheduler
{
    public const string UniquePeriodicWorkName = "TelegramDrive_AutoBackup_Periodic";
    public const string UniqueImmediateWorkName = "TelegramDrive_AutoBackup_Now";

    public void SchedulePeriodicBackup(BackupSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        Constraints constraints = new Constraints.Builder()
            .SetRequiredNetworkType(settings.RequireWifi ? NetworkType.Unmetered! : NetworkType.Connected!)
            .SetRequiresCharging(settings.RequireCharging)
            .SetRequiresBatteryNotLow(settings.RequireBatteryAbove20)
            .Build();

        TimeSpan repeatInterval = TimeSpan.FromHours(Math.Max(1, settings.IntervalHours));
        PeriodicWorkRequest request = (PeriodicWorkRequest)PeriodicWorkRequest.Builder
            .From<AutoBackupWorker>(repeatInterval)
            .SetConstraints(constraints)
            .Build();

        WorkManager.GetInstance(Application.Context).EnqueueUniquePeriodicWork(
            UniquePeriodicWorkName,
            ExistingPeriodicWorkPolicy.Update!,
            request);
    }

    public void TriggerImmediateBackup(BackupSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        Constraints constraints = new Constraints.Builder()
            .SetRequiredNetworkType(NetworkType.Connected!)
            .Build();

        OneTimeWorkRequest request = (OneTimeWorkRequest)OneTimeWorkRequest.Builder
            .From<AutoBackupWorker>()
            .SetConstraints(constraints)
            .Build();

        WorkManager.GetInstance(Application.Context).EnqueueUniqueWork(
            UniqueImmediateWorkName,
            ExistingWorkPolicy.Keep!,
            request);
    }

    public void CancelScheduledBackup()
    {
        WorkManager.GetInstance(Application.Context).CancelUniqueWork(UniquePeriodicWorkName);
    }
}
