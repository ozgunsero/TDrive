using Microsoft.Extensions.Logging.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Crypto;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Domain.Enums;
using TelegramDrive.Core.Persistence;
using TelegramDrive.Core.Queue;
using TelegramDrive.Core.Services;
using TelegramDrive.Core.Telegram;
using TelegramDrive.Core.Tests.Fakes;
using Xunit;

namespace TelegramDrive.Core.Tests.Services;

public sealed class SyncEngineTests : IAsyncLifetime
{
    private readonly string _rootDir = Path.Combine(Path.GetTempPath(), $"td_sync_test_{Guid.NewGuid():N}");

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_rootDir);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        if (Directory.Exists(_rootDir))
        {
            Directory.Delete(_rootDir, recursive: true);
        }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task MultiDeviceSync_ReplicatesFoldersFilesRenamesMovesAndDeletes()
    {
        var transport = new FakeTelegramTransport();
        (SqliteDriveRepository repoA, SyncEngine engineA, byte[] key) = await CreateDeviceAsync("DeviceA", transport);
        (SqliteDriveRepository repoB, SyncEngine engineB, _) = await CreateDeviceAsync("DeviceB", transport, masterKeyOverride: key);

        await using (repoA)
        await using (repoB)
        {
            TelegramChannelSet channelsA = await engineA.EnsureProvisionedAsync();
            TelegramChannelSet channelsB = await engineB.EnsureProvisionedAsync();

            Guid folderId = Guid.CreateVersion7();
            Guid folder2Id = Guid.CreateVersion7();
            Guid fileId = Guid.CreateVersion7();

            await engineA.PublishDeltaAsync(new DeltaOperation
            {
                Type = DeltaOperationType.AddFolder,
                NodeId = folderId,
                Name = "Work",
                IsFolder = true
            }, channelsA, key);

            await engineA.PublishDeltaAsync(new DeltaOperation
            {
                Type = DeltaOperationType.AddFolder,
                NodeId = folder2Id,
                Name = "Archive",
                IsFolder = true
            }, channelsA, key);

            await engineA.PublishDeltaAsync(new DeltaOperation
            {
                Type = DeltaOperationType.AddFile,
                NodeId = fileId,
                ParentId = folderId,
                Name = "draft.txt",
                Size = 100,
                ContentHash = "hash1"
            }, channelsA, key);

            DriveNode? createdFile = await repoA.GetNodeByIdAsync(fileId);
            Assert.NotNull(createdFile);

            await engineA.PublishDeltaAsync(new DeltaOperation
            {
                Type = DeltaOperationType.Rename,
                NodeId = fileId,
                ParentId = folderId,
                Name = "final.txt",
                BaseMsgId = createdFile.LastMsgId
            }, channelsA, key);

            DriveNode? renamedFile = await repoA.GetNodeByIdAsync(fileId);
            await engineA.PublishDeltaAsync(new DeltaOperation
            {
                Type = DeltaOperationType.Move,
                NodeId = fileId,
                ParentId = folder2Id,
                Name = "final.txt",
                BaseMsgId = renamedFile!.LastMsgId
            }, channelsA, key);

            int pulled = await engineB.PullAndApplyDeltasAsync(channelsB, key);
            Assert.Equal(5, pulled);

            DriveNode? resolvedOnB = await repoB.ResolvePathAsync("Archive/final.txt");
            Assert.NotNull(resolvedOnB);
            Assert.Equal(fileId, resolvedOnB.Id);

            DriveNode? movedFile = await repoA.GetNodeByIdAsync(fileId);
            await engineA.PublishDeltaAsync(new DeltaOperation
            {
                Type = DeltaOperationType.Delete,
                NodeId = fileId,
                BaseMsgId = movedFile!.LastMsgId
            }, channelsA, key);

            await engineB.PullAndApplyDeltasAsync(channelsB, key);
            Assert.Null(await repoB.ResolvePathAsync("Archive/final.txt"));
        }
    }

    [Fact]
    public async Task OfflineConflict_HigherMessageIdWins_AndPreservesLosingConflictCopy()
    {
        var transport = new FakeTelegramTransport();
        (SqliteDriveRepository repoA, SyncEngine engineA, byte[] key) = await CreateDeviceAsync("Laptop", transport);
        (SqliteDriveRepository repoB, SyncEngine engineB, _) = await CreateDeviceAsync("Telefon", transport, masterKeyOverride: key);

        await using (repoA)
        await using (repoB)
        {
            TelegramChannelSet channelsA = await engineA.EnsureProvisionedAsync();
            TelegramChannelSet channelsB = await engineB.EnsureProvisionedAsync();

            Guid fileId = Guid.CreateVersion7();
            long baseMsgId = await engineA.PublishDeltaAsync(new DeltaOperation
            {
                Type = DeltaOperationType.AddFile,
                NodeId = fileId,
                Name = "rapor.docx",
                Size = 10,
                ContentHash = "v1"
            }, channelsA, key);

            await engineB.PullAndApplyDeltasAsync(channelsB, key);

            // Both devices edit the same file offline based on baseMsgId.
            await engineA.PublishDeltaAsync(new DeltaOperation
            {
                Type = DeltaOperationType.UpdateFile,
                NodeId = fileId,
                Name = "rapor.docx",
                Size = 20,
                ContentHash = "v2-laptop",
                BaseMsgId = baseMsgId
            }, channelsA, key);

            // Device B publishes later => higher MessageId => wins primary name.
            await engineB.PublishDeltaAsync(new DeltaOperation
            {
                Type = DeltaOperationType.UpdateFile,
                NodeId = fileId,
                Name = "rapor.docx",
                Size = 30,
                ContentHash = "v2-telefon",
                BaseMsgId = baseMsgId
            }, channelsB, key);

            await engineA.PullAndApplyDeltasAsync(channelsA, key);
            await engineB.PullAndApplyDeltasAsync(channelsB, key);

            DriveNode? primaryA = await repoA.ResolvePathAsync("rapor.docx");
            DriveNode? primaryB = await repoB.ResolvePathAsync("rapor.docx");
            Assert.NotNull(primaryA);
            Assert.NotNull(primaryB);
            Assert.Equal("v2-telefon", primaryA.ContentHash);
            Assert.Equal("v2-telefon", primaryB.ContentHash);

            DriveNode? conflictA = await repoA.ResolvePathAsync("rapor (Çakışan Kopya - Laptop).docx");
            DriveNode? conflictB = await repoB.ResolvePathAsync("rapor (Çakışan Kopya - Laptop).docx");
            Assert.NotNull(conflictA);
            Assert.NotNull(conflictB);
            Assert.Equal("v2-laptop", conflictA.ContentHash);
            Assert.Equal("v2-laptop", conflictB.ContentHash);
            Assert.Equal(conflictA.Id, conflictB.Id);
        }
    }

    [Fact]
    public async Task SnapshotAndPinning_TriggersAtInterval_AndBootstrapsNewDevice()
    {
        var transport = new FakeTelegramTransport();
        (SqliteDriveRepository repoA, SyncEngine engineA, byte[] key) = await CreateDeviceAsync("Primary", transport, snapshotInterval: 5);

        await using (repoA)
        {
            TelegramChannelSet channelsA = await engineA.EnsureProvisionedAsync();

            for (int i = 1; i <= 5; i++)
            {
                await engineA.PublishDeltaAsync(new DeltaOperation
                {
                    Type = DeltaOperationType.AddFolder,
                    NodeId = Guid.CreateVersion7(),
                    Name = $"Folder_{i}",
                    IsFolder = true
                }, channelsA, key);
            }

            // Snapshot should now be pinned in #TelegramDrive-Index.
            var indexChannelRef = new Abstractions.TelegramChannelRef(channelsA.IndexChannelId, channelsA.IndexAccessHash, TelegramChannelSet.IndexChannelTitle);
            Abstractions.TelegramMessageEnvelope? pinned = await transport.GetPinnedMessageAsync(indexChannelRef);
            Assert.NotNull(pinned);
            Assert.StartsWith("TDSNAP:", pinned.Text);

            // Publish 1 extra delta AFTER the snapshot.
            await engineA.PublishDeltaAsync(new DeltaOperation
            {
                Type = DeltaOperationType.AddFolder,
                NodeId = Guid.CreateVersion7(),
                Name = "Folder_6_AfterSnap",
                IsFolder = true
            }, channelsA, key);

            // Bootstrap a brand-new Device C from the pinned snapshot + trailing delta.
            (SqliteDriveRepository repoC, SyncEngine engineC, _) = await CreateDeviceAsync("FreshDevice", transport, snapshotInterval: 5, masterKeyOverride: key);
            await using (repoC)
            {
                TelegramChannelSet channelsC = await engineC.EnsureProvisionedAsync();
                bool bootstrapped = await engineC.BootstrapFromSnapshotAsync(channelsC, key);
                Assert.True(bootstrapped);

                IReadOnlyList<DriveNode> children = await repoC.ListChildrenAsync(null);
                Assert.Equal(6, children.Count);
                Assert.NotNull(await repoC.ResolvePathAsync("Folder_1"));
                Assert.NotNull(await repoC.ResolvePathAsync("Folder_6_AfterSnap"));
            }
        }
    }

    [Fact]
    public async Task DeltaBatching_Coalesces50RapidDeltasInto3IndexMessages_AndReplicatesAllToSecondDevice()
    {
        var transport = new FakeTelegramTransport();
        (SqliteDriveRepository repoA, SyncEngine engineA, byte[] key) = await CreateDeviceAsync(
            "BatchSender",
            transport,
            deltaBatchWindowMs: 250,
            deltaBatchMaxItems: 20);
        (SqliteDriveRepository repoB, SyncEngine engineB, _) = await CreateDeviceAsync(
            "BatchReceiver",
            transport,
            masterKeyOverride: key,
            deltaBatchWindowMs: 250,
            deltaBatchMaxItems: 20);

        await using (repoA)
        await using (repoB)
        {
            TelegramChannelSet channelsA = await engineA.EnsureProvisionedAsync();
            TelegramChannelSet channelsB = await engineB.EnsureProvisionedAsync();

            // Publish 50 deltas concurrently -> 20 + 20 + 10 = exactly 3 Telegram messages.
            Task<long>[] publishTasks = Enumerable.Range(1, 50).Select(i =>
                engineA.PublishDeltaAsync(new DeltaOperation
                {
                    Type = DeltaOperationType.AddFile,
                    NodeId = Guid.CreateVersion7(),
                    Name = $"file_{i:D2}.dat",
                    Size = i * 1024,
                    ContentHash = $"hash_{i}"
                }, channelsA, key)).ToArray();

            await Task.WhenAll(publishTasks);

            IReadOnlyList<FakeTelegramTransport.StoredMessage> indexMessages =
                transport.GetAllStoredMessages(channelsA.IndexChannelId);
            Assert.Equal(3, indexMessages.Count);

            int pulled = await engineB.PullAndApplyDeltasAsync(channelsB, key);
            Assert.Equal(50, pulled);

            IReadOnlyList<DriveNode> nodesOnB = await repoB.ListChildrenAsync(null);
            Assert.Equal(50, nodesOnB.Count);
            Assert.NotNull(await repoB.ResolvePathAsync("file_50.dat"));
        }
    }

    [Fact]
    public async Task MultiDeviceDriveService_SharesSaltViaVaultInit_AndSyncsWithoutKeyOverride()
    {
        var transport = new FakeTelegramTransport();
        const string passphrase = "SuperSecretPass123!";

        (SqliteDriveRepository repoA, PriorityTransferQueue queueA, DriveService driveA) = await CreateDriveServiceDeviceAsync("Phone", transport);
        (SqliteDriveRepository repoB, PriorityTransferQueue queueB, DriveService driveB) = await CreateDriveServiceDeviceAsync("Desktop", transport);

        await using (repoA)
        await using (repoB)
        await using (queueA)
        await using (queueB)
        using (driveA)
        using (driveB)
        {
            await driveA.InitializeVaultAsync(passphrase);
            await driveB.InitializeVaultAsync(passphrase);

            DriveNode created = await driveA.CreateFolderAsync(null, "deneme");
            Assert.Equal("deneme", created.Name);

            int synced = await driveB.SyncNowAsync();
            Assert.True(synced >= 1);

            DriveNode? resolvedOnB = await driveB.ResolvePathAsync("deneme");
            Assert.NotNull(resolvedOnB);
            Assert.True(resolvedOnB.IsFolder);
            Assert.Equal(created.Id, resolvedOnB.Id);
        }
    }

    [Fact]
    public async Task PullAndApplyDeltas_SkipsUndecryptableOrphanMessage_WithoutThrowing()
    {
        var transport = new FakeTelegramTransport();
        (SqliteDriveRepository repoA, SyncEngine engineA, byte[] keyA) = await CreateDeviceAsync("DeviceA", transport);
        (SqliteDriveRepository repoOther, SyncEngine engineOther, byte[] otherKey) = await CreateDeviceAsync("WrongSaltDevice", transport);

        await using (repoA)
        await using (repoOther)
        {
            TelegramChannelSet channelsA = await engineA.EnsureProvisionedAsync();

            // Publish an undecryptable orphan message encrypted with a mismatched key/salt.
            await engineOther.PublishDeltaAsync(new DeltaOperation
            {
                Type = DeltaOperationType.AddFolder,
                NodeId = Guid.CreateVersion7(),
                Name = "orphan_wrong_key",
                IsFolder = true
            }, channelsA, otherKey);

            // Publish a valid delta with keyA.
            await engineA.PublishDeltaAsync(new DeltaOperation
            {
                Type = DeltaOperationType.AddFolder,
                NodeId = Guid.CreateVersion7(),
                Name = "valid_folder",
                IsFolder = true
            }, channelsA, keyA);

            // Sync into a clean second device using keyA -> skips orphan, applies valid folder without throwing.
            (SqliteDriveRepository repoB, SyncEngine engineB, _) = await CreateDeviceAsync("DeviceB", transport, masterKeyOverride: keyA);
            await using (repoB)
            {
                TelegramChannelSet channelsB = await engineB.EnsureProvisionedAsync();
                int applied = await engineB.PullAndApplyDeltasAsync(channelsB, keyA);
                Assert.Equal(1, applied);

                Assert.Null(await repoB.ResolvePathAsync("orphan_wrong_key"));
                Assert.NotNull(await repoB.ResolvePathAsync("valid_folder"));
            }
        }
    }

    private async Task<(SqliteDriveRepository Repo, PriorityTransferQueue Queue, DriveService Drive)> CreateDriveServiceDeviceAsync(
        string deviceName,
        FakeTelegramTransport transport)
    {
        string dir = Path.Combine(_rootDir, $"{deviceName}_{Guid.NewGuid():N}");
        var options = new TelegramDriveOptions
        {
            DeviceName = deviceName,
            DataDirectory = dir,
            DeltaBatchWindowMs = 0,
            Argon2 = new Argon2Options { MemorySizeKb = 1024, Iterations = 1, DegreeOfParallelism = 1 }
        };

        var repo = new SqliteDriveRepository(options);
        await repo.InitializeAsync();
        var crypto = new AesGcmCryptoService(options);
        var queue = new PriorityTransferQueue(options, NullLogger<PriorityTransferQueue>.Instance);
        var chunks = new ChunkTransferService(transport, queue, crypto, repo, options);
        var provisioner = new TelegramChannelProvisioner(transport, repo, NullLogger<TelegramChannelProvisioner>.Instance);
        var sync = new SyncEngine(transport, repo, crypto, provisioner, options, NullLogger<SyncEngine>.Instance);
        var thumbs = new ThumbnailService(transport, queue, crypto, options);
        var drive = new DriveService(repo, crypto, chunks, sync, thumbs, options);
        return (repo, queue, drive);
    }

    private async Task<(SqliteDriveRepository Repo, SyncEngine Engine, byte[] Key)> CreateDeviceAsync(
        string deviceName,
        FakeTelegramTransport transport,
        int snapshotInterval = 500,
        byte[]? masterKeyOverride = null,
        int deltaBatchWindowMs = 0,
        int deltaBatchMaxItems = 20)
    {
        string dir = Path.Combine(_rootDir, $"{deviceName}_{Guid.NewGuid():N}");
        var options = new TelegramDriveOptions
        {
            DeviceName = deviceName,
            DataDirectory = dir,
            SnapshotDeltaInterval = snapshotInterval,
            DeltaBatchWindowMs = deltaBatchWindowMs,
            DeltaBatchMaxItems = deltaBatchMaxItems,
            Argon2 = new Argon2Options { MemorySizeKb = 1024, Iterations = 1, DegreeOfParallelism = 1 }
        };

        var repo = new SqliteDriveRepository(options);
        await repo.InitializeAsync();
        var crypto = new AesGcmCryptoService(options);
        byte[] key = masterKeyOverride ?? crypto.DeriveMasterKey("SyncPassphrase!", crypto.GenerateSalt());
        var provisioner = new TelegramChannelProvisioner(transport, repo, NullLogger<TelegramChannelProvisioner>.Instance);
        var engine = new SyncEngine(transport, repo, crypto, provisioner, options, NullLogger<SyncEngine>.Instance);
        return (repo, engine, key);
    }
}
