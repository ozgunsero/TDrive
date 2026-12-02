namespace TelegramDrive.Core.Domain.ValueObjects;

/// <summary>
/// Metadata describing the latest GitHub Release and whether an update is available.
/// </summary>
public sealed record AppUpdateInfo(
    string CurrentVersion,
    string LatestVersion,
    bool IsUpdateAvailable,
    string ReleaseName,
    string ReleaseNotes,
    string ReleaseUrl,
    string? AssetName,
    string? AssetDownloadUrl,
    long AssetSizeBytes);
