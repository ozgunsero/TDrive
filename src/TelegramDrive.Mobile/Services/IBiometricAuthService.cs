namespace TelegramDrive.Mobile.Services;

/// <summary>
/// Abstraction for device biometric or credential authentication.
/// </summary>
public interface IBiometricAuthService
{
    Task<bool> IsAvailableAsync(CancellationToken ct = default);

    Task<bool> AuthenticateAsync(string title, string subtitle, CancellationToken ct = default);
}
