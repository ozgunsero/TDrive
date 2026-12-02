using System.Threading.RateLimiting;
using Microsoft.Extensions.Logging;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Domain.Enums;
using TL;

namespace TelegramDrive.Core.Telegram;

/// <summary>
/// Centralized Telegram API rate limiter combining:
/// - <see cref="ConcurrencyLimiter"/> (max 2 concurrent chunk transfers),
/// - Two-tier priority scheduling (High before Normal),
/// - Serialized metadata pacing (350-500 ms + jitter),
/// - Global FLOOD_WAIT_X circuit breaker (X + 2s pause across all threads + 1s UI countdown + auto-retry).
/// </summary>
public sealed class TelegramRateLimiter : ITelegramRateLimiter
{
    private readonly TelegramDriveOptions _options;
    private readonly ILogger<TelegramRateLimiter> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrencyLimiter _chunkConcurrencyLimiter;

    // Priority scheduler for chunk transfers (ensures High priority always precedes Normal).
    private readonly PriorityQueue<PriorityWaiter, (int Priority, long Seq)> _transferWaiters = new();
    private readonly Lock _schedulerLock = new();
    private readonly int _maxConcurrentTransfers;
    private int _activeTransfers;
    private long _sequence;

    // Metadata pacing state.
    private readonly SemaphoreSlim _metadataPaceLock = new(1, 1);
    private DateTimeOffset _nextMetadataAllowedUtc = DateTimeOffset.MinValue;

    // Global FloodWait circuit breaker state.
    private readonly Lock _pauseLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private DateTimeOffset? _pausedUntilUtc;
    private TaskCompletionSource _pauseClearedTcs = NewCompletedTcs();
    private Task? _countdownTask;

    public event Action<bool, int>? OnRateLimitStatusChanged;

    public bool IsPaused
    {
        get
        {
            lock (_pauseLock)
            {
                return _pausedUntilUtc.HasValue && _pausedUntilUtc.Value > _timeProvider.GetUtcNow();
            }
        }
    }

    public int RemainingWaitSeconds
    {
        get
        {
            lock (_pauseLock)
            {
                if (!_pausedUntilUtc.HasValue)
                {
                    return 0;
                }

                TimeSpan remaining = _pausedUntilUtc.Value - _timeProvider.GetUtcNow();
                return remaining > TimeSpan.Zero ? (int)Math.Ceiling(remaining.TotalSeconds) : 0;
            }
        }
    }

    public TelegramRateLimiter(
        TelegramDriveOptions options,
        ILogger<TelegramRateLimiter> logger,
        TimeProvider? timeProvider = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;

        _maxConcurrentTransfers = Math.Max(1, options.MaxConcurrentTransfers);
        _chunkConcurrencyLimiter = new ConcurrencyLimiter(new ConcurrencyLimiterOptions
        {
            PermitLimit = _maxConcurrentTransfers,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = int.MaxValue
        });
    }

    public async Task<T> ExecuteAsync<T>(
        TelegramRequestKind kind,
        TelegramRequestPriority priority,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposeCts.IsCancellationRequested, this);
        ArgumentNullException.ThrowIfNull(action);

        int maxRetries = Math.Max(1, _options.MaxFloodWaitRetries);

        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            await WaitForGlobalPauseAsync(ct).ConfigureAwait(false);

