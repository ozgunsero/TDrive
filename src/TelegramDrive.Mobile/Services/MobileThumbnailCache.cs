using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Domain.Entities;

namespace TelegramDrive.Mobile.Services;

/// <summary>
/// Downloads and caches decrypted WebP thumbnails from #TelegramDrive-Thumbs on local cache storage.
/// </summary>
public interface IThumbnailCacheService
{
    Task<string?> GetThumbnailPathAsync(DriveNode node, CancellationToken ct = default);

    Task ClearAsync(CancellationToken ct = default);
}

/// <summary>
/// Thread-safe, LRU-bounded disk cache for decrypted WebP thumbnails stored under FileSystem.CacheDirectory.
/// </summary>
public sealed class MobileThumbnailCache : IThumbnailCacheService
{
    public const long DefaultMaxCacheBytes = 128L * 1024 * 1024;

    private sealed class CacheEntry(string cacheKey, string filePath, long sizeBytes)
    {
        public string CacheKey { get; } = cacheKey;
        public string FilePath { get; } = filePath;
        public long SizeBytes { get; set; } = sizeBytes;
    }

    private readonly IThumbnailService _thumbnailService;
    private readonly IMobileVaultSession _vaultSession;
    private readonly ILogger<MobileThumbnailCache> _logger;
    private readonly string _cacheDir;
    private readonly long _maxCacheBytes;
    private readonly ConcurrentDictionary<string, Task<string?>> _inflight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private readonly LinkedList<CacheEntry> _lruList = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _index = new(StringComparer.Ordinal);

    private long _currentSizeBytes;
    private long _cacheGeneration;
    private bool _initialized;

    [ActivatorUtilitiesConstructor]
    public MobileThumbnailCache(
        IThumbnailService thumbnailService,
        IMobileVaultSession vaultSession,
        ILogger<MobileThumbnailCache> logger)
        : this(thumbnailService, vaultSession, logger, DefaultMaxCacheBytes)
    {
    }

    public MobileThumbnailCache(
        IThumbnailService thumbnailService,
        IMobileVaultSession vaultSession,
        ILogger<MobileThumbnailCache> logger,
        long maxCacheBytes)
    {
        _thumbnailService = thumbnailService ?? throw new ArgumentNullException(nameof(thumbnailService));
        _vaultSession = vaultSession ?? throw new ArgumentNullException(nameof(vaultSession));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _maxCacheBytes = Math.Max(0, maxCacheBytes);
        _cacheDir = Path.Combine(FileSystem.CacheDirectory, "thumbnails");
        Directory.CreateDirectory(_cacheDir);
    }

