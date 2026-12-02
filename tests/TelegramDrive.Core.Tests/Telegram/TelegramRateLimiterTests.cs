using Microsoft.Extensions.Logging.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Domain.Enums;
using TelegramDrive.Core.Telegram;
using Xunit;

namespace TelegramDrive.Core.Tests.Telegram;

public sealed class TelegramRateLimiterTests
{
    [Fact]
    public async Task ChunkTransferConcurrencyLimiter_CapsConcurrentTransfersAtTwo()
    {
        var options = new TelegramDriveOptions
        {
            MaxConcurrentTransfers = 2,
            MinMetadataIntervalMs = 0,
            MetadataJitterMaxMs = 0
        };

        await using var limiter = new TelegramRateLimiter(options, NullLogger<TelegramRateLimiter>.Instance);

        int currentConcurrent = 0;
        int maxObservedConcurrent = 0;

        Task[] tasks = Enumerable.Range(0, 6).Select(_ =>
            limiter.ExecuteAsync(TelegramRequestKind.ChunkTransfer, TelegramRequestPriority.Normal, async ct =>
            {
                int now = Interlocked.Increment(ref currentConcurrent);
                UpdateMax(ref maxObservedConcurrent, now);
                await Task.Delay(60, ct);
                Interlocked.Decrement(ref currentConcurrent);
            })).ToArray();

        await Task.WhenAll(tasks);

        Assert.Equal(2, maxObservedConcurrent);
    }

    [Fact]
    public async Task MetadataPacing_EnforcesMinimumIntervalBetweenConsecutiveCalls()
    {
        var options = new TelegramDriveOptions
        {
            MinMetadataIntervalMs = 120,
            MetadataJitterMaxMs = 0
        };

        await using var limiter = new TelegramRateLimiter(options, NullLogger<TelegramRateLimiter>.Instance);

        var timestamps = new List<long>();
        for (int i = 0; i < 4; i++)
        {
            await limiter.ExecuteAsync(TelegramRequestKind.Metadata, TelegramRequestPriority.High, _ =>
            {
                timestamps.Add(Environment.TickCount64);
                return Task.CompletedTask;
            });
        }

        long totalElapsed = timestamps[^1] - timestamps[0];
        Assert.True(totalElapsed >= 300, $"Expected >= 300ms across 3 intervals of 120ms, got {totalElapsed}ms.");
    }

    [Fact]
    public async Task HighPriorityTransfers_ExecuteBeforeNormalPriorityWhenSaturated()
    {
        var options = new TelegramDriveOptions
        {
            MaxConcurrentTransfers = 1,
            MinMetadataIntervalMs = 0,
            MetadataJitterMaxMs = 0
        };

        await using var limiter = new TelegramRateLimiter(options, NullLogger<TelegramRateLimiter>.Instance);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        var orderLock = new Lock();

        Task blocker = limiter.ExecuteAsync(TelegramRequestKind.ChunkTransfer, TelegramRequestPriority.Normal, async ct =>
        {
            started.SetResult();
            await gate.Task.WaitAsync(ct);
        });
        await started.Task;

        Task normalTask = limiter.ExecuteAsync(TelegramRequestKind.ChunkTransfer, TelegramRequestPriority.Normal, _ =>
        {
            lock (orderLock) { order.Add("Normal"); }
            return Task.CompletedTask;
        });

        Task highTask = limiter.ExecuteAsync(TelegramRequestKind.ChunkTransfer, TelegramRequestPriority.High, _ =>
        {
            lock (orderLock) { order.Add("High"); }
            return Task.CompletedTask;
        });

        gate.SetResult();
        await Task.WhenAll(blocker, normalTask, highTask);

        Assert.Equal(["High", "Normal"], order);
    }

    [Fact]
    public async Task FloodWait_PausesAllThreads_EmitsStatusCountdown_AndRetriesAutomatically()
    {
        var options = new TelegramDriveOptions
        {
            MaxConcurrentTransfers = 2,
            MinMetadataIntervalMs = 0,
            MetadataJitterMaxMs = 0,
            FloodWaitSafetyBufferSeconds = 0,
            MaxFloodWaitRetries = 3
        };

        await using var limiter = new TelegramRateLimiter(options, NullLogger<TelegramRateLimiter>.Instance);

        var statusEvents = new List<(bool IsPaused, int Seconds)>();
        var statusLock = new Lock();
        limiter.OnRateLimitStatusChanged += (paused, secs) =>
        {
            lock (statusLock) { statusEvents.Add((paused, secs)); }
        };

        int attempts = 0;
        var floodTriggered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> failingTask = limiter.ExecuteAsync(TelegramRequestKind.ChunkTransfer, TelegramRequestPriority.Normal, _ =>
        {
            int attempt = Interlocked.Increment(ref attempts);
            if (attempt == 1)
            {
                floodTriggered.TrySetResult();
                throw new FloodWaitException(TimeSpan.FromMilliseconds(350));
            }
            return Task.FromResult(99);
        });

        await floodTriggered.Task;

        // A concurrent metadata call on another thread must wait until the global pause expires.
        long beforeOther = Environment.TickCount64;
        string otherResult = await limiter.ExecuteAsync(TelegramRequestKind.Metadata, TelegramRequestPriority.High, _ => Task.FromResult("ok"));
        long otherElapsed = Environment.TickCount64 - beforeOther;

        int retriedResult = await failingTask;

        Assert.Equal(99, retriedResult);
        Assert.Equal("ok", otherResult);
        Assert.Equal(2, attempts);
        Assert.True(otherElapsed >= 250, $"Expected global pause to delay concurrent request, got {otherElapsed}ms.");

        lock (statusLock)
        {
            Assert.Contains(statusEvents, e => e.IsPaused && e.Seconds >= 1);
            Assert.Equal((false, 0), statusEvents[^1]);
        }
    }

    private static void UpdateMax(ref int target, int value)
    {
        int current;
        do
        {
            current = Volatile.Read(ref target);
            if (value <= current) return;
        } while (Interlocked.CompareExchange(ref target, value, current) != current);
    }
}
