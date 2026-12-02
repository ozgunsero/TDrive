using Microsoft.Extensions.Logging;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Domain.Enums;
using TelegramDrive.Core.Domain.ValueObjects;
using TelegramDrive.Core.Telegram;

namespace TelegramDrive.Core.Queue;

/// <summary>
/// Priority-ordered asynchronous transfer queue with per-direction concurrency limits and global FloodWait backoff.
/// </summary>
public sealed class PriorityTransferQueue : ITransferQueue
{
    private readonly TelegramDriveOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ITelegramRateLimiter? _rateLimiter;
    private readonly ILogger<PriorityTransferQueue> _logger;

    private readonly PriorityQueue<QueueItem, (int Priority, long Sequence)> _queue = new();
    private readonly SemaphoreSlim _queueLock = new(1, 1);
    private readonly SemaphoreSlim _itemsAvailable = new(0);
    private readonly SemaphoreSlim _uploadSlots;
    private readonly SemaphoreSlim _downloadSlots;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task[] _workers;

    private long _sequenceCounter;
    private int _pendingCount;
    private DateTimeOffset? _floodWaitUntilUtc;
    private readonly Lock _floodGateLock = new();

    public event EventHandler<TransferProgress>? ProgressChanged;

    public int PendingCount => Volatile.Read(ref _pendingCount);

    public DateTimeOffset? FloodWaitUntilUtc
    {
        get
        {
            lock (_floodGateLock)
            {
                return _floodWaitUntilUtc;
            }
        }
    }

    public PriorityTransferQueue(
        TelegramDriveOptions options,
        ILogger<PriorityTransferQueue> logger,
        TimeProvider? timeProvider = null,
        ITelegramRateLimiter? rateLimiter = null)
    {
        _options = options;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _rateLimiter = rateLimiter;

        int uploads = Math.Max(1, options.MaxConcurrentUploads);
        int downloads = Math.Max(1, options.MaxConcurrentDownloads);
        _uploadSlots = new SemaphoreSlim(uploads, uploads);
        _downloadSlots = new SemaphoreSlim(downloads, downloads);

        int workerCount = uploads + downloads;
        _workers = new Task[workerCount];
        for (int i = 0; i < workerCount; i++)
        {
            _workers[i] = Task.Run(() => WorkerLoopAsync(_disposeCts.Token));
        }
    }

    public Task<T> EnqueueAsync<T>(
        TransferPriority priority,
        TransferDirection direction,
        string description,
        Func<CancellationToken, Task<T>> work,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposeCts.IsCancellationRequested, this);
        ArgumentNullException.ThrowIfNull(work);

        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(ct);
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transferId = Guid.NewGuid();
        var item = new QueueItem(
            transferId,
            priority,
            direction,
            description,
            async token =>
            {
                T result = await work(token).ConfigureAwait(false);
                tcs.TrySetResult(result);
            },
            ex =>
            {
                if (ex is OperationCanceledException oce)
                {
                    tcs.TrySetCanceled(oce.CancellationToken.CanBeCanceled ? oce.CancellationToken : ct);
                }
                else
                {
                    tcs.TrySetException(ex);
                }
            },
            ct);

