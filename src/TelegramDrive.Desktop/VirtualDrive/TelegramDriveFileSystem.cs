using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Fsp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Domain.Enums;
using TelegramDrive.Desktop.Cache;
using FspFileInfo = Fsp.Interop.FileInfo;
using FspVolumeInfo = Fsp.Interop.VolumeInfo;

namespace TelegramDrive.Desktop.VirtualDrive;

/// <summary>
/// WinFsp user-mode filesystem backed by TelegramDrive's encrypted repository,
/// LRU disk cache, and local staging files for writes.
/// </summary>
public sealed class TelegramDriveFileSystem : FileSystemBase
{
    private const int StreamBlockSize = 256 * 1024;
    private const ulong VolumeTotalSize = 1024UL * 1024 * 1024 * 1024 * 1024; // 1 PB
    private const ulong AllocationUnitBytes = 4096UL;

    private const uint FileAttributeDirectory = (uint)FileAttributes.Directory;
    private const uint FileAttributeNormal = (uint)FileAttributes.Normal;

    private static readonly byte[] DefaultSecurityDescriptor = CreateDefaultSecurityDescriptor();

    private readonly IDriveRepository _repository;
    private readonly IDriveService _driveService;
    private readonly ILruDiskCache _diskCache;
    private readonly TelegramDriveOptions _options;
    private readonly ILogger<TelegramDriveFileSystem> _logger;
    private readonly string _stagingDirectory;
    private readonly ulong _volumeCreationTime;
    private readonly uint _volumeSerialNumber;

    public TelegramDriveFileSystem(
        IDriveRepository repository,
        IDriveService driveService,
        ILruDiskCache diskCache,
        TelegramDriveOptions options,
        ILogger<TelegramDriveFileSystem>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(driveService);
        ArgumentNullException.ThrowIfNull(diskCache);
        ArgumentNullException.ThrowIfNull(options);

        _repository = repository;
        _driveService = driveService;
        _diskCache = diskCache;
        _options = options;
        _logger = logger ?? NullLogger<TelegramDriveFileSystem>.Instance;

        _stagingDirectory = Path.Combine(_options.DataDirectory, "staging");
        _volumeCreationTime = (ulong)DateTimeOffset.UtcNow.ToFileTime();
        _volumeSerialNumber = ComputeVolumeSerialNumber(_options.DeviceName);
    }

    public override int ExceptionHandler(Exception ex)
    {
        _logger.LogError(ex, "Unhandled exception in WinFsp filesystem operation.");
        return ex switch
        {
            InvalidOperationException when !_driveService.IsUnlocked => STATUS_ACCESS_DENIED,
            System.Security.Cryptography.CryptographicException => STATUS_ACCESS_DENIED,
            FileNotFoundException or DirectoryNotFoundException => STATUS_OBJECT_NAME_NOT_FOUND,
            UnauthorizedAccessException => STATUS_ACCESS_DENIED,
            ArgumentException => STATUS_INVALID_PARAMETER,
            _ => unchecked((int)0xC0000001) // STATUS_UNSUCCESSFUL
        };
    }

    public override int Init(object Host)
    {
        Directory.CreateDirectory(_stagingDirectory);
        CleanupOrphanedStagingFiles();
        RunSync(() => _repository.InitializeAsync());

        if (Host is FileSystemHost host)
        {
            host.FileSystemName = "TelegramDrive";
            host.SectorSize = 4096;
            host.SectorsPerAllocationUnit = 1;
            host.MaxComponentLength = 255;
            host.FileInfoTimeout = 1000;
            host.CaseSensitiveSearch = false;
            host.CasePreservedNames = true;
            host.UnicodeOnDisk = true;
            host.PersistentAcls = false;
            host.PostCleanupWhenModifiedOnly = true;
            host.VolumeCreationTime = _volumeCreationTime;
            host.VolumeSerialNumber = _volumeSerialNumber;
        }

        return STATUS_SUCCESS;
    }

    public override int GetVolumeInfo(out FspVolumeInfo VolumeInfo)
    {
        VolumeInfo = default;
        ulong usedBytes = ComputeUsedSpaceBytes();
        VolumeInfo.TotalSize = VolumeTotalSize;
        VolumeInfo.FreeSize = VolumeTotalSize > usedBytes ? VolumeTotalSize - usedBytes : 0UL;
        VolumeInfo.SetVolumeLabel("TelegramDrive");
        return STATUS_SUCCESS;
    }

    public override int GetSecurityByName(
        string FileName,
        out uint FileAttributes,
        ref byte[] SecurityDescriptor)
    {
        string normalizedPath = NormalizePath(FileName);
        if (IsRootPath(normalizedPath))
        {
            FileAttributes = FileAttributeDirectory;
            if (SecurityDescriptor is not null)
            {
                SecurityDescriptor = DefaultSecurityDescriptor;
            }

            return STATUS_SUCCESS;
        }

        DriveNode? node = RunSync(() => _repository.ResolvePathAsync(normalizedPath));
        if (node is null)
        {
            FileAttributes = 0;
            return STATUS_OBJECT_NAME_NOT_FOUND;
        }

        FileAttributes = node.IsFolder ? FileAttributeDirectory : FileAttributeNormal;
        if (SecurityDescriptor is not null)
        {
            SecurityDescriptor = DefaultSecurityDescriptor;
        }

        return STATUS_SUCCESS;
    }

