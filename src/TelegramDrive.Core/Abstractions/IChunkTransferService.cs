using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Domain.Enums;

namespace TelegramDrive.Core.Abstractions;

public sealed record ChunkUploadResult(
    string ContentHash,
    long TotalSize,
    byte[] WrappedDek,
    IReadOnlyList<DeltaChunkRef> Chunks,
    bool WasDeduplicated);

/// <summary>
/// Handles file chunking, SHA-256 deduplication, per-chunk AES-GCM encryption, and range reads.
/// </summary>
public interface IChunkTransferService
{
    Task<ChunkUploadResult> UploadFileContentAsync(
        Stream source,
        long length,
        TelegramChannelSet channels,
        byte[] masterKey,
        TransferPriority priority = TransferPriority.Normal,
        Action<long, long>? progress = null,
        CancellationToken ct = default);

    Task DownloadFileContentAsync(
        DriveNode node,
        Stream destination,
        TelegramChannelSet channels,
        byte[] masterKey,
        TransferPriority priority = TransferPriority.Interactive,
        Action<long, long>? progress = null,
        CancellationToken ct = default);

    Task<int> ReadFileRangeAsync(
        DriveNode node,
        long offset,
        Memory<byte> buffer,
        TelegramChannelSet channels,
        byte[] masterKey,
        TransferPriority priority = TransferPriority.Streaming,
        CancellationToken ct = default);
}
