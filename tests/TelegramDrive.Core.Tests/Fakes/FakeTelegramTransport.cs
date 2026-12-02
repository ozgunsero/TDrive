using System.Collections.Concurrent;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Domain.Enums;
using TelegramDrive.Core.Telegram;

namespace TelegramDrive.Core.Tests.Fakes;

/// <summary>
/// Thread-safe in-memory ITelegramTransport simulating channels, messages, pinned snapshots, and FloodWait faults.
/// </summary>
public sealed class FakeTelegramTransport : ITelegramTransport
{
    private sealed class ChannelBucket
    {
        public required TelegramChannelRef Ref { get; init; }
        public long NextMessageId;
        public long? PinnedMessageId;
        public readonly List<StoredMessage> Messages = [];
        public readonly Lock Sync = new();
    }

    public sealed record StoredMessage(
        long MessageId,
        DateTime DateUtc,
        string? Text,
        bool HasDocument,
        string? DocumentFileName,
        byte[]? DocumentBytes);

    private readonly ConcurrentDictionary<long, ChannelBucket> _channels = new();
    private readonly ConcurrentQueue<TimeSpan> _pendingFloodWaits = new();
    private long _nextChannelId = 1000;

    public bool Authenticated { get; set; } = true;
    public int UploadDocumentCallCount => Volatile.Read(ref _uploadDocCount);
    public int DownloadDocumentCallCount => Volatile.Read(ref _downloadDocCount);

    private int _uploadDocCount;
    private int _downloadDocCount;

    public void EnqueueFloodWait(TimeSpan duration) => _pendingFloodWaits.Enqueue(duration);

    public IReadOnlyList<StoredMessage> GetAllStoredMessages(long channelId)
    {
        if (!_channels.TryGetValue(channelId, out ChannelBucket? bucket))
        {
            return [];
        }

        lock (bucket.Sync)
        {
            return [.. bucket.Messages];
        }
    }

    public Task<AuthState> LoginWithPhoneAsync(string phoneNumber, CancellationToken ct = default)
        => Task.FromResult(AuthState.AwaitingVerificationCode);

    public Task<AuthState> SubmitVerificationCodeAsync(string code, CancellationToken ct = default)
        => Task.FromResult(AuthState.Authenticated);

    public Task<AuthState> SubmitTwoFactorPasswordAsync(string password, CancellationToken ct = default)
    {
        Authenticated = true;
        return Task.FromResult(AuthState.Authenticated);
    }

    public Task<QrLoginToken> ExportQrLoginTokenAsync(CancellationToken ct = default)
        => Task.FromResult(new QrLoginToken("tg://login?token=fake", [1, 2, 3], DateTime.UtcNow.AddMinutes(5)));

    public Task<bool> IsAuthenticatedAsync(CancellationToken ct = default)
        => Task.FromResult(Authenticated);

    public Task<IReadOnlyList<TelegramChannelRef>> GetChannelsAsync(CancellationToken ct = default)
    {
        ThrowIfFloodWait();
        IReadOnlyList<TelegramChannelRef> list = _channels.Values.Select(b => b.Ref).ToList();
        return Task.FromResult(list);
    }

    public Task<TelegramChannelRef> CreatePrivateChannelAsync(string title, string about, CancellationToken ct = default)
    {
        ThrowIfFloodWait();
        long id = Interlocked.Increment(ref _nextChannelId);
        var chRef = new TelegramChannelRef(id, id * 97, title);
        _channels[id] = new ChannelBucket { Ref = chRef };
        return Task.FromResult(chRef);
    }

    public Task<long> SendTextMessageAsync(TelegramChannelRef channel, string text, CancellationToken ct = default)
    {
        ThrowIfFloodWait();
        ChannelBucket bucket = GetBucket(channel.Id);
        lock (bucket.Sync)
        {
            long msgId = ++bucket.NextMessageId;
            bucket.Messages.Add(new StoredMessage(msgId, DateTime.UtcNow, text, false, null, null));
            return Task.FromResult(msgId);
        }
    }

