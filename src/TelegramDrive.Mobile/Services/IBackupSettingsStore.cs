using System.Text.Json;
using TelegramDrive.Mobile.Models;

namespace TelegramDrive.Mobile.Services;

/// <summary>
/// Persists auto-backup configuration and telemetry for both MAUI UI and Android background workers.
/// </summary>
public interface IBackupSettingsStore
{
    Task<BackupSettings> LoadAsync(CancellationToken ct = default);

    Task SaveAsync(BackupSettings settings, CancellationToken ct = default);
}

public sealed class FileBackupSettingsStore : IBackupSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _filePath;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public FileBackupSettingsStore()
    {
        _filePath = Path.Combine(FileSystem.AppDataDirectory, "backup_settings.json");
    }

    public async Task<BackupSettings> LoadAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_filePath))
            {
                return new BackupSettings();
            }

            string json = await File.ReadAllTextAsync(_filePath, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize<BackupSettings>(json, JsonOptions) ?? new BackupSettings();
        }
        catch
        {
            return new BackupSettings();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task SaveAsync(BackupSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tempPath = _filePath + ".tmp";
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            await File.WriteAllTextAsync(tempPath, json, ct).ConfigureAwait(false);
            File.Move(tempPath, _filePath, overwrite: true);
        }
        finally
        {
            _lock.Release();
        }
    }
}
