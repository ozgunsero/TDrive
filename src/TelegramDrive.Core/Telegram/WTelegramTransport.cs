using Microsoft.Extensions.Logging;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Domain.Enums;
using TL;
using WTelegram;

namespace TelegramDrive.Core.Telegram;

/// <summary>
/// MTProto transport implementation powered by WTelegramClient and protected by <see cref="ITelegramRateLimiter"/>.
/// </summary>
public sealed class WTelegramTransport : ITelegramTransport
{
    private readonly TelegramDriveOptions _options;
    private readonly ITelegramRateLimiter _rateLimiter;
    private readonly ILogger<WTelegramTransport> _logger;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    private Client? _client;
    private string? _pendingPhone;

    public WTelegramTransport(
        TelegramDriveOptions options,
        ILogger<WTelegramTransport> logger,
        ITelegramRateLimiter? rateLimiter = null)
    {
        _options = options;
        _logger = logger;
        _rateLimiter = rateLimiter ?? new TelegramRateLimiter(options, Microsoft.Extensions.Logging.Abstractions.NullLogger<TelegramRateLimiter>.Instance);

        Helpers.Log = (lvl, str) =>
        {
            LogLevel mapped = lvl switch
            {
                0 or 1 => LogLevel.Trace,
                2 => LogLevel.Debug,
                3 => LogLevel.Information,
                4 => LogLevel.Warning,
                5 => LogLevel.Error,
                _ => LogLevel.Debug
            };
            _logger.Log(mapped, "[WTelegram] {Message}", str);
        };
    }

    public async Task<AuthState> LoginWithPhoneAsync(string phoneNumber, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(phoneNumber);
        _pendingPhone = phoneNumber.Trim();

        Client client = await EnsureClientAsync(ct).ConfigureAwait(false);
        return await ExecuteRateLimitedAsync(
            TelegramRequestKind.Metadata,
            TelegramRequestPriority.High,
            async _ =>
            {
                string? next = await client.Login(_pendingPhone).ConfigureAwait(false);
                return MapPromptToAuthState(next);
            },
            ct).ConfigureAwait(false);
    }

    public async Task<AuthState> SubmitVerificationCodeAsync(string code, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Client client = await EnsureClientAsync(ct).ConfigureAwait(false);
        return await ExecuteRateLimitedAsync(
            TelegramRequestKind.Metadata,
            TelegramRequestPriority.High,
            async _ =>
            {
                string? next = await client.Login(code.Trim()).ConfigureAwait(false);
                return MapPromptToAuthState(next);
            },
            ct).ConfigureAwait(false);
    }

    public async Task<AuthState> SubmitTwoFactorPasswordAsync(string password, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        Client client = await EnsureClientAsync(ct).ConfigureAwait(false);
        return await ExecuteRateLimitedAsync(
            TelegramRequestKind.Metadata,
            TelegramRequestPriority.High,
            async _ =>
            {
                string? next = await client.Login(password).ConfigureAwait(false);
                return MapPromptToAuthState(next);
            },
            ct).ConfigureAwait(false);
    }

    public async Task<QrLoginToken> ExportQrLoginTokenAsync(CancellationToken ct = default)
    {
        Client client = await EnsureClientAsync(ct).ConfigureAwait(false);
        await client.ConnectAsync().ConfigureAwait(false);

        return await ExecuteRateLimitedAsync(
            TelegramRequestKind.Metadata,
            TelegramRequestPriority.High,
            async _ =>
            {
                Auth_LoginTokenBase res = await client.Auth_ExportLoginToken(
                    _options.ApiId,
                    _options.ApiHash,
                    []).ConfigureAwait(false);

                switch (res)
                {
                    case Auth_LoginToken token:
                        string base64Url = Convert.ToBase64String(token.token)
                            .TrimEnd('=')
                            .Replace('+', '-')
                            .Replace('/', '_');
                        return new QrLoginToken(
                            $"tg://login?token={base64Url}",
                            token.token,
                            token.expires);

                    case Auth_LoginTokenMigrateTo migrate:
                        await client.LoginUserIfNeeded(reloginOnFailedResume: false).ConfigureAwait(false);
                        throw new InvalidOperationException($"DC migration required to DC {migrate.dc_id}.");

                    case Auth_LoginTokenSuccess:
                        return new QrLoginToken(string.Empty, [], DateTime.UtcNow);

                    default:
                        throw new InvalidOperationException($"Unexpected login token response: {res.GetType().Name}");
                }
            },
            ct).ConfigureAwait(false);
    }

