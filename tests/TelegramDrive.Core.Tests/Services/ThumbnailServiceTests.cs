using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Crypto;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Persistence;
using TelegramDrive.Core.Queue;
using TelegramDrive.Core.Services;
using TelegramDrive.Core.Telegram;
using TelegramDrive.Core.Tests.Fakes;
using Xunit;

namespace TelegramDrive.Core.Tests.Services;

public sealed class ThumbnailServiceTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"td_thumb_test_{Guid.NewGuid():N}");
    private SqliteDriveRepository _repo = null!;
    private PriorityTransferQueue _queue = null!;
    private ThumbnailService _service = null!;
    private TelegramChannelSet _channels = null!;
    private byte[] _masterKey = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        var options = new TelegramDriveOptions
        {
            DataDirectory = _tempDir,
            ThumbnailMaxDimension = 320,
            ThumbnailTargetMaxBytes = 20 * 1024,
            Argon2 = new Argon2Options { MemorySizeKb = 1024, Iterations = 1, DegreeOfParallelism = 1 }
        };

        _repo = new SqliteDriveRepository(options);
        await _repo.InitializeAsync();
        var transport = new FakeTelegramTransport();
        _queue = new PriorityTransferQueue(options, NullLogger<PriorityTransferQueue>.Instance);
        var crypto = new AesGcmCryptoService(options);
        _service = new ThumbnailService(transport, _queue, crypto, options);

        var provisioner = new TelegramChannelProvisioner(transport, _repo, NullLogger<TelegramChannelProvisioner>.Instance);
        _channels = await provisioner.EnsureProvisionedAsync();
        _masterKey = crypto.DeriveMasterKey("ThumbPass!", crypto.GenerateSalt());
    }

    public async Task DisposeAsync()
    {
        await _queue.DisposeAsync();
        await _repo.DisposeAsync();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task GenerateAndRoundTripEncryptedWebpThumbnail_FitsWithin20Kb()
    {
        byte[] pngBytes = CreateSyntheticPng(1200, 800);

        using var genStream = new MemoryStream(pngBytes);
        byte[] webp = _service.GenerateWebpThumbnail(genStream);

        Assert.NotEmpty(webp);
        Assert.True(webp.Length <= 20 * 1024, $"Expected <= 20480 bytes, got {webp.Length}");

        using (SKBitmap decoded = SKBitmap.Decode(webp))
        {
            Assert.NotNull(decoded);
            Assert.True(Math.Max(decoded.Width, decoded.Height) <= 320);
        }

        using var uploadStream = new MemoryStream(pngBytes);
        long msgId = await _service.UploadThumbnailAsync(uploadStream, _channels, _masterKey);
        byte[] downloaded = await _service.DownloadThumbnailAsync(msgId, _channels, _masterKey);

        Assert.Equal(webp, downloaded);
    }

    private static byte[] CreateSyntheticPng(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.DarkSlateBlue);

        using var paint = new SKPaint { IsAntialias = true };
        var rng = new Random(42);
        for (int i = 0; i < 60; i++)
        {
            paint.Color = new SKColor((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256));
            canvas.DrawCircle(rng.Next(width), rng.Next(height), rng.Next(20, 120), paint);
        }

        using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
