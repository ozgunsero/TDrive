using TelegramDrive.Core.Domain.Enums;

namespace TelegramDrive.Core.Abstractions;

/// <summary>
/// Centralized Telegram API rate limiter, priority dispatcher, and global FLOOD_WAIT_X circuit breaker.
/// </summary>
public interface ITelegramRateLimiter : IAsyncDisposable
{
    /// <summary>
    /// Raised when global FloodWait pause starts, ticks every second with remaining seconds, and clears (false, 0).
    /// </summary>
    event Action<bool, int>? OnRateLimitStatusChanged;

    bool IsPaused { get; }

    int RemainingWaitSeconds { get; }

    Task<T> ExecuteAsync<T>(
        TelegramRequestKind kind,
        TelegramRequestPriority priority,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct = default);

    Task ExecuteAsync(
        TelegramRequestKind kind,
        TelegramRequestPriority priority,
        Func<CancellationToken, Task> action,
        CancellationToken ct = default);

    void TriggerGlobalPause(TimeSpan waitDuration);
}
