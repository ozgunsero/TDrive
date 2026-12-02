namespace TelegramDrive.Core.Domain.Enums;

/// <summary>
/// Priority levels for the asynchronous transfer queue. Lower numerical values run first.
/// </summary>
public enum TransferPriority
{
    Streaming = 0,
    Interactive = 1,
    Normal = 2,
    Background = 3
}
