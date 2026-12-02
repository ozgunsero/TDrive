using System.Security.AccessControl;
using Fsp;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Domain.Enums;
using TelegramDrive.Core.Persistence;
using TelegramDrive.Desktop.Cache;
using TelegramDrive.Desktop.VirtualDrive;
using Xunit;
using FspFileInfo = Fsp.Interop.FileInfo;
using FspVolumeInfo = Fsp.Interop.VolumeInfo;

namespace TelegramDrive.Desktop.Tests.VirtualDrive;

public sealed class TelegramDriveFileSystemTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"td_winfsp_test_{Guid.NewGuid():N}");
    private SqliteDriveRepository _repository = null!;
    private TelegramDriveFileSystem _fs = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        var options = new TelegramDriveOptions { DataDirectory = _tempDir };
        _repository = new SqliteDriveRepository(options);
        var cache = new LruDiskCache(Path.Combine(_tempDir, "cache"), 10 * 1024 * 1024);
        _fs = new TelegramDriveFileSystem(_repository, new StubDriveService(_repository), cache, options);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _repository.DisposeAsync();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void InitAndRootQueries_SucceedOnFreshUninitializedDatabase()
    {
        // Calling Init must initialize SQLite tables even before vault unlock.
        int initStatus = _fs.Init(new object());
        Assert.Equal(FileSystemBase.STATUS_SUCCESS, initStatus);

        int volStatus = _fs.GetVolumeInfo(out FspVolumeInfo volInfo);
        Assert.Equal(FileSystemBase.STATUS_SUCCESS, volStatus);
        Assert.Equal(1024UL * 1024 * 1024 * 1024 * 1024, volInfo.TotalSize);

        byte[] sd = [];
        int secByNameStatus = _fs.GetSecurityByName("\\", out uint attrs, ref sd);
        Assert.Equal(FileSystemBase.STATUS_SUCCESS, secByNameStatus);
        Assert.True((attrs & (uint)FileAttributes.Directory) != 0);
        Assert.NotEmpty(sd);

        int openStatus = _fs.Open("\\", 0, 0, out object fileNode, out object fileDesc, out FspFileInfo fileInfo, out string normalizedName);
        Assert.Equal(FileSystemBase.STATUS_SUCCESS, openStatus);
        Assert.Equal("\\", normalizedName);
        Assert.True((fileInfo.FileAttributes & (uint)FileAttributes.Directory) != 0);

        byte[] handleSd = [];
        int getSecStatus = _fs.GetSecurity(fileNode, fileDesc, ref handleSd);
        Assert.Equal(FileSystemBase.STATUS_SUCCESS, getSecStatus);
        Assert.NotEmpty(handleSd);

        int setSecStatus = _fs.SetSecurity(fileNode, fileDesc, AccessControlSections.All, handleSd);
        Assert.Equal(FileSystemBase.STATUS_SUCCESS, setSecStatus);

        object context = null!;
        var names = new List<string>();
        while (_fs.ReadDirectoryEntry(fileNode, fileDesc, "*", null!, ref context, out string entryName, out _))
        {
            names.Add(entryName);
        }

        Assert.Contains(".", names);
        Assert.Contains("..", names);

        _fs.Cleanup(fileNode, fileDesc, "\\", 0);
        _fs.Close(fileNode, fileDesc);
    }

    private sealed class StubDriveService(IDriveRepository repo) : IDriveService
    {
        public bool IsUnlocked => false;
        public Task InitializeVaultAsync(string passphrase, CancellationToken ct = default) => Task.CompletedTask;
        public Task<DriveNode> CreateFolderAsync(Guid? parentId, string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DriveNode> UploadFileAsync(Guid? parentId, string fileName, Stream content, long length, Stream? thumbnailSource = null, TransferPriority priority = TransferPriority.Normal, Action<long, long>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DownloadFileAsync(Guid nodeId, Stream destination, TransferPriority priority = TransferPriority.Interactive, Action<long, long>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> ReadRangeAsync(Guid nodeId, long offset, Memory<byte> buffer, TransferPriority priority = TransferPriority.Streaming, CancellationToken ct = default) => Task.FromResult(0);
        public Task<DriveNode> RenameAsync(Guid nodeId, string newName, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DriveNode> MoveAsync(Guid nodeId, Guid? newParentId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAsync(Guid nodeId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DriveNode>> ListChildrenAsync(Guid? parentId, CancellationToken ct = default) => repo.ListChildrenAsync(parentId, false, ct);
        public Task<DriveNode?> ResolvePathAsync(string path, CancellationToken ct = default) => repo.ResolvePathAsync(path, ct);
        public Task<int> SyncNowAsync(CancellationToken ct = default) => Task.FromResult(0);
    }
}
