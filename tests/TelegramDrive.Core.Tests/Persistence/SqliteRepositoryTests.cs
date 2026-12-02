using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Persistence;
using Xunit;

namespace TelegramDrive.Core.Tests.Persistence;

public sealed class SqliteRepositoryTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"td_repo_test_{Guid.NewGuid():N}");
    private SqliteDriveRepository _repo = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        _repo = new SqliteDriveRepository(new TelegramDriveOptions { DataDirectory = _tempDir });
        await _repo.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await _repo.DisposeAsync();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task CrudResolvePathAndDeduplication_WorkAsExpected()
    {
        var docs = new DriveNode
        {
            Id = Guid.CreateVersion7(),
            ParentId = null,
            Name = "Documents",
            IsFolder = true,
            LastMsgId = 1
        };
        var report = new DriveNode
        {
            Id = Guid.CreateVersion7(),
            ParentId = docs.Id,
            Name = "report.pdf",
            IsFolder = false,
            Size = 1234,
            ContentHash = "abc123deadbeef",
            EncryptionKey = [1, 2, 3, 4],
            LastMsgId = 2
        };

        var chunks = new List<FileChunk>
        {
            new() { NodeId = report.Id, ChunkIndex = 0, TelegramMsgId = 50, ChunkSize = 1234, Nonce = new byte[12] }
        };

        await _repo.UpsertNodeAsync(docs);
        await _repo.UpsertNodeAsync(report, chunks);

        DriveNode? resolved = await _repo.ResolvePathAsync("/Documents/report.pdf");
        Assert.NotNull(resolved);
        Assert.Equal(report.Id, resolved.Id);

        DriveNode? dedup = await _repo.FindByContentHashAsync("abc123deadbeef");
        Assert.NotNull(dedup);
        Assert.Equal(report.Id, dedup.Id);

        IReadOnlyList<FileChunk> loadedChunks = await _repo.GetChunksAsync(report.Id);
        Assert.Single(loadedChunks);
        Assert.Equal(50, loadedChunks[0].TelegramMsgId);

        await _repo.MarkDeletedAsync(report.Id, 9999, 3, "PC");
        Assert.Null(await _repo.ResolvePathAsync("/Documents/report.pdf"));
        Assert.Null(await _repo.FindByContentHashAsync("abc123deadbeef"));
    }

    [Fact]
    public async Task ExportAndImportSnapshotBytes_PreservesFullDatabaseState()
    {
        var folder = new DriveNode
        {
            Id = Guid.CreateVersion7(),
            Name = "Photos",
            IsFolder = true,
            LastMsgId = 10
        };
        await _repo.UpsertNodeAsync(folder);
        await _repo.SetSyncStateAsync(SyncStateKeys.LastSyncedMessageId, "10");

        byte[] snapshotBytes = await _repo.ExportDatabaseSnapshotBytesAsync();
        Assert.NotEmpty(snapshotBytes);

        string secondDir = Path.Combine(_tempDir, "restored");
        await using var secondRepo = new SqliteDriveRepository(new TelegramDriveOptions { DataDirectory = secondDir });
        await secondRepo.InitializeAsync();
        await secondRepo.ImportDatabaseSnapshotBytesAsync(snapshotBytes);

        DriveNode? restored = await secondRepo.ResolvePathAsync("Photos");
        Assert.NotNull(restored);
        Assert.Equal(folder.Id, restored.Id);
        Assert.Equal("10", await secondRepo.GetSyncStateAsync(SyncStateKeys.LastSyncedMessageId));
    }
}
