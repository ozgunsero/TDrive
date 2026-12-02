namespace TelegramDrive.Core.Domain.Enums;

/// <summary>
/// Represents metadata operations serialized into #TelegramDrive-Index delta messages.
/// </summary>
public enum DeltaOperationType
{
    AddFile = 0,
    AddFolder = 1,
    UpdateFile = 2,
    Rename = 3,
    Move = 4,
    Delete = 5
}
