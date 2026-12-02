using TelegramDrive.Core.Domain.Enums;

namespace TelegramDrive.Core.Abstractions;

public sealed record TelegramChannelRef(long Id, long AccessHash, string Title);

public sealed record TelegramMessageEnvelope(
    long MessageId,
    DateTime DateUtc,
    string? Text,
    bool HasDocument,
    string? DocumentFileName,
    long DocumentSize);

public sealed record QrLoginToken(
    string LoginUrl,
    byte[] TokenBytes,
    DateTime ExpiresUtc);

/// <summary>
/// Abstraction over the MTProto Telegram transport (implemented via WTelegramClient or in-memory test double).
/// </summary>
public interface ITelegramTransport : IAsyncDisposable
{
    Task<AuthState> LoginWithPhoneAsync(string phoneNumber, CancellationToken ct = default);

    Task<AuthState> SubmitVerificationCodeAsync(string code, CancellationToken ct = default);

    Task<AuthState> SubmitTwoFactorPasswordAsync(string password, CancellationToken ct = default);

    Task<QrLoginToken> ExportQrLoginTokenAsync(CancellationToken ct = default);

    Task<bool> IsAuthenticatedAsync(CancellationToken ct = default);

    Task<IReadOnlyList<TelegramChannelRef>> GetChannelsAsync(CancellationToken ct = default);

    Task<TelegramChannelRef> CreatePrivateChannelAsync(string title, string about, CancellationToken ct = default);

    Task<long> SendTextMessageAsync(TelegramChannelRef channel, string text, CancellationToken ct = default);

    Task<long> UploadDocumentAsync(
        TelegramChannelRef channel,
        Stream content,
        string fileName,
        string? caption = null,
        Action<long, long>? progress = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<TelegramMessageEnvelope>> GetMessagesAfterAsync(
        TelegramChannelRef channel,
        long minMessageId,
        int limit = 100,
        CancellationToken ct = default);

    Task<TelegramMessageEnvelope?> GetPinnedMessageAsync(TelegramChannelRef channel, CancellationToken ct = default);

    Task PinMessageAsync(TelegramChannelRef channel, long messageId, CancellationToken ct = default);

    Task DownloadDocumentAsync(
        TelegramChannelRef channel,
        long messageId,
        Stream destination,
        Action<long, long>? progress = null,
        CancellationToken ct = default);

    Task<byte[]> DownloadDocumentBytesAsync(TelegramChannelRef channel, long messageId, CancellationToken ct = default);
}
