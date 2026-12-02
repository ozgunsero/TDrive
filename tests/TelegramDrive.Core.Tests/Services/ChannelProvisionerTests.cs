using Microsoft.Extensions.Logging.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Persistence;
using TelegramDrive.Core.Telegram;
using TelegramDrive.Core.Tests.Fakes;
using Xunit;

namespace TelegramDrive.Core.Tests.Services;

public sealed class ChannelProvisionerTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"td_prov_test_{Guid.NewGuid():N}");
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
    public async Task EnsureProvisioned_CreatesAllThreeChannels_AndReusesThemOnSecondDevice()
    {
        var transport = new FakeTelegramTransport();
        var provisioner1 = new TelegramChannelProvisioner(transport, _repo, NullLogger<TelegramChannelProvisioner>.Instance);

        TelegramChannelSet set1 = await provisioner1.EnsureProvisionedAsync();
        IReadOnlyList<Abstractions.TelegramChannelRef> channelsAfterFirst = await transport.GetChannelsAsync();

        Assert.Equal(3, channelsAfterFirst.Count);
        Assert.Contains(channelsAfterFirst, c => c.Title == TelegramChannelSet.IndexChannelTitle && c.Id == set1.IndexChannelId);
        Assert.Contains(channelsAfterFirst, c => c.Title == TelegramChannelSet.VaultChannelTitle && c.Id == set1.VaultChannelId);
        Assert.Contains(channelsAfterFirst, c => c.Title == TelegramChannelSet.ThumbsChannelTitle && c.Id == set1.ThumbsChannelId);

        // Fresh second device SQLite DB connecting to same Telegram account.
        string dir2 = Path.Combine(_tempDir, "device2");
        await using var repo2 = new SqliteDriveRepository(new TelegramDriveOptions { DataDirectory = dir2 });
        await repo2.InitializeAsync();

        var provisioner2 = new TelegramChannelProvisioner(transport, repo2, NullLogger<TelegramChannelProvisioner>.Instance);
        TelegramChannelSet set2 = await provisioner2.EnsureProvisionedAsync();

        Assert.Equal(set1, set2);
        Assert.Equal(3, (await transport.GetChannelsAsync()).Count);
    }
}
