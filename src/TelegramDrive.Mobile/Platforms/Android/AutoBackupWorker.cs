using Android.Content;
using Android.Net;
using Android.OS;
using AndroidX.Work;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Domain.Enums;
using TelegramDrive.Mobile.Models;
using TelegramDrive.Mobile.Services;

namespace TelegramDrive.Mobile.Platforms.Android;

/// <summary>
/// WorkManager background worker that enforces battery/Wi-Fi/charging rules, deduplicates via SHA-256,
/// uploads new media with Background priority, and mirrors live progress + FLOOD_WAIT countdowns.
/// </summary>
public sealed class AutoBackupWorker : Worker
{
    public AutoBackupWorker(Context context, WorkerParameters workerParams)
        : base(context, workerParams)
    {
    }

    public override Result DoWork()
    {
        IServiceProvider services = MobileServiceLocator.GetServices();
        var logger = services.GetRequiredService<ILogger<AutoBackupWorker>>();

        try
        {
            return RunBackupAsync(services, logger).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled failure in AutoBackupWorker.");
            return Result.InvokeRetry();
        }
    }

    private async Task<Result> RunBackupAsync(IServiceProvider services, ILogger logger)
    {
        var settingsStore = services.GetRequiredService<IBackupSettingsStore>();
        var repository = services.GetRequiredService<IDriveRepository>();
        var driveService = services.GetRequiredService<IDriveService>();
        var crypto = services.GetRequiredService<ICryptoService>();
        var vaultSession = services.GetRequiredService<IMobileVaultSession>();
        var rateLimiter = services.GetRequiredService<ITelegramRateLimiter>();

        BackupSettings settings = await settingsStore.LoadAsync().ConfigureAwait(false);

        string? constraintViolation = CheckRuntimeConstraints(ApplicationContext, settings);
        if (constraintViolation is not null)
        {
            settings.LastStatusMessage = constraintViolation;
            await settingsStore.SaveAsync(settings).ConfigureAwait(false);
            return Result.InvokeRetry();
        }

        await repository.InitializeAsync().ConfigureAwait(false);

        if (!await vaultSession.TryAutoUnlockAsync().ConfigureAwait(false))
        {
            settings.LastStatusMessage = "Kasa kilitli olduğu için yedekleme atlandı.";
            await settingsStore.SaveAsync(settings).ConfigureAwait(false);
            return Result.InvokeSuccess();
        }

        string? externalRoot = global::Android.OS.Environment.ExternalStorageDirectory?.AbsolutePath;
        if (string.IsNullOrWhiteSpace(externalRoot) || !Directory.Exists(externalRoot))
        {
            settings.LastStatusMessage = "Cihaz depolama dizinine erişilemedi.";
            await settingsStore.SaveAsync(settings).ConfigureAwait(false);
            return Result.InvokeFailure();
        }

        object progressLock = new();
        int currentIndex = 0;
        int totalFiles = 0;
        string activeFileName = "Bulut dizini senkronize ediliyor...";

        void OnRateLimitChanged(bool isPaused, int waitSeconds)
        {
            int idx;
            int total;
            string file;
            lock (progressLock)
            {
                idx = currentIndex;
                total = totalFiles;
                file = activeFileName;
            }

            BackupForegroundService.StartOrUpdate(
                ApplicationContext,
                idx,
                total,
                file,
                isPaused,
                waitSeconds);
        }

        rateLimiter.OnRateLimitStatusChanged += OnRateLimitChanged;
        BackupForegroundService.StartOrUpdate(
            ApplicationContext,
            0,
            0,
            activeFileName,
            rateLimiter.IsPaused,
            rateLimiter.RemainingWaitSeconds);

        try
        {
            await driveService.SyncNowAsync().ConfigureAwait(false);

            DriveNode backupRoot = await EnsureFolderAsync(
                repository,
                driveService,
                parentId: null,
                string.IsNullOrWhiteSpace(settings.TargetRootFolder) ? "MobileBackup" : settings.TargetRootFolder)
                .ConfigureAwait(false);

            DriveNode deviceFolder = await EnsureFolderAsync(
                repository,
                driveService,
                backupRoot.Id,
                DeviceInfo.Current.Name)
                .ConfigureAwait(false);

            var candidates = new List<(DriveNode TargetFolder, string FilePath, string FileName)>();

            foreach (string relativeFolder in settings.SelectedFolders)
            {
                if (string.IsNullOrWhiteSpace(relativeFolder))
                {
                    continue;
                }

                string localFolder = Path.Combine(
                    externalRoot,
                    relativeFolder.Trim().Replace('/', Path.DirectorySeparatorChar));

                if (!Directory.Exists(localFolder))
                {
                    continue;
                }

                string remoteFolderName = Path.GetFileName(localFolder.TrimEnd(Path.DirectorySeparatorChar));
                if (string.IsNullOrWhiteSpace(remoteFolderName))
                {
                    continue;
                }

                DriveNode targetFolder = await EnsureFolderAsync(
                    repository,
                    driveService,
                    deviceFolder.Id,
                    remoteFolderName)
                    .ConfigureAwait(false);

                try
                {
                    foreach (string filePath in Directory.EnumerateFiles(localFolder, "*", SearchOption.TopDirectoryOnly))
                    {
                        string fileName = Path.GetFileName(filePath);
                        if (string.IsNullOrWhiteSpace(fileName) || fileName.StartsWith('.'))
                        {
                            continue;
                        }

                        candidates.Add((targetFolder, filePath, fileName));
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    logger.LogWarning(ex, "Could not enumerate backup folder {LocalFolder}.", localFolder);
                }
            }

            lock (progressLock)
            {
                totalFiles = candidates.Count;
                activeFileName = candidates.Count > 0 ? "Yedekleme başlıyor..." : "Yeni dosya bulunamadı";
            }

            int uploaded = 0;
            int skipped = 0;

            foreach ((DriveNode targetFolder, string filePath, string fileName) in candidates)
            {
                if (IsStopped)
                {
                    settings.LastStatusMessage = $"Yedekleme durduruldu ({uploaded} yüklendi, {skipped} atlandı).";
                    await settingsStore.SaveAsync(settings).ConfigureAwait(false);
                    return Result.InvokeRetry();
                }

                int idx;
                lock (progressLock)
                {
                    currentIndex++;
                    idx = currentIndex;
                    activeFileName = fileName;
                }

                BackupForegroundService.StartOrUpdate(
                    ApplicationContext,
                    idx,
                    candidates.Count,
                    fileName,
                    rateLimiter.IsPaused,
                    rateLimiter.RemainingWaitSeconds);

                try
                {
                    await using FileStream fs = File.OpenRead(filePath);
                    string hash = await crypto.ComputeSha256HexAsync(fs).ConfigureAwait(false);

                    DriveNode? existingByHash = await repository
                        .FindByContentHashAsync(hash)
                        .ConfigureAwait(false);

                    if (existingByHash is not null)
                    {
                        skipped++;
                        continue;
                    }

                    fs.Position = 0;
                    await using FileStream? thumbStream = MediaFileClassifier.IsImage(fileName)
                        ? File.OpenRead(filePath)
                        : null;

                    await driveService.UploadFileAsync(
                        targetFolder.Id,
                        fileName,
                        fs,
                        fs.Length,
                        thumbStream,
                        TransferPriority.Background).ConfigureAwait(false);

                    uploaded++;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to back up file {FilePath}.", filePath);
                }
            }

            settings.LastBackupUtc = DateTimeOffset.UtcNow;
            settings.LastUploadedCount = uploaded;
            settings.LastSkippedCount = skipped;
            settings.LastStatusMessage = $"Yedekleme tamamlandı: {uploaded} yeni dosya, {skipped} atlandı.";
            await settingsStore.SaveAsync(settings).ConfigureAwait(false);

            return Result.InvokeSuccess();
        }
        finally
        {
            rateLimiter.OnRateLimitStatusChanged -= OnRateLimitChanged;
            BackupForegroundService.Stop(ApplicationContext);
        }
    }

    private static string? CheckRuntimeConstraints(Context context, BackupSettings settings)
    {
        var batteryManager = context.GetSystemService(Context.BatteryService) as BatteryManager;

        if (settings.RequireBatteryAbove20)
        {
            int capacity = batteryManager?.GetIntProperty((int)BatteryProperty.Capacity) ?? -1;
            if (capacity < 0)
            {
                capacity = ReadBatteryPercentFromIntent(context);
            }

            if (capacity >= 0 && capacity < 20)
            {
                return $"Pil seviyesi %{capacity} (%20 altı olduğu için yedekleme ertelendi).";
            }
        }

        if (settings.RequireCharging)
        {
            bool isCharging = batteryManager?.IsCharging ?? IsChargingFromIntent(context);
            if (!isCharging)
            {
                return "Cihaz şarjda olmadığı için yedekleme ertelendi.";
            }
        }

        if (settings.RequireWifi)
        {
            var connectivityManager = context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
            global::Android.Net.Network? activeNetwork = connectivityManager?.ActiveNetwork;
            NetworkCapabilities? capabilities = activeNetwork is not null
                ? connectivityManager?.GetNetworkCapabilities(activeNetwork)
                : null;

            bool isWifi = capabilities is not null && capabilities.HasTransport(TransportType.Wifi);
            if (!isWifi)
            {
                return "Wi-Fi bağlantısı olmadığı için yedekleme ertelendi.";
            }
        }

        return null;
    }

    private static int ReadBatteryPercentFromIntent(Context context)
    {
        using var filter = new IntentFilter(Intent.ActionBatteryChanged);
        using Intent? batteryStatus = context.RegisterReceiver(null, filter);
        if (batteryStatus is null)
        {
            return -1;
        }

        int level = batteryStatus.GetIntExtra(BatteryManager.ExtraLevel, -1);
        int scale = batteryStatus.GetIntExtra(BatteryManager.ExtraScale, -1);
        if (level < 0 || scale <= 0)
        {
            return -1;
        }

        return (int)Math.Round(level * 100.0 / scale);
    }

    private static bool IsChargingFromIntent(Context context)
    {
        using var filter = new IntentFilter(Intent.ActionBatteryChanged);
        using Intent? batteryStatus = context.RegisterReceiver(null, filter);
        if (batteryStatus is null)
        {
            return false;
        }

        int status = batteryStatus.GetIntExtra(BatteryManager.ExtraStatus, -1);
        return status == (int)BatteryStatus.Charging || status == (int)BatteryStatus.Full;
    }

    private static async Task<DriveNode> EnsureFolderAsync(
        IDriveRepository repository,
        IDriveService driveService,
        Guid? parentId,
        string name)
    {
        DriveNode? existing = await repository
            .GetChildByNameAsync(parentId, name, includeDeleted: false)
            .ConfigureAwait(false);

        if (existing is not null && existing.IsFolder)
        {
            return existing;
        }

        return await driveService.CreateFolderAsync(parentId, name).ConfigureAwait(false);
    }
}
