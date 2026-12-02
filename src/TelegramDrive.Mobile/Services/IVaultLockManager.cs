namespace TelegramDrive.Mobile.Services;

/// <summary>
/// Manages vault auto-lock preferences, background inactivity tracking, and biometric unlock configuration.
/// </summary>
public interface IVaultLockManager
{
    bool IsAutoLockEnabled { get; set; }

    int AutoLockTimeoutMinutes { get; set; }

    bool IsBiometricUnlockEnabled { get; set; }

    event EventHandler? LockRequested;

    void OnAppBackgrounded();

    bool ShouldLockOnResume();

    void MarkUnlocked();
}
