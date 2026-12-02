using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Domain.Enums;
using TelegramDrive.Core.Domain.ValueObjects;
using TelegramDrive.Core.Telegram;

namespace TelegramDrive.Core.Services;

/// <summary>
/// Implements Delta Log + Snapshot synchronization with deterministic offline conflict resolution
/// and index message batching/debouncing to prevent FLOOD_WAIT_X bursts.
/// </summary>
public sealed class SyncEngine : ISyncEngine, IAsyncDisposable
{
    private const string VaultInitPrefix = "TDINIT:";
    private const string DeltaTextPrefix = "TD1:";
    private const string DeltaDocCaption = "TD1DOC";
    private const string DeltaBatchTextPrefix = "TD1B:";
    private const string DeltaBatchDocCaption = "TD1BDOC";
    private const string SnapshotCaptionPrefix = "TDSNAP:";
    private const int MaxInlineDeltaChars = 3500;

    private static readonly byte[] DeltaAad = "TDDELTA-V1"u8.ToArray();
    private static readonly byte[] SnapshotAad = "TDSNAP-V1"u8.ToArray();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ITelegramTransport _transport;
    private readonly IDriveRepository _repository;
    private readonly ICryptoService _crypto;
    private readonly TelegramChannelProvisioner _provisioner;
    private readonly TelegramDriveOptions _options;
    private readonly ILogger<SyncEngine> _logger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    // Delta batching / debounce state.
    private readonly Lock _batchLock = new();
    private readonly List<PendingDelta> _pendingDeltas = [];
    private CancellationTokenSource? _debounceCts;
    private Task _activeFlushTask = Task.CompletedTask;

    public SyncEngine(
        ITelegramTransport transport,
        IDriveRepository repository,
        ICryptoService crypto,
        TelegramChannelProvisioner provisioner,
        TelegramDriveOptions options,
        ILogger<SyncEngine> logger)
    {
        _transport = transport;
        _repository = repository;
        _crypto = crypto;
        _provisioner = provisioner;
        _options = options;
        _logger = logger;
    }

    public Task<TelegramChannelSet> EnsureProvisionedAsync(CancellationToken ct = default) =>
        _provisioner.EnsureProvisionedAsync(ct);

