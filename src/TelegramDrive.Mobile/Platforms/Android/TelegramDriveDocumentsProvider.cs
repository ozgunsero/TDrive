using Android;
using Android.Content;
using Android.Database;
using Android.OS;
using Android.Provider;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Domain.Enums;
using TelegramDrive.Mobile.Services;
using NetUri = Android.Net.Uri;

namespace TelegramDrive.Mobile.Platforms.Android;

/// <summary>
/// Android Storage Access Framework (SAF) DocumentsProvider exposing TelegramDrive in the system Files picker.
/// </summary>
[ContentProvider(
    ["com.telegramdrive.mobile.documents"],
    Name = "com.telegramdrive.mobile.TelegramDriveDocumentsProvider",
    Exported = true,
    GrantUriPermissions = true,
    Permission = Manifest.Permission.ManageDocuments)]
public sealed class TelegramDriveDocumentsProvider : DocumentsProvider
{
    private const string Authority = "com.telegramdrive.mobile.documents";
    private const string RootId = "telegramdrive_root";
    private const string RootDocumentId = "root";

    private static readonly string[] DefaultRootProjection =
    [
        DocumentsContract.Root.ColumnRootId,
        DocumentsContract.Root.ColumnFlags,
        DocumentsContract.Root.ColumnTitle,
        DocumentsContract.Root.ColumnSummary,
        DocumentsContract.Root.ColumnDocumentId,
        DocumentsContract.Root.ColumnMimeTypes,
        DocumentsContract.Root.ColumnIcon
    ];

    private static readonly string[] DefaultDocumentProjection =
    [
        DocumentsContract.Document.ColumnDocumentId,
        DocumentsContract.Document.ColumnMimeType,
        DocumentsContract.Document.ColumnDisplayName,
        DocumentsContract.Document.ColumnLastModified,
        DocumentsContract.Document.ColumnFlags,
        DocumentsContract.Document.ColumnSize
    ];

    public override bool OnCreate()
    {
        return true;
    }

    public override ICursor QueryRoots(string[]? projection)
    {
        var result = new MatrixCursor(projection ?? DefaultRootProjection);
        MatrixCursor.RowBuilder? row = result.NewRow();
        if (row is null)
        {
            return result;
        }

        int rootFlags = (int)(DocumentRootFlags.SupportsCreate | DocumentRootFlags.SupportsIsChild);

        row.Add(DocumentsContract.Root.ColumnRootId, RootId);
        row.Add(DocumentsContract.Root.ColumnFlags, rootFlags);
        row.Add(DocumentsContract.Root.ColumnTitle, "TelegramDrive");
        row.Add(DocumentsContract.Root.ColumnSummary, "Şifreli Bulut Depolama");
        row.Add(DocumentsContract.Root.ColumnDocumentId, RootDocumentId);
        row.Add(DocumentsContract.Root.ColumnMimeTypes, "*/*");
        row.Add(DocumentsContract.Root.ColumnIcon, global::Android.Resource.Drawable.IcMenuGallery);

        return result;
    }

    public override ICursor QueryDocument(string? documentId, string[]? projection)
    {
        var result = new MatrixCursor(projection ?? DefaultDocumentProjection);

        if (string.Equals(documentId, RootDocumentId, StringComparison.Ordinal))
        {
            IncludeRootRow(result);
            return result;
        }

        if (!Guid.TryParse(documentId, out Guid nodeId))
        {
            return result;
        }

        IDriveRepository repository = GetRepository();
        DriveNode? node = repository.GetNodeByIdAsync(nodeId).GetAwaiter().GetResult();
        if (node is not null)
        {
            IncludeNodeRow(result, node);
        }

        return result;
    }

