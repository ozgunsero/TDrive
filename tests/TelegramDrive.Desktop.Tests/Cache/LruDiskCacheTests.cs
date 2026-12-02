using TelegramDrive.Desktop.Cache;
using Xunit;

namespace TelegramDrive.Desktop.Tests.Cache;

public sealed class LruDiskCacheTests : IDisposable
{
    private readonly string _cacheDir = Path.Combine(Path.GetTempPath(), $"td_lru_test_{Guid.NewGuid():N}");

    public LruDiskCacheTests()
    {
        Directory.CreateDirectory(_cacheDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_cacheDir))
        {
            Directory.Delete(_cacheDir, recursive: true);
        }
    }

    [Fact]
    public async Task PutAndGet_ReturnsExactBytes_AndMissingKeyReturnsNull()
    {
        var cache = new LruDiskCache(_cacheDir, maxSizeBytes: 4096);
        byte[] payload = CreateBytes(256, seed: 11);

        Assert.Null(await cache.TryGetAsync("missing-key"));

        await cache.PutAsync("chunk-1", payload);
        byte[]? loaded = await cache.TryGetAsync("chunk-1");

        Assert.NotNull(loaded);
        Assert.Equal(payload, loaded);
        Assert.Equal(payload.Length, cache.CurrentSizeBytes);
        Assert.Equal(1, cache.EntryCount);
    }

    [Fact]
    public async Task PutAsync_EvictsLeastRecentlyUsedEntry_WhenMaxSizeBytesExceeded()
    {
        var cache = new LruDiskCache(_cacheDir, maxSizeBytes: 250);
        byte[] data1 = CreateBytes(100, seed: 1);
        byte[] data2 = CreateBytes(100, seed: 2);
        byte[] data3 = CreateBytes(100, seed: 3);

        await cache.PutAsync("k1", data1);
        await cache.PutAsync("k2", data2);
        await cache.PutAsync("k3", data3);

        Assert.Equal(200, cache.CurrentSizeBytes);
        Assert.Equal(2, cache.EntryCount);
        Assert.Null(await cache.TryGetAsync("k1"));
        Assert.Equal(data2, await cache.TryGetAsync("k2"));
        Assert.Equal(data3, await cache.TryGetAsync("k3"));
    }

    [Fact]
    public async Task TryGetAsync_PromotesOlderEntryToMostRecentlyUsed_SoNewerUnaccessedIsEvicted()
    {
        var cache = new LruDiskCache(_cacheDir, maxSizeBytes: 250);
        byte[] data1 = CreateBytes(100, seed: 10);
        byte[] data2 = CreateBytes(100, seed: 20);
        byte[] data3 = CreateBytes(100, seed: 30);

        await cache.PutAsync("older", data1);
        await cache.PutAsync("newer", data2);

        // Accessing "older" promotes it to MRU, making "newer" the LRU entry.
        byte[]? promoted = await cache.TryGetAsync("older");
        Assert.Equal(data1, promoted);

        await cache.PutAsync("newest", data3);

        Assert.Equal(200, cache.CurrentSizeBytes);
        Assert.Equal(2, cache.EntryCount);
        Assert.Equal(data1, await cache.TryGetAsync("older"));
        Assert.Equal(data3, await cache.TryGetAsync("newest"));
        Assert.Null(await cache.TryGetAsync("newer"));
    }

    [Fact]
    public async Task ReinstantiatingOnSameDirectory_PreservesEntriesAndEnforcesMaxSizeBytes()
    {
        byte[] a = CreateBytes(100, seed: 1);
        byte[] b = CreateBytes(100, seed: 2);
        byte[] c = CreateBytes(100, seed: 3);

        var initial = new LruDiskCache(_cacheDir, maxSizeBytes: 500);
        await initial.PutAsync("a", a);
        await initial.PutAsync("b", b);
        await initial.PutAsync("c", c);

        var reopenedSameLimit = new LruDiskCache(_cacheDir, maxSizeBytes: 500);
        Assert.Equal(3, reopenedSameLimit.EntryCount);
        Assert.Equal(300, reopenedSameLimit.CurrentSizeBytes);
        Assert.Equal(a, await reopenedSameLimit.TryGetAsync("a"));
        Assert.Equal(b, await reopenedSameLimit.TryGetAsync("b"));
        Assert.Equal(c, await reopenedSameLimit.TryGetAsync("c"));

        var reopenedSmallerLimit = new LruDiskCache(_cacheDir, maxSizeBytes: 250);
        Assert.Equal(2, reopenedSmallerLimit.EntryCount);
        Assert.Equal(200, reopenedSmallerLimit.CurrentSizeBytes);

        int remainingValid = 0;
        if (await reopenedSmallerLimit.TryGetAsync("a") is { } gotA)
        {
            Assert.Equal(a, gotA);
            remainingValid++;
        }
        if (await reopenedSmallerLimit.TryGetAsync("b") is { } gotB)
        {
            Assert.Equal(b, gotB);
            remainingValid++;
        }
        if (await reopenedSmallerLimit.TryGetAsync("c") is { } gotC)
        {
            Assert.Equal(c, gotC);
            remainingValid++;
        }

        Assert.Equal(2, remainingValid);
    }

    [Fact]
    public async Task ClearAsync_RemovesAllEntriesAndResetsCurrentSizeBytes()
    {
        var cache = new LruDiskCache(_cacheDir, maxSizeBytes: 4096);
        await cache.PutAsync("one", CreateBytes(128, seed: 5));
        await cache.PutAsync("two", CreateBytes(256, seed: 6));

        Assert.Equal(384, cache.CurrentSizeBytes);
        Assert.Equal(2, cache.EntryCount);

        await cache.ClearAsync();

        Assert.Equal(0, cache.CurrentSizeBytes);
        Assert.Equal(0, cache.EntryCount);
        Assert.Null(await cache.TryGetAsync("one"));
        Assert.Null(await cache.TryGetAsync("two"));
    }

    private static byte[] CreateBytes(int length, byte seed)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)((seed + i * 17) & 0xFF);
        }
        return data;
    }
}
