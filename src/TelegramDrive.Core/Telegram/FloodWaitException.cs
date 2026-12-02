namespace TelegramDrive.Core.Telegram;

/// <summary>
/// Exception thrown when Telegram enforces a FLOOD_WAIT_X rate limit.
/// </summary>
public sealed class FloodWaitException : Exception
{
    public TimeSpan WaitDuration { get; }

    public FloodWaitException(TimeSpan waitDuration, string? message = null, Exception? innerException = null)
        : base(message ?? $"Telegram FloodWait enforced for {waitDuration.TotalSeconds:F1}s.", innerException)
    {
        WaitDuration = waitDuration < TimeSpan.Zero ? TimeSpan.Zero : waitDuration;
    }
}
