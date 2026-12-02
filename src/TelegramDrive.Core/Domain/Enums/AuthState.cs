namespace TelegramDrive.Core.Domain.Enums;

/// <summary>
/// Current authentication state of the Telegram MTProto session.
/// </summary>
public enum AuthState
{
    NotAuthenticated = 0,
    AwaitingVerificationCode = 1,
    AwaitingTwoFactorPassword = 2,
    AwaitingQrScan = 3,
    Authenticated = 4
}
