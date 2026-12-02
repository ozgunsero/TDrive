using TelegramDrive.Core.Domain.Entities;

namespace TelegramDrive.Core.Abstractions;

/// <summary>
/// Generates compact WebP thumbnails (15-20 KB target) and stores/retrieves them encrypted in #TelegramDrive-Thumbs.
/// </summary>
public interface IThumbnailService
{
    byte[] GenerateWebpThumbnail(Stream imageStream);

    Task<long> UploadThumbnailAsync(
        Stream imageStream,
        TelegramChannelSet channels,
        byte[] masterKey,
        CancellationToken ct = default);

    Task<byte[]> DownloadThumbnailAsync(
        long thumbMsgId,
        TelegramChannelSet channels,
        byte[] masterKey,
        CancellationToken ct = default);
}
