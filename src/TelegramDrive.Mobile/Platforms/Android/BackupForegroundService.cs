using Android.App;
using Android.Content;
using Android.OS;
using TelegramDrive.Mobile.Models;

namespace TelegramDrive.Mobile.Platforms.Android;

/// <summary>
/// Foreground service maintaining a persistent progress notification during background uploads and FLOOD_WAIT pauses.
/// </summary>
[Service(
    Name = "com.telegramdrive.mobile.BackupForegroundService",
    ForegroundServiceType = global::Android.Content.PM.ForegroundService.TypeDataSync,
    Exported = false)]
public sealed class BackupForegroundService : global::Android.App.Service
{
    public const string ChannelId = "telegramdrive_backup";
    public const string ChannelName = "TelegramDrive Yedekleme";
    public const int NotificationId = 4102;

    private const string ExtraCurrent = "extra_current";
    private const string ExtraTotal = "extra_total";
    private const string ExtraFileName = "extra_file_name";
    private const string ExtraIsRateLimited = "extra_is_rate_limited";
    private const string ExtraWaitSeconds = "extra_wait_seconds";

    private static volatile bool _isForegroundActive;

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnCreate()
    {
        base.OnCreate();
        EnsureNotificationChannel(this);
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        EnsureNotificationChannel(this);

        int current = intent?.GetIntExtra(ExtraCurrent, 0) ?? 0;
        int total = intent?.GetIntExtra(ExtraTotal, 0) ?? 0;
        string fileName = intent?.GetStringExtra(ExtraFileName) ?? string.Empty;
        bool isRateLimited = intent?.GetBooleanExtra(ExtraIsRateLimited, false) ?? false;
        int waitSeconds = intent?.GetIntExtra(ExtraWaitSeconds, 0) ?? 0;

        Notification notification = BuildNotification(this, current, total, fileName, isRateLimited, waitSeconds);

        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            StartForeground(NotificationId, notification, global::Android.Content.PM.ForegroundService.TypeDataSync);
        }
        else
        {
            StartForeground(NotificationId, notification);
        }

        _isForegroundActive = true;
        return StartCommandResult.NotSticky;
    }

    public override void OnDestroy()
    {
        _isForegroundActive = false;

        if (OperatingSystem.IsAndroidVersionAtLeast(24))
        {
            StopForeground(StopForegroundFlags.Remove);
        }
        else
        {
#pragma warning disable CA1422
            StopForeground(true);
#pragma warning restore CA1422
        }

        base.OnDestroy();
    }

    public static void StartOrUpdate(
        Context context,
        int current,
        int total,
        string fileName,
        bool isRateLimited,
        int waitSeconds)
    {
        ArgumentNullException.ThrowIfNull(context);

        BackupProgressNotifier.Update(
            isRunning: true,
            current: current,
            total: total,
            activeFileName: fileName,
            isRateLimited: isRateLimited,
            waitSeconds: waitSeconds);

        EnsureNotificationChannel(context);

        if (_isForegroundActive)
        {
            var manager = context.GetSystemService(Context.NotificationService) as NotificationManager;
            if (manager is not null)
            {
                Notification notification = BuildNotification(context, current, total, fileName, isRateLimited, waitSeconds);
                manager.Notify(NotificationId, notification);
                return;
            }
        }

        var intent = new Intent(context, typeof(BackupForegroundService));
        intent.PutExtra(ExtraCurrent, current);
        intent.PutExtra(ExtraTotal, total);
        intent.PutExtra(ExtraFileName, fileName ?? string.Empty);
        intent.PutExtra(ExtraIsRateLimited, isRateLimited);
        intent.PutExtra(ExtraWaitSeconds, waitSeconds);

        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            context.StartForegroundService(intent);
        }
        else
        {
            context.StartService(intent);
        }
    }

    public static void Stop(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);

        _isForegroundActive = false;
        BackupProgressNotifier.Reset();

        var manager = context.GetSystemService(Context.NotificationService) as NotificationManager;
        manager?.Cancel(NotificationId);

        context.StopService(new Intent(context, typeof(BackupForegroundService)));
    }

    private static void EnsureNotificationChannel(Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            return;
        }

        var manager = context.GetSystemService(Context.NotificationService) as NotificationManager;
        if (manager is null || manager.GetNotificationChannel(ChannelId) is not null)
        {
            return;
        }

        var channel = new NotificationChannel(ChannelId, ChannelName, NotificationImportance.Low)
        {
            Description = "TelegramDrive arka plan medya yedekleme durumu"
        };
        channel.SetShowBadge(false);
        manager.CreateNotificationChannel(channel);
    }

    private static Notification BuildNotification(
        Context context,
        int current,
        int total,
        string fileName,
        bool isRateLimited,
        int waitSeconds)
    {
        string title = isRateLimited
            ? "TelegramDrive Yedekleme (Beklemede)"
            : "TelegramDrive Yedekleme";

        string contentText;
        if (isRateLimited)
        {
            contentText = $"Telegram hız sınırı: {waitSeconds} sn...";
        }
        else if (total > 0)
        {
            contentText = string.IsNullOrWhiteSpace(fileName)
                ? $"{current} / {total} dosya yedekleniyor"
                : $"{current} / {total} • {fileName}";
        }
        else
        {
            contentText = string.IsNullOrWhiteSpace(fileName)
                ? "Dosyalar taranıyor..."
                : fileName;
        }

        int max = Math.Max(0, total);
        int progress = max > 0 ? Math.Clamp(current, 0, max) : 0;
        bool indeterminate = max <= 0 || isRateLimited;

#pragma warning disable CA1416
        var builder = new Notification.Builder(context, ChannelId)
            .SetSmallIcon(global::Android.Resource.Drawable.StatSysUpload)
            .SetContentTitle(title)
            .SetContentText(contentText)
            .SetOngoing(true)
            .SetOnlyAlertOnce(true)
            .SetProgress(max, progress, indeterminate);
#pragma warning restore CA1416

        if (!string.IsNullOrWhiteSpace(fileName) && isRateLimited)
        {
            builder.SetSubText(fileName);
        }

        Intent? launchIntent = context.PackageManager?.GetLaunchIntentForPackage(context.PackageName ?? string.Empty);
        if (launchIntent is not null)
        {
            PendingIntentFlags pendingFlags = PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable;
            PendingIntent? pendingIntent = PendingIntent.GetActivity(context, 0, launchIntent, pendingFlags);
            if (pendingIntent is not null)
            {
                builder.SetContentIntent(pendingIntent);
            }
        }

        return builder.Build();
    }
}
