using TelegramDrive.Core.Domain.Entities;

namespace TelegramDrive.Mobile.Services;

/// <summary>
/// Holds the unlocked Zero-Knowledge vault session context for thumbnail decryption and background services.
/// </summary>
public interface IMobileVaultSession : IDisposable
{
    bool IsUnlocked { get; }

    TelegramChannelSet? Channels { get; }

    event EventHandler? StateChanged;

    Task UnlockAsync(string passphrase, bool rememberForBackground = false, CancellationToken ct = default);

    Task<bool> TryAutoUnlockAsync(CancellationToken ct = default);

    byte[]? CopyMasterKeyOrNull();

    void Lock();
}
