namespace TelegramDrive.Core.Domain.Entities;

/// <summary>
/// Well-known keys stored in the SyncState key-value table.
/// </summary>
public static class SyncStateKeys
{
    public const string LastSyncedMessageId = "LastSyncedMessageId";
    public const string LastSnapshotMessageId = "LastSnapshotMessageId";
    public const string DeltasSinceSnapshot = "DeltasSinceSnapshot";
    public const string IndexChannelId = "IndexChannelId";
    public const string IndexAccessHash = "IndexAccessHash";
    public const string VaultChannelId = "VaultChannelId";
    public const string VaultAccessHash = "VaultAccessHash";
    public const string ThumbsChannelId = "ThumbsChannelId";
    public const string ThumbsAccessHash = "ThumbsAccessHash";
    public const string MasterKeySalt = "MasterKeySalt";
    public const string MasterKeyVerifier = "MasterKeyVerifier";
    public const string DeviceId = "DeviceId";
}