        EnqueueInternal(item);
        return tcs.Task;
    }

    public Task EnqueueAsync(
        TransferPriority priority,
        TransferDirection direction,
        string description,
        Func<CancellationToken, Task> work,
        CancellationToken ct = default) =>
        EnqueueAsync(
            priority,
            direction,
            description,
            async token =>
            {
                await work(token).ConfigureAwait(false);
                return true;
            },
            ct);

    private void EnqueueInternal(QueueItem item)
    {
        _queueLock.Wait();
        try
        {
            long seq = Interlocked.Increment(ref _sequenceCounter);
            _queue.Enqueue(item, ((int)item.Priority, seq));
            Interlocked.Increment(ref _pendingCount);
        }
        finally
        {
            _queueLock.Release();
        }

        EmitProgress(item, "Queued");
        _itemsAvailable.Release();
    }

    private async Task WorkerLoopAsync(CancellationToken shutdownToken)
    {
        while (!shutdownToken.IsCancellationRequested)
        {
            try
            {
                await _itemsAvailable.WaitAsync(shutdownToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            QueueItem? item;
            await _queueLock.WaitAsync(shutdownToken).ConfigureAwait(false);
            try
            {
                _queue.TryDequeue(out item, out _);
            }
            finally
            {
                _queueLock.Release();
            }

            if (item is null)
            {
                continue;
            }

            try
            {
                await ExecuteItemAsync(item, shutdownToken).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _pendingCount);
            }
        }
    }

    private async Task ExecuteItemAsync(QueueItem item, CancellationToken shutdownToken)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken, item.CancellationToken);
        CancellationToken ct = linkedCts.Token;

        SemaphoreSlim directionSlot = item.Direction == TransferDirection.Upload ? _uploadSlots : _downloadSlots;

        try
        {
            await directionSlot.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException oce)
        {
            item.Fail(oce);
            EmitProgress(item, "Cancelled");
            return;
        }

        try
        {
            int maxRetries = Math.Max(0, _options.MaxFloodWaitRetries);
            for (int attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                await WaitForFloodGateAsync(ct).ConfigureAwait(false);

                try
                {
                    EmitProgress(item, "Running");
                    TelegramRequestPriority reqPriority = item.Priority <= TransferPriority.Interactive
                        ? TelegramRequestPriority.High
                        : TelegramRequestPriority.Normal;
                    using (TelegramPriorityScope.Use(reqPriority))
                    {
                        await item.RunAsync(ct).ConfigureAwait(false);
                    }
                    EmitProgress(item, "Completed");
                    return;
                }
                catch (FloodWaitException fwEx) when (attempt < maxRetries && !ct.IsCancellationRequested)
                {
                    _rateLimiter?.TriggerGlobalPause(fwEx.WaitDuration);
                    DateTimeOffset until = RegisterFloodWait(fwEx.WaitDuration);
                    _logger.LogWarning(
                        "FloodWait hit on '{Description}' (attempt {Attempt}/{Max}); pausing until {Until:O}.",
                        item.Description,
                        attempt + 1,
                        maxRetries,
                        until);
                    EmitProgress(item, $"FloodWait ({fwEx.WaitDuration.TotalSeconds:F1}s)");
                }
            }
        }
        catch (Exception ex)
        {
            item.Fail(ex);
            EmitProgress(item, ex is OperationCanceledException ? "Cancelled" : "Failed");
        }
        finally
        {
            directionSlot.Release();
        }
    }

    private DateTimeOffset RegisterFloodWait(TimeSpan waitDuration)
    {
        DateTimeOffset candidate = _timeProvider.GetUtcNow() + waitDuration + TimeSpan.FromMilliseconds(50);
        lock (_floodGateLock)
        {
            if (!_floodWaitUntilUtc.HasValue || candidate > _floodWaitUntilUtc.Value)
            {
                _floodWaitUntilUtc = candidate;
            }

            return _floodWaitUntilUtc.Value;
        }
    }

    private async Task WaitForFloodGateAsync(CancellationToken ct)
    {
        while (true)
        {
            DateTimeOffset? until;
            lock (_floodGateLock)
            {
                until = _floodWaitUntilUtc;
            }

            if (!until.HasValue)
            {
                return;
            }

            TimeSpan remaining = until.Value - _timeProvider.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                lock (_floodGateLock)
                {
                    if (_floodWaitUntilUtc.HasValue && _floodWaitUntilUtc.Value <= _timeProvider.GetUtcNow())
                    {
                        _floodWaitUntilUtc = null;
                    }
                }
                return;
            }

            await Task.Delay(remaining, _timeProvider, ct).ConfigureAwait(false);
        }
    }

    private void EmitProgress(QueueItem item, string status)
    {
        ProgressChanged?.Invoke(
            this,
            new TransferProgress(
                item.Id,
                item.Direction,
                item.Description,
                0,
                0,
                0,
                item.Priority,
                status));
    }

    public async ValueTask DisposeAsync()
    {
        await _disposeCts.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_workers).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }

        _disposeCts.Dispose();
        _queueLock.Dispose();
        _itemsAvailable.Dispose();
        _uploadSlots.Dispose();
        _downloadSlots.Dispose();
    }

    private sealed class QueueItem(
        Guid id,
        TransferPriority priority,
        TransferDirection direction,
        string description,
        Func<CancellationToken, Task> runAsync,
        Action<Exception> fail,
        CancellationToken cancellationToken)
    {
        public Guid Id { get; } = id;
        public TransferPriority Priority { get; } = priority;
        public TransferDirection Direction { get; } = direction;
        public string Description { get; } = description;
        public Func<CancellationToken, Task> RunAsync { get; } = runAsync;
        public Action<Exception> Fail { get; } = fail;
        public CancellationToken CancellationToken { get; } = cancellationToken;
    }
}