    public override int GetSecurity(
        object FileNode,
        object FileDesc,
        ref byte[] SecurityDescriptor)
    {
        SecurityDescriptor = DefaultSecurityDescriptor;
        return STATUS_SUCCESS;
    }

    public override int SetSecurity(
        object FileNode,
        object FileDesc,
        AccessControlSections Sections,
        byte[] SecurityDescriptor)
    {
        return STATUS_SUCCESS;
    }

    public override int Open(
        string FileName,
        uint CreateOptions,
        uint GrantedAccess,
        out object FileNode,
        out object FileDesc,
        out FspFileInfo FileInfo,
        out string NormalizedName)
    {
        FileNode = null!;
        FileDesc = null!;
        FileInfo = default;
        NormalizedName = null!;

        string normalizedPath = NormalizePath(FileName);
        if (IsRootPath(normalizedPath))
        {
            if ((CreateOptions & FILE_NON_DIRECTORY_FILE) != 0)
            {
                return STATUS_FILE_IS_A_DIRECTORY;
            }

            var rootCtx = OpenFileContext.CreateRoot(_volumeCreationTime);
            FileNode = rootCtx;
            FileDesc = rootCtx;
            NormalizedName = "\\";
            FillFileInfo(rootCtx, out FileInfo);
            return STATUS_SUCCESS;
        }

        DriveNode? node = RunSync(() => _repository.ResolvePathAsync(normalizedPath));
        if (node is null)
        {
            return STATUS_OBJECT_NAME_NOT_FOUND;
        }

        if ((CreateOptions & FILE_DIRECTORY_FILE) != 0 && !node.IsFolder)
        {
            return STATUS_NOT_A_DIRECTORY;
        }

        if ((CreateOptions & FILE_NON_DIRECTORY_FILE) != 0 && node.IsFolder)
        {
            return STATUS_FILE_IS_A_DIRECTORY;
        }

        var ctx = OpenFileContext.FromNode(node, normalizedPath);
        FileNode = ctx;
        FileDesc = ctx;
        NormalizedName = normalizedPath;
        FillFileInfo(ctx, out FileInfo);
        return STATUS_SUCCESS;
    }

    public override int Create(
        string FileName,
        uint CreateOptions,
        uint GrantedAccess,
        uint FileAttributes,
        byte[] SecurityDescriptor,
        ulong AllocationSize,
        out object FileNode,
        out object FileDesc,
        out FspFileInfo FileInfo,
        out string NormalizedName)
    {
        FileNode = null!;
        FileDesc = null!;
        FileInfo = default;
        NormalizedName = null!;

        if (!_driveService.IsUnlocked)
        {
            return STATUS_ACCESS_DENIED;
        }

        string normalizedPath = NormalizePath(FileName);
        if (IsRootPath(normalizedPath))
        {
            return STATUS_OBJECT_NAME_COLLISION;
        }

        (string parentPath, string name) = SplitParentAndName(normalizedPath);
        if (string.IsNullOrEmpty(name))
        {
            return STATUS_OBJECT_NAME_INVALID;
        }

        Guid? parentId = null;
        if (!IsRootPath(parentPath))
        {
            DriveNode? parentNode = RunSync(() => _repository.ResolvePathAsync(parentPath));
            if (parentNode is null)
            {
                return STATUS_OBJECT_NAME_NOT_FOUND;
            }

            if (!parentNode.IsFolder)
            {
                return STATUS_NOT_A_DIRECTORY;
            }

            parentId = parentNode.Id;
        }

        DriveNode? existing = RunSync(() => _repository.GetChildByNameAsync(parentId, name));
        if (existing is not null)
        {
            return STATUS_OBJECT_NAME_COLLISION;
        }

        bool isDirectory = (CreateOptions & FILE_DIRECTORY_FILE) != 0;
        if (isDirectory)
        {
            DriveNode createdFolder = RunSync(() => _driveService.CreateFolderAsync(parentId, name));
            var dirCtx = OpenFileContext.FromNode(createdFolder, normalizedPath);
            if (FileAttributes != 0 && FileAttributes != uint.MaxValue)
            {
                dirCtx.FileAttributes = FileAttributes | FileAttributeDirectory;
            }

            FileNode = dirCtx;
            FileDesc = dirCtx;
            NormalizedName = normalizedPath;
            FillFileInfo(dirCtx, out FileInfo);
            return STATUS_SUCCESS;
        }

        Directory.CreateDirectory(_stagingDirectory);
        string stagingPath = CreateStagingFilePath();
        var stagingStream = new FileStream(
            stagingPath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.Read,
            bufferSize: 65536);

        uint effectiveAttributes = (FileAttributes != 0 && FileAttributes != uint.MaxValue)
            ? (FileAttributes & ~FileAttributeDirectory)
            : FileAttributeNormal;
        if (effectiveAttributes == 0)
        {
            effectiveAttributes = FileAttributeNormal;
        }

        var fileCtx = OpenFileContext.CreateNewFile(
            normalizedPath,
            parentId,
            name,
            stagingStream,
            stagingPath,
            effectiveAttributes);

        FileNode = fileCtx;
        FileDesc = fileCtx;
        NormalizedName = normalizedPath;
        FillFileInfo(fileCtx, out FileInfo);
        return STATUS_SUCCESS;
    }

