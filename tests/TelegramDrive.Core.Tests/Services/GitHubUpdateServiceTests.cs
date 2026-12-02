using System.Net;
using System.Text;
using TelegramDrive.Core.Domain.ValueObjects;
using TelegramDrive.Core.Services;
using Xunit;

namespace TelegramDrive.Core.Tests.Services;

public sealed class GitHubUpdateServiceTests
{
    private const string SampleReleaseJson = """
        {
          "tag_name": "v1.2.0",
          "name": "TelegramDrive v1.2.0",
          "body": "Hata duzeltmeleri ve hiz iyilestirmeleri.",
          "html_url": "https://github.com/ozgunsero/TDrive/releases/tag/v1.2.0",
          "assets": [
            {
              "name": "TelegramDrive_Setup_x64.exe",
              "browser_download_url": "https://github.com/ozgunsero/TDrive/releases/download/v1.2.0/TelegramDrive_Setup_x64.exe",
              "size": 55952390
            },
            {
              "name": "com.telegramdrive.mobile-Signed.apk",
              "browser_download_url": "https://github.com/ozgunsero/TDrive/releases/download/v1.2.0/com.telegramdrive.mobile-Signed.apk",
              "size": 48396929
            }
          ]
        }
        """;

    [Fact]
    public async Task CheckForUpdatesAsync_DetectsNewerVersion_AndMatchesPreferredAsset()
    {
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(SampleReleaseJson, Encoding.UTF8, "application/json")
        });
        using var httpClient = new HttpClient(handler);
        using var service = new GitHubUpdateService(httpClient, "ozgunsero", "TDrive");

        AppUpdateInfo apkInfo = await service.CheckForUpdatesAsync("1.0.0", ".apk");
        Assert.True(apkInfo.IsUpdateAvailable);
        Assert.Equal("1.2.0", apkInfo.LatestVersion);
        Assert.Equal("com.telegramdrive.mobile-Signed.apk", apkInfo.AssetName);
        Assert.Equal(48396929, apkInfo.AssetSizeBytes);
        Assert.EndsWith(".apk", apkInfo.AssetDownloadUrl, StringComparison.OrdinalIgnoreCase);

        AppUpdateInfo setupInfo = await service.CheckForUpdatesAsync("1.0.0", "Setup_x64.exe");
        Assert.True(setupInfo.IsUpdateAvailable);
        Assert.Equal("1.2.0", setupInfo.LatestVersion);
        Assert.Equal("TelegramDrive_Setup_x64.exe", setupInfo.AssetName);
        Assert.Equal(55952390, setupInfo.AssetSizeBytes);
        Assert.EndsWith("Setup_x64.exe", setupInfo.AssetDownloadUrl, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_WhenUpToDate_ReturnsIsUpdateAvailableFalse()
    {
        const string json = """
            {
              "tag_name": "v1.0.0",
              "name": "v1.0.0",
              "body": "Initial release",
              "html_url": "https://github.com/ozgunsero/TDrive/releases/tag/v1.0.0",
              "assets": []
            }
            """;

        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
        using var httpClient = new HttpClient(handler);
        using var service = new GitHubUpdateService(httpClient, "ozgunsero", "TDrive");

        AppUpdateInfo info = await service.CheckForUpdatesAsync("1.0.0", ".apk");
        Assert.False(info.IsUpdateAvailable);
        Assert.Equal("1.0.0", info.LatestVersion);
        Assert.Equal("1.0.0", info.CurrentVersion);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_WhenNoRelease404_ReturnsGracefullyWithoutThrowing()
    {
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var httpClient = new HttpClient(handler);
        using var service = new GitHubUpdateService(httpClient, "ozgunsero", "TDrive");

        AppUpdateInfo info = await service.CheckForUpdatesAsync("1.0.0", "Setup_x64.exe");
        Assert.False(info.IsUpdateAvailable);
        Assert.Equal("Sürüm Yok", info.ReleaseName);
        Assert.Null(info.AssetDownloadUrl);
        Assert.Equal("https://github.com/ozgunsero/TDrive/releases", info.ReleaseUrl);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
