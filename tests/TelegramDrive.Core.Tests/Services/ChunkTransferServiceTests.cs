using Microsoft.Extensions.Logging.Abstractions;
using TelegramDrive.Core.Abstractions;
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

public sealed class ChunkTransferServiceTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"td_chunk_test_{Guid.NewGuid():N}");
    private SqliteDriveRepository _repo = null!;
    private PriorityTransferQueue _queue = null!;
    private FakeTelegramTransport _transport = null!;
    private AesGcmCryptoService _crypto = null!;
    private ChunkTransferService _service = null!;
    private TelegramChannelSet _channels = null!;
    private byte[] _masterKey = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        var options = new TelegramDriveOptions
        {
            DataDirectory = _tempDir,
            ChunkSizeBytes = 64 * 1024, // 64 KB chunks for fast multi-chunk tests
            Argon2 = new Argon2Options { MemorySizeKb = 1024, Iterations = 1, DegreeOfParallelism = 1 }
        };

        _repo = new SqliteDriveRepository(options);
        await _repo.InitializeAsync();
        _transport = new FakeTelegramTransport();
        _queue = new PriorityTransferQueue(options, NullLogger<PriorityTransferQueue>.Instance);
        _crypto = new AesGcmCryptoService(options);
        _service = new ChunkTransferService(_transport, _queue, _crypto, _repo, options);

        var provisioner = new TelegramChannelProvisioner(_transport, _repo, NullLogger<TelegramChannelProvisioner>.Instance);
        _channels = await provisioner.EnsureProvisionedAsync();
        _masterKey = _crypto.DeriveMasterKey("ChunkPass!", _crypto.GenerateSalt());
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
    public async Task MultiChunkUploadDownloadAndDeduplication_WorkCorrectly()
    {
        byte[] payload = RandomData(200 * 1024); // 4 chunks (64 + 64 + 64 + 8 KB)

        using var upStream1 = new MemoryStream(payload);
        ChunkUploadResult result1 = await _service.UploadFileContentAsync(upStream1, payload.Length, _channels, _masterKey);

        Assert.False(result1.WasDeduplicated);
        Assert.Equal(4, result1.Chunks.Count);
        Assert.Equal(4, _transport.UploadDocumentCallCount);

        // Verify vault filenames use random UUIDs (.tdc), never original file names.
        IReadOnlyList<FakeTelegramTransport.StoredMessage> vaultMsgs = _transport.GetAllStoredMessages(_channels.VaultChannelId);
        Assert.All(vaultMsgs, m => Assert.EndsWith(".tdc", m.DocumentFileName));

        var node1 = new DriveNode
        {
            Id = Guid.CreateVersion7(),
            Name = "video.bin",
            IsFolder = false,
            Size = result1.TotalSize,
            ContentHash = result1.ContentHash,
            EncryptionKey = result1.WrappedDek,
            LastMsgId = 1
        };
        await _repo.UpsertNodeAsync(node1, ToChunks(node1.Id, result1.Chunks));

        // Second upload with identical content must deduplicate with 0 new Vault uploads.
        using var upStream2 = new MemoryStream(payload);
        ChunkUploadResult result2 = await _service.UploadFileContentAsync(upStream2, payload.Length, _channels, _masterKey);
        Assert.True(result2.WasDeduplicated);
        Assert.Equal(4, _transport.UploadDocumentCallCount);

        var node2 = new DriveNode
        {
            Id = Guid.CreateVersion7(),
            Name = "video_copy.bin",
            IsFolder = false,
            Size = result2.TotalSize,
            ContentHash = result2.ContentHash,
            EncryptionKey = result2.WrappedDek,
            LastMsgId = 2
        };
        await _repo.UpsertNodeAsync(node2, ToChunks(node2.Id, result2.Chunks));

        // Full download verification on deduplicated node2.
        using var downStream = new MemoryStream();
        await _service.DownloadFileContentAsync(node2, downStream, _channels, _masterKey);
        Assert.Equal(payload, downStream.ToArray());
    }

    [Fact]
    public async Task ReadFileRangeAsync_ReadsAcrossChunkBoundaries_AndDownloadsOnlyNeededChunks()
    {
        byte[] payload = RandomData(200 * 1024); // chunks: [0..64K), [64K..128K), [128K..192K), [192K..200K)
        using var upStream = new MemoryStream(payload);
        ChunkUploadResult upload = await _service.UploadFileContentAsync(upStream, payload.Length, _channels, _masterKey);

        var node = new DriveNode
        {
            Id = Guid.CreateVersion7(),
            Name = "movie.mp4",
            IsFolder = false,
            Size = upload.TotalSize,
            ContentHash = upload.ContentHash,
            EncryptionKey = upload.WrappedDek,
            LastMsgId = 1
        };
        await _repo.UpsertNodeAsync(node, ToChunks(node.Id, upload.Chunks));

        // Read 70 KB starting at offset 50 KB -> [50K..120K) spans Chunk 0 and Chunk 1 only (not Chunk 2 or 3).
        int offset = 50 * 1024;
        byte[] slice = new byte[70 * 1024];
        int bytesRead = await _service.ReadFileRangeAsync(node, offset, slice, _channels, _masterKey);

        Assert.Equal(slice.Length, bytesRead);
        Assert.Equal(payload.AsSpan(offset, slice.Length).ToArray(), slice);
        Assert.Equal(2, _transport.DownloadDocumentCallCount);
    }

    private static List<FileChunk> ToChunks(Guid nodeId, IReadOnlyList<DeltaChunkRef> refs) =>
        refs.Select(r => new FileChunk
        {
            NodeId = nodeId,
            ChunkIndex = r.ChunkIndex,
            TelegramMsgId = r.TelegramMsgId,
            ChunkSize = r.ChunkSize,
            Nonce = r.Nonce
        }).ToList();

    private static byte[] RandomData(int length)
    {
        var bytes = new byte[length];
        new Random(1337).NextBytes(bytes);
        return bytes;
    }
}