    public override int Overwrite(
        object FileNode,
        object FileDesc,
        uint FileAttributes,
        bool ReplaceFileAttributes,
        ulong AllocationSize,
        out FspFileInfo FileInfo)
    {
        FileInfo = default;
        if (!_driveService.IsUnlocked)
        {
            return STATUS_ACCESS_DENIED;
        }

        if (FileDesc is not OpenFileContext ctx)
        {
            return STATUS_INVALID_PARAMETER;
        }

        if (ctx.IsDirectory || ctx.IsRoot)
        {
            return STATUS_FILE_IS_A_DIRECTORY;
        }

        lock (ctx.SyncRoot)
        {
            if (ctx.StagingStream is null)
            {
                Directory.CreateDirectory(_stagingDirectory);
                string stagingPath = CreateStagingFilePath();
                ctx.StagingFilePath = stagingPath;
                ctx.StagingStream = new FileStream(
                    stagingPath,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.Read,
                    bufferSize: 65536);
            }
            else
            {
                ctx.StagingStream.SetLength(0);
                ctx.StagingStream.Position = 0;
            }

            ctx.IsDirty = true;
            ctx.ReplaceExisting = ctx.Node is not null;

            if (ReplaceFileAttributes)
            {
                uint attrs = FileAttributes & ~FileAttributeDirectory;
                ctx.FileAttributes = attrs != 0 ? attrs : FileAttributeNormal;
            }
            else if (FileAttributes != 0 && FileAttributes != uint.MaxValue)
            {
                ctx.FileAttributes |= FileAttributes & ~FileAttributeDirectory;
            }

            ulong now = (ulong)DateTimeOffset.UtcNow.ToFileTime();
            ctx.LastWriteTime = now;
            ctx.ChangeTime = now;
            ctx.LastAccessTime = now;

            FillFileInfo(ctx, out FileInfo);
            return STATUS_SUCCESS;
        }
    }

    public override int Read(
        object FileNode,
        object FileDesc,
        IntPtr Buffer,
        ulong Offset,
        uint Length,
        out uint BytesTransferred)
    {
        BytesTransferred = 0;
        if (FileDesc is not OpenFileContext ctx)
        {
            return STATUS_INVALID_PARAMETER;
        }

        if (ctx.IsDirectory || ctx.IsRoot)
        {
            return STATUS_FILE_IS_A_DIRECTORY;
        }

        lock (ctx.SyncRoot)
        {
            if (ctx.StagingStream is not null)
            {
                long streamLength = ctx.StagingStream.Length;
                if (Offset >= (ulong)streamLength)
                {
                    return STATUS_END_OF_FILE;
                }

                int toRead = (int)Math.Min(Length, (ulong)(streamLength - (long)Offset));
                if (toRead == 0)
                {
                    return STATUS_SUCCESS;
                }

                byte[] temp = ArrayPool<byte>.Shared.Rent(toRead);
                try
                {
                    ctx.StagingStream.Position = (long)Offset;
                    int totalRead = 0;
                    while (totalRead < toRead)
                    {
                        int n = ctx.StagingStream.Read(temp, totalRead, toRead - totalRead);
                        if (n == 0)
                        {
                            break;
                        }

                        totalRead += n;
                    }

                    if (totalRead > 0)
                    {
                        Marshal.Copy(temp, 0, Buffer, totalRead);
                    }

                    BytesTransferred = (uint)totalRead;
                    ctx.LastAccessTime = (ulong)DateTimeOffset.UtcNow.ToFileTime();
                    return totalRead > 0 ? STATUS_SUCCESS : STATUS_END_OF_FILE;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(temp);
                }
            }
        }

        DriveNode? node = ctx.Node;
        if (node is null)
        {
            return STATUS_OBJECT_NAME_NOT_FOUND;
        }

        long fileSize = node.Size;
        if (Offset >= (ulong)fileSize)
        {
            return STATUS_END_OF_FILE;
        }

        int totalToRead = (int)Math.Min(Length, (ulong)(fileSize - (long)Offset));
        if (totalToRead == 0)
        {
            return STATUS_SUCCESS;
        }

        long startOffset = (long)Offset;
        long firstBlock = startOffset / StreamBlockSize;
        long lastBlock = (startOffset + totalToRead - 1) / StreamBlockSize;

        int destOffset = 0;
        for (long blockIdx = firstBlock; blockIdx <= lastBlock; blockIdx++)
        {
            long blockStart = blockIdx * StreamBlockSize;
            int expectedBlockLen = (int)Math.Min(StreamBlockSize, fileSize - blockStart);
            if (expectedBlockLen <= 0)
            {
                break;
            }

            byte[]? blockData = ReadBlockWithCache(node, blockStart, expectedBlockLen);
            if (blockData is null || blockData.Length == 0)
            {
                break;
            }

            long requestPos = startOffset + destOffset;
            int srcOffset = (int)(requestPos - blockStart);
            if (srcOffset >= blockData.Length)
            {
                break;
            }

            int copyLen = Math.Min(blockData.Length - srcOffset, totalToRead - destOffset);
            if (copyLen <= 0)
            {
                break;
            }

            Marshal.Copy(blockData, srcOffset, IntPtr.Add(Buffer, destOffset), copyLen);
            destOffset += copyLen;
        }

        BytesTransferred = (uint)destOffset;
        ctx.LastAccessTime = (ulong)DateTimeOffset.UtcNow.ToFileTime();
        return destOffset > 0 ? STATUS_SUCCESS : STATUS_END_OF_FILE;
    }

