namespace TelegramDrive.Core.Domain.Entities;

/// <summary>
/// Identifies the three private Telegram channels backing TelegramDrive.
/// </summary>
public sealed record TelegramChannelSet(
    long IndexChannelId,
    long IndexAccessHash,
    long VaultChannelId,
    long VaultAccessHash,
    long ThumbsChannelId,
    long ThumbsAccessHash)
{
    public const string IndexChannelTitle = "#TelegramDrive-Index";
    public const string VaultChannelTitle = "#TelegramDrive-Vault";
    public const string ThumbsChannelTitle = "#TelegramDrive-Thumbs";
}
