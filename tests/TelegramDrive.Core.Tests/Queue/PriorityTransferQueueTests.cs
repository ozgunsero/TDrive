using Microsoft.Extensions.Logging.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Domain.Enums;
using TelegramDrive.Core.Queue;
using TelegramDrive.Core.Telegram;
using Xunit;

namespace TelegramDrive.Core.Tests.Queue;

public sealed class PriorityTransferQueueTests
{
    [Fact]
    public async Task HigherPriorityExecutesBeforeLowerPriority_WhenWorkersSaturated()
    {
        var options = new TelegramDriveOptions
        {
            MaxConcurrentDownloads = 1,
            MaxConcurrentUploads = 1
        };
        await using var queue = new PriorityTransferQueue(options, NullLogger<PriorityTransferQueue>.Instance);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executionOrder = new List<string>();
        var orderLock = new Lock();

        // Saturate the single download slot.
        Task blocker = queue.EnqueueAsync(TransferPriority.Normal, TransferDirection.Download, "blocker", async ct =>
        {
            startedFirst.SetResult();
            await gate.Task.WaitAsync(ct);
        });
        await startedFirst.Task;

        Task bg = queue.EnqueueAsync(TransferPriority.Background, TransferDirection.Download, "bg", _ =>
        {
            lock (orderLock) { executionOrder.Add("Background"); }
            return Task.CompletedTask;
        });

        Task stream = queue.EnqueueAsync(TransferPriority.Streaming, TransferDirection.Download, "stream", _ =>
        {
            lock (orderLock) { executionOrder.Add("Streaming"); }
            return Task.CompletedTask;
        });

        gate.SetResult();
        await Task.WhenAll(blocker, bg, stream);

        Assert.Equal(["Streaming", "Background"], executionOrder);
    }

    [Fact]
    public async Task FloodWaitException_PausesAndRetriesAutomatically()
    {
        var options = new TelegramDriveOptions
        {
            MaxConcurrentUploads = 1,
            MaxFloodWaitRetries = 3
        };
        await using var queue = new PriorityTransferQueue(options, NullLogger<PriorityTransferQueue>.Instance);

        int attempts = 0;
        int result = await queue.EnqueueAsync(TransferPriority.Normal, TransferDirection.Upload, "flood-test", _ =>
        {
            attempts++;
            if (attempts == 1)
            {
                throw new FloodWaitException(TimeSpan.FromMilliseconds(50));
            }
            return Task.FromResult(42);
        });

        Assert.Equal(42, result);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task CancelledToken_CancelsQueuedTask()
    {
        var options = new TelegramDriveOptions { MaxConcurrentDownloads = 1 };
        await using var queue = new PriorityTransferQueue(options, NullLogger<PriorityTransferQueue>.Instance);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            queue.EnqueueAsync(TransferPriority.Normal, TransferDirection.Download, "cancelled", _ => Task.FromResult(1), cts.Token));
    }
}