            try
            {
                if (kind == TelegramRequestKind.ChunkTransfer)
                {
                    await AcquireTransferPrioritySlotAsync(priority, ct).ConfigureAwait(false);
                    try
                    {
                        using RateLimitLease lease = await _chunkConcurrencyLimiter.AcquireAsync(1, ct).ConfigureAwait(false);
                        if (!lease.IsAcquired)
                        {
                            throw new InvalidOperationException("Failed to acquire Telegram transfer concurrency permit.");
                        }

                        await WaitForGlobalPauseAsync(ct).ConfigureAwait(false);
                        return await action(ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        ReleaseTransferPrioritySlot();
                    }
                }
                else
                {
                    await WaitMetadataPacingAsync(priority, ct).ConfigureAwait(false);
                    await WaitForGlobalPauseAsync(ct).ConfigureAwait(false);
                    return await action(ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                                       attempt < maxRetries &&
                                       TryExtractFloodWait(ex, out TimeSpan rawWait))
            {
                TriggerGlobalPause(rawWait);
                _logger.LogWarning(
                    "Telegram FLOOD_WAIT ({Seconds}s) detected on {Kind} attempt {Attempt}/{Max}; pausing all Telegram requests.",
                    (int)Math.Ceiling(rawWait.TotalSeconds),
                    kind,
                    attempt + 1,
                    maxRetries);
            }
        }
    }

    public Task ExecuteAsync(
        TelegramRequestKind kind,
        TelegramRequestPriority priority,
        Func<CancellationToken, Task> action,
        CancellationToken ct = default) =>
        ExecuteAsync(
            kind,
            priority,
            async token =>
            {
                await action(token).ConfigureAwait(false);
                return true;
            },
            ct);

    public void TriggerGlobalPause(TimeSpan waitDuration)
    {
        TimeSpan buffer = TimeSpan.FromSeconds(Math.Max(0, _options.FloodWaitSafetyBufferSeconds));
        TimeSpan effectiveWait = (waitDuration < TimeSpan.Zero ? TimeSpan.Zero : waitDuration) + buffer;
        if (effectiveWait <= TimeSpan.Zero)
        {
            return;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateTimeOffset candidateUntil = now + effectiveWait;
        int initialSeconds;
        bool shouldStartCountdown = false;

        lock (_pauseLock)
        {
            if (!_pausedUntilUtc.HasValue || candidateUntil > _pausedUntilUtc.Value)
            {
                _pausedUntilUtc = candidateUntil;
            }

            if (_pauseClearedTcs.Task.IsCompleted)
            {
                _pauseClearedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            initialSeconds = Math.Max(1, (int)Math.Ceiling((_pausedUntilUtc.Value - now).TotalSeconds));

            if (_countdownTask is null || _countdownTask.IsCompleted)
            {
                shouldStartCountdown = true;
                _countdownTask = Task.Run(() => RunCountdownLoopAsync(_disposeCts.Token));
            }
        }

        OnRateLimitStatusChanged?.Invoke(true, initialSeconds);

        if (shouldStartCountdown)
        {
            _logger.LogInformation("Global Telegram pause active for ~{Seconds}s.", initialSeconds);
        }
    }

    private async Task WaitForGlobalPauseAsync(CancellationToken ct)
    {
        while (true)
        {
            Task waitTask;
            lock (_pauseLock)
            {
                if (!_pausedUntilUtc.HasValue || _pausedUntilUtc.Value <= _timeProvider.GetUtcNow())
                {
                    return;
                }

                waitTask = _pauseClearedTcs.Task;
            }

            await waitTask.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task RunCountdownLoopAsync(CancellationToken shutdownToken)
    {
        try
        {
            while (!shutdownToken.IsCancellationRequested)
            {
                DateTimeOffset? until;
                lock (_pauseLock)
                {
                    until = _pausedUntilUtc;
                }

                if (!until.HasValue)
                {
                    break;
                }

                TimeSpan remaining = until.Value - _timeProvider.GetUtcNow();
                if (remaining <= TimeSpan.Zero)
                {
                    lock (_pauseLock)
                    {
                        if (_pausedUntilUtc.HasValue && _pausedUntilUtc.Value <= _timeProvider.GetUtcNow())
                        {
                            _pausedUntilUtc = null;
                            _pauseClearedTcs.TrySetResult();
                        }
                    }

                    OnRateLimitStatusChanged?.Invoke(false, 0);
                    break;
                }

                int seconds = Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds));
                OnRateLimitStatusChanged?.Invoke(true, seconds);

                TimeSpan step = remaining < TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1);
                await Task.Delay(step, _timeProvider, shutdownToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            lock (_pauseLock)
            {
                _pauseClearedTcs.TrySetCanceled(shutdownToken);
            }
        }
    }

    private async Task AcquireTransferPrioritySlotAsync(TelegramRequestPriority priority, CancellationToken ct)
    {
        TaskCompletionSource gate;
        lock (_schedulerLock)
        {
            if (_activeTransfers < _maxConcurrentTransfers)
            {
                _activeTransfers++;
                return;
            }

            gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            long seq = Interlocked.Increment(ref _sequence);
            _transferWaiters.Enqueue(new PriorityWaiter(gate), ((int)priority, seq));
        }

        using CancellationTokenRegistration reg = ct.Register(() => gate.TrySetCanceled(ct));
        await gate.Task.ConfigureAwait(false);
    }

    private void ReleaseTransferPrioritySlot()
    {
        lock (_schedulerLock)
        {
            while (_transferWaiters.TryDequeue(out PriorityWaiter? next, out _))
            {
                if (next.Gate.TrySetResult())
                {
                    return;
                }
            }

            _activeTransfers = Math.Max(0, _activeTransfers - 1);
        }
    }

    private async Task WaitMetadataPacingAsync(TelegramRequestPriority priority, CancellationToken ct)
    {
        await _metadataPaceLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            int minMs = Math.Max(0, _options.MinMetadataIntervalMs);
            int jitterMaxMs = Math.Max(0, _options.MetadataJitterMaxMs);

            // High-priority metadata operations use minimum interval with minimal jitter;
            // normal operations include full random jitter to avoid burst alignment.
            int jitter = priority == TelegramRequestPriority.High
                ? (jitterMaxMs > 0 ? Random.Shared.Next(0, Math.Min(35, jitterMaxMs) + 1) : 0)
                : (jitterMaxMs > 0 ? Random.Shared.Next(0, jitterMaxMs + 1) : 0);

            int intervalMs = minMs + jitter;
            DateTimeOffset now = _timeProvider.GetUtcNow();

            if (_nextMetadataAllowedUtc > now)
            {
                TimeSpan delay = _nextMetadataAllowedUtc - now;
                await Task.Delay(delay, _timeProvider, ct).ConfigureAwait(false);
                now = _timeProvider.GetUtcNow();
            }

            _nextMetadataAllowedUtc = now + TimeSpan.FromMilliseconds(intervalMs);
        }
        finally
        {
            _metadataPaceLock.Release();
        }
    }

    public static bool TryExtractFloodWait(Exception ex, out TimeSpan wait)
    {
        if (ex is FloodWaitException fw)
        {
            wait = fw.WaitDuration;
            return true;
        }

        if (ex is RpcException rpc && (rpc.Code == 420 || rpc.Message.Contains("FLOOD_WAIT", StringComparison.OrdinalIgnoreCase)))
        {
            wait = TimeSpan.FromSeconds(Math.Max(1, rpc.X));
            return true;
        }

        wait = TimeSpan.Zero;
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        await _disposeCts.CancelAsync().ConfigureAwait(false);
        if (_countdownTask is not null)
        {
            try
            {
                await _countdownTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _disposeCts.Dispose();
        _metadataPaceLock.Dispose();
        _chunkConcurrencyLimiter.Dispose();
    }

    private static TaskCompletionSource NewCompletedTcs()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }

    private sealed record PriorityWaiter(TaskCompletionSource Gate);
}

/// <summary>
/// Ambient async-local scope for propagating <see cref="TelegramRequestPriority"/> across transport calls.
/// </summary>
public static class TelegramPriorityScope
{
    private static readonly AsyncLocal<TelegramRequestPriority?> CurrentPriority = new();

    public static TelegramRequestPriority Current => CurrentPriority.Value ?? TelegramRequestPriority.Normal;

    public static IDisposable Use(TelegramRequestPriority priority)
    {
        TelegramRequestPriority? previous = CurrentPriority.Value;
        CurrentPriority.Value = priority;
        return new ScopeReset(previous);
    }

    private sealed class ScopeReset(TelegramRequestPriority? previous) : IDisposable
    {
        public void Dispose() => CurrentPriority.Value = previous;
    }
}
