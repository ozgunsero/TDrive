using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Domain.Enums;

namespace TelegramDrive.Mobile.Services;

/// <summary>
/// Downloads and persists offline-pinned files under AppDataDirectory/offline with a thread-safe JSON index.
/// </summary>
public sealed class OfflinePinService : IOfflinePinService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly IDriveService _driveService;
    private readonly ILogger<OfflinePinService> _logger;
    private readonly string _offlineDir;
    private readonly string _indexPath;
    private readonly SemaphoreSlim _indexLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _nodeLocks = new();
    private readonly Dictionary<Guid, PinnedFileRecord> _index = new();
    private bool _indexLoaded;

    public OfflinePinService(
        IDriveService driveService,
        ILogger<OfflinePinService> logger)
    {
        _driveService = driveService ?? throw new ArgumentNullException(nameof(driveService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _offlineDir = Path.Combine(FileSystem.AppDataDirectory, "offline");
        _indexPath = Path.Combine(_offlineDir, "pinned.json");
        Directory.CreateDirectory(_offlineDir);
    }

    public async Task<bool> IsPinnedAsync(Guid nodeId, CancellationToken ct = default)
    {
        string? localPath = await TryGetLocalFilePathAsync(nodeId, ct).ConfigureAwait(false);
        return !string.IsNullOrEmpty(localPath);
    }

    public async Task<string?> TryGetLocalFilePathAsync(Guid nodeId, CancellationToken ct = default)
    {
        await _indexLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureIndexLoadedLockedAsync(ct).ConfigureAwait(false);

            if (!_index.TryGetValue(nodeId, out PinnedFileRecord? record))
            {
                return null;
            }

            if (File.Exists(record.LocalPath))
            {
                return record.LocalPath;
            }

            _index.Remove(nodeId);
            await SaveIndexLockedAsync(ct).ConfigureAwait(false);
            return null;
        }
        finally
        {
            _indexLock.Release();
        }
    }

    public async Task<string> PinFileAsync(DriveNode node, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.IsFolder)
        {
            throw new InvalidOperationException("Klasörler çevrimdışı erişim için sabitlenemez.");
        }

        SemaphoreSlim nodeLock = _nodeLocks.GetOrAdd(node.Id, _ => new SemaphoreSlim(1, 1));
        await nodeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string targetPath = BuildOfflineFilePath(node);
            string tempPath = Path.Combine(_offlineDir, $"{node.Id:N}.{Guid.NewGuid():N}.tmp");
            Directory.CreateDirectory(_offlineDir);

            try
            {
                progress?.Report(0d);

                await using (FileStream fs = File.Create(tempPath))
                {
                    await _driveService.DownloadFileAsync(
                        node.Id,
                        fs,
                        TransferPriority.Interactive,
                        (done, total) =>
                        {
                            double ratio = total > 0
                                ? Math.Clamp((double)done / total, 0d, 1d)
                                : 0d;
                            progress?.Report(ratio);
                        },
                        ct).ConfigureAwait(false);
                }

                File.Move(tempPath, targetPath, overwrite: true);
                progress?.Report(1d);

                await _indexLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await EnsureIndexLoadedLockedAsync(ct).ConfigureAwait(false);

                    if (_index.TryGetValue(node.Id, out PinnedFileRecord? previous) &&
                        !string.Equals(previous.LocalPath, targetPath, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDeleteFile(previous.LocalPath);
                    }

                    _index[node.Id] = new PinnedFileRecord
                    {
                        NodeId = node.Id,
                        FileName = node.Name,
                        LocalPath = targetPath,
                        Size = node.Size,
                        PinnedAtUtc = DateTimeOffset.UtcNow
                    };

                    await SaveIndexLockedAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    _indexLock.Release();
                }

                return targetPath;
            }
            finally
            {
                TryDeleteFile(tempPath);
            }
        }
        finally
        {
            nodeLock.Release();
        }
    }

    public async Task UnpinFileAsync(Guid nodeId, CancellationToken ct = default)
    {
        SemaphoreSlim nodeLock = _nodeLocks.GetOrAdd(nodeId, _ => new SemaphoreSlim(1, 1));
        await nodeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string? pathToDelete = null;

            await _indexLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await EnsureIndexLoadedLockedAsync(ct).ConfigureAwait(false);
                if (_index.Remove(nodeId, out PinnedFileRecord? removed))
                {
                    pathToDelete = removed.LocalPath;
                    await SaveIndexLockedAsync(ct).ConfigureAwait(false);
                }
            }
            finally
            {
                _indexLock.Release();
            }

            if (!string.IsNullOrEmpty(pathToDelete))
            {
                TryDeleteFile(pathToDelete);
            }
        }
        finally
        {
            nodeLock.Release();
        }
    }

    public async Task<IReadOnlyList<Guid>> GetPinnedNodeIdsAsync(CancellationToken ct = default)
    {
        await _indexLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureIndexLoadedLockedAsync(ct).ConfigureAwait(false);

            List<Guid>? stale = null;
            foreach (KeyValuePair<Guid, PinnedFileRecord> kv in _index)
            {
                if (!File.Exists(kv.Value.LocalPath))
                {
                    stale ??= [];
                    stale.Add(kv.Key);
                }
            }

            if (stale is not null)
            {
                foreach (Guid id in stale)
                {
                    _index.Remove(id);
                }

                await SaveIndexLockedAsync(ct).ConfigureAwait(false);
            }

            return _index.Keys.ToList();
        }
        finally
        {
            _indexLock.Release();
        }
    }

    private string BuildOfflineFilePath(DriveNode node) =>
        Path.Combine(_offlineDir, $"{node.Id:N}{Path.GetExtension(node.Name)}");

    private async Task EnsureIndexLoadedLockedAsync(CancellationToken ct)
    {
        if (_indexLoaded)
        {
            return;
        }

        _index.Clear();
        if (File.Exists(_indexPath))
        {
            try
            {
                await using FileStream fs = File.OpenRead(_indexPath);
                List<PinnedFileRecord>? records = await JsonSerializer
                    .DeserializeAsync<List<PinnedFileRecord>>(fs, JsonOptions, ct)
                    .ConfigureAwait(false);

                if (records is not null)
                {
                    foreach (PinnedFileRecord record in records)
                    {
                        if (record.NodeId != Guid.Empty && !string.IsNullOrWhiteSpace(record.LocalPath))
                        {
                            _index[record.NodeId] = record;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                _logger.LogWarning(ex, "Pinned index could not be read; starting with empty index.");
            }
        }

        _indexLoaded = true;
    }

    private async Task SaveIndexLockedAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_offlineDir);
        string tempIndexPath = $"{_indexPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            await using (FileStream fs = File.Create(tempIndexPath))
            {
                await JsonSerializer
                    .SerializeAsync(fs, _index.Values.ToList(), JsonOptions, ct)
                    .ConfigureAwait(false);
            }

            File.Move(tempIndexPath, _indexPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(tempIndexPath);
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
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class PinnedFileRecord
    {
        public Guid NodeId { get; set; }
        public string FileName { get; set; } = string.Empty;
        public string LocalPath { get; set; } = string.Empty;
        public long Size { get; set; }
        public DateTimeOffset PinnedAtUtc { get; set; }
    }
}
