using System.Security.Cryptography;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Domain.Enums;
using TelegramDrive.Core.Domain.ValueObjects;

namespace TelegramDrive.Core.Services;

/// <summary>
/// High-level facade coordinating cryptography, storage, sync, chunks, and thumbnails.
/// </summary>
public sealed class DriveService : IDriveService, IDisposable
{
    private readonly IDriveRepository _repository;
    private readonly ICryptoService _crypto;
    private readonly IChunkTransferService _chunkTransfer;
    private readonly ISyncEngine _syncEngine;
    private readonly IThumbnailService _thumbnailService;
    private readonly TelegramDriveOptions _options;

    private byte[]? _masterKey;
    private TelegramChannelSet? _channels;

    public bool IsUnlocked => _masterKey is not null && _channels is not null;

    public DriveService(
        IDriveRepository repository,
        ICryptoService crypto,
        IChunkTransferService chunkTransfer,
        ISyncEngine syncEngine,
        IThumbnailService thumbnailService,
        TelegramDriveOptions options)
    {
        _repository = repository;
        _crypto = crypto;
        _chunkTransfer = chunkTransfer;
        _syncEngine = syncEngine;
        _thumbnailService = thumbnailService;
        _options = options;
    }

    public async Task InitializeVaultAsync(string passphrase, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(passphrase);

        await _repository.InitializeAsync(ct).ConfigureAwait(false);
        TelegramChannelSet channels = await _syncEngine.EnsureProvisionedAsync(ct).ConfigureAwait(false);

        string? saltB64 = await _repository.GetSyncStateAsync(SyncStateKeys.MasterKeySalt, ct).ConfigureAwait(false);
        string? verifierB64 = await _repository.GetSyncStateAsync(SyncStateKeys.MasterKeyVerifier, ct).ConfigureAwait(false);

        VaultInitMetadata? remoteInit = await _syncEngine.FetchRemoteVaultInitAsync(channels, ct).ConfigureAwait(false);

        byte[] salt;
        byte[] masterKey;

        if (remoteInit is { Salt.Length: > 0, KeyVerifier.Length: > 0 })
        {
            salt = remoteInit.Salt;
            masterKey = _crypto.DeriveMasterKey(passphrase, salt);

            if (!_crypto.VerifyMasterKey(masterKey, remoteInit.KeyVerifier))
            {
                CryptographicOperations.ZeroMemory(masterKey);
                throw new CryptographicException("Invalid master passphrase.");
            }

            string remoteSaltB64 = Convert.ToBase64String(salt);
            if (!string.Equals(saltB64, remoteSaltB64, StringComparison.Ordinal))
            {
                await _repository.SetSyncStateAsync(SyncStateKeys.LastSyncedMessageId, "0", ct).ConfigureAwait(false);
            }

            await _repository.SetSyncStateAsync(SyncStateKeys.MasterKeySalt, remoteSaltB64, ct).ConfigureAwait(false);
            await _repository.SetSyncStateAsync(SyncStateKeys.MasterKeyVerifier, Convert.ToBase64String(remoteInit.KeyVerifier), ct).ConfigureAwait(false);
        }
        else
        {
            byte[] verifier;
            if (!string.IsNullOrEmpty(saltB64) && !string.IsNullOrEmpty(verifierB64))
            {
                salt = Convert.FromBase64String(saltB64);
                masterKey = _crypto.DeriveMasterKey(passphrase, salt);
                verifier = Convert.FromBase64String(verifierB64);

                if (!_crypto.VerifyMasterKey(masterKey, verifier))
                {
                    CryptographicOperations.ZeroMemory(masterKey);
                    throw new CryptographicException("Invalid master passphrase.");
                }
            }
            else
            {
                salt = _crypto.GenerateSalt();
                masterKey = _crypto.DeriveMasterKey(passphrase, salt);
                verifier = _crypto.CreateKeyVerifier(masterKey);

                await _repository.SetSyncStateAsync(SyncStateKeys.MasterKeySalt, Convert.ToBase64String(salt), ct).ConfigureAwait(false);
                await _repository.SetSyncStateAsync(SyncStateKeys.MasterKeyVerifier, Convert.ToBase64String(verifier), ct).ConfigureAwait(false);
            }

            await _syncEngine.PublishVaultInitAsync(
                channels,
                new VaultInitMetadata
                {
                    Version = 1,
                    Salt = salt,
                    KeyVerifier = verifier
                },
                ct).ConfigureAwait(false);
        }

        _masterKey = masterKey;
        _channels = channels;

        await _syncEngine.BootstrapFromSnapshotAsync(channels, masterKey, ct).ConfigureAwait(false);
        await _syncEngine.PullAndApplyDeltasAsync(channels, masterKey, ct).ConfigureAwait(false);
    }

