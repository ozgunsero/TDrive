using TelegramDrive.Core.Domain.Enums;

namespace TelegramDrive.Core.Domain.ValueObjects;

/// <summary>
/// Progress snapshot emitted by the transfer queue.
/// </summary>
public sealed record TransferProgress(
    Guid TransferId,
    TransferDirection Direction,
    string FileName,
    long BytesTransferred,
    long TotalBytes,
    double BytesPerSecond,
    TransferPriority Priority,
    string Status);