    public async Task<string?> GetThumbnailPathAsync(DriveNode node, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(node);

        if (!node.ThumbMsgId.HasValue)
        {
            return null;
        }

        string cacheKey = $"{node.Id:N}_{node.ThumbMsgId.Value}";
        string targetPath = Path.Combine(_cacheDir, $"{cacheKey}.webp");

        string? cachedPath = await TryTouchCacheHitAsync(cacheKey, targetPath, ct).ConfigureAwait(false);
        if (cachedPath is not null)
        {
            return cachedPath;
        }

        Task<string?> inflightTask = _inflight.GetOrAdd(
            cacheKey,
            _ => FetchAndCacheAsync(node.ThumbMsgId.Value, cacheKey, targetPath));

        return await inflightTask.WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task ClearAsync(CancellationToken ct = default)
    {
        await _cacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Interlocked.Increment(ref _cacheGeneration);
            _lruList.Clear();
            _index.Clear();
            _currentSizeBytes = 0;

            if (Directory.Exists(_cacheDir))
            {
                foreach (string file in Directory.EnumerateFiles(_cacheDir, "*.*", SearchOption.TopDirectoryOnly))
                {
                    TryDelete(file);
                }
            }

            _initialized = true;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    private async Task<string?> TryTouchCacheHitAsync(string cacheKey, string targetPath, CancellationToken ct)
    {
        await _cacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureInitializedLocked();

            if (_index.TryGetValue(cacheKey, out LinkedListNode<CacheEntry>? existingNode))
            {
                if (File.Exists(existingNode.Value.FilePath))
                {
                    _lruList.Remove(existingNode);
                    _lruList.AddFirst(existingNode);
                    TryTouch(existingNode.Value.FilePath);
                    return existingNode.Value.FilePath;
                }

                RemoveNodeLocked(existingNode, deleteFile: false);
                return null;
            }

            if (File.Exists(targetPath))
            {
                long size = new FileInfo(targetPath).Length;
                if (size > 0 && (_maxCacheBytes == 0 || size <= _maxCacheBytes))
                {
                    AddOrUpdateLocked(cacheKey, targetPath, size);
                    EvictOverflowLocked();
                    TryTouch(targetPath);
                    return File.Exists(targetPath) ? targetPath : null;
                }
            }

            return null;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    private async Task<string?> FetchAndCacheAsync(
        long thumbMsgId,
        string cacheKey,
        string targetPath)
    {
        long startGeneration = Interlocked.Read(ref _cacheGeneration);
        byte[]? masterKey = null;
        string tempPath = Path.Combine(_cacheDir, $"{cacheKey}_{Guid.NewGuid():N}.tmp");

        try
        {
            TelegramChannelSet? channels = _vaultSession.Channels;
            masterKey = _vaultSession.CopyMasterKeyOrNull();
            if (channels is null || masterKey is null)
            {
                return null;
            }

            byte[] webpBytes = await _thumbnailService
                .DownloadThumbnailAsync(thumbMsgId, channels, masterKey, CancellationToken.None)
                .ConfigureAwait(false);

            if (webpBytes.Length == 0)
            {
                return null;
            }

            Directory.CreateDirectory(_cacheDir);
            await File.WriteAllBytesAsync(tempPath, webpBytes, CancellationToken.None).ConfigureAwait(false);

            await _cacheLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                EnsureInitializedLocked();

                // If ClearAsync ran while downloading, discard this stale result.
                if (Interlocked.Read(ref _cacheGeneration) != startGeneration)
                {
                    return null;
                }

                if (_maxCacheBytes > 0 && webpBytes.LongLength > _maxCacheBytes)
                {
                    return null;
                }

                File.Move(tempPath, targetPath, overwrite: true);
                AddOrUpdateLocked(cacheKey, targetPath, webpBytes.LongLength);
                EvictOverflowLocked();

                return _index.ContainsKey(cacheKey) && File.Exists(targetPath) ? targetPath : null;
            }
            finally
            {
                _cacheLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch thumbnail #{ThumbMsgId}.", thumbMsgId);
            return null;
        }
        finally
        {
            if (masterKey is not null)
            {
                CryptographicOperations.ZeroMemory(masterKey);
            }

            TryDelete(tempPath);
            _inflight.TryRemove(cacheKey, out _);
        }
    }

    private void EnsureInitializedLocked()
    {
        if (_initialized)
        {
            return;
        }

        _lruList.Clear();
        _index.Clear();
        _currentSizeBytes = 0;

        if (Directory.Exists(_cacheDir))
        {
            List<FileInfo> files = new DirectoryInfo(_cacheDir)
                .EnumerateFiles("*.webp", SearchOption.TopDirectoryOnly)
                .OrderByDescending(f => f.LastAccessTimeUtc)
                .ToList();

            foreach (FileInfo fi in files)
            {
                string cacheKey = Path.GetFileNameWithoutExtension(fi.Name);
                var entry = new CacheEntry(cacheKey, fi.FullName, fi.Length);
                LinkedListNode<CacheEntry> node = _lruList.AddLast(entry);
                _index[cacheKey] = node;
                _currentSizeBytes += fi.Length;
            }

            EvictOverflowLocked();
        }

        _initialized = true;
    }

    private void AddOrUpdateLocked(string cacheKey, string filePath, long sizeBytes)
    {
        if (_index.TryGetValue(cacheKey, out LinkedListNode<CacheEntry>? existingNode))
        {
            _currentSizeBytes += sizeBytes - existingNode.Value.SizeBytes;
            existingNode.Value.SizeBytes = sizeBytes;
            _lruList.Remove(existingNode);
            _lruList.AddFirst(existingNode);
            return;
        }

        var entry = new CacheEntry(cacheKey, filePath, sizeBytes);
        LinkedListNode<CacheEntry> node = _lruList.AddFirst(entry);
        _index[cacheKey] = node;
        _currentSizeBytes += sizeBytes;
    }

    private void EvictOverflowLocked()
    {
        while (_currentSizeBytes > _maxCacheBytes && _lruList.Last is not null)
        {
            RemoveNodeLocked(_lruList.Last, deleteFile: true);
        }
    }

    private void RemoveNodeLocked(LinkedListNode<CacheEntry> node, bool deleteFile)
    {
        _lruList.Remove(node);
        _index.Remove(node.Value.CacheKey);
        _currentSizeBytes = Math.Max(0, _currentSizeBytes - node.Value.SizeBytes);

        if (deleteFile)
        {
            TryDelete(node.Value.FilePath);
        }
    }

    private static void TryTouch(string path)
    {
        try
        {
            File.SetLastAccessTimeUtc(path, DateTime.UtcNow);
        }
        catch (IOException)
        {
        }
    }

    private static void TryDelete(string path)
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
}
