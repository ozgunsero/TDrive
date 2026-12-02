using TelegramDrive.Core.Domain.Entities;

namespace TelegramDrive.Mobile.Services;

/// <summary>
/// Manages local encrypted-at-rest-decrypted offline copies of pinned Drive files.
/// </summary>
public interface IOfflinePinService
{
    Task<bool> IsPinnedAsync(Guid nodeId, CancellationToken ct = default);

    Task<string?> TryGetLocalFilePathAsync(Guid nodeId, CancellationToken ct = default);

    Task<string> PinFileAsync(DriveNode node, IProgress<double>? progress = null, CancellationToken ct = default);

    Task UnpinFileAsync(Guid nodeId, CancellationToken ct = default);

    Task<IReadOnlyList<Guid>> GetPinnedNodeIdsAsync(CancellationToken ct = default);
}