    public async Task<VaultInitMetadata?> FetchRemoteVaultInitAsync(TelegramChannelSet channels, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channels);

        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using (TelegramPriorityScope.Use(TelegramRequestPriority.High))
            {
                var indexChannel = new TelegramChannelRef(channels.IndexChannelId, channels.IndexAccessHash, TelegramChannelSet.IndexChannelTitle);
                long minMessageId = 0;

                for (int page = 0; page < 5; page++)
                {
                    ct.ThrowIfCancellationRequested();
                    IReadOnlyList<TelegramMessageEnvelope> messages = await _transport
                        .GetMessagesAfterAsync(indexChannel, minMessageId, limit: 100, ct)
                        .ConfigureAwait(false);

                    if (messages.Count == 0)
                    {
                        break;
                    }

                    foreach (TelegramMessageEnvelope msg in messages.OrderBy(m => m.MessageId))
                    {
                        if (!msg.HasDocument &&
                            !string.IsNullOrEmpty(msg.Text) &&
                            msg.Text.StartsWith(VaultInitPrefix, StringComparison.Ordinal))
                        {
                            try
                            {
                                byte[] bytes = Convert.FromBase64String(msg.Text[VaultInitPrefix.Length..]);
                                VaultInitMetadata? metadata = JsonSerializer.Deserialize<VaultInitMetadata>(bytes, JsonOptions);
                                if (metadata is { Salt.Length: > 0, KeyVerifier.Length: > 0 })
                                {
                                    return metadata;
                                }
                            }
                            catch (Exception ex) when (ex is FormatException or JsonException)
                            {
                                _logger.LogWarning(ex, "Skipping malformed vault init message {MsgId}.", msg.MessageId);
                            }
                        }

                        if (msg.MessageId > minMessageId)
                        {
                            minMessageId = msg.MessageId;
                        }
                    }
                }

                return null;
            }
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task<long> PublishVaultInitAsync(TelegramChannelSet channels, VaultInitMetadata metadata, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(metadata);

        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using (TelegramPriorityScope.Use(TelegramRequestPriority.High))
            {
                var indexChannel = new TelegramChannelRef(channels.IndexChannelId, channels.IndexAccessHash, TelegramChannelSet.IndexChannelTitle);
                byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(metadata, JsonOptions);
                string payload = VaultInitPrefix + Convert.ToBase64String(jsonBytes);
                return await _transport.SendTextMessageAsync(indexChannel, payload, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task<bool> BootstrapFromSnapshotAsync(TelegramChannelSet channels, byte[] masterKey, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(masterKey);

        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using (TelegramPriorityScope.Use(TelegramRequestPriority.High))
            {
                var indexChannel = new TelegramChannelRef(channels.IndexChannelId, channels.IndexAccessHash, TelegramChannelSet.IndexChannelTitle);
                TelegramMessageEnvelope? pinned = await _transport.GetPinnedMessageAsync(indexChannel, ct).ConfigureAwait(false);

                if (pinned is null || !pinned.HasDocument || string.IsNullOrEmpty(pinned.Text) ||
                    !pinned.Text.StartsWith(SnapshotCaptionPrefix, StringComparison.Ordinal))
                {
                    return false;
                }

                byte[] encryptedBlob = await _transport.DownloadDocumentBytesAsync(indexChannel, pinned.MessageId, ct).ConfigureAwait(false);
                byte[] compressedBytes;
                try
                {
                    compressedBytes = _crypto.DecryptPayload(encryptedBlob, masterKey, SnapshotAad);
                }
                catch (CryptographicException ex)
                {
                    _logger.LogWarning(ex, "Skipping undecryptable snapshot message {MsgId} (key/salt mismatch or corrupted payload).", pinned.MessageId);
                    return false;
                }

                byte[] sqliteBytes = DecompressGzip(compressedBytes);

                await _repository.ImportDatabaseSnapshotBytesAsync(sqliteBytes, ct).ConfigureAwait(false);

                await SaveChannelSetAsync(channels, ct).ConfigureAwait(false);
                if (long.TryParse(pinned.Text[SnapshotCaptionPrefix.Length..], out long snapshotLastMsgId))
                {
                    string? currentLastStr = await _repository.GetSyncStateAsync(SyncStateKeys.LastSyncedMessageId, ct).ConfigureAwait(false);
                    long currentLast = long.TryParse(currentLastStr, out long parsed) ? parsed : 0;
                    if (snapshotLastMsgId > currentLast)
                    {
                        await _repository.SetSyncStateAsync(SyncStateKeys.LastSyncedMessageId, snapshotLastMsgId.ToString(), ct).ConfigureAwait(false);
                    }
                }

                await _repository.SetSyncStateAsync(SyncStateKeys.LastSnapshotMessageId, pinned.MessageId.ToString(), ct).ConfigureAwait(false);
                await _repository.SetSyncStateAsync(SyncStateKeys.DeltasSinceSnapshot, "0", ct).ConfigureAwait(false);

                await PullAndApplyDeltasInternalAsync(channels, masterKey, ct).ConfigureAwait(false);
                return true;
            }
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task<long> PublishDeltaAsync(DeltaOperation delta, TelegramChannelSet channels, byte[] masterKey, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(delta);
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(masterKey);

        if (_options.DeltaBatchWindowMs <= 0 || _options.DeltaBatchMaxItems <= 1)
        {
            return await PublishBatchSynchronizedAsync([delta], channels, masterKey, ct).ConfigureAwait(false);
        }

        var tcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool flushImmediately = false;
        CancellationTokenSource? debounceCtsToStart = null;

        lock (_batchLock)
        {
            _pendingDeltas.Add(new PendingDelta(delta, channels, masterKey, tcs));

            if (_pendingDeltas.Count >= _options.DeltaBatchMaxItems)
            {
                _debounceCts?.Cancel();
                _debounceCts?.Dispose();
                _debounceCts = null;
                flushImmediately = true;
            }
            else if (_debounceCts is null)
            {
                _debounceCts = new CancellationTokenSource();
                debounceCtsToStart = _debounceCts;
            }
        }

        if (flushImmediately)
        {
            _ = TriggerFlushAsync(CancellationToken.None);
        }
        else if (debounceCtsToStart is not null)
        {
            int delayMs = _options.DeltaBatchWindowMs;
            CancellationToken debounceToken = debounceCtsToStart.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delayMs, debounceToken).ConfigureAwait(false);
                    await TriggerFlushAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Flushed early because batch hit DeltaBatchMaxItems or FlushPendingDeltasAsync was called.
                }
            }, CancellationToken.None);
        }

        return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    public Task FlushPendingDeltasAsync(CancellationToken ct = default) =>
        TriggerFlushAsync(ct);

    public async Task<int> PullAndApplyDeltasAsync(TelegramChannelSet channels, byte[] masterKey, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(masterKey);

        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using (TelegramPriorityScope.Use(TelegramRequestPriority.High))
            {
                return await PullAndApplyDeltasInternalAsync(channels, masterKey, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task<long> CreateAndPinSnapshotAsync(TelegramChannelSet channels, byte[] masterKey, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(masterKey);

        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using (TelegramPriorityScope.Use(TelegramRequestPriority.Normal))
            {
                string? lastStr = await _repository.GetSyncStateAsync(SyncStateKeys.LastSyncedMessageId, ct).ConfigureAwait(false);
                long lastSyncedMsgId = long.TryParse(lastStr, out long v) ? v : 0;
                return await CreateAndPinSnapshotInternalAsync(channels, masterKey, lastSyncedMsgId, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await FlushPendingDeltasAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }

        lock (_batchLock)
        {
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;
        }

        _syncLock.Dispose();
    }

    private Task TriggerFlushAsync(CancellationToken ct)
    {
        List<PendingDelta> batch;
        lock (_batchLock)
        {
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;

            if (_pendingDeltas.Count == 0)
            {
                return _activeFlushTask;
            }

            batch = [.. _pendingDeltas];
            _pendingDeltas.Clear();

            Task previous = _activeFlushTask;
            _activeFlushTask = FlushSequentialAsync(previous, batch, ct);
            return _activeFlushTask;
        }
    }

    private async Task FlushSequentialAsync(Task previousFlush, List<PendingDelta> batch, CancellationToken ct)
    {
        try
        {
            await previousFlush.ConfigureAwait(false);
        }
        catch
        {
        }

        // Group items by IndexChannelId in the unlikely event multiple channel sets share an instance.
        foreach (IGrouping<long, PendingDelta> group in batch.GroupBy(b => b.Channels.IndexChannelId))
        {
            List<PendingDelta> items = [.. group];
            TelegramChannelSet channels = items[0].Channels;
            byte[] masterKey = items[0].MasterKey;
            List<DeltaOperation> deltas = items.Select(i => i.Delta).ToList();

            try
            {
                long msgId = await PublishBatchSynchronizedAsync(deltas, channels, masterKey, ct).ConfigureAwait(false);
                foreach (PendingDelta item in items)
                {
                    item.Completion.TrySetResult(msgId);
                }
            }
            catch (OperationCanceledException oce)
            {
                foreach (PendingDelta item in items)
                {
                    item.Completion.TrySetCanceled(oce.CancellationToken);
                }
            }
            catch (Exception ex)
            {
                foreach (PendingDelta item in items)
                {
                    item.Completion.TrySetException(ex);
                }
            }
        }
    }

    private async Task<long> PublishBatchSynchronizedAsync(
        IReadOnlyList<DeltaOperation> deltas,
        TelegramChannelSet channels,
        byte[] masterKey,
        CancellationToken ct)
    {
        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string deviceId = await GetOrCreateDeviceIdAsync(ct).ConfigureAwait(false);
            foreach (DeltaOperation delta in deltas)
            {
                if (string.IsNullOrWhiteSpace(delta.DeviceId))
                {
                    delta.DeviceId = deviceId;
                }

                if (string.IsNullOrWhiteSpace(delta.DeviceName))
                {
                    delta.DeviceName = _options.DeviceName;
                }
            }

            byte[] jsonBytes = deltas.Count == 1
                ? JsonSerializer.SerializeToUtf8Bytes(deltas[0], JsonOptions)
                : JsonSerializer.SerializeToUtf8Bytes(deltas, JsonOptions);

            string textPrefix = deltas.Count == 1 ? DeltaTextPrefix : DeltaBatchTextPrefix;
            string docCaption = deltas.Count == 1 ? DeltaDocCaption : DeltaBatchDocCaption;

            byte[] encrypted = _crypto.EncryptPayload(jsonBytes, masterKey, DeltaAad);
            string base64 = Convert.ToBase64String(encrypted);

            var indexChannel = new TelegramChannelRef(channels.IndexChannelId, channels.IndexAccessHash, TelegramChannelSet.IndexChannelTitle);
            long msgId;

            using (TelegramPriorityScope.Use(TelegramRequestPriority.Normal))
            {
                if (textPrefix.Length + base64.Length <= MaxInlineDeltaChars)
                {
                    msgId = await _transport.SendTextMessageAsync(indexChannel, textPrefix + base64, ct).ConfigureAwait(false);
                }
                else
                {
                    using var ms = new MemoryStream(encrypted, writable: false);
                    msgId = await _transport.UploadDocumentAsync(
                        indexChannel,
                        ms,
                        $"delta_{Guid.NewGuid():N}.tdd",
                        docCaption,
                        ct: ct).ConfigureAwait(false);
                }

                if (deltas.Count > 1)
                {
                    _logger.LogInformation("Published batched index message {MsgId} containing {Count} delta operations.", msgId, deltas.Count);
                }

                await PullAndApplyDeltasInternalAsync(channels, masterKey, ct).ConfigureAwait(false);

                int deltaCount = await IncrementDeltasSinceSnapshotAsync(deltas.Count, ct).ConfigureAwait(false);
                if (_options.SnapshotDeltaInterval > 0 && deltaCount >= _options.SnapshotDeltaInterval)
                {
                    string? lastStr = await _repository.GetSyncStateAsync(SyncStateKeys.LastSyncedMessageId, ct).ConfigureAwait(false);
                    long lastSynced = long.TryParse(lastStr, out long v) ? v : msgId;
                    await CreateAndPinSnapshotInternalAsync(channels, masterKey, lastSynced, ct).ConfigureAwait(false);
                }
            }

            return msgId;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task<int> PullAndApplyDeltasInternalAsync(TelegramChannelSet channels, byte[] masterKey, CancellationToken ct)
    {
        string? lastStr = await _repository.GetSyncStateAsync(SyncStateKeys.LastSyncedMessageId, ct).ConfigureAwait(false);
        long lastSyncedMsgId = long.TryParse(lastStr, out long parsed) ? parsed : 0;

        var indexChannel = new TelegramChannelRef(channels.IndexChannelId, channels.IndexAccessHash, TelegramChannelSet.IndexChannelTitle);
        int totalApplied = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<TelegramMessageEnvelope> messages = await _transport
                .GetMessagesAfterAsync(indexChannel, lastSyncedMsgId, limit: 100, ct)
                .ConfigureAwait(false);

            if (messages.Count == 0)
            {
                break;
            }

            foreach (TelegramMessageEnvelope msg in messages.OrderBy(m => m.MessageId))
            {
                IReadOnlyList<DeltaOperation> deltas = await TryDecodeDeltasAsync(indexChannel, msg, masterKey, ct).ConfigureAwait(false);
                foreach (DeltaOperation delta in deltas)
                {
                    await ApplyDeltaToRepositoryAsync(delta, msg.MessageId, ct).ConfigureAwait(false);
                    totalApplied++;
                }

                if (msg.MessageId > lastSyncedMsgId)
                {
                    lastSyncedMsgId = msg.MessageId;
                }
            }

            await _repository.SetSyncStateAsync(SyncStateKeys.LastSyncedMessageId, lastSyncedMsgId.ToString(), ct).ConfigureAwait(false);
        }

        return totalApplied;
    }

    private async Task<IReadOnlyList<DeltaOperation>> TryDecodeDeltasAsync(
        TelegramChannelRef indexChannel,
        TelegramMessageEnvelope msg,
        byte[] masterKey,
        CancellationToken ct)
    {
        byte[]? encryptedBytes = null;
        bool isBatch = false;

        if (!msg.HasDocument && !string.IsNullOrEmpty(msg.Text))
        {
            try
            {
                if (msg.Text.StartsWith(DeltaBatchTextPrefix, StringComparison.Ordinal))
                {
                    encryptedBytes = Convert.FromBase64String(msg.Text[DeltaBatchTextPrefix.Length..]);
                    isBatch = true;
                }
                else if (msg.Text.StartsWith(DeltaTextPrefix, StringComparison.Ordinal))
                {
                    encryptedBytes = Convert.FromBase64String(msg.Text[DeltaTextPrefix.Length..]);
                }
            }
            catch (FormatException ex)
            {
                _logger.LogWarning(ex, "Skipping malformed base64 delta message {MsgId}.", msg.MessageId);
                return [];
            }
        }
        else if (msg.HasDocument)
        {
            if (string.Equals(msg.Text, DeltaBatchDocCaption, StringComparison.Ordinal))
            {
                encryptedBytes = await _transport.DownloadDocumentBytesAsync(indexChannel, msg.MessageId, ct).ConfigureAwait(false);
                isBatch = true;
            }
            else if (string.Equals(msg.Text, DeltaDocCaption, StringComparison.Ordinal))
            {
                encryptedBytes = await _transport.DownloadDocumentBytesAsync(indexChannel, msg.MessageId, ct).ConfigureAwait(false);
            }
        }

        if (encryptedBytes is null)
        {
            return [];
        }

        byte[] plainJson;
        try
        {
            plainJson = _crypto.DecryptPayload(encryptedBytes, masterKey, DeltaAad);
        }
        catch (CryptographicException ex)
        {
            _logger.LogWarning(ex, "Skipping undecryptable delta message {MsgId} (key/salt mismatch or corrupted payload).", msg.MessageId);
            return [];
        }
        if (isBatch)
        {
            return JsonSerializer.Deserialize<List<DeltaOperation>>(plainJson, JsonOptions) ?? [];
        }

        DeltaOperation? single = JsonSerializer.Deserialize<DeltaOperation>(plainJson, JsonOptions);
        return single is null ? [] : [single];
    }

    private async Task ApplyDeltaToRepositoryAsync(DeltaOperation delta, long msgId, CancellationToken ct)
    {
        DriveNode? existing = await _repository.GetNodeByIdAsync(delta.NodeId, includeDeleted: true, ct).ConfigureAwait(false);

        if (existing is not null && existing.LastMsgId == msgId)
        {
            return;
        }

        if (existing is not null &&
            !existing.IsDeleted &&
            delta.BaseMsgId > 0 &&
            existing.LastMsgId > delta.BaseMsgId &&
            delta.Type is DeltaOperationType.UpdateFile or DeltaOperationType.Rename or DeltaOperationType.Move or DeltaOperationType.AddFile)
        {
            if (msgId > existing.LastMsgId)
            {
                await PreserveExistingAsConflictCopyAsync(existing, ct).ConfigureAwait(false);
            }
            else
            {
                await SaveIncomingAsConflictCopyAsync(delta, msgId, ct).ConfigureAwait(false);
                return;
            }
        }

        switch (delta.Type)
        {
            case DeltaOperationType.AddFolder:
            case DeltaOperationType.AddFile:
            {
                string name = delta.Name ?? existing?.Name ?? delta.NodeId.ToString();
                await ResolveSiblingNameCollisionAsync(delta.ParentId, name, delta.NodeId, msgId, delta.DeviceName, ct)
                    .ConfigureAwait(false);

                var node = new DriveNode
                {
                    Id = delta.NodeId,
                    ParentId = delta.ParentId,
                    Name = name,
                    IsFolder = delta.IsFolder,
                    Size = delta.Size,
                    ContentHash = delta.ContentHash,
                    ThumbMsgId = delta.ThumbMsgId,
                    EncryptionKey = delta.EncryptionKey,
                    ModifiedAt = delta.Timestamp,
                    IsDeleted = false,
                    LastMsgId = msgId,
                    LastDeviceName = delta.DeviceName
                };

                List<FileChunk>? chunks = ToFileChunks(delta.NodeId, delta.Chunks);
                await _repository.UpsertNodeAsync(node, chunks, ct).ConfigureAwait(false);
                break;
            }

            case DeltaOperationType.UpdateFile:
            {
                if (existing is null)
                {
                    var newNode = new DriveNode
                    {
                        Id = delta.NodeId,
                        ParentId = delta.ParentId,
                        Name = delta.Name ?? delta.NodeId.ToString(),
                        IsFolder = false,
                        Size = delta.Size,
                        ContentHash = delta.ContentHash,
                        ThumbMsgId = delta.ThumbMsgId,
                        EncryptionKey = delta.EncryptionKey,
                        ModifiedAt = delta.Timestamp,
                        IsDeleted = false,
                        LastMsgId = msgId,
                        LastDeviceName = delta.DeviceName
                    };
                    await _repository.UpsertNodeAsync(newNode, ToFileChunks(delta.NodeId, delta.Chunks), ct).ConfigureAwait(false);
                    break;
                }

                existing.Size = delta.Size;
                existing.ContentHash = delta.ContentHash ?? existing.ContentHash;
                existing.ThumbMsgId = delta.ThumbMsgId ?? existing.ThumbMsgId;
                existing.EncryptionKey = delta.EncryptionKey ?? existing.EncryptionKey;
                existing.ModifiedAt = delta.Timestamp;
                existing.IsDeleted = false;
                existing.LastMsgId = msgId;
                existing.LastDeviceName = delta.DeviceName;
                if (!string.IsNullOrEmpty(delta.Name))
                {
                    existing.Name = delta.Name;
                }

                await _repository.UpsertNodeAsync(existing, ToFileChunks(delta.NodeId, delta.Chunks), ct).ConfigureAwait(false);
                break;
            }

            case DeltaOperationType.Rename:
            {
                if (existing is null)
                {
                    return;
                }

                string targetName = delta.Name ?? existing.Name;
                await ResolveSiblingNameCollisionAsync(existing.ParentId, targetName, existing.Id, msgId, delta.DeviceName, ct)
                    .ConfigureAwait(false);

                existing.Name = targetName;
                existing.ModifiedAt = delta.Timestamp;
                existing.LastMsgId = msgId;
                existing.LastDeviceName = delta.DeviceName;
                await _repository.UpsertNodeAsync(existing, chunks: null, ct).ConfigureAwait(false);
                break;
            }

            case DeltaOperationType.Move:
            {
                if (existing is null)
                {
                    return;
                }

                string targetName = delta.Name ?? existing.Name;
                await ResolveSiblingNameCollisionAsync(delta.ParentId, targetName, existing.Id, msgId, delta.DeviceName, ct)
                    .ConfigureAwait(false);

                existing.ParentId = delta.ParentId;
                existing.Name = targetName;
                existing.ModifiedAt = delta.Timestamp;
                existing.LastMsgId = msgId;
                existing.LastDeviceName = delta.DeviceName;
                await _repository.UpsertNodeAsync(existing, chunks: null, ct).ConfigureAwait(false);
                break;
            }

            case DeltaOperationType.Delete:
            {
                await _repository.MarkDeletedAsync(delta.NodeId, delta.Timestamp, msgId, delta.DeviceName, ct)
                    .ConfigureAwait(false);
                break;
            }
        }
    }

    private async Task PreserveExistingAsConflictCopyAsync(DriveNode existing, CancellationToken ct)
    {
        Guid conflictId = ComputeDeterministicConflictId(existing.Id, existing.LastMsgId);
        string conflictName = BuildConflictCopyName(existing.Name, existing.LastDeviceName ?? "BilinmeyenCihaz");

        IReadOnlyList<FileChunk> existingChunks = existing.IsFolder
            ? []
            : await _repository.GetChunksAsync(existing.Id, ct).ConfigureAwait(false);

        var conflictNode = new DriveNode
        {
            Id = conflictId,
            ParentId = existing.ParentId,
            Name = conflictName,
            IsFolder = existing.IsFolder,
            Size = existing.Size,
            ContentHash = existing.ContentHash,
            ThumbMsgId = existing.ThumbMsgId,
            EncryptionKey = existing.EncryptionKey is null ? null : [.. existing.EncryptionKey],
            ModifiedAt = existing.ModifiedAt,
            IsDeleted = false,
            LastMsgId = existing.LastMsgId,
            LastDeviceName = existing.LastDeviceName
        };

        var clonedChunks = existingChunks.Select(c => new FileChunk
        {
            NodeId = conflictId,
            ChunkIndex = c.ChunkIndex,
            TelegramMsgId = c.TelegramMsgId,
            ChunkSize = c.ChunkSize,
            Nonce = [.. c.Nonce]
        }).ToList();

        await _repository.UpsertNodeAsync(conflictNode, clonedChunks, ct).ConfigureAwait(false);
        _logger.LogInformation("Conflict preserved: '{Original}' -> '{ConflictName}'.", existing.Name, conflictName);
    }

    private async Task SaveIncomingAsConflictCopyAsync(DeltaOperation delta, long msgId, CancellationToken ct)
    {
        Guid conflictId = ComputeDeterministicConflictId(delta.NodeId, msgId);
        string baseName = delta.Name ?? delta.NodeId.ToString();
        string conflictName = BuildConflictCopyName(baseName, string.IsNullOrWhiteSpace(delta.DeviceName) ? "BilinmeyenCihaz" : delta.DeviceName);

        var conflictNode = new DriveNode
        {
            Id = conflictId,
            ParentId = delta.ParentId,
            Name = conflictName,
            IsFolder = delta.IsFolder,
            Size = delta.Size,
            ContentHash = delta.ContentHash,
            ThumbMsgId = delta.ThumbMsgId,
            EncryptionKey = delta.EncryptionKey is null ? null : [.. delta.EncryptionKey],
            ModifiedAt = delta.Timestamp,
            IsDeleted = false,
            LastMsgId = msgId,
            LastDeviceName = delta.DeviceName
        };

        await _repository.UpsertNodeAsync(conflictNode, ToFileChunks(conflictId, delta.Chunks), ct).ConfigureAwait(false);
    }

    private async Task ResolveSiblingNameCollisionAsync(
        Guid? parentId,
        string name,
        Guid incomingNodeId,
        long incomingMsgId,
        string incomingDeviceName,
        CancellationToken ct)
    {
        DriveNode? occupant = await _repository.GetChildByNameAsync(parentId, name, includeDeleted: false, ct).ConfigureAwait(false);
        if (occupant is null || occupant.Id == incomingNodeId)
        {
            return;
        }

        if (incomingMsgId >= occupant.LastMsgId)
        {
            occupant.Name = BuildConflictCopyName(occupant.Name, occupant.LastDeviceName ?? "BilinmeyenCihaz");
            await _repository.UpsertNodeAsync(occupant, chunks: null, ct).ConfigureAwait(false);
        }
    }

    public static string BuildConflictCopyName(string originalName, string deviceName)
    {
        string safeDevice = string.IsNullOrWhiteSpace(deviceName) ? "BilinmeyenCihaz" : deviceName.Trim();
        string? ext = Path.GetExtension(originalName);
        if (string.IsNullOrEmpty(ext))
        {
            return $"{originalName} (Çakışan Kopya - {safeDevice})";
        }

        string stem = Path.GetFileNameWithoutExtension(originalName);
        return $"{stem} (Çakışan Kopya - {safeDevice}){ext}";
    }

    private static Guid ComputeDeterministicConflictId(Guid originalId, long msgId)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"conflict:{originalId:N}:{msgId}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    private async Task<long> CreateAndPinSnapshotInternalAsync(
        TelegramChannelSet channels,
        byte[] masterKey,
        long lastSyncedMsgId,
        CancellationToken ct)
    {
        byte[] rawSqlite = await _repository.ExportDatabaseSnapshotBytesAsync(ct).ConfigureAwait(false);
        byte[] compressed = CompressGzip(rawSqlite);
        byte[] encrypted = _crypto.EncryptPayload(compressed, masterKey, SnapshotAad);

        var indexChannel = new TelegramChannelRef(channels.IndexChannelId, channels.IndexAccessHash, TelegramChannelSet.IndexChannelTitle);
        using var ms = new MemoryStream(encrypted, writable: false);
        long snapMsgId = await _transport.UploadDocumentAsync(
            indexChannel,
            ms,
            $"snapshot_{lastSyncedMsgId}.tdsnap",
            $"{SnapshotCaptionPrefix}{lastSyncedMsgId}",
            ct: ct).ConfigureAwait(false);

        await _transport.PinMessageAsync(indexChannel, snapMsgId, ct).ConfigureAwait(false);
        await _repository.SetSyncStateAsync(SyncStateKeys.LastSnapshotMessageId, snapMsgId.ToString(), ct).ConfigureAwait(false);
        await _repository.SetSyncStateAsync(SyncStateKeys.DeltasSinceSnapshot, "0", ct).ConfigureAwait(false);
        _logger.LogInformation("Created and pinned SQLite snapshot at message {MsgId} (covering up to delta {LastMsgId}).", snapMsgId, lastSyncedMsgId);
        return snapMsgId;
    }

    private async Task<int> IncrementDeltasSinceSnapshotAsync(int count, CancellationToken ct)
    {
        string? str = await _repository.GetSyncStateAsync(SyncStateKeys.DeltasSinceSnapshot, ct).ConfigureAwait(false);
        int current = int.TryParse(str, out int v) ? v : 0;
        int next = current + Math.Max(1, count);
        await _repository.SetSyncStateAsync(SyncStateKeys.DeltasSinceSnapshot, next.ToString(), ct).ConfigureAwait(false);
        return next;
    }

    private async Task<string> GetOrCreateDeviceIdAsync(CancellationToken ct)
    {
        string? existing = await _repository.GetSyncStateAsync(SyncStateKeys.DeviceId, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(existing))
        {
            return existing;
        }

        string created = Guid.NewGuid().ToString("N");
        await _repository.SetSyncStateAsync(SyncStateKeys.DeviceId, created, ct).ConfigureAwait(false);
        return created;
    }

    private async Task SaveChannelSetAsync(TelegramChannelSet set, CancellationToken ct)
    {
        await _repository.SetSyncStateAsync(SyncStateKeys.IndexChannelId, set.IndexChannelId.ToString(), ct).ConfigureAwait(false);
        await _repository.SetSyncStateAsync(SyncStateKeys.IndexAccessHash, set.IndexAccessHash.ToString(), ct).ConfigureAwait(false);
        await _repository.SetSyncStateAsync(SyncStateKeys.VaultChannelId, set.VaultChannelId.ToString(), ct).ConfigureAwait(false);
        await _repository.SetSyncStateAsync(SyncStateKeys.VaultAccessHash, set.VaultAccessHash.ToString(), ct).ConfigureAwait(false);
        await _repository.SetSyncStateAsync(SyncStateKeys.ThumbsChannelId, set.ThumbsChannelId.ToString(), ct).ConfigureAwait(false);
        await _repository.SetSyncStateAsync(SyncStateKeys.ThumbsAccessHash, set.ThumbsAccessHash.ToString(), ct).ConfigureAwait(false);
    }

    private static List<FileChunk>? ToFileChunks(Guid nodeId, List<DeltaChunkRef>? refs)
    {
        if (refs is null)
        {
            return null;
        }

        return refs.Select(r => new FileChunk
        {
            NodeId = nodeId,
            ChunkIndex = r.ChunkIndex,
            TelegramMsgId = r.TelegramMsgId,
            ChunkSize = r.ChunkSize,
            Nonce = r.Nonce
        }).ToList();
    }

    private static byte[] CompressGzip(byte[] data)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(data, 0, data.Length);
        }
        return output.ToArray();
    }

    private static byte[] DecompressGzip(byte[] compressed)
    {
        using var input = new MemoryStream(compressed);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    private sealed record PendingDelta(
        DeltaOperation Delta,
        TelegramChannelSet Channels,
        byte[] MasterKey,
        TaskCompletionSource<long> Completion);
}
