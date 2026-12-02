using TelegramDrive.Core.Configuration;
using TelegramDrive.Desktop.Services;
using Xunit;

namespace TelegramDrive.Desktop.Tests.Services;

public sealed class WindowsConfigStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"td_cfg_test_{Guid.NewGuid():N}");

    public WindowsConfigStoreTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void SaveAndLoad_ProtectsApiHashWithDpapiOnDiskAndRoundTripsPlaintext()
    {
        const int expectedApiId = 123456;
        const string expectedApiHash = "0123456789abcdef0123456789abcdef";

        string configPath = Path.Combine(_tempDir, "config.json");
        var store = new WindowsConfigStore(configPath);

        var config = new AppConfig
        {
            ApiId = expectedApiId,
            ApiHash = expectedApiHash,
            DriveLetter = "T",
            Theme = "Dark"
        };

        store.Save(config);

        Assert.True(File.Exists(configPath));
        string rawJson = File.ReadAllText(configPath);
        Assert.DoesNotContain(expectedApiHash, rawJson, StringComparison.Ordinal);
        Assert.Contains("\"apiHashProtected\"", rawJson, StringComparison.Ordinal);

        AppConfig loaded = store.Load();
        Assert.Equal(expectedApiId, loaded.ApiId);
        Assert.Equal(expectedApiHash, loaded.ApiHash);
    }
}