    public override int Write(
        object FileNode,
        object FileDesc,
        IntPtr Buffer,
        ulong Offset,
        uint Length,
        bool WriteToEndOfFile,
        bool ConstrainedIo,
        out uint BytesTransferred,
        out FspFileInfo FileInfo)
    {
        BytesTransferred = 0;
        FileInfo = default;

        if (FileDesc is not OpenFileContext ctx)
        {
            return STATUS_INVALID_PARAMETER;
        }

        if (ctx.IsDirectory || ctx.IsRoot)
        {
            return STATUS_FILE_IS_A_DIRECTORY;
        }

        lock (ctx.SyncRoot)
        {
            EnsureStagingStream(ctx, hydrateRemote: true);

            FileStream stream = ctx.StagingStream!;
            long writeOffset = WriteToEndOfFile ? stream.Length : (long)Offset;
            int toWrite = (int)Length;

            if (ConstrainedIo)
            {
                if (writeOffset >= stream.Length)
                {
                    FillFileInfo(ctx, out FileInfo);
                    return STATUS_SUCCESS;
                }

                toWrite = (int)Math.Min(toWrite, stream.Length - writeOffset);
            }

            if (toWrite > 0)
            {
                byte[] temp = ArrayPool<byte>.Shared.Rent(toWrite);
                try
                {
                    Marshal.Copy(Buffer, temp, 0, toWrite);
                    stream.Position = writeOffset;
                    stream.Write(temp, 0, toWrite);
                    BytesTransferred = (uint)toWrite;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(temp);
                }
            }

            ctx.IsDirty = true;
            ulong now = (ulong)DateTimeOffset.UtcNow.ToFileTime();
            ctx.LastWriteTime = now;
            ctx.ChangeTime = now;

            FillFileInfo(ctx, out FileInfo);
            return STATUS_SUCCESS;
        }
    }

    public override int SetFileSize(
        object FileNode,
        object FileDesc,
        ulong NewSize,
        bool SetAllocationSize,
        out FspFileInfo FileInfo)
    {
        FileInfo = default;
        if (FileDesc is not OpenFileContext ctx)
        {
            return STATUS_INVALID_PARAMETER;
        }

        if (ctx.IsDirectory || ctx.IsRoot)
        {
            return STATUS_FILE_IS_A_DIRECTORY;
        }

        lock (ctx.SyncRoot)
        {
            if (!SetAllocationSize)
            {
                bool needHydrate = NewSize > 0;
                EnsureStagingStream(ctx, hydrateRemote: needHydrate);
                ctx.StagingStream!.SetLength((long)NewSize);
                ctx.IsDirty = true;

                ulong now = (ulong)DateTimeOffset.UtcNow.ToFileTime();
                ctx.LastWriteTime = now;
                ctx.ChangeTime = now;
            }
            else if (ctx.StagingStream is not null && NewSize < (ulong)ctx.StagingStream.Length)
            {
                ctx.StagingStream.SetLength((long)NewSize);
                ctx.IsDirty = true;
            }

            FillFileInfo(ctx, out FileInfo);
            return STATUS_SUCCESS;
        }
    }

    public override int Flush(object FileNode, object FileDesc, out FspFileInfo FileInfo)
    {
        FileInfo = default;
        if (FileDesc is not OpenFileContext ctx)
        {
            return STATUS_INVALID_PARAMETER;
        }

        lock (ctx.SyncRoot)
        {
            ctx.StagingStream?.Flush();
            FillFileInfo(ctx, out FileInfo);
            return STATUS_SUCCESS;
        }
    }

    public override int GetFileInfo(object FileNode, object FileDesc, out FspFileInfo FileInfo)
    {
        FileInfo = default;
        if (FileDesc is not OpenFileContext ctx)
        {
            return STATUS_INVALID_PARAMETER;
        }

        lock (ctx.SyncRoot)
        {
            if (!ctx.IsRoot && !ctx.IsDirty && ctx.Node is not null)
            {
                DriveNode? refreshed = RunSync(() => _repository.GetNodeByIdAsync(ctx.Node.Id));
                if (refreshed is not null)
                {
                    ctx.Node = refreshed;
                }
            }

            FillFileInfo(ctx, out FileInfo);
            return STATUS_SUCCESS;
        }
    }

