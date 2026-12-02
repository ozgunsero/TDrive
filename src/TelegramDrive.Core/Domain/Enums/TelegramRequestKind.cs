namespace TelegramDrive.Core.Domain.Enums;

/// <summary>
/// Categorizes Telegram API operations for rate-limiting rules.
/// </summary>
public enum TelegramRequestKind
{
    Metadata = 0,
    ChunkTransfer = 1
}
