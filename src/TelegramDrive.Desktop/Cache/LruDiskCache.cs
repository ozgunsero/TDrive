using System.Security.Cryptography;
using System.Text;

namespace TelegramDrive.Desktop.Cache;

/// <summary>
/// Thread-safe file-backed LRU cache for frequently accessed file chunks and thumbnails.
/// </summary>
public sealed class LruDiskCache : ILruDiskCache
{
    private sealed class CacheEntry(string hashKey, string filePath, long sizeBytes)
    {
        public string HashKey { get; } = hashKey;
        public string FilePath { get; } = filePath;
        public long SizeBytes { get; set; } = sizeBytes;
    }

    private readonly string _cacheDirectory;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly LinkedList<CacheEntry> _lruList = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _index = new(StringComparer.Ordinal);

    private long _currentSizeBytes;
    private long _maxSizeBytes;

    public long CurrentSizeBytes => Interlocked.Read(ref _currentSizeBytes);

    public long MaxSizeBytes
    {
        get => Interlocked.Read(ref _maxSizeBytes);
        set => Interlocked.Exchange(ref _maxSizeBytes, Math.Max(0, value));
    }

    public int EntryCount
    {
        get
        {
            _lock.Wait();
            try
            {
                return _index.Count;
            }
            finally
            {
                _lock.Release();
            }
        }
    }

    public LruDiskCache(string cacheDirectory, long maxSizeBytes = 10L * 1024 * 1024 * 1024)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        _cacheDirectory = cacheDirectory;
        _maxSizeBytes = Math.Max(0, maxSizeBytes);

        Directory.CreateDirectory(_cacheDirectory);
        LoadExistingEntries();
    }

    public async Task<byte[]?> TryGetAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        string hashKey = ComputeHashKey(key);

        string? filePath = null;
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_index.TryGetValue(hashKey, out LinkedListNode<CacheEntry>? node))
            {
                return null;
            }

            if (!File.Exists(node.Value.FilePath))
            {
                RemoveNodeInternal(node, deleteFile: false);
                return null;
            }

            _lruList.Remove(node);
            _lruList.AddFirst(node);
            filePath = node.Value.FilePath;
        }
        finally
        {
            _lock.Release();
        }

        try
        {
            byte[] data = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false);
            TryTouchFile(filePath);
            return data;
        }
        catch (FileNotFoundException)
        {
            await RemoveByHashAsync(hashKey, ct).ConfigureAwait(false);
            return null;
        }
    }

    public async Task PutAsync(string key, byte[] data, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(data);

        long maxBytes = MaxSizeBytes;
        if (maxBytes == 0 || data.LongLength > maxBytes)
        {
            return;
        }

        string hashKey = ComputeHashKey(key);
        string targetPath = Path.Combine(_cacheDirectory, hashKey + ".bin");
        string tempPath = Path.Combine(_cacheDirectory, $"{hashKey}_{Guid.NewGuid():N}.tmp");

        await File.WriteAllBytesAsync(tempPath, data, ct).ConfigureAwait(false);

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            File.Move(tempPath, targetPath, overwrite: true);

            if (_index.TryGetValue(hashKey, out LinkedListNode<CacheEntry>? existingNode))
            {
                Interlocked.Add(ref _currentSizeBytes, data.LongLength - existingNode.Value.SizeBytes);
                existingNode.Value.SizeBytes = data.LongLength;
                _lruList.Remove(existingNode);
                _lruList.AddFirst(existingNode);
            }
            else
            {
                var entry = new CacheEntry(hashKey, targetPath, data.LongLength);
                LinkedListNode<CacheEntry> node = _lruList.AddFirst(entry);
                _index[hashKey] = node;
                Interlocked.Add(ref _currentSizeBytes, data.LongLength);
            }

            EvictOverflowInternal();
        }
        finally
        {
            _lock.Release();
            TryDeleteFile(tempPath);
        }
    }

    public Task RemoveAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return RemoveByHashAsync(ComputeHashKey(key), ct);
    }

    public async Task ClearAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (CacheEntry entry in _lruList)
            {
                TryDeleteFile(entry.FilePath);
            }

            _lruList.Clear();
            _index.Clear();
            Interlocked.Exchange(ref _currentSizeBytes, 0);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task RemoveByHashAsync(string hashKey, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_index.TryGetValue(hashKey, out LinkedListNode<CacheEntry>? node))
            {
                RemoveNodeInternal(node, deleteFile: true);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private void LoadExistingEntries()
    {
        var files = new DirectoryInfo(_cacheDirectory)
            .EnumerateFiles("*.bin", SearchOption.TopDirectoryOnly)
            .OrderByDescending(f => f.LastAccessTimeUtc)
            .ToList();

        foreach (FileInfo fi in files)
        {
            string hashKey = Path.GetFileNameWithoutExtension(fi.Name);
            var entry = new CacheEntry(hashKey, fi.FullName, fi.Length);
            LinkedListNode<CacheEntry> node = _lruList.AddLast(entry);
            _index[hashKey] = node;
            Interlocked.Add(ref _currentSizeBytes, fi.Length);
        }

        EvictOverflowInternal();
    }

    private void EvictOverflowInternal()
    {
        long maxBytes = MaxSizeBytes;
        while (Interlocked.Read(ref _currentSizeBytes) > maxBytes && _lruList.Last is not null)
        {
            RemoveNodeInternal(_lruList.Last, deleteFile: true);
        }
    }

    private void RemoveNodeInternal(LinkedListNode<CacheEntry> node, bool deleteFile)
    {
        _lruList.Remove(node);
        _index.Remove(node.Value.HashKey);
        Interlocked.Add(ref _currentSizeBytes, -node.Value.SizeBytes);

        if (deleteFile)
        {
            TryDeleteFile(node.Value.FilePath);
        }
    }

    private static string ComputeHashKey(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private static void TryTouchFile(string path)
    {
        try
        {
            File.SetLastAccessTimeUtc(path, DateTime.UtcNow);
        }
        catch (IOException)
        {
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
    }
}