    public override int SetBasicInfo(
        object FileNode,
        object FileDesc,
        uint FileAttributes,
        ulong CreationTime,
        ulong LastAccessTime,
        ulong LastWriteTime,
        ulong ChangeTime,
        out FspFileInfo FileInfo)
    {
        FileInfo = default;
        if (FileDesc is not OpenFileContext ctx)
        {
            return STATUS_INVALID_PARAMETER;
        }

        lock (ctx.SyncRoot)
        {
            if (FileAttributes != 0 && FileAttributes != uint.MaxValue)
            {
                ctx.FileAttributes = ctx.IsDirectory
                    ? (FileAttributes | FileAttributeDirectory)
                    : ((FileAttributes & ~FileAttributeDirectory) is var f && f != 0 ? f : FileAttributeNormal);
            }

            if (CreationTime != 0)
            {
                ctx.CreationTime = CreationTime;
            }

            if (LastAccessTime != 0)
            {
                ctx.LastAccessTime = LastAccessTime;
            }

            if (LastWriteTime != 0)
            {
                ctx.LastWriteTime = LastWriteTime;
            }

            if (ChangeTime != 0)
            {
                ctx.ChangeTime = ChangeTime;
            }

            FillFileInfo(ctx, out FileInfo);
            return STATUS_SUCCESS;
        }
    }

    public override bool ReadDirectoryEntry(
        object FileNode,
        object FileDesc,
        string Pattern,
        string Marker,
        ref object Context,
        out string FileName,
        out FspFileInfo FileInfo)
    {
        FileName = null!;
        FileInfo = default;

        if (FileDesc is not OpenFileContext ctx || !ctx.IsDirectory)
        {
            return false;
        }

        if (Context is not DirectoryEnumeratorState state)
        {
            Guid? dirId = ctx.IsRoot ? null : ctx.Node?.Id;
            IReadOnlyList<DriveNode> children = RunSync(() => _repository.ListChildrenAsync(dirId));

            var entries = new List<DirectoryEntry>(children.Count + 2);

            FillFileInfo(ctx, out FspFileInfo selfInfo);
            entries.Add(new DirectoryEntry(".", selfInfo));

            FspFileInfo parentInfo = ResolveParentFileInfo(ctx);
            entries.Add(new DirectoryEntry("..", parentInfo));

            foreach (DriveNode child in children)
            {
                FillNodeFileInfo(child, out FspFileInfo childInfo);
                entries.Add(new DirectoryEntry(child.Name, childInfo));
            }

            int startIndex = 0;
            if (!string.IsNullOrEmpty(Marker))
            {
                int foundIdx = entries.FindIndex(e => string.Equals(e.Name, Marker, StringComparison.Ordinal));
                if (foundIdx < 0)
                {
                    foundIdx = entries.FindIndex(e => string.Equals(e.Name, Marker, StringComparison.OrdinalIgnoreCase));
                }

                startIndex = foundIdx >= 0 ? foundIdx + 1 : entries.Count;
            }

            state = new DirectoryEnumeratorState(entries, startIndex);
            Context = state;
        }

        if (state.Index >= state.Entries.Count)
        {
            return false;
        }

        DirectoryEntry next = state.Entries[state.Index++];
        FileName = next.Name;
        FileInfo = next.Info;
        return true;
    }

    public override int Rename(
        object FileNode,
        object FileDesc,
        string FileName,
        string NewFileName,
        bool ReplaceIfExists)
    {
        if (!_driveService.IsUnlocked)
        {
            return STATUS_ACCESS_DENIED;
        }

        string oldPath = NormalizePath(FileName);
        string newPath = NormalizePath(NewFileName);

        if (IsRootPath(oldPath) || IsRootPath(newPath))
        {
            return STATUS_ACCESS_DENIED;
        }

        if (string.Equals(oldPath, newPath, StringComparison.Ordinal))
        {
            return STATUS_SUCCESS;
        }

        DriveNode? srcNode = RunSync(() => _repository.ResolvePathAsync(oldPath));
        if (srcNode is null)
        {
            return STATUS_OBJECT_NAME_NOT_FOUND;
        }

        (string newParentPath, string newName) = SplitParentAndName(newPath);
        if (string.IsNullOrEmpty(newName))
        {
            return STATUS_OBJECT_NAME_INVALID;
        }

        Guid? newParentId = null;
        if (!IsRootPath(newParentPath))
        {
            DriveNode? newParentNode = RunSync(() => _repository.ResolvePathAsync(newParentPath));
            if (newParentNode is null)
            {
                return STATUS_OBJECT_NAME_NOT_FOUND;
            }

            if (!newParentNode.IsFolder)
            {
                return STATUS_NOT_A_DIRECTORY;
            }

            newParentId = newParentNode.Id;
        }

        DriveNode? existingTarget = RunSync(() => _repository.GetChildByNameAsync(newParentId, newName));
        if (existingTarget is not null && existingTarget.Id != srcNode.Id)
        {
            if (!ReplaceIfExists)
            {
                return STATUS_OBJECT_NAME_COLLISION;
            }

            if (existingTarget.IsFolder)
            {
                return STATUS_ACCESS_DENIED;
            }

            RunSync(() => _driveService.DeleteAsync(existingTarget.Id));
        }

        if (srcNode.ParentId != newParentId)
        {
            srcNode = RunSync(() => _driveService.MoveAsync(srcNode.Id, newParentId));
        }

        if (!string.Equals(srcNode.Name, newName, StringComparison.Ordinal))
        {
            srcNode = RunSync(() => _driveService.RenameAsync(srcNode.Id, newName));
        }

        if (FileDesc is OpenFileContext ctx)
        {
            lock (ctx.SyncRoot)
            {
                ctx.Node = srcNode;
                ctx.ParentId = newParentId;
                ctx.Name = newName;
                ctx.NormalizedPath = newPath;
            }
        }

        return STATUS_SUCCESS;
    }

