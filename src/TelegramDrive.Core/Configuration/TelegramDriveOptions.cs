namespace TelegramDrive.Core.Configuration;

/// <summary>
/// Argon2id key derivation tuning parameters.
/// </summary>
public sealed class Argon2Options
{
    public int MemorySizeKb { get; set; } = 65_536;

    public int Iterations { get; set; } = 3;

    public int DegreeOfParallelism { get; set; } = 4;
}

/// <summary>
/// Core configuration options for TelegramDrive.
/// </summary>
public sealed class TelegramDriveOptions
{
    public int ApiId { get; set; }

    public string ApiHash { get; set; } = string.Empty;

    public string DeviceName { get; set; } = Environment.MachineName;

    public string DataDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "TelegramDrive");

    public string? DatabasePath { get; set; }

    public int ChunkSizeBytes { get; set; } = 32 * 1024 * 1024;

    public int SnapshotDeltaInterval { get; set; } = 500;

    public int MaxConcurrentUploads { get; set; } = 2;

    public int MaxConcurrentDownloads { get; set; } = 2;

    public int MaxConcurrentTransfers { get; set; } = 2;

    public int FloodRetryThresholdSeconds { get; set; } = 60;

    public int MinMetadataIntervalMs { get; set; } = 350;

    public int MetadataJitterMaxMs { get; set; } = 150;

    public int FloodWaitSafetyBufferSeconds { get; set; } = 2;

    public int MaxFloodWaitRetries { get; set; } = 5;

    public int DeltaBatchWindowMs { get; set; } = 1500;

    public int DeltaBatchMaxItems { get; set; } = 20;

    public Argon2Options Argon2 { get; set; } = new();

    public int ThumbnailMaxDimension { get; set; } = 320;

    public int ThumbnailTargetMaxBytes { get; set; } = 20 * 1024;

    public string ResolveDatabasePath() =>
        !string.IsNullOrWhiteSpace(DatabasePath)
            ? DatabasePath
            : Path.Combine(DataDirectory, "telegramdrive.db");

    public string ResolveSessionPath() =>
        Path.Combine(DataDirectory, "wtelegram.session");
}