    public async Task<long> UploadDocumentAsync(
        TelegramChannelRef channel,
        Stream content,
        string fileName,
        string? caption = null,
        Action<long, long>? progress = null,
        CancellationToken ct = default)
    {
        ThrowIfFloodWait();
        Interlocked.Increment(ref _uploadDocCount);

        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct).ConfigureAwait(false);
        byte[] bytes = ms.ToArray();
        progress?.Invoke(bytes.Length, bytes.Length);

        ChannelBucket bucket = GetBucket(channel.Id);
        lock (bucket.Sync)
        {
            long msgId = ++bucket.NextMessageId;
            bucket.Messages.Add(new StoredMessage(msgId, DateTime.UtcNow, caption, true, fileName, bytes));
            return msgId;
        }
    }

    public Task<IReadOnlyList<TelegramMessageEnvelope>> GetMessagesAfterAsync(
        TelegramChannelRef channel,
        long minMessageId,
        int limit = 100,
        CancellationToken ct = default)
    {
        ThrowIfFloodWait();
        ChannelBucket bucket = GetBucket(channel.Id);
        lock (bucket.Sync)
        {
            IReadOnlyList<TelegramMessageEnvelope> result = bucket.Messages
                .Where(m => m.MessageId > minMessageId)
                .OrderBy(m => m.MessageId)
                .Take(limit)
                .Select(ToEnvelope)
                .ToList();
            return Task.FromResult(result);
        }
    }

    public Task<TelegramMessageEnvelope?> GetPinnedMessageAsync(TelegramChannelRef channel, CancellationToken ct = default)
    {
        ThrowIfFloodWait();
        ChannelBucket bucket = GetBucket(channel.Id);
        lock (bucket.Sync)
        {
            if (!bucket.PinnedMessageId.HasValue)
            {
                return Task.FromResult<TelegramMessageEnvelope?>(null);
            }

            StoredMessage? msg = bucket.Messages.FirstOrDefault(m => m.MessageId == bucket.PinnedMessageId.Value);
            return Task.FromResult(msg is null ? null : ToEnvelope(msg));
        }
    }

    public Task PinMessageAsync(TelegramChannelRef channel, long messageId, CancellationToken ct = default)
    {
        ThrowIfFloodWait();
        ChannelBucket bucket = GetBucket(channel.Id);
        lock (bucket.Sync)
        {
            bucket.PinnedMessageId = messageId;
            return Task.CompletedTask;
        }
    }

    public async Task DownloadDocumentAsync(
        TelegramChannelRef channel,
        long messageId,
        Stream destination,
        Action<long, long>? progress = null,
        CancellationToken ct = default)
    {
        byte[] bytes = await DownloadDocumentBytesAsync(channel, messageId, ct).ConfigureAwait(false);
        await destination.WriteAsync(bytes, ct).ConfigureAwait(false);
        progress?.Invoke(bytes.Length, bytes.Length);
    }

    public Task<byte[]> DownloadDocumentBytesAsync(TelegramChannelRef channel, long messageId, CancellationToken ct = default)
    {
        ThrowIfFloodWait();
        Interlocked.Increment(ref _downloadDocCount);

        ChannelBucket bucket = GetBucket(channel.Id);
        lock (bucket.Sync)
        {
            StoredMessage? msg = bucket.Messages.FirstOrDefault(m => m.MessageId == messageId && m.HasDocument);
            if (msg?.DocumentBytes is null)
            {
                throw new FileNotFoundException($"Document message {messageId} not found.");
            }

            return Task.FromResult<byte[]>([.. msg.DocumentBytes]);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void ThrowIfFloodWait()
    {
        if (_pendingFloodWaits.TryDequeue(out TimeSpan wait))
        {
            throw new FloodWaitException(wait);
        }
    }

    private ChannelBucket GetBucket(long channelId)
        => _channels.TryGetValue(channelId, out ChannelBucket? bucket)
            ? bucket
            : throw new InvalidOperationException($"Channel {channelId} does not exist.");

    private static TelegramMessageEnvelope ToEnvelope(StoredMessage m)
        => new(m.MessageId, m.DateUtc, m.Text, m.HasDocument, m.DocumentFileName, m.DocumentBytes?.Length ?? 0);
}