    public override int CanDelete(object FileNode, object FileDesc, string FileName)
    {
        if (!_driveService.IsUnlocked)
        {
            return STATUS_ACCESS_DENIED;
        }

        string normalizedPath = NormalizePath(FileName);
        if (IsRootPath(normalizedPath))
        {
            return STATUS_ACCESS_DENIED;
        }

        DriveNode? node = (FileDesc as OpenFileContext)?.Node
            ?? RunSync(() => _repository.ResolvePathAsync(normalizedPath));

        if (node is null)
        {
            return STATUS_OBJECT_NAME_NOT_FOUND;
        }

        if (node.IsFolder)
        {
            IReadOnlyList<DriveNode> children = RunSync(() => _repository.ListChildrenAsync(node.Id));
            if (children.Count > 0)
            {
                return STATUS_DIRECTORY_NOT_EMPTY;
            }
        }

        return STATUS_SUCCESS;
    }

    public override void Cleanup(object FileNode, object FileDesc, string FileName, uint Flags)
    {
        if (FileDesc is not OpenFileContext ctx)
        {
            return;
        }

        lock (ctx.SyncRoot)
        {
            if ((Flags & CleanupDelete) != 0)
            {
                DisposeStagingResources(ctx);

                if (ctx.Node is not null && !ctx.IsRoot)
                {
                    try
                    {
                        RunSync(() => _driveService.DeleteAsync(ctx.Node.Id));
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to delete node {NodeId} ({FileName}) during Cleanup.", ctx.Node.Id, FileName);
                    }

                    ctx.Node = null;
                }

                ctx.IsDirty = false;
                return;
            }

            if (ctx.IsDirty && ctx.StagingStream is not null && !ctx.IsDirectory)
            {
                try
                {
                    ctx.StagingStream.Flush();
                    long length = ctx.StagingStream.Length;
                    ctx.StagingStream.Position = 0;

                    DriveNode? previousNode = ctx.Node;
                    DriveNode uploaded = RunSync(() => _driveService.UploadFileAsync(
                        ctx.ParentId,
                        ctx.Name,
                        ctx.StagingStream,
                        length,
                        priority: TransferPriority.Normal));

                    if (previousNode is not null)
                    {
                        RunSync(() => _driveService.DeleteAsync(previousNode.Id));
                    }

                    ctx.Node = uploaded;
                    ctx.IsDirty = false;
                    ctx.IsNewFile = false;
                    ctx.ReplaceExisting = false;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to upload staged file {FileName} during Cleanup.", FileName);
                }
            }
        }
    }

    public override void Close(object FileNode, object FileDesc)
    {
        if (FileDesc is not OpenFileContext ctx)
        {
            return;
        }

        lock (ctx.SyncRoot)
        {
            DisposeStagingResources(ctx);
        }
    }

    private byte[]? ReadBlockWithCache(DriveNode node, long blockStart, int expectedBlockLen)
    {
        string cacheKey = $"stream:{node.Id:N}:{node.LastMsgId}:{blockStart}:{expectedBlockLen}";
        byte[]? cached = RunSync(() => _diskCache.TryGetAsync(cacheKey));
        if (cached is not null && cached.Length == expectedBlockLen)
        {
            return cached;
        }

        byte[] buffer = new byte[expectedBlockLen];
        int read = RunSync(() => _driveService.ReadRangeAsync(
            node.Id,
            blockStart,
            buffer.AsMemory(),
            TransferPriority.Streaming));

        if (read <= 0)
        {
            return null;
        }

        byte[] exact = read == buffer.Length ? buffer : buffer.AsSpan(0, read).ToArray();
        string actualKey = $"stream:{node.Id:N}:{node.LastMsgId}:{blockStart}:{exact.Length}";
        RunSync(() => _diskCache.PutAsync(actualKey, exact));
        return exact;
    }

    private void EnsureStagingStream(OpenFileContext ctx, bool hydrateRemote)
    {
        if (ctx.StagingStream is not null)
        {
            return;
        }

        Directory.CreateDirectory(_stagingDirectory);
        string stagingPath = CreateStagingFilePath();

        var fs = new FileStream(
            stagingPath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.Read,
            bufferSize: 65536);

        try
        {
            if (hydrateRemote && ctx.Node is not null && ctx.Node.Size > 0)
            {
                RunSync(() => _driveService.DownloadFileAsync(
                    ctx.Node.Id,
                    fs,
                    TransferPriority.Interactive));
                fs.Flush();
                fs.Position = 0;
            }

            ctx.StagingFilePath = stagingPath;
            ctx.StagingStream = fs;
            ctx.ReplaceExisting = ctx.Node is not null;
        }
        catch
        {
            fs.Dispose();
            TryDeleteFile(stagingPath);
            throw;
        }
    }

