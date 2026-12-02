using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Domain.Enums;

namespace TelegramDrive.Core.Abstractions;

/// <summary>
/// High-level facade for Desktop and Mobile clients to interact with the encrypted TelegramDrive filesystem.
/// </summary>
public interface IDriveService
{
    bool IsUnlocked { get; }

    Task InitializeVaultAsync(string passphrase, CancellationToken ct = default);

    Task<DriveNode> CreateFolderAsync(Guid? parentId, string name, CancellationToken ct = default);

    Task<DriveNode> UploadFileAsync(
        Guid? parentId,
        string fileName,
        Stream content,
        long length,
        Stream? thumbnailSource = null,
        TransferPriority priority = TransferPriority.Normal,
        Action<long, long>? progress = null,
        CancellationToken ct = default);

    Task DownloadFileAsync(
        Guid nodeId,
        Stream destination,
        TransferPriority priority = TransferPriority.Interactive,
        Action<long, long>? progress = null,
        CancellationToken ct = default);

    Task<int> ReadRangeAsync(
        Guid nodeId,
        long offset,
        Memory<byte> buffer,
        TransferPriority priority = TransferPriority.Streaming,
        CancellationToken ct = default);

    Task<DriveNode> RenameAsync(Guid nodeId, string newName, CancellationToken ct = default);

    Task<DriveNode> MoveAsync(Guid nodeId, Guid? newParentId, CancellationToken ct = default);

    Task DeleteAsync(Guid nodeId, CancellationToken ct = default);

    Task<IReadOnlyList<DriveNode>> ListChildrenAsync(Guid? parentId, CancellationToken ct = default);

    Task<DriveNode?> ResolvePathAsync(string path, CancellationToken ct = default);

    Task<int> SyncNowAsync(CancellationToken ct = default);
}
