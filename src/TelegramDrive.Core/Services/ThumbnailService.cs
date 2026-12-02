using SkiaSharp;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Domain.Enums;

namespace TelegramDrive.Core.Services;

/// <summary>
/// Generates compact WebP thumbnails via SkiaSharp (target 15-20 KB) and encrypts them in #TelegramDrive-Thumbs.
/// </summary>
public sealed class ThumbnailService : IThumbnailService
{
    private static readonly byte[] ThumbAad = "TDTHUMB-V1"u8.ToArray();
    private static readonly int[] QualitySteps = [75, 60, 45, 30, 20];

    private readonly ITelegramTransport _transport;
    private readonly ITransferQueue _queue;
    private readonly ICryptoService _crypto;
    private readonly TelegramDriveOptions _options;

    public ThumbnailService(
        ITelegramTransport transport,
        ITransferQueue queue,
        ICryptoService crypto,
        TelegramDriveOptions options)
    {
        _transport = transport;
        _queue = queue;
        _crypto = crypto;
        _options = options;
    }

    public byte[] GenerateWebpThumbnail(Stream imageStream)
    {
        ArgumentNullException.ThrowIfNull(imageStream);

        using SKBitmap source = SKBitmap.Decode(imageStream)
            ?? throw new InvalidDataException("Unable to decode image stream for thumbnail generation.");

        int maxDim = Math.Max(64, _options.ThumbnailMaxDimension);
        int targetMaxBytes = Math.Max(4096, _options.ThumbnailTargetMaxBytes);

        (int targetW, int targetH) = ComputeTargetSize(source.Width, source.Height, maxDim);
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);

        using SKBitmap initialResized = ResizeIfNeeded(source, targetW, targetH, sampling);
        SKBitmap current = initialResized;
        bool ownsCurrent = false;

        try
        {
            byte[]? lastEncoded = null;
            for (int scaleAttempt = 0; scaleAttempt < 3; scaleAttempt++)
            {
                foreach (int quality in QualitySteps)
                {
                    using SKData data = current.Encode(SKEncodedImageFormat.Webp, quality)
                        ?? throw new InvalidOperationException("SkiaSharp failed to encode WebP thumbnail.");
                    lastEncoded = data.ToArray();
                    if (lastEncoded.Length <= targetMaxBytes)
                    {
                        return lastEncoded;
                    }
                }

                // Scale down further if image noise kept WebP above targetMaxBytes.
                int nextW = Math.Max(32, (int)(current.Width * 0.75));
                int nextH = Math.Max(32, (int)(current.Height * 0.75));
                SKBitmap smaller = current.Resize(new SKImageInfo(nextW, nextH), sampling)
                    ?? throw new InvalidOperationException("SkiaSharp failed to downscale thumbnail.");

                if (ownsCurrent)
                {
                    current.Dispose();
                }

                current = smaller;
                ownsCurrent = true;
            }

            return lastEncoded ?? throw new InvalidOperationException("Failed to generate WebP thumbnail.");
        }
        finally
        {
            if (ownsCurrent)
            {
                current.Dispose();
            }
        }
    }

    public async Task<long> UploadThumbnailAsync(
        Stream imageStream,
        TelegramChannelSet channels,
        byte[] masterKey,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(masterKey);

        byte[] webpBytes = GenerateWebpThumbnail(imageStream);
        byte[] encrypted = _crypto.EncryptPayload(webpBytes, masterKey, ThumbAad);
        string fileName = $"{Guid.NewGuid():N}.tdt";
        var thumbsChannel = new TelegramChannelRef(channels.ThumbsChannelId, channels.ThumbsAccessHash, TelegramChannelSet.ThumbsChannelTitle);

        return await _queue.EnqueueAsync(
            TransferPriority.Interactive,
            TransferDirection.Upload,
            $"Thumbnail {fileName}",
            async token =>
            {
                using var ms = new MemoryStream(encrypted, writable: false);
                return await _transport.UploadDocumentAsync(thumbsChannel, ms, fileName, ct: token).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    public async Task<byte[]> DownloadThumbnailAsync(
        long thumbMsgId,
        TelegramChannelSet channels,
        byte[] masterKey,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(masterKey);

        var thumbsChannel = new TelegramChannelRef(channels.ThumbsChannelId, channels.ThumbsAccessHash, TelegramChannelSet.ThumbsChannelTitle);
        byte[] encrypted = await _queue.EnqueueAsync(
            TransferPriority.Interactive,
            TransferDirection.Download,
            $"Thumbnail #{thumbMsgId}",
            token => _transport.DownloadDocumentBytesAsync(thumbsChannel, thumbMsgId, token),
            ct).ConfigureAwait(false);

        return _crypto.DecryptPayload(encrypted, masterKey, ThumbAad);
    }

    private static (int Width, int Height) ComputeTargetSize(int width, int height, int maxDim)
    {
        if (width <= maxDim && height <= maxDim)
        {
            return (width, height);
        }

        double scale = Math.Min((double)maxDim / width, (double)maxDim / height);
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    private static SKBitmap ResizeIfNeeded(SKBitmap source, int targetW, int targetH, SKSamplingOptions sampling)
    {
        if (source.Width == targetW && source.Height == targetH)
        {
            return source.Copy();
        }

        return source.Resize(new SKImageInfo(targetW, targetH), sampling)
            ?? throw new InvalidOperationException("SkiaSharp failed to resize thumbnail.");
    }
}
