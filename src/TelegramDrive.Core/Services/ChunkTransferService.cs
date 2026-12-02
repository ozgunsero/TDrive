using System.Buffers;
using System.Security.Cryptography;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Domain.Enums;

namespace TelegramDrive.Core.Services;

/// <summary>
/// Splits files into 32 MB encrypted chunks, deduplicates by SHA-256, and supports random-access range reads.
/// </summary>
public sealed class ChunkTransferService : IChunkTransferService
{
    private readonly ITelegramTransport _transport;
    private readonly ITransferQueue _queue;
    private readonly ICryptoService _crypto;
    private readonly IDriveRepository _repository;
    private readonly TelegramDriveOptions _options;

    public ChunkTransferService(
        ITelegramTransport transport,
        ITransferQueue queue,
        ICryptoService crypto,
        IDriveRepository repository,
        TelegramDriveOptions options)
    {
        _transport = transport;
        _queue = queue;
        _crypto = crypto;
        _repository = repository;
        _options = options;
    }

    public async Task<ChunkUploadResult> UploadFileContentAsync(
        Stream source,
        long length,
        TelegramChannelSet channels,
        byte[] masterKey,
        TransferPriority priority = TransferPriority.Normal,
        Action<long, long>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(masterKey);

        string? tempBufferPath = null;
        Stream readableStream = source;

        try
        {
            if (!source.CanSeek)
            {
                tempBufferPath = Path.Combine(Path.GetTempPath(), $"td_up_{Guid.NewGuid():N}.tmp");
                await using (var tempFs = new FileStream(tempBufferPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    await source.CopyToAsync(tempFs, ct).ConfigureAwait(false);
                }

                readableStream = new FileStream(tempBufferPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                length = readableStream.Length;
            }
            else if (length <= 0)
            {
                length = readableStream.Length - readableStream.Position;
            }

            long startPos = readableStream.Position;
            string contentHash = await _crypto.ComputeSha256HexAsync(readableStream, ct).ConfigureAwait(false);
            readableStream.Position = startPos;

            // Check SHA-256 deduplication against existing non-deleted nodes.
            DriveNode? existing = await _repository.FindByContentHashAsync(contentHash, ct).ConfigureAwait(false);
            if (existing is not null && existing.Size == length && existing.EncryptionKey is not null)
            {
                IReadOnlyList<FileChunk> existingChunks = await _repository.GetChunksAsync(existing.Id, ct).ConfigureAwait(false);
                if (existing.Size == 0 || existingChunks.Count > 0)
                {
                    var clonedRefs = existingChunks
                        .OrderBy(c => c.ChunkIndex)
                        .Select(c => new DeltaChunkRef
                        {
                            ChunkIndex = c.ChunkIndex,
                            TelegramMsgId = c.TelegramMsgId,
                            ChunkSize = c.ChunkSize,
                            Nonce = [.. c.Nonce]
                        })
                        .ToList();

                    progress?.Invoke(length, length);
                    return new ChunkUploadResult(contentHash, length, [.. existing.EncryptionKey], clonedRefs, WasDeduplicated: true);
                }
            }

            byte[] dek = _crypto.GenerateFileDek();
            try
            {
                byte[] wrappedDek = _crypto.WrapDek(dek, masterKey);
                var uploadedChunks = new List<DeltaChunkRef>();

                if (length == 0)
                {
                    progress?.Invoke(0, 0);
                    return new ChunkUploadResult(contentHash, 0, wrappedDek, uploadedChunks, WasDeduplicated: false);
                }

                int chunkSize = Math.Max(1, _options.ChunkSizeBytes);
                var vaultChannel = new TelegramChannelRef(channels.VaultChannelId, channels.VaultAccessHash, TelegramChannelSet.VaultChannelTitle);

                byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
                try
                {
                    long totalUploaded = 0;
                    int chunkIndex = 0;

                    while (totalUploaded < length)
                    {
                        ct.ThrowIfCancellationRequested();
                        int toRead = (int)Math.Min(chunkSize, length - totalUploaded);
                        int read = await ReadExactlyUpToAsync(readableStream, buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        byte[] nonce = _crypto.GenerateNonce();
                        byte[] encryptedChunk = _crypto.EncryptChunk(buffer.AsSpan(0, read), dek, nonce, chunkIndex);
                        string randomName = $"{Guid.NewGuid():N}.tdc";
                        int currentChunkIndex = chunkIndex;
                        long baseOffset = totalUploaded;

                        long msgId = await _queue.EnqueueAsync(
                            priority,
                            TransferDirection.Upload,
                            $"Chunk #{currentChunkIndex} ({randomName})",
                            async token =>
                            {
                                using var ms = new MemoryStream(encryptedChunk, writable: false);
                                return await _transport.UploadDocumentAsync(
                                    vaultChannel,
                                    ms,
                                    randomName,
                                    caption: null,
                                    progress: progress is null
                                        ? null
                                        : (sent, _) => progress(Math.Min(length, baseOffset + Math.Min(read, sent)), length),
                                    token).ConfigureAwait(false);
                            },
                            ct).ConfigureAwait(false);

                        uploadedChunks.Add(new DeltaChunkRef
                        {
                            ChunkIndex = currentChunkIndex,
                            TelegramMsgId = msgId,
                            ChunkSize = read,
                            Nonce = nonce
                        });

                        totalUploaded += read;
                        progress?.Invoke(totalUploaded, length);
                        chunkIndex++;
                    }

                    return new ChunkUploadResult(contentHash, totalUploaded, wrappedDek, uploadedChunks, WasDeduplicated: false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(dek);
            }
        }
        finally
        {
            if (tempBufferPath is not null)
            {
                await readableStream.DisposeAsync().ConfigureAwait(false);
                TryDelete(tempBufferPath);
            }
        }
    }

    public async Task DownloadFileContentAsync(
        DriveNode node,
        Stream destination,
        TelegramChannelSet channels,
        byte[] masterKey,
        TransferPriority priority = TransferPriority.Interactive,
        Action<long, long>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(masterKey);

        if (node.Size == 0)
        {
            progress?.Invoke(0, 0);
            return;
        }

        if (node.EncryptionKey is null)
        {
            throw new InvalidOperationException($"Node '{node.Name}' ({node.Id}) has no EncryptionKey.");
        }

        IReadOnlyList<FileChunk> chunks = await _repository.GetChunksAsync(node.Id, ct).ConfigureAwait(false);
        if (chunks.Count == 0)
        {
            throw new InvalidOperationException($"Node '{node.Name}' ({node.Id}) has size {node.Size} but no FileChunks.");
        }

        byte[] dek = _crypto.UnwrapDek(node.EncryptionKey, masterKey);
        try
        {
            var vaultChannel = new TelegramChannelRef(channels.VaultChannelId, channels.VaultAccessHash, TelegramChannelSet.VaultChannelTitle);
            long downloaded = 0;

            foreach (FileChunk chunk in chunks.OrderBy(c => c.ChunkIndex))
            {
                ct.ThrowIfCancellationRequested();
                byte[] encryptedBytes = await _queue.EnqueueAsync(
                    priority,
                    TransferDirection.Download,
                    $"Download chunk #{chunk.ChunkIndex} of {node.Name}",
                    token => _transport.DownloadDocumentBytesAsync(vaultChannel, chunk.TelegramMsgId, token),
                    ct).ConfigureAwait(false);

                byte[] plain = _crypto.DecryptChunk(encryptedBytes, dek, chunk.Nonce, chunk.ChunkIndex);
                try
                {
                    await destination.WriteAsync(plain, ct).ConfigureAwait(false);
                    downloaded += plain.Length;
                    progress?.Invoke(downloaded, node.Size);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plain);
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    public async Task<int> ReadFileRangeAsync(
        DriveNode node,
        long offset,
        Memory<byte> buffer,
        TelegramChannelSet channels,
        byte[] masterKey,
        TransferPriority priority = TransferPriority.Streaming,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(masterKey);

        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        if (buffer.IsEmpty || offset >= node.Size || node.Size == 0)
        {
            return 0;
        }

        if (node.EncryptionKey is null)
        {
            throw new InvalidOperationException($"Node '{node.Name}' ({node.Id}) has no EncryptionKey.");
        }

        IReadOnlyList<FileChunk> chunks = await _repository.GetChunksAsync(node.Id, ct).ConfigureAwait(false);
        if (chunks.Count == 0)
        {
            return 0;
        }

        int targetLength = (int)Math.Min(buffer.Length, node.Size - offset);
        long rangeEnd = offset + targetLength;

        byte[] dek = _crypto.UnwrapDek(node.EncryptionKey, masterKey);
        try
        {
            var vaultChannel = new TelegramChannelRef(channels.VaultChannelId, channels.VaultAccessHash, TelegramChannelSet.VaultChannelTitle);
            int totalCopied = 0;
            long chunkStart = 0;

            foreach (FileChunk chunk in chunks.OrderBy(c => c.ChunkIndex))
            {
                long chunkEnd = chunkStart + chunk.ChunkSize;
                if (chunkEnd <= offset)
                {
                    chunkStart = chunkEnd;
                    continue;
                }

                if (chunkStart >= rangeEnd)
                {
                    break;
                }

                byte[] encryptedBytes = await _queue.EnqueueAsync(
                    priority,
                    TransferDirection.Download,
                    $"Stream chunk #{chunk.ChunkIndex} of {node.Name}",
                    token => _transport.DownloadDocumentBytesAsync(vaultChannel, chunk.TelegramMsgId, token),
                    ct).ConfigureAwait(false);

                byte[] plain = _crypto.DecryptChunk(encryptedBytes, dek, chunk.Nonce, chunk.ChunkIndex);
                try
                {
                    long overlapStart = Math.Max(offset, chunkStart);
                    long overlapEnd = Math.Min(rangeEnd, chunkEnd);
                    int sliceStart = (int)(overlapStart - chunkStart);
                    int sliceLength = (int)(overlapEnd - overlapStart);

                    plain.AsSpan(sliceStart, sliceLength).CopyTo(buffer.Span.Slice(totalCopied, sliceLength));
                    totalCopied += sliceLength;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plain);
                }

                chunkStart = chunkEnd;
            }

            return totalCopied;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    private static async Task<int> ReadExactlyUpToAsync(Stream stream, Memory<byte> destination, CancellationToken ct)
    {
        int totalRead = 0;
        while (totalRead < destination.Length)
        {
            int read = await stream.ReadAsync(destination[totalRead..], ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        return totalRead;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }
}
