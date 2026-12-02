using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging.Abstractions;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Domain.Enums;
using TelegramDrive.Core.Persistence;
using TelegramDrive.Desktop.Cache;
using TelegramDrive.Desktop.Streaming;
using Xunit;

namespace TelegramDrive.Desktop.Tests.Streaming;

public sealed class LocalHttpStreamingProxyTests : IAsyncLifetime
{
    private const int SampleSize = 102400; // 100 KB

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"td_proxy_test_{Guid.NewGuid():N}");
    private readonly byte[] _sampleBytes = CreateDeterministicPayload(SampleSize);
    private readonly DriveNode _sampleNode = new()
    {
        Id = Guid.CreateVersion7(),
        Name = "sample.mp4",
        IsFolder = false,
        Size = SampleSize,
        LastMsgId = 101
    };

    private SqliteDriveRepository _repository = null!;
    private LruDiskCache _cache = null!;
    private LocalHttpStreamingProxy _proxy = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);

        _repository = new SqliteDriveRepository(new TelegramDriveOptions { DataDirectory = _tempDir });
        await _repository.InitializeAsync();
        await _repository.UpsertNodeAsync(_sampleNode);

        _cache = new LruDiskCache(Path.Combine(_tempDir, "cache"), maxSizeBytes: 1024 * 1024);
        var driveService = new FakeStreamingDriveService(_sampleNode.Id, _sampleBytes);

        _proxy = new LocalHttpStreamingProxy(
            _repository,
            driveService,
            _cache,
            NullLogger<LocalHttpStreamingProxy>.Instance,
            port: 0);

        await _proxy.StartAsync();

        _http = new HttpClient
        {
            BaseAddress = _proxy.BaseUri
        };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _proxy.DisposeAsync();
        await _repository.DisposeAsync();

        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RequestWithoutOrWithWrongToken_ReturnsUnauthorized()
    {
        using HttpResponseMessage missingToken = await _http.GetAsync($"/stream/{_sampleNode.Id}");
        Assert.Equal(HttpStatusCode.Unauthorized, missingToken.StatusCode);

        using HttpResponseMessage wrongToken = await _http.GetAsync($"/stream/{_sampleNode.Id}?token=invalid-token");
        Assert.Equal(HttpStatusCode.Unauthorized, wrongToken.StatusCode);
    }

    [Fact]
    public async Task UnknownNodeId_ReturnsNotFound()
    {
        Guid missingId = Guid.NewGuid();
        using HttpResponseMessage response = await _http.GetAsync($"/stream/{missingId}?token={_proxy.AuthToken}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task HeadRequest_ReturnsExpectedMetadataHeaders()
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, _proxy.BuildStreamUrl(_sampleNode.Id));
        using HttpResponseMessage response = await _http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("bytes", response.Headers.AcceptRanges);
        Assert.Equal("video/mp4", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(SampleSize, response.Content.Headers.ContentLength);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task FullGetRequest_ReturnsAll102400Bytes()
    {
        using HttpResponseMessage response = await _http.GetAsync(_proxy.BuildStreamUrl(_sampleNode.Id));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        byte[] body = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(SampleSize, body.Length);
        Assert.Equal(_sampleBytes, body);
    }

    [Fact]
    public async Task PartialGetRange_Returns206AndExact2000Bytes()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _proxy.BuildStreamUrl(_sampleNode.Id));
        request.Headers.Range = new RangeHeaderValue(1000, 2999);

        using HttpResponseMessage response = await _http.SendAsync(request);

        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("bytes 1000-2999/102400", response.Content.Headers.ContentRange?.ToString());

        byte[] body = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(2000, body.Length);
        Assert.Equal(_sampleBytes[1000..3000], body);
    }

    [Fact]
    public async Task OpenEndedRange_Returns206AndLast2400Bytes()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _proxy.BuildStreamUrl(_sampleNode.Id));
        request.Headers.Range = new RangeHeaderValue(100000, null);

        using HttpResponseMessage response = await _http.SendAsync(request);

        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("bytes 100000-102399/102400", response.Content.Headers.ContentRange?.ToString());

        byte[] body = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(2400, body.Length);
        Assert.Equal(_sampleBytes[100000..], body);
    }

    [Fact]
    public async Task SuffixRange_Returns206AndLast500Bytes()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _proxy.BuildStreamUrl(_sampleNode.Id));
        request.Headers.Range = new RangeHeaderValue(null, 500);

        using HttpResponseMessage response = await _http.SendAsync(request);

        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("bytes 101900-102399/102400", response.Content.Headers.ContentRange?.ToString());

        byte[] body = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(500, body.Length);
        Assert.Equal(_sampleBytes[^500..], body);
    }

    [Fact]
    public async Task OutOfBoundsRange_Returns416RangeNotSatisfiable()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _proxy.BuildStreamUrl(_sampleNode.Id));
        request.Headers.Range = new RangeHeaderValue(200000, 200100);

        using HttpResponseMessage response = await _http.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, response.StatusCode);
    }

    private static byte[] CreateDeterministicPayload(int size)
    {
        byte[] bytes = new byte[size];
        for (int i = 0; i < size; i++)
        {
            bytes[i] = (byte)((i * 31 + 7) & 0xFF);
        }
        return bytes;
    }

    private sealed class FakeStreamingDriveService(Guid nodeId, byte[] payload) : IDriveService
    {
        public bool IsUnlocked => true;

        public Task<int> ReadRangeAsync(
            Guid id,
            long offset,
            Memory<byte> buffer,
            TransferPriority priority = TransferPriority.Streaming,
            CancellationToken ct = default)
        {
            if (id != nodeId || offset < 0 || offset >= payload.Length)
            {
                return Task.FromResult(0);
            }

            int toCopy = (int)Math.Min(buffer.Length, payload.Length - offset);
            payload.AsSpan((int)offset, toCopy).CopyTo(buffer.Span);
            return Task.FromResult(toCopy);
        }

        public Task InitializeVaultAsync(string passphrase, CancellationToken ct = default) => Task.CompletedTask;
        public Task<DriveNode> CreateFolderAsync(Guid? parentId, string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DriveNode> UploadFileAsync(Guid? parentId, string fileName, Stream content, long length, Stream? thumbnailSource = null, TransferPriority priority = TransferPriority.Normal, Action<long, long>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DownloadFileAsync(Guid id, Stream destination, TransferPriority priority = TransferPriority.Interactive, Action<long, long>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DriveNode> RenameAsync(Guid id, string newName, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DriveNode> MoveAsync(Guid id, Guid? newParentId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DriveNode>> ListChildrenAsync(Guid? parentId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DriveNode?> ResolvePathAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> SyncNowAsync(CancellationToken ct = default) => Task.FromResult(0);
    }
}
