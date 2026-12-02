using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TelegramDrive.Core.Configuration;

namespace TelegramDrive.Desktop.Services;

/// <summary>
/// Loads and persists %AppData%\TelegramDrive\config.json with Windows DPAPI protection for ApiHash.
/// </summary>
public sealed class WindowsConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public string ConfigFilePath { get; }

    public WindowsConfigStore(string? configFilePath = null)
    {
        ConfigFilePath = configFilePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "TelegramDrive",
            "config.json");
    }

    public AppConfig Load()
    {
        if (!File.Exists(ConfigFilePath))
        {
            return new AppConfig();
        }

        string json = File.ReadAllText(ConfigFilePath, Encoding.UTF8);
        AppConfig config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();

        if (string.IsNullOrWhiteSpace(config.ApiHash) && !string.IsNullOrWhiteSpace(config.ApiHashProtected))
        {
            config.ApiHash = UnprotectString(config.ApiHashProtected);
        }

        return config;
    }

    public void Save(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        string? directory = Path.GetDirectoryName(ConfigFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string? protectedHash = !string.IsNullOrWhiteSpace(config.ApiHash)
            ? ProtectString(config.ApiHash)
            : config.ApiHashProtected;

        var persisted = new AppConfig
        {
            ApiId = config.ApiId,
            ApiHash = null,
            ApiHashProtected = protectedHash,
            DriveLetter = config.DriveLetter,
            CacheMaxBytes = config.CacheMaxBytes,
            StartWithWindows = config.StartWithWindows,
            Theme = config.Theme,
            DeviceName = config.DeviceName
        };

        string json = JsonSerializer.Serialize(persisted, JsonOptions);
        File.WriteAllText(ConfigFilePath, json, Encoding.UTF8);
    }

    public static string ProtectString(string plaintext)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(plaintext);
        byte[] encrypted = ProtectedData.Protect(bytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(encrypted);
    }

    public static string? UnprotectString(string protectedBase64)
    {
        try
        {
            byte[] encrypted = Convert.FromBase64String(protectedBase64);
            byte[] plain = ProtectedData.Unprotect(encrypted, optionalEntropy: null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
