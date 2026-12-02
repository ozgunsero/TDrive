using Microsoft.Maui.Storage;

namespace TelegramDrive.Mobile.Services;

/// <summary>
/// Persists vault lock preferences in <see cref="Preferences"/> and enforces inactivity timeout on app resume.
/// </summary>
public sealed class VaultLockManager : IVaultLockManager
{
    private const string AutoLockEnabledKey = "vault_auto_lock_enabled";
    private const string AutoLockTimeoutMinutesKey = "vault_auto_lock_timeout_minutes";
    private const string BiometricUnlockEnabledKey = "vault_biometric_unlock_enabled";

    private readonly object _syncRoot = new();
    private readonly IPreferences? _preferences;

    private bool _fallbackAutoLockEnabled = true;
    private int _fallbackTimeoutMinutes = 5;
    private bool _fallbackBiometricEnabled;
    private DateTime? _backgroundedAtUtc;

    public VaultLockManager()
        : this(TryGetDefaultPreferences())
    {
    }

    internal VaultLockManager(IPreferences? preferences)
    {
        _preferences = preferences;
    }

    public event EventHandler? LockRequested;

    public bool IsAutoLockEnabled
    {
        get => GetBool(AutoLockEnabledKey, _fallbackAutoLockEnabled);
        set
        {
            _fallbackAutoLockEnabled = value;
            SetBool(AutoLockEnabledKey, value);
        }
    }

    public int AutoLockTimeoutMinutes
    {
        get => Math.Max(0, GetInt(AutoLockTimeoutMinutesKey, _fallbackTimeoutMinutes));
        set
        {
            int clamped = Math.Clamp(value, 0, 1440);
            _fallbackTimeoutMinutes = clamped;
            SetInt(AutoLockTimeoutMinutesKey, clamped);
        }
    }

    public bool IsBiometricUnlockEnabled
    {
        get => GetBool(BiometricUnlockEnabledKey, _fallbackBiometricEnabled);
        set
        {
            _fallbackBiometricEnabled = value;
            SetBool(BiometricUnlockEnabledKey, value);
        }
    }

    public void OnAppBackgrounded()
    {
        lock (_syncRoot)
        {
            _backgroundedAtUtc = DateTime.UtcNow;
        }
    }

    public bool ShouldLockOnResume()
    {
        bool shouldLock = false;

        lock (_syncRoot)
        {
            DateTime? backgroundedAt = _backgroundedAtUtc;
            _backgroundedAtUtc = null;

            if (!IsAutoLockEnabled || backgroundedAt is null)
            {
                return false;
            }

            TimeSpan elapsed = DateTime.UtcNow - backgroundedAt.Value;
            TimeSpan threshold = TimeSpan.FromMinutes(AutoLockTimeoutMinutes);
            shouldLock = elapsed >= threshold;
        }

        if (shouldLock)
        {
            LockRequested?.Invoke(this, EventArgs.Empty);
        }

        return shouldLock;
    }

    public void MarkUnlocked()
    {
        lock (_syncRoot)
        {
            _backgroundedAtUtc = null;
        }
    }

    private static IPreferences? TryGetDefaultPreferences()
    {
        try
        {
            return Preferences.Default;
        }
        catch
        {
            return null;
        }
    }

    private bool GetBool(string key, bool defaultValue)
    {
        try
        {
            return _preferences?.Get(key, defaultValue) ?? defaultValue;
        }
        catch
        {
            return defaultValue;
        }
    }

    private void SetBool(string key, bool value)
    {
        try
        {
            _preferences?.Set(key, value);
        }
        catch
        {
            // Keep in-memory fallback when platform Preferences are unavailable.
        }
    }

    private int GetInt(string key, int defaultValue)
    {
        try
        {
            return _preferences?.Get(key, defaultValue) ?? defaultValue;
        }
        catch
        {
            return defaultValue;
        }
    }

    private void SetInt(string key, int value)
    {
        try
        {
            _preferences?.Set(key, value);
        }
        catch
        {
            // Keep in-memory fallback when platform Preferences are unavailable.
        }
    }
}
