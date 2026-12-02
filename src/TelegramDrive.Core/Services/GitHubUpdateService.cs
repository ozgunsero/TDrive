using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Domain.ValueObjects;

namespace TelegramDrive.Core.Services;

/// <summary>
/// Queries GitHub Releases API to detect newer versions and download installer/APK assets.
/// </summary>
public sealed class GitHubUpdateService : IAppUpdateService, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    public string RepositoryOwner { get; }
    public string RepositoryName { get; }

    public GitHubUpdateService(
        HttpClient? httpClient = null,
        string owner = "ozgunsero",
        string repo = "TDrive")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repo);

        RepositoryOwner = owner.Trim();
        RepositoryName = repo.Trim();

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = new HttpClient
            {
                Timeout = TimeSpan.FromMinutes(10)
            };
            _ownsHttpClient = true;
        }
    }

    public async Task<AppUpdateInfo> CheckForUpdatesAsync(
        string currentVersion,
        string preferredAssetSuffix,
        CancellationToken ct = default)
    {
        string normalizedCurrent = NormalizeVersionText(currentVersion);
        string releasesUrl = $"https://github.com/{RepositoryOwner}/{RepositoryName}/releases";
        string apiUrl = $"https://api.github.com/repos/{RepositoryOwner}/{RepositoryName}/releases/latest";

        using var request = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        request.Headers.UserAgent.ParseAdd("TelegramDrive-Updater/1.0");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new AppUpdateInfo(
                CurrentVersion: normalizedCurrent,
                LatestVersion: normalizedCurrent,
                IsUpdateAvailable: false,
                ReleaseName: "Sürüm Yok",
                ReleaseNotes: "GitHub üzerinde henüz yayınlanmış bir sürüm bulunamadı.",
                ReleaseUrl: releasesUrl,
                AssetName: null,
                AssetDownloadUrl: null,
                AssetSizeBytes: 0);
        }

        response.EnsureSuccessStatusCode();

        await using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using JsonDocument doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        JsonElement root = doc.RootElement;

        string tagName = GetString(root, "tag_name") ?? normalizedCurrent;
        string latestVersion = NormalizeVersionText(tagName);
        string releaseName = GetString(root, "name") ?? $"v{latestVersion}";
        string releaseNotes = GetString(root, "body") ?? string.Empty;
        string releaseHtmlUrl = GetString(root, "html_url") ?? releasesUrl;

        (string? assetName, string? assetUrl, long assetSize) = SelectBestAsset(root, preferredAssetSuffix);
        bool isNewer = CompareVersions(latestVersion, normalizedCurrent) > 0;

        return new AppUpdateInfo(
            CurrentVersion: normalizedCurrent,
            LatestVersion: latestVersion,
            IsUpdateAvailable: isNewer,
            ReleaseName: releaseName,
            ReleaseNotes: releaseNotes,
            ReleaseUrl: releaseHtmlUrl,
            AssetName: assetName,
            AssetDownloadUrl: assetUrl,
            AssetSizeBytes: assetSize);
    }

    public async Task<string> DownloadAssetAsync(
        string downloadUrl,
        string destinationPath,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        string? parentDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
        request.Headers.UserAgent.ParseAdd("TelegramDrive-Updater/1.0");

        using HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        long? contentLength = response.Content.Headers.ContentLength;
        await using Stream source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var destination = new FileStream(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true);

        byte[] buffer = new byte[81920];
        long totalRead = 0;
        int bytesRead;

        while ((bytesRead = await source.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
            totalRead += bytesRead;

            if (contentLength is > 0)
            {
                progress?.Report(Math.Clamp((double)totalRead / contentLength.Value, 0.0, 1.0));
            }
        }

        progress?.Report(1.0);
        return destinationPath;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    internal static int CompareVersions(string left, string right)
    {
        Version vLeft = ParseComparableVersion(left);
        Version vRight = ParseComparableVersion(right);
        return vLeft.CompareTo(vRight);
    }

    private static string NormalizeVersionText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "1.0.0";
        }

        string trimmed = raw.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
        {
            trimmed = trimmed[1..];
        }

        int dashIdx = trimmed.IndexOf('-');
        if (dashIdx > 0)
        {
            trimmed = trimmed[..dashIdx];
        }

        return string.IsNullOrWhiteSpace(trimmed) ? "1.0.0" : trimmed;
    }

    private static Version ParseComparableVersion(string raw)
    {
        string cleaned = NormalizeVersionText(raw);
        if (!Version.TryParse(cleaned, out Version? parsed))
        {
            return new Version(0, 0, 0, 0);
        }

        return new Version(
            Math.Max(0, parsed.Major),
            Math.Max(0, parsed.Minor),
            Math.Max(0, parsed.Build),
            Math.Max(0, parsed.Revision));
    }

    private static (string? Name, string? DownloadUrl, long Size) SelectBestAsset(
        JsonElement root,
        string preferredAssetSuffix)
    {
        if (!root.TryGetProperty("assets", out JsonElement assets) || assets.ValueKind != JsonValueKind.Array)
        {
            return (null, null, 0);
        }

        string? fallbackExtension = Path.GetExtension(preferredAssetSuffix);
        (string? Name, string? DownloadUrl, long Size)? fallbackMatch = null;

        foreach (JsonElement asset in assets.EnumerateArray())
        {
            string? name = GetString(asset, "name");
            string? url = GetString(asset, "browser_download_url");
            long size = asset.TryGetProperty("size", out JsonElement sizeEl) && sizeEl.TryGetInt64(out long s) ? s : 0;

            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(preferredAssetSuffix) &&
                name.EndsWith(preferredAssetSuffix, StringComparison.OrdinalIgnoreCase))
            {
                return (name, url, size);
            }

            if (fallbackMatch is null &&
                !string.IsNullOrWhiteSpace(fallbackExtension) &&
                name.EndsWith(fallbackExtension, StringComparison.OrdinalIgnoreCase))
            {
                fallbackMatch = (name, url, size);
            }
        }

        return fallbackMatch ?? (null, null, 0);
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }
}