    private static void DisposeStagingResources(OpenFileContext ctx)
    {
        if (ctx.StagingStream is not null)
        {
            try
            {
                ctx.StagingStream.Dispose();
            }
            catch
            {
                // Ignore disposal exceptions on close.
            }
            finally
            {
                ctx.StagingStream = null;
            }
        }

        if (!string.IsNullOrEmpty(ctx.StagingFilePath))
        {
            TryDeleteFile(ctx.StagingFilePath);
            ctx.StagingFilePath = null;
        }
    }

    private string CreateStagingFilePath() =>
        Path.Combine(_stagingDirectory, $"{Guid.NewGuid():N}.tmp");

    private void CleanupOrphanedStagingFiles()
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(_stagingDirectory, "*.tmp"))
            {
                TryDeleteFile(file);
            }
        }
        catch
        {
            // Best-effort cleanup of orphaned staging files.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp file deletion.
        }
    }

    private ulong ComputeUsedSpaceBytes()
    {
        try
        {
            if (!_driveService.IsUnlocked)
            {
                return 0UL;
            }

            IReadOnlyList<DriveNode> rootChildren = RunSync(() => _repository.ListChildrenAsync(null));
            ulong total = 0UL;
            foreach (DriveNode child in rootChildren)
            {
                if (!child.IsFolder && child.Size > 0)
                {
                    total += (ulong)child.Size;
                }
            }

            return total;
        }
        catch
        {
            return 0UL;
        }
    }

    private FspFileInfo ResolveParentFileInfo(OpenFileContext ctx)
    {
        if (ctx.IsRoot || !ctx.ParentId.HasValue)
        {
            FillFileInfo(OpenFileContext.CreateRoot(_volumeCreationTime), out FspFileInfo rootInfo);
            return rootInfo;
        }

        DriveNode? parent = RunSync(() => _repository.GetNodeByIdAsync(ctx.ParentId.Value));
        if (parent is null)
        {
            FillFileInfo(OpenFileContext.CreateRoot(_volumeCreationTime), out FspFileInfo rootInfo);
            return rootInfo;
        }

        FillNodeFileInfo(parent, out FspFileInfo parentInfo);
        return parentInfo;
    }

    private void FillFileInfo(OpenFileContext ctx, out FspFileInfo fileInfo)
    {
        fileInfo = default;
        if (ctx.IsRoot)
        {
            fileInfo.FileAttributes = FileAttributeDirectory;
            fileInfo.FileSize = 0;
            fileInfo.AllocationSize = 0;
            fileInfo.CreationTime = _volumeCreationTime;
            fileInfo.LastAccessTime = _volumeCreationTime;
            fileInfo.LastWriteTime = _volumeCreationTime;
            fileInfo.ChangeTime = _volumeCreationTime;
            fileInfo.IndexNumber = 1;
            return;
        }

        ulong size = ctx.IsDirectory ? 0UL : (ulong)Math.Max(0L, ctx.GetCurrentSize());
        fileInfo.FileAttributes = ctx.FileAttributes;
        fileInfo.FileSize = size;
        fileInfo.AllocationSize = ctx.IsDirectory || size == 0UL
            ? 0UL
            : ((size + AllocationUnitBytes - 1UL) / AllocationUnitBytes) * AllocationUnitBytes;
        fileInfo.CreationTime = ctx.CreationTime;
        fileInfo.LastAccessTime = ctx.LastAccessTime;
        fileInfo.LastWriteTime = ctx.LastWriteTime;
        fileInfo.ChangeTime = ctx.ChangeTime;
        fileInfo.IndexNumber = ComputeIndexNumber(ctx.Node?.Id ?? ctx.TempId);
    }

    private static void FillNodeFileInfo(DriveNode node, out FspFileInfo fileInfo)
    {
        fileInfo = default;
        ulong size = node.IsFolder ? 0UL : (ulong)Math.Max(0L, node.Size);
        ulong ft = UnixMsToFileTime(node.ModifiedAt);

        fileInfo.FileAttributes = node.IsFolder ? FileAttributeDirectory : FileAttributeNormal;
        fileInfo.FileSize = size;
        fileInfo.AllocationSize = node.IsFolder || size == 0UL
            ? 0UL
            : ((size + AllocationUnitBytes - 1UL) / AllocationUnitBytes) * AllocationUnitBytes;
        fileInfo.CreationTime = ft;
        fileInfo.LastAccessTime = ft;
        fileInfo.LastWriteTime = ft;
        fileInfo.ChangeTime = ft;
        fileInfo.IndexNumber = ComputeIndexNumber(node.Id);
    }

    private static ulong UnixMsToFileTime(long unixMs)
    {
        if (unixMs <= 0)
        {
            return (ulong)DateTimeOffset.UtcNow.ToFileTime();
        }

        try
        {
            return (ulong)DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToFileTime();
        }
        catch (ArgumentOutOfRangeException)
        {
            return (ulong)DateTimeOffset.UtcNow.ToFileTime();
        }
    }

    private static ulong ComputeIndexNumber(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes);
        return BitConverter.ToUInt64(bytes[..8]) ^ BitConverter.ToUInt64(bytes[8..]);
    }

    private static uint ComputeVolumeSerialNumber(string? seed)
    {
        if (string.IsNullOrEmpty(seed))
        {
            return 0x5444_5256; // "TDRV"
        }

        unchecked
        {
            uint hash = 2166136261u;
            foreach (char c in seed)
            {
                hash ^= c;
                hash *= 16777619u;
            }

            return hash == 0 ? 0x5444_5256u : hash;
        }
    }

    private static byte[] CreateDefaultSecurityDescriptor()
    {
        var sd = new RawSecurityDescriptor("O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;WD)");
        byte[] bytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes, 0);
        return bytes;
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "\\";
        }

        string replaced = path.Replace('/', '\\').Trim();
        string[] parts = replaced.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? "\\" : "\\" + string.Join('\\', parts);
    }

    private static bool IsRootPath(string normalizedPath) =>
        string.Equals(normalizedPath, "\\", StringComparison.Ordinal);

    private static (string ParentPath, string Name) SplitParentAndName(string normalizedPath)
    {
        int lastSep = normalizedPath.LastIndexOf('\\');
        if (lastSep <= 0)
        {
            return ("\\", normalizedPath.TrimStart('\\'));
        }

        string parent = normalizedPath[..lastSep];
        string name = normalizedPath[(lastSep + 1)..];
        return (string.IsNullOrEmpty(parent) ? "\\" : parent, name);
    }

    private static T RunSync<T>(Func<Task<T>> action)
    {
        if (SynchronizationContext.Current is null)
        {
            return action().GetAwaiter().GetResult();
        }

        return Task.Run(action).GetAwaiter().GetResult();
    }

    private static void RunSync(Func<Task> action)
    {
        if (SynchronizationContext.Current is null)
        {
            action().GetAwaiter().GetResult();
            return;
        }

        Task.Run(action).GetAwaiter().GetResult();
    }

    private sealed class OpenFileContext
    {
        public object SyncRoot { get; } = new();
        public Guid TempId { get; } = Guid.NewGuid();
        public bool IsRoot { get; init; }
        public bool IsDirectory { get; init; }
        public DriveNode? Node { get; set; }
        public string NormalizedPath { get; set; } = "\\";
        public Guid? ParentId { get; set; }
        public string Name { get; set; } = string.Empty;
        public FileStream? StagingStream { get; set; }
        public string? StagingFilePath { get; set; }
        public bool IsDirty { get; set; }
        public bool IsNewFile { get; set; }
        public bool ReplaceExisting { get; set; }
        public uint FileAttributes { get; set; }
        public ulong CreationTime { get; set; }
        public ulong LastAccessTime { get; set; }
        public ulong LastWriteTime { get; set; }
        public ulong ChangeTime { get; set; }

        public long GetCurrentSize()
        {
            if (StagingStream is not null)
            {
                return StagingStream.Length;
            }

            return Node?.Size ?? 0L;
        }

        public static OpenFileContext CreateRoot(ulong volumeCreationTime) => new()
        {
            IsRoot = true,
            IsDirectory = true,
            NormalizedPath = "\\",
            FileAttributes = FileAttributeDirectory,
            CreationTime = volumeCreationTime,
            LastAccessTime = volumeCreationTime,
            LastWriteTime = volumeCreationTime,
            ChangeTime = volumeCreationTime
        };

        public static OpenFileContext FromNode(DriveNode node, string normalizedPath)
        {
            ulong ft = UnixMsToFileTime(node.ModifiedAt);
            return new OpenFileContext
            {
                IsRoot = false,
                IsDirectory = node.IsFolder,
                Node = node,
                NormalizedPath = normalizedPath,
                ParentId = node.ParentId,
                Name = node.Name,
                FileAttributes = node.IsFolder ? FileAttributeDirectory : FileAttributeNormal,
                CreationTime = ft,
                LastAccessTime = ft,
                LastWriteTime = ft,
                ChangeTime = ft
            };
        }

        public static OpenFileContext CreateNewFile(
            string normalizedPath,
            Guid? parentId,
            string name,
            FileStream stagingStream,
            string stagingPath,
            uint fileAttributes)
        {
            ulong now = (ulong)DateTimeOffset.UtcNow.ToFileTime();
            return new OpenFileContext
            {
                IsRoot = false,
                IsDirectory = false,
                NormalizedPath = normalizedPath,
                ParentId = parentId,
                Name = name,
                StagingStream = stagingStream,
                StagingFilePath = stagingPath,
                IsDirty = true,
                IsNewFile = true,
                FileAttributes = fileAttributes,
                CreationTime = now,
                LastAccessTime = now,
                LastWriteTime = now,
                ChangeTime = now
            };
        }
    }

    private readonly record struct DirectoryEntry(string Name, FspFileInfo Info);

    private sealed class DirectoryEnumeratorState(List<DirectoryEntry> entries, int startIndex)
    {
        public List<DirectoryEntry> Entries { get; } = entries;
        public int Index { get; set; } = startIndex;
    }
}
