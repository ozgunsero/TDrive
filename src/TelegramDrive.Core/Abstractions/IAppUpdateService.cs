using TelegramDrive.Core.Domain.ValueObjects;

namespace TelegramDrive.Core.Abstractions;

/// <summary>
/// Checks for application updates on GitHub Releases and downloads release assets.
/// </summary>
public interface IAppUpdateService
{
    string RepositoryOwner { get; }

    string RepositoryName { get; }

    Task<AppUpdateInfo> CheckForUpdatesAsync(string currentVersion, string preferredAssetSuffix, CancellationToken ct = default);

    Task<string> DownloadAssetAsync(string downloadUrl, string destinationPath, IProgress<double>? progress = null, CancellationToken ct = default);
}
