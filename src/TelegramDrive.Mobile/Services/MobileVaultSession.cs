using System.Security.Cryptography;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Domain.Entities;

namespace TelegramDrive.Mobile.Services;

/// <summary>
/// Coordinates vault unlock across IDriveService, channel provisioning, and secure key retention.
/// </summary>
public sealed class MobileVaultSession : IMobileVaultSession
{
    private const string SecurePassphraseKey = "telegramdrive_vault_passphrase";

    private readonly IDriveService _driveService;
    private readonly IDriveRepository _repository;
    private readonly ICryptoService _crypto;
    private readonly ISyncEngine _syncEngine;
    private readonly SemaphoreSlim _unlockLock = new(1, 1);

    private byte[]? _masterKey;
    private TelegramChannelSet? _channels;

    public bool IsUnlocked => _driveService.IsUnlocked && _masterKey is not null && _channels is not null;

    public TelegramChannelSet? Channels => _channels;

    public event EventHandler? StateChanged;

    public MobileVaultSession(
        IDriveService driveService,
        IDriveRepository repository,
        ICryptoService crypto,
        ISyncEngine syncEngine)
    {
        _driveService = driveService;
        _repository = repository;
        _crypto = crypto;
        _syncEngine = syncEngine;
    }

    public async Task UnlockAsync(string passphrase, bool rememberForBackground = false, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(passphrase);

        await _unlockLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _driveService.InitializeVaultAsync(passphrase, ct).ConfigureAwait(false);

            string? saltB64 = await _repository.GetSyncStateAsync(SyncStateKeys.MasterKeySalt, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(saltB64))
            {
                throw new InvalidOperationException("Vault salt missing after initialization.");
            }

            byte[] salt = Convert.FromBase64String(saltB64);
            byte[] derivedKey = _crypto.DeriveMasterKey(passphrase, salt);
            TelegramChannelSet channels = await _syncEngine.EnsureProvisionedAsync(ct).ConfigureAwait(false);

            ClearKey();
            _masterKey = derivedKey;
            _channels = channels;

            if (rememberForBackground)
            {
                await TrySavePassphraseAsync(passphrase).ConfigureAwait(false);
            }
        }
        finally
        {
            _unlockLock.Release();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<bool> TryAutoUnlockAsync(CancellationToken ct = default)
    {
        if (IsUnlocked)
        {
            return true;
        }

        string? savedPassphrase = await TryReadPassphraseAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(savedPassphrase))
        {
            return false;
        }

        await UnlockAsync(savedPassphrase, rememberForBackground: false, ct).ConfigureAwait(false);
        return IsUnlocked;
    }

    public byte[]? CopyMasterKeyOrNull()
    {
        if (_masterKey is null)
        {
            return null;
        }

        var copy = new byte[_masterKey.Length];
        Buffer.BlockCopy(_masterKey, 0, copy, 0, _masterKey.Length);
        return copy;
    }

    public void Lock()
    {
        ClearKey();
        _channels = null;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        ClearKey();
        _unlockLock.Dispose();
    }

    private void ClearKey()
    {
        if (_masterKey is not null)
        {
            CryptographicOperations.ZeroMemory(_masterKey);
            _masterKey = null;
        }
    }

    private static async Task TrySavePassphraseAsync(string passphrase)
    {
        try
        {
            await SecureStorage.Default.SetAsync(SecurePassphraseKey, passphrase).ConfigureAwait(false);
        }
        catch
        {
            // Ignore when SecureStorage is unavailable in restricted contexts.
        }
    }

    private static async Task<string?> TryReadPassphraseAsync()
    {
        try
        {
            return await SecureStorage.Default.GetAsync(SecurePassphraseKey).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }
}
