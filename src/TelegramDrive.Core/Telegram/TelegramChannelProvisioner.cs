using Microsoft.Extensions.Logging;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Domain.Entities;

namespace TelegramDrive.Core.Telegram;

/// <summary>
/// Discovers or creates the 3 private TelegramDrive channels and caches their IDs in SyncState.
/// </summary>
public sealed class TelegramChannelProvisioner
{
    private readonly ITelegramTransport _transport;
    private readonly IDriveRepository _repository;
    private readonly ILogger<TelegramChannelProvisioner> _logger;

    public TelegramChannelProvisioner(
        ITelegramTransport transport,
        IDriveRepository repository,
        ILogger<TelegramChannelProvisioner> logger)
    {
        _transport = transport;
        _repository = repository;
        _logger = logger;
    }

    public async Task<TelegramChannelSet> EnsureProvisionedAsync(CancellationToken ct = default)
    {
        TelegramChannelSet? cached = await TryLoadFromSyncStateAsync(ct).ConfigureAwait(false);
        IReadOnlyList<TelegramChannelRef> existing = await _transport.GetChannelsAsync(ct).ConfigureAwait(false);

        if (cached is not null)
        {
            bool hasAll = existing.Any(c => c.Id == cached.IndexChannelId)
                          && existing.Any(c => c.Id == cached.VaultChannelId)
                          && existing.Any(c => c.Id == cached.ThumbsChannelId);
            if (hasAll)
            {
                return cached;
            }
        }

        TelegramChannelRef index = await FindOrCreateAsync(
            existing,
            TelegramChannelSet.IndexChannelTitle,
            "TelegramDrive encrypted metadata delta log and snapshots",
            ct).ConfigureAwait(false);

        TelegramChannelRef vault = await FindOrCreateAsync(
            existing,
            TelegramChannelSet.VaultChannelTitle,
            "TelegramDrive encrypted chunk vault",
            ct).ConfigureAwait(false);

        TelegramChannelRef thumbs = await FindOrCreateAsync(
            existing,
            TelegramChannelSet.ThumbsChannelTitle,
            "TelegramDrive encrypted WebP thumbnails",
            ct).ConfigureAwait(false);

        var channelSet = new TelegramChannelSet(
            index.Id, index.AccessHash,
            vault.Id, vault.AccessHash,
            thumbs.Id, thumbs.AccessHash);

        await SaveToSyncStateAsync(channelSet, ct).ConfigureAwait(false);
        return channelSet;
    }

    private async Task<TelegramChannelRef> FindOrCreateAsync(
        IReadOnlyList<TelegramChannelRef> existing,
        string title,
        string about,
        CancellationToken ct)
    {
        TelegramChannelRef? found = existing.FirstOrDefault(
            c => string.Equals(c.Title, title, StringComparison.Ordinal));

        if (found is not null)
        {
            _logger.LogInformation("Found existing channel {Title} ({Id}).", title, found.Id);
            return found;
        }

        _logger.LogInformation("Creating missing private channel {Title}.", title);
        return await _transport.CreatePrivateChannelAsync(title, about, ct).ConfigureAwait(false);
    }

    private async Task<TelegramChannelSet?> TryLoadFromSyncStateAsync(CancellationToken ct)
    {
        string? idxId = await _repository.GetSyncStateAsync(SyncStateKeys.IndexChannelId, ct).ConfigureAwait(false);
        string? idxHash = await _repository.GetSyncStateAsync(SyncStateKeys.IndexAccessHash, ct).ConfigureAwait(false);
        string? vId = await _repository.GetSyncStateAsync(SyncStateKeys.VaultChannelId, ct).ConfigureAwait(false);
        string? vHash = await _repository.GetSyncStateAsync(SyncStateKeys.VaultAccessHash, ct).ConfigureAwait(false);
        string? tId = await _repository.GetSyncStateAsync(SyncStateKeys.ThumbsChannelId, ct).ConfigureAwait(false);
        string? tHash = await _repository.GetSyncStateAsync(SyncStateKeys.ThumbsAccessHash, ct).ConfigureAwait(false);

        if (long.TryParse(idxId, out long indexId) &&
            long.TryParse(idxHash, out long indexHash) &&
            long.TryParse(vId, out long vaultId) &&
            long.TryParse(vHash, out long vaultHash) &&
            long.TryParse(tId, out long thumbsId) &&
            long.TryParse(tHash, out long thumbsHash))
        {
            return new TelegramChannelSet(indexId, indexHash, vaultId, vaultHash, thumbsId, thumbsHash);
        }

        return null;
    }

    private async Task SaveToSyncStateAsync(TelegramChannelSet set, CancellationToken ct)
    {
        await _repository.SetSyncStateAsync(SyncStateKeys.IndexChannelId, set.IndexChannelId.ToString(), ct).ConfigureAwait(false);
        await _repository.SetSyncStateAsync(SyncStateKeys.IndexAccessHash, set.IndexAccessHash.ToString(), ct).ConfigureAwait(false);
        await _repository.SetSyncStateAsync(SyncStateKeys.VaultChannelId, set.VaultChannelId.ToString(), ct).ConfigureAwait(false);
        await _repository.SetSyncStateAsync(SyncStateKeys.VaultAccessHash, set.VaultAccessHash.ToString(), ct).ConfigureAwait(false);
        await _repository.SetSyncStateAsync(SyncStateKeys.ThumbsChannelId, set.ThumbsChannelId.ToString(), ct).ConfigureAwait(false);
        await _repository.SetSyncStateAsync(SyncStateKeys.ThumbsAccessHash, set.ThumbsAccessHash.ToString(), ct).ConfigureAwait(false);
    }
}
