using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Domain.ValueObjects;

namespace TelegramDrive.Core.Abstractions;

/// <summary>
/// Provisions the 3 TelegramDrive channels and orchestrates delta log + snapshot synchronization.
/// </summary>
public interface ISyncEngine
{
    Task<TelegramChannelSet> EnsureProvisionedAsync(CancellationToken ct = default);

    Task<VaultInitMetadata?> FetchRemoteVaultInitAsync(TelegramChannelSet channels, CancellationToken ct = default);

    Task<long> PublishVaultInitAsync(TelegramChannelSet channels, VaultInitMetadata metadata, CancellationToken ct = default);

    Task<bool> BootstrapFromSnapshotAsync(TelegramChannelSet channels, byte[] masterKey, CancellationToken ct = default);

    Task<long> PublishDeltaAsync(DeltaOperation delta, TelegramChannelSet channels, byte[] masterKey, CancellationToken ct = default);

    Task FlushPendingDeltasAsync(CancellationToken ct = default);

    Task<int> PullAndApplyDeltasAsync(TelegramChannelSet channels, byte[] masterKey, CancellationToken ct = default);

    Task<long> CreateAndPinSnapshotAsync(TelegramChannelSet channels, byte[] masterKey, CancellationToken ct = default);
}
