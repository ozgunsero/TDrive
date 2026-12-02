namespace TelegramDrive.Desktop.Cache;

/// <summary>
/// Size-bounded local disk cache using Least Recently Used (LRU) eviction.
/// </summary>
public interface ILruDiskCache
{
    long CurrentSizeBytes { get; }

    long MaxSizeBytes { get; set; }

    int EntryCount { get; }

    Task<byte[]?> TryGetAsync(string key, CancellationToken ct = default);

    Task PutAsync(string key, byte[] data, CancellationToken ct = default);

    Task RemoveAsync(string key, CancellationToken ct = default);

    Task ClearAsync(CancellationToken ct = default);
}
