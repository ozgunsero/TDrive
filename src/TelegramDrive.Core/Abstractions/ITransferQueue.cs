using TelegramDrive.Core.Domain.Enums;
using TelegramDrive.Core.Domain.ValueObjects;

namespace TelegramDrive.Core.Abstractions;

/// <summary>
/// Asynchronous priority queue with global FloodWait backoff and retry handling.
/// </summary>
public interface ITransferQueue : IAsyncDisposable
{
    event EventHandler<TransferProgress>? ProgressChanged;

    int PendingCount { get; }

    DateTimeOffset? FloodWaitUntilUtc { get; }

    Task<T> EnqueueAsync<T>(
        TransferPriority priority,
        TransferDirection direction,
        string description,
        Func<CancellationToken, Task<T>> work,
        CancellationToken ct = default);

    Task EnqueueAsync(
        TransferPriority priority,
        TransferDirection direction,
        string description,
        Func<CancellationToken, Task> work,
        CancellationToken ct = default);
}
