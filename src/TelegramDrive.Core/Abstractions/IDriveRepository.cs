using TelegramDrive.Core.Domain.Entities;

namespace TelegramDrive.Core.Abstractions;

/// <summary>
/// Persistence abstraction over the local SQLite index (Nodes, FileChunks, SyncState).
/// </summary>
public interface IDriveRepository : IAsyncDisposable
{
    Task InitializeAsync(CancellationToken ct = default);

    Task<DriveNode?> GetNodeByIdAsync(Guid id, bool includeDeleted = false, CancellationToken ct = default);

    Task<DriveNode?> GetChildByNameAsync(Guid? parentId, string name, bool includeDeleted = false, CancellationToken ct = default);

    Task<IReadOnlyList<DriveNode>> ListChildrenAsync(Guid? parentId, bool includeDeleted = false, CancellationToken ct = default);

    Task<DriveNode?> FindByContentHashAsync(string contentHash, CancellationToken ct = default);

    Task<DriveNode?> ResolvePathAsync(string normalizedPath, CancellationToken ct = default);

    Task UpsertNodeAsync(DriveNode node, IReadOnlyList<FileChunk>? chunks = null, CancellationToken ct = default);

    Task MarkDeletedAsync(Guid nodeId, long modifiedAt, long msgId, string? deviceName, CancellationToken ct = default);

    Task<IReadOnlyList<FileChunk>> GetChunksAsync(Guid nodeId, CancellationToken ct = default);

    Task ReplaceChunksAsync(Guid nodeId, IReadOnlyList<FileChunk> chunks, CancellationToken ct = default);

    Task<string?> GetSyncStateAsync(string key, CancellationToken ct = default);

    Task SetSyncStateAsync(string key, string value, CancellationToken ct = default);

    Task<byte[]> ExportDatabaseSnapshotBytesAsync(CancellationToken ct = default);

    Task ImportDatabaseSnapshotBytesAsync(byte[] sqliteBytes, CancellationToken ct = default);
}
