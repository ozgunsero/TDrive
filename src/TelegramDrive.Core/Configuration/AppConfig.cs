namespace TelegramDrive.Core.Configuration;

/// <summary>
/// Persisted application configuration stored in %AppData%\TelegramDrive\config.json.
/// </summary>
public sealed class AppConfig
{
    public int ApiId { get; set; }

    public string? ApiHash { get; set; }

    public string? ApiHashProtected { get; set; }

    public string DriveLetter { get; set; } = "T";

    public long CacheMaxBytes { get; set; } = 10L * 1024 * 1024 * 1024;

    public bool StartWithWindows { get; set; }

    public string Theme { get; set; } = "Dark";

    public string DeviceName { get; set; } = Environment.MachineName;
}