    public override ICursor QueryChildDocuments(string? parentDocumentId, string[]? projection, string? sortOrder)
    {
        var result = new MatrixCursor(projection ?? DefaultDocumentProjection);
        Guid? parentId = ParseParentId(parentDocumentId);

        IDriveRepository repository = GetRepository();
        IReadOnlyList<DriveNode> children = repository.ListChildrenAsync(parentId).GetAwaiter().GetResult();

        foreach (DriveNode child in children)
        {
            IncludeNodeRow(result, child);
        }

        NetUri? notifyUri = DocumentsContract.BuildChildDocumentsUri(Authority, parentDocumentId);
        if (Context?.ContentResolver is { } resolver && notifyUri is not null)
        {
            result.SetNotificationUri(resolver, notifyUri);
        }

        return result;
    }

    public override bool IsChildDocument(string? parentDocumentId, string? documentId)
    {
        if (string.Equals(documentId, RootDocumentId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!Guid.TryParse(documentId, out Guid childId))
        {
            return false;
        }

        Guid? expectedParentId = ParseParentId(parentDocumentId);
        IDriveRepository repository = GetRepository();
        DriveNode? current = repository.GetNodeByIdAsync(childId).GetAwaiter().GetResult();

        while (current is not null)
        {
            if (current.ParentId == expectedParentId)
            {
                return true;
            }

            if (!current.ParentId.HasValue)
            {
                break;
            }

            current = repository.GetNodeByIdAsync(current.ParentId.Value).GetAwaiter().GetResult();
        }

        return false;
    }

    public override ParcelFileDescriptor OpenDocument(string? documentId, string? mode, CancellationSignal? signal)
    {
        if (!Guid.TryParse(documentId, out Guid nodeId))
        {
            throw new Java.IO.FileNotFoundException($"Invalid document id: {documentId}");
        }

        IServiceProvider services = MobileServiceLocator.GetServices();
        var repository = services.GetRequiredService<IDriveRepository>();
        var driveService = services.GetRequiredService<IDriveService>();
        var vaultSession = services.GetRequiredService<IMobileVaultSession>();
        var logger = services.GetRequiredService<ILogger<TelegramDriveDocumentsProvider>>();

        repository.InitializeAsync().GetAwaiter().GetResult();
        if (!vaultSession.IsUnlocked)
        {
            vaultSession.TryAutoUnlockAsync().GetAwaiter().GetResult();
        }

        DriveNode? node = repository.GetNodeByIdAsync(nodeId).GetAwaiter().GetResult();
        if (node is null || node.IsFolder)
        {
            throw new Java.IO.FileNotFoundException($"Document not found: {documentId}");
        }

        bool isWrite = !string.IsNullOrEmpty(mode) && mode.Contains('w', StringComparison.OrdinalIgnoreCase);

        if (!isWrite)
        {
            IOfflinePinService? offlinePinService = services.GetService<IOfflinePinService>();
            if (offlinePinService is not null)
            {
                string? localPinnedPath = offlinePinService.TryGetLocalFilePathAsync(nodeId).GetAwaiter().GetResult();
                if (!string.IsNullOrWhiteSpace(localPinnedPath) && File.Exists(localPinnedPath))
                {
                    return ParcelFileDescriptor.Open(new Java.IO.File(localPinnedPath), ParcelFileMode.ReadOnly)
                        ?? throw new Java.IO.FileNotFoundException($"Failed to open offline-pinned file: {documentId}");
                }
            }
        }

        if (!driveService.IsUnlocked)
        {
            throw new Java.Lang.SecurityException("TelegramDrive vault is locked.");
        }

        ParcelFileDescriptor[] pipe = ParcelFileDescriptor.CreatePipe()
            ?? throw new Java.IO.IOException("Failed to create ParcelFileDescriptor pipe.");

        ParcelFileDescriptor readEnd = pipe[0];
        ParcelFileDescriptor writeEnd = pipe[1];

        var cts = new CancellationTokenSource();
        signal?.SetOnCancelListener(new ActionCancelListener(cts.Cancel));

        if (!isWrite)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var fdHandle = new SafeFileHandle((nint)writeEnd.DetachFd(), ownsHandle: true);
                    await using var outputStream = new FileStream(fdHandle, FileAccess.Write, bufferSize: 64 * 1024);
                    await driveService.DownloadFileAsync(
                        nodeId,
                        outputStream,
                        TransferPriority.Interactive,
                        ct: cts.Token).ConfigureAwait(false);
                    await outputStream.FlushAsync(cts.Token).ConfigureAwait(false);
                }
                catch (global::System.OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "SAF OpenDocument read stream failed for {NodeId}.", nodeId);
                }
                finally
                {
                    writeEnd.Dispose();
                    cts.Dispose();
                }
            });

            return readEnd;
        }

        // Write mode: read incoming bytes from pipe and upload to encrypted vault on stream completion.
        _ = Task.Run(async () =>
        {
            string tempFile = Path.Combine(FileSystem.CacheDirectory, $"saf_{nodeId:N}.tmp");
            try
            {
                using (var fdHandle = new SafeFileHandle((nint)readEnd.DetachFd(), ownsHandle: true))
                await using (var inputStream = new FileStream(fdHandle, FileAccess.Read, bufferSize: 64 * 1024))
                await using (FileStream tempOut = File.Create(tempFile))
                {
                    await inputStream.CopyToAsync(tempOut, cts.Token).ConfigureAwait(false);
                }

                await using FileStream uploadStream = File.OpenRead(tempFile);
                await driveService.UploadFileAsync(
                    node.ParentId,
                    node.Name,
                    uploadStream,
                    uploadStream.Length,
                    priority: TransferPriority.Normal,
                    ct: cts.Token).ConfigureAwait(false);

                if (uploadStream.Length >= 0)
                {
                    await driveService.DeleteAsync(node.Id, cts.Token).ConfigureAwait(false);
                }

                NotifyParentChanged(node.ParentId?.ToString() ?? RootDocumentId);
            }
            catch (global::System.OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "SAF OpenDocument write stream failed for {NodeId}.", nodeId);
            }
            finally
            {
                readEnd.Dispose();
                cts.Dispose();
                TryDeleteFile(tempFile);
            }
        });

        return writeEnd;
    }

    public override string CreateDocument(string? parentDocumentId, string? mimeType, string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            throw new Java.Lang.IllegalArgumentException("Display name is required.");
        }

        Guid? parentId = ParseParentId(parentDocumentId);
        IDriveService driveService = GetUnlockedDriveService();

        DriveNode created;
        if (string.Equals(mimeType, DocumentsContract.Document.MimeTypeDir, StringComparison.Ordinal))
        {
            created = driveService.CreateFolderAsync(parentId, displayName).GetAwaiter().GetResult();
        }
        else
        {
            using var empty = new MemoryStream();
            created = driveService.UploadFileAsync(
                parentId,
                displayName,
                empty,
                0,
                priority: TransferPriority.Interactive).GetAwaiter().GetResult();
        }

        NotifyParentChanged(parentDocumentId);
        return created.Id.ToString();
    }

    public override void DeleteDocument(string? documentId)
    {
        if (!Guid.TryParse(documentId, out Guid nodeId))
        {
            throw new Java.IO.FileNotFoundException($"Invalid document id: {documentId}");
        }

        IServiceProvider services = MobileServiceLocator.GetServices();
        var repository = services.GetRequiredService<IDriveRepository>();
        DriveNode? existing = repository.GetNodeByIdAsync(nodeId).GetAwaiter().GetResult();

        IDriveService driveService = GetUnlockedDriveService();
        driveService.DeleteAsync(nodeId).GetAwaiter().GetResult();

        string parentDocId = existing?.ParentId?.ToString() ?? RootDocumentId;
        NotifyParentChanged(parentDocId);
    }

    public override string RenameDocument(string? documentId, string? displayName)
    {
        if (!Guid.TryParse(documentId, out Guid nodeId) || string.IsNullOrWhiteSpace(displayName))
        {
            throw new Java.Lang.IllegalArgumentException("Valid document id and display name are required.");
        }

        IDriveService driveService = GetUnlockedDriveService();
        DriveNode renamed = driveService.RenameAsync(nodeId, displayName).GetAwaiter().GetResult();

        string parentDocId = renamed.ParentId?.ToString() ?? RootDocumentId;
        NotifyParentChanged(parentDocId);
        return renamed.Id.ToString();
    }

    private static IDriveRepository GetRepository()
    {
        IServiceProvider services = MobileServiceLocator.GetServices();
        var repository = services.GetRequiredService<IDriveRepository>();
        repository.InitializeAsync().GetAwaiter().GetResult();
        return repository;
    }

    private static IDriveService GetUnlockedDriveService()
    {
        IServiceProvider services = MobileServiceLocator.GetServices();
        var repository = services.GetRequiredService<IDriveRepository>();
        var vaultSession = services.GetRequiredService<IMobileVaultSession>();
        var driveService = services.GetRequiredService<IDriveService>();

        repository.InitializeAsync().GetAwaiter().GetResult();
        if (!vaultSession.IsUnlocked)
        {
            vaultSession.TryAutoUnlockAsync().GetAwaiter().GetResult();
        }

        if (!driveService.IsUnlocked)
        {
            throw new Java.Lang.SecurityException("TelegramDrive vault is locked.");
        }

        return driveService;
    }

    private void NotifyParentChanged(string? parentDocumentId)
    {
        string targetParent = string.IsNullOrEmpty(parentDocumentId) ? RootDocumentId : parentDocumentId;
        NetUri? notifyUri = DocumentsContract.BuildChildDocumentsUri(Authority, targetParent);
        if (notifyUri is not null)
        {
            Context?.ContentResolver?.NotifyChange(notifyUri, null);
        }
    }

    private static Guid? ParseParentId(string? parentDocumentId)
    {
        if (string.IsNullOrEmpty(parentDocumentId) ||
            string.Equals(parentDocumentId, RootDocumentId, StringComparison.Ordinal))
        {
            return null;
        }

        return Guid.TryParse(parentDocumentId, out Guid id) ? id : null;
    }

    private static void IncludeRootRow(MatrixCursor result)
    {
        MatrixCursor.RowBuilder? row = result.NewRow();
        if (row is null)
        {
            return;
        }

        int flags = (int)DocumentContractFlags.DirSupportsCreate;
        row.Add(DocumentsContract.Document.ColumnDocumentId, RootDocumentId);
        row.Add(DocumentsContract.Document.ColumnMimeType, DocumentsContract.Document.MimeTypeDir);
        row.Add(DocumentsContract.Document.ColumnDisplayName, "TelegramDrive");
        row.Add(DocumentsContract.Document.ColumnLastModified, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        row.Add(DocumentsContract.Document.ColumnFlags, flags);
        row.Add(DocumentsContract.Document.ColumnSize, 0L);
    }

    private static void IncludeNodeRow(MatrixCursor result, DriveNode node)
    {
        MatrixCursor.RowBuilder? row = result.NewRow();
        if (row is null)
        {
            return;
        }

        DocumentContractFlags flags = DocumentContractFlags.SupportsDelete | DocumentContractFlags.SupportsRename;
        if (node.IsFolder)
        {
            flags |= DocumentContractFlags.DirSupportsCreate;
        }
        else
        {
            flags |= DocumentContractFlags.SupportsWrite;
            if (node.ThumbMsgId.HasValue)
            {
                flags |= DocumentContractFlags.SupportsThumbnail;
            }
        }

        string mimeType = node.IsFolder
            ? DocumentsContract.Document.MimeTypeDir
            : MediaFileClassifier.GetMimeType(node.Name);

        row.Add(DocumentsContract.Document.ColumnDocumentId, node.Id.ToString());
        row.Add(DocumentsContract.Document.ColumnMimeType, mimeType);
        row.Add(DocumentsContract.Document.ColumnDisplayName, node.Name);
        row.Add(DocumentsContract.Document.ColumnLastModified, node.ModifiedAt);
        row.Add(DocumentsContract.Document.ColumnFlags, (int)flags);
        row.Add(DocumentsContract.Document.ColumnSize, node.Size);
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
        catch (IOException)
        {
        }
    }

    private sealed class ActionCancelListener(Action onCancel) : Java.Lang.Object, CancellationSignal.IOnCancelListener
    {
        public void OnCancel() => onCancel();
    }
}