    public async Task<bool> IsAuthenticatedAsync(CancellationToken ct = default)
    {
        Client client = await EnsureClientAsync(ct).ConfigureAwait(false);
        if (client.User is not null)
        {
            return true;
        }

        if (!File.Exists(_options.ResolveSessionPath()))
        {
            return false;
        }

        try
        {
            await client.ConnectAsync().ConfigureAwait(false);
            return client.User is not null;
        }
        catch
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<TelegramChannelRef>> GetChannelsAsync(CancellationToken ct = default)
    {
        Client client = await EnsureAuthenticatedClientAsync(ct).ConfigureAwait(false);
        return await ExecuteRateLimitedAsync(
            TelegramRequestKind.Metadata,
            TelegramRequestPriority.High,
            async _ =>
            {
                Messages_Chats chats = await client.Messages_GetAllChats().ConfigureAwait(false);
                var list = new List<TelegramChannelRef>();
                foreach (ChatBase chat in chats.chats.Values)
                {
                    if (chat is Channel ch && ch.IsActive)
                    {
                        list.Add(new TelegramChannelRef(ch.id, ch.access_hash, ch.title));
                    }
                }

                return (IReadOnlyList<TelegramChannelRef>)list;
            },
            ct).ConfigureAwait(false);
    }

    public async Task<TelegramChannelRef> CreatePrivateChannelAsync(string title, string about, CancellationToken ct = default)
    {
        Client client = await EnsureAuthenticatedClientAsync(ct).ConfigureAwait(false);
        return await ExecuteRateLimitedAsync(
            TelegramRequestKind.Metadata,
            TelegramRequestPriority.High,
            async _ =>
            {
                UpdatesBase updates = await client.Channels_CreateChannel(
                    title: title,
                    about: about,
                    broadcast: true).ConfigureAwait(false);

                Channel created = updates.Chats.Values.OfType<Channel>().FirstOrDefault()
                    ?? throw new InvalidOperationException($"Channel '{title}' was not returned in updates.");

                return new TelegramChannelRef(created.id, created.access_hash, created.title);
            },
            ct).ConfigureAwait(false);
    }

    public async Task<long> SendTextMessageAsync(TelegramChannelRef channel, string text, CancellationToken ct = default)
    {
        Client client = await EnsureAuthenticatedClientAsync(ct).ConfigureAwait(false);
        return await ExecuteRateLimitedAsync(
            TelegramRequestKind.Metadata,
            TelegramPriorityScope.Current,
            async _ =>
            {
                var peer = new InputPeerChannel(channel.Id, channel.AccessHash);
                Message msg = await client.SendMessageAsync(peer, text).ConfigureAwait(false);
                return (long)msg.id;
            },
            ct).ConfigureAwait(false);
    }

    public async Task<long> UploadDocumentAsync(
        TelegramChannelRef channel,
        Stream content,
        string fileName,
        string? caption = null,
        Action<long, long>? progress = null,
        CancellationToken ct = default)
    {
        Client client = await EnsureAuthenticatedClientAsync(ct).ConfigureAwait(false);
        long initialPosition = content.CanSeek ? content.Position : 0;

        return await ExecuteRateLimitedAsync(
            TelegramRequestKind.ChunkTransfer,
            TelegramPriorityScope.Current,
            async _ =>
            {
                if (content.CanSeek)
                {
                    content.Position = initialPosition;
                }

                long totalLength = content.CanSeek ? content.Length - initialPosition : 0;
                InputFileBase uploadedFile = await client.UploadFileAsync(
                    content,
                    fileName,
                    progress is null
                        ? null
                        : (transmitted, total) => progress(transmitted, total > 0 ? total : totalLength)).ConfigureAwait(false);

                var peer = new InputPeerChannel(channel.Id, channel.AccessHash);
                Message msg = await client.SendMediaAsync(
                    peer,
                    caption ?? string.Empty,
                    uploadedFile,
                    mimeType: "application/octet-stream").ConfigureAwait(false);

                return (long)msg.id;
            },
            ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TelegramMessageEnvelope>> GetMessagesAfterAsync(
        TelegramChannelRef channel,
        long minMessageId,
        int limit = 100,
        CancellationToken ct = default)
    {
        Client client = await EnsureAuthenticatedClientAsync(ct).ConfigureAwait(false);
        return await ExecuteRateLimitedAsync(
            TelegramRequestKind.Metadata,
            TelegramPriorityScope.Current,
            async _ =>
            {
                var peer = new InputPeerChannel(channel.Id, channel.AccessHash);
                Messages_MessagesBase history = await client.Messages_GetHistory(
                    peer: peer,
                    min_id: (int)minMessageId,
                    limit: limit).ConfigureAwait(false);

                var results = new List<TelegramMessageEnvelope>();
                foreach (MessageBase mb in history.Messages)
                {
                    if (mb is Message m && m.id > minMessageId)
                    {
                        results.Add(ToEnvelope(m));
                    }
                }

                results.Sort((a, b) => a.MessageId.CompareTo(b.MessageId));
                return (IReadOnlyList<TelegramMessageEnvelope>)results;
            },
            ct).ConfigureAwait(false);
    }

    public async Task<TelegramMessageEnvelope?> GetPinnedMessageAsync(TelegramChannelRef channel, CancellationToken ct = default)
    {
        Client client = await EnsureAuthenticatedClientAsync(ct).ConfigureAwait(false);
        return await ExecuteRateLimitedAsync(
            TelegramRequestKind.Metadata,
            TelegramRequestPriority.High,
            async _ =>
            {
                var inputChannel = new InputChannel(channel.Id, channel.AccessHash);
                Messages_ChatFull full = await client.Channels_GetFullChannel(inputChannel).ConfigureAwait(false);
                if (full.full_chat is ChannelFull cf && cf.pinned_msg_id > 0)
                {
                    Messages_MessagesBase msgs = await client.Channels_GetMessages(
                        inputChannel,
                        new InputMessageID { id = cf.pinned_msg_id }).ConfigureAwait(false);

                    Message? pinned = msgs.Messages.OfType<Message>().FirstOrDefault();
                    return pinned is null ? null : ToEnvelope(pinned);
                }

                return null;
            },
            ct).ConfigureAwait(false);
    }

    public async Task PinMessageAsync(TelegramChannelRef channel, long messageId, CancellationToken ct = default)
    {
        Client client = await EnsureAuthenticatedClientAsync(ct).ConfigureAwait(false);
        await ExecuteRateLimitedAsync(
            TelegramRequestKind.Metadata,
            TelegramRequestPriority.Normal,
            async _ =>
            {
                var peer = new InputPeerChannel(channel.Id, channel.AccessHash);
                await client.Messages_UpdatePinnedMessage(
                    peer: peer,
                    id: (int)messageId,
                    silent: true).ConfigureAwait(false);
                return true;
            },
            ct).ConfigureAwait(false);
    }

    public async Task DownloadDocumentAsync(
        TelegramChannelRef channel,
        long messageId,
        Stream destination,
        Action<long, long>? progress = null,
        CancellationToken ct = default)
    {
        Client client = await EnsureAuthenticatedClientAsync(ct).ConfigureAwait(false);
        long initialPosition = destination.CanSeek ? destination.Position : 0;

        await ExecuteRateLimitedAsync(
            TelegramRequestKind.ChunkTransfer,
            TelegramPriorityScope.Current,
            async _ =>
            {
                if (destination.CanSeek)
                {
                    destination.SetLength(initialPosition);
                    destination.Position = initialPosition;
                }

                var inputChannel = new InputChannel(channel.Id, channel.AccessHash);
                Messages_MessagesBase msgs = await client.Channels_GetMessages(
                    inputChannel,
                    new InputMessageID { id = (int)messageId }).ConfigureAwait(false);

                Message? msg = msgs.Messages.OfType<Message>().FirstOrDefault();
                if (msg?.media is not MessageMediaDocument { document: Document doc })
                {
                    throw new FileNotFoundException($"Document message {messageId} not found in channel {channel.Id}.");
                }

                await client.DownloadFileAsync(
                    doc,
                    destination,
                    progress: progress is null ? null : (transmitted, total) => progress(transmitted, total)).ConfigureAwait(false);

                return true;
            },
            ct).ConfigureAwait(false);
    }

    public async Task<byte[]> DownloadDocumentBytesAsync(TelegramChannelRef channel, long messageId, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await DownloadDocumentAsync(channel, messageId, ms, ct: ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    public ValueTask DisposeAsync()
    {
        _client?.Dispose();
        _initLock.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<Client> EnsureClientAsync(CancellationToken ct)
    {
        if (_client is not null)
        {
            return _client;
        }

        await _initLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_client is not null)
            {
                return _client;
            }

            if (_options.ApiId <= 0 || string.IsNullOrWhiteSpace(_options.ApiHash))
            {
                throw new InvalidOperationException("Telegram ApiId and ApiHash must be configured before connecting.");
            }

            string sessionPath = _options.ResolveSessionPath();
            string? dir = Path.GetDirectoryName(sessionPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var client = new Client(what => what switch
            {
                "api_id" => _options.ApiId.ToString(),
                "api_hash" => _options.ApiHash,
                "session_pathname" => sessionPath,
                "phone_number" => _pendingPhone,
                _ => null
            });

            // Let WTelegramClient handle brief waits (< FloodRetryThresholdSeconds, default 60s) internally;
            // longer waits surface as RpcException and trigger our global circuit breaker + UI countdown.
            client.FloodRetryThreshold = Math.Max(0, _options.FloodRetryThresholdSeconds);
            _client = client;
            return client;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task<Client> EnsureAuthenticatedClientAsync(CancellationToken ct)
    {
        Client client = await EnsureClientAsync(ct).ConfigureAwait(false);
        if (client.User is null)
        {
            await client.ConnectAsync().ConfigureAwait(false);
        }

        if (client.User is null)
        {
            throw new InvalidOperationException("Telegram client is not authenticated.");
        }

        return client;
    }

    private async Task<T> ExecuteRateLimitedAsync<T>(
        TelegramRequestKind kind,
        TelegramRequestPriority priority,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct)
    {
        try
        {
            return await _rateLimiter.ExecuteAsync(kind, priority, action, ct).ConfigureAwait(false);
        }
        catch (RpcException ex) when (TelegramRateLimiter.TryExtractFloodWait(ex, out TimeSpan wait))
        {
            throw new FloodWaitException(wait, ex.Message, ex);
        }
    }

    private static AuthState MapPromptToAuthState(string? nextPrompt) => nextPrompt switch
    {
        null => AuthState.Authenticated,
        "verification_code" => AuthState.AwaitingVerificationCode,
        "password" => AuthState.AwaitingTwoFactorPassword,
        _ => AuthState.NotAuthenticated
    };

    private static TelegramMessageEnvelope ToEnvelope(Message m)
    {
        bool hasDoc = m.media is MessageMediaDocument { document: Document };
        string? fileName = null;
        long docSize = 0;
        if (m.media is MessageMediaDocument { document: Document doc })
        {
            docSize = doc.size;
            fileName = doc.Filename;
        }

        return new TelegramMessageEnvelope(
            m.id,
            m.date,
            m.message,
            hasDoc,
            fileName,
            docSize);
    }
}