    public async Task<DriveNode> CreateFolderAsync(Guid? parentId, string name, CancellationToken ct = default)
    {
        EnsureUnlocked(out byte[] masterKey, out TelegramChannelSet channels);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        Guid nodeId = Guid.CreateVersion7();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var delta = new DeltaOperation
        {
            Type = DeltaOperationType.AddFolder,
            DeviceName = _options.DeviceName,
            Timestamp = now,
            NodeId = nodeId,
            ParentId = parentId,
            Name = name,
            IsFolder = true,
            Size = 0
        };

        await _syncEngine.PublishDeltaAsync(delta, channels, masterKey, ct).ConfigureAwait(false);
        return await _repository.GetNodeByIdAsync(nodeId, ct: ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Created folder was not persisted.");
    }

    public async Task<DriveNode> UploadFileAsync(
        Guid? parentId,
        string fileName,
        Stream content,
        long length,
        Stream? thumbnailSource = null,
        TransferPriority priority = TransferPriority.Normal,
        Action<long, long>? progress = null,
        CancellationToken ct = default)
    {
        EnsureUnlocked(out byte[] masterKey, out TelegramChannelSet channels);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        ChunkUploadResult upload = await _chunkTransfer
            .UploadFileContentAsync(content, length, channels, masterKey, priority, progress, ct)
            .ConfigureAwait(false);

        long? thumbMsgId = null;
        if (thumbnailSource is not null)
        {
            thumbMsgId = await _thumbnailService
                .UploadThumbnailAsync(thumbnailSource, channels, masterKey, ct)
                .ConfigureAwait(false);
        }

        Guid nodeId = Guid.CreateVersion7();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var delta = new DeltaOperation
        {
            Type = DeltaOperationType.AddFile,
            DeviceName = _options.DeviceName,
            Timestamp = now,
            NodeId = nodeId,
            ParentId = parentId,
            Name = fileName,
            IsFolder = false,
            Size = upload.TotalSize,
            ContentHash = upload.ContentHash,
            ThumbMsgId = thumbMsgId,
            EncryptionKey = upload.WrappedDek,
            Chunks = [.. upload.Chunks]
        };

        await _syncEngine.PublishDeltaAsync(delta, channels, masterKey, ct).ConfigureAwait(false);
        return await _repository.GetNodeByIdAsync(nodeId, ct: ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Uploaded file was not persisted.");
    }

    public async Task DownloadFileAsync(
        Guid nodeId,
        Stream destination,
        TransferPriority priority = TransferPriority.Interactive,
        Action<long, long>? progress = null,
        CancellationToken ct = default)
    {
        EnsureUnlocked(out byte[] masterKey, out TelegramChannelSet channels);
        DriveNode node = await _repository.GetNodeByIdAsync(nodeId, ct: ct).ConfigureAwait(false)
            ?? throw new FileNotFoundException($"Node {nodeId} was not found.");

        await _chunkTransfer
            .DownloadFileContentAsync(node, destination, channels, masterKey, priority, progress, ct)
            .ConfigureAwait(false);
    }

    public async Task<int> ReadRangeAsync(
        Guid nodeId,
        long offset,
        Memory<byte> buffer,
        TransferPriority priority = TransferPriority.Streaming,
        CancellationToken ct = default)
    {
        EnsureUnlocked(out byte[] masterKey, out TelegramChannelSet channels);
        DriveNode node = await _repository.GetNodeByIdAsync(nodeId, ct: ct).ConfigureAwait(false)
            ?? throw new FileNotFoundException($"Node {nodeId} was not found.");

        return await _chunkTransfer
            .ReadFileRangeAsync(node, offset, buffer, channels, masterKey, priority, ct)
            .ConfigureAwait(false);
    }

    public async Task<DriveNode> RenameAsync(Guid nodeId, string newName, CancellationToken ct = default)
    {
        EnsureUnlocked(out byte[] masterKey, out TelegramChannelSet channels);
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);

        DriveNode existing = await _repository.GetNodeByIdAsync(nodeId, ct: ct).ConfigureAwait(false)
            ?? throw new FileNotFoundException($"Node {nodeId} was not found.");

        var delta = new DeltaOperation
        {
            Type = DeltaOperationType.Rename,
            DeviceName = _options.DeviceName,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            NodeId = nodeId,
            ParentId = existing.ParentId,
            Name = newName,
            IsFolder = existing.IsFolder,
            BaseMsgId = existing.LastMsgId
        };

        await _syncEngine.PublishDeltaAsync(delta, channels, masterKey, ct).ConfigureAwait(false);
        return await _repository.GetNodeByIdAsync(nodeId, ct: ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Renamed node was not found.");
    }

    public async Task<DriveNode> MoveAsync(Guid nodeId, Guid? newParentId, CancellationToken ct = default)
    {
        EnsureUnlocked(out byte[] masterKey, out TelegramChannelSet channels);

        DriveNode existing = await _repository.GetNodeByIdAsync(nodeId, ct: ct).ConfigureAwait(false)
            ?? throw new FileNotFoundException($"Node {nodeId} was not found.");

        var delta = new DeltaOperation
        {
            Type = DeltaOperationType.Move,
            DeviceName = _options.DeviceName,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            NodeId = nodeId,
            ParentId = newParentId,
            Name = existing.Name,
            IsFolder = existing.IsFolder,
            BaseMsgId = existing.LastMsgId
        };

        await _syncEngine.PublishDeltaAsync(delta, channels, masterKey, ct).ConfigureAwait(false);
        return await _repository.GetNodeByIdAsync(nodeId, ct: ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Moved node was not found.");
    }

    public async Task DeleteAsync(Guid nodeId, CancellationToken ct = default)
    {
        EnsureUnlocked(out byte[] masterKey, out TelegramChannelSet channels);

        DriveNode existing = await _repository.GetNodeByIdAsync(nodeId, ct: ct).ConfigureAwait(false)
            ?? throw new FileNotFoundException($"Node {nodeId} was not found.");

        var delta = new DeltaOperation
        {
            Type = DeltaOperationType.Delete,
            DeviceName = _options.DeviceName,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            NodeId = nodeId,
            BaseMsgId = existing.LastMsgId
        };

        await _syncEngine.PublishDeltaAsync(delta, channels, masterKey, ct).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<DriveNode>> ListChildrenAsync(Guid? parentId, CancellationToken ct = default) =>
        _repository.ListChildrenAsync(parentId, includeDeleted: false, ct);

    public Task<DriveNode?> ResolvePathAsync(string path, CancellationToken ct = default) =>
        _repository.ResolvePathAsync(path, ct);

    public Task<int> SyncNowAsync(CancellationToken ct = default)
    {
        EnsureUnlocked(out byte[] masterKey, out TelegramChannelSet channels);
        return _syncEngine.PullAndApplyDeltasAsync(channels, masterKey, ct);
    }

    private void EnsureUnlocked(out byte[] masterKey, out TelegramChannelSet channels)
    {
        if (_masterKey is null || _channels is null)
        {
            throw new InvalidOperationException("Vault is locked. Call InitializeVaultAsync first.");
        }

        masterKey = _masterKey;
        channels = _channels;
    }

    public void Dispose()
    {
        if (_masterKey is not null)
        {
            CryptographicOperations.ZeroMemory(_masterKey);
            _masterKey = null;
        }
    }
}
