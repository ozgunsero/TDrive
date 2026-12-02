using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Storage;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Domain.Enums;
using TelegramDrive.Mobile.Services;

namespace TelegramDrive.Mobile.ViewModels;

public enum LoginVaultStep
{
    ApiConfig = 0,
    PhoneNumber = 1,
    VerificationCode = 2,
    TwoFactorPassword = 3,
    MasterPassword = 4
}

/// <summary>
/// Multi-step onboarding, Telegram MTProto login, and Argon2id/Biometric vault unlock ViewModel.
/// </summary>
public sealed partial class LoginVaultViewModel : ObservableObject, IDisposable
{
    public const string SecurePassphraseKey = "telegramdrive_vault_passphrase";

    private readonly ITelegramTransport _transport;
    private readonly IMobileVaultSession _vaultSession;
    private readonly IBiometricAuthService _biometricAuth;
    private readonly IVaultLockManager _lockManager;
    private readonly MobileConfigImportService _configImportService;
    private readonly TelegramDriveOptions _options;
    private readonly ITelegramRateLimiter? _rateLimiter;
    private readonly ILogger<LoginVaultViewModel>? _logger;

    private bool _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsApiConfigStep),
        nameof(IsPhoneStep),
        nameof(IsVerificationCodeStep),
        nameof(IsTwoFactorStep),
        nameof(IsMasterPasswordStep),
        nameof(StepNumber),
        nameof(StepProgress),
        nameof(StepTitle),
        nameof(StepSubtitle))]
    private LoginVaultStep _currentStep = LoginVaultStep.ApiConfig;

    [ObservableProperty]
    private string _apiIdText = string.Empty;

    [ObservableProperty]
    private string _apiHash = string.Empty;

    [ObservableProperty]
    private string _phoneNumber = string.Empty;

    [ObservableProperty]
    private string _verificationCode = string.Empty;

    [ObservableProperty]
    private string _twoFactorPassword = string.Empty;

    [ObservableProperty]
    private string _masterPassword = string.Empty;

    [ObservableProperty]
    private bool _enableBiometricUnlock;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUseBiometricUnlock))]
    private bool _isBiometricAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUseBiometricUnlock))]
    private bool _hasStoredPassphrase;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusMessage))]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWarning))]
    private string _warningMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private bool _isFloodWaitActive;

    [ObservableProperty]
    private string _floodWaitText = string.Empty;

    public bool IsApiConfigStep => CurrentStep == LoginVaultStep.ApiConfig;

    public bool IsPhoneStep => CurrentStep == LoginVaultStep.PhoneNumber;

    public bool IsVerificationCodeStep => CurrentStep == LoginVaultStep.VerificationCode;

    public bool IsTwoFactorStep => CurrentStep == LoginVaultStep.TwoFactorPassword;

    public bool IsMasterPasswordStep => CurrentStep == LoginVaultStep.MasterPassword;

    public int StepNumber => (int)CurrentStep + 1;

    public double StepProgress => StepNumber / 5.0;

    public bool CanUseBiometricUnlock => IsBiometricAvailable && HasStoredPassphrase;

    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    public bool HasWarning => !string.IsNullOrWhiteSpace(WarningMessage);

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public string StepTitle => CurrentStep switch
    {
        LoginVaultStep.ApiConfig => "1. Telegram API Yapılandırması",
        LoginVaultStep.PhoneNumber => "2. Telefon Numarası ile Giriş",
        LoginVaultStep.VerificationCode => "3. Doğrulama Kodu",
        LoginVaultStep.TwoFactorPassword => "4. İki Adımlı Doğrulama (2FA)",
        LoginVaultStep.MasterPassword => "5. Ana Kasa Kilidi (Zero-Knowledge)",
        _ => "TelegramDrive Giriş"
    };

    public string StepSubtitle => CurrentStep switch
    {
        LoginVaultStep.ApiConfig => "my.telegram.org API bilgilerinizi girin veya masaüstü config.json dosyasını içe aktarın.",
        LoginVaultStep.PhoneNumber => "Telegram hesabınıza bağlı telefon numaranızı uluslararası biçimde (+90...) girin.",
        LoginVaultStep.VerificationCode => "Telegram uygulamanıza veya SMS olarak gelen doğrulama kodunu girin.",
        LoginVaultStep.TwoFactorPassword => "Telegram hesabınızda etkin olan 2FA bulut parolasını girin.",
        LoginVaultStep.MasterPassword => "Verilerinizi Argon2id + XChaCha20-Poly1305 ile çözmek için ana kasa parolanızı girin.",
        _ => string.Empty
    };

    public LoginVaultViewModel(
        ITelegramTransport transport,
        IMobileVaultSession vaultSession,
        IBiometricAuthService biometricAuth,
        IVaultLockManager lockManager,
        MobileConfigImportService configImportService,
        TelegramDriveOptions options,
        ITelegramRateLimiter? rateLimiter = null,
        ILogger<LoginVaultViewModel>? logger = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _vaultSession = vaultSession ?? throw new ArgumentNullException(nameof(vaultSession));
        _biometricAuth = biometricAuth ?? throw new ArgumentNullException(nameof(biometricAuth));
        _lockManager = lockManager ?? throw new ArgumentNullException(nameof(lockManager));
        _configImportService = configImportService ?? throw new ArgumentNullException(nameof(configImportService));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _rateLimiter = rateLimiter;
        _logger = logger;

        if (_rateLimiter is not null)
        {
            _rateLimiter.OnRateLimitStatusChanged += OnRateLimitStatusChanged;
            UpdateFloodWait(_rateLimiter.IsPaused, _rateLimiter.RemainingWaitSeconds);
        }
    }

    [RelayCommand]
    public async Task InitializeAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ClearMessages();

        try
        {
            (int apiId, string apiHash) = await _configImportService.LoadCredentialsAsync();
            if (apiId > 0)
            {
                ApiIdText = apiId.ToString(CultureInfo.InvariantCulture);
            }

            if (!string.IsNullOrWhiteSpace(apiHash))
            {
                ApiHash = apiHash;
            }

            IsBiometricAvailable = await _biometricAuth.IsAvailableAsync();
            string? storedPassphrase = await TryReadStoredPassphraseAsync();
            HasStoredPassphrase = !string.IsNullOrWhiteSpace(storedPassphrase);
            EnableBiometricUnlock = IsBiometricAvailable && (_lockManager.IsBiometricUnlockEnabled || HasStoredPassphrase);

            if (_vaultSession.IsUnlocked)
            {
                _lockManager.MarkUnlocked();
                await NavigateToFilesAsync();
                return;
            }

            if (apiId > 0 && !string.IsNullOrWhiteSpace(apiHash))
            {
                bool isAuthenticated = false;
                try
                {
                    isAuthenticated = await _transport.IsAuthenticatedAsync();
                }
                catch (Exception ex)
                {
                    _logger?.LogDebug(ex, "IsAuthenticatedAsync check failed; continuing with Phone step.");
                }

                if (isAuthenticated)
                {
                    CurrentStep = LoginVaultStep.MasterPassword;
                    StatusMessage = CanUseBiometricUnlock
                        ? "Telegram oturumu aktif. Biyometrik doğrulama veya ana parolanız ile kasayı açın."
                        : "Telegram oturumu aktif. Devam etmek için ana kasa parolanızı girin.";
                }
                else
                {
                    CurrentStep = LoginVaultStep.PhoneNumber;
                    StatusMessage = "API bilgileri hazır. Telegram hesabınızla oturum açın.";
                }
            }
            else
            {
                CurrentStep = LoginVaultStep.ApiConfig;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to initialize LoginVaultViewModel.");
            ErrorMessage = $"Başlatma hatası: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ImportConfigJsonAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ClearMessages();

        try
        {
            ConfigImportResult result = await _configImportService.ImportFromFilePickerAsync();

            if (result.ApiId is > 0)
            {
                ApiIdText = result.ApiId.Value.ToString(CultureInfo.InvariantCulture);
            }

            if (!string.IsNullOrWhiteSpace(result.ApiHash))
            {
                ApiHash = result.ApiHash;
            }

            if (!result.Success)
            {
                ErrorMessage = result.Message;
                return;
            }

            if (result.RequiresManualApiHash)
            {
                WarningMessage = result.Message;
                return;
            }

            StatusMessage = result.Message;
            CurrentStep = LoginVaultStep.PhoneNumber;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "config.json import failed.");
            ErrorMessage = $"İçe aktarma hatası: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveApiConfigAsync()
    {
        if (IsBusy)
        {
            return;
        }

        ClearMessages();

        if (!int.TryParse(ApiIdText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int apiId) || apiId <= 0)
        {
            ErrorMessage = "Geçerli bir pozitif API_ID tam sayısı girin.";
            return;
        }

        if (string.IsNullOrWhiteSpace(ApiHash))
        {
            ErrorMessage = "API_HASH alanı boş bırakılamaz.";
            return;
        }

        IsBusy = true;
        try
        {
            await _configImportService.SaveCredentialsAsync(apiId, ApiHash.Trim());
            StatusMessage = "API bilgileri Android güvenli depolamaya kaydedildi.";
            CurrentStep = LoginVaultStep.PhoneNumber;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to save API credentials.");
            ErrorMessage = $"API bilgileri kaydedilemedi: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SubmitPhoneNumberAsync()
    {
        if (IsBusy)
        {
            return;
        }

        ClearMessages();

        if (string.IsNullOrWhiteSpace(PhoneNumber))
        {
            ErrorMessage = "Lütfen telefon numaranızı girin (ör. +905551234567).";
            return;
        }

        IsBusy = true;
        try
        {
            StatusMessage = "Telegram doğrulama kodu isteniyor...";
            AuthState state = await _transport.LoginWithPhoneAsync(PhoneNumber.Trim());
            HandleAuthState(state);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Phone login failed.");
            ErrorMessage = $"Telefon girişi başarısız: {ex.Message}";
            StatusMessage = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SubmitVerificationCodeAsync()
    {
        if (IsBusy)
        {
            return;
        }

        ClearMessages();

        if (string.IsNullOrWhiteSpace(VerificationCode))
        {
            ErrorMessage = "Lütfen Telegram doğrulama kodunu girin.";
            return;
        }

        IsBusy = true;
        try
        {
            StatusMessage = "Doğrulama kodu kontrol ediliyor...";
            AuthState state = await _transport.SubmitVerificationCodeAsync(VerificationCode.Trim());
            VerificationCode = string.Empty;
            HandleAuthState(state);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Verification code submission failed.");
            ErrorMessage = $"Kod doğrulaması başarısız: {ex.Message}";
            StatusMessage = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SubmitTwoFactorPasswordAsync()
    {
        if (IsBusy)
        {
            return;
        }

        ClearMessages();

        if (string.IsNullOrWhiteSpace(TwoFactorPassword))
        {
            ErrorMessage = "Lütfen 2FA bulut parolanızı girin.";
            return;
        }

        IsBusy = true;
        try
        {
            StatusMessage = "İki adımlı doğrulama kontrol ediliyor...";
            string password = TwoFactorPassword;
            TwoFactorPassword = string.Empty;
            AuthState state = await _transport.SubmitTwoFactorPasswordAsync(password);
            HandleAuthState(state);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "2FA password submission failed.");
            ErrorMessage = $"2FA doğrulaması başarısız: {ex.Message}";
            StatusMessage = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task UnlockVaultAsync()
    {
        if (IsBusy)
        {
            return;
        }

        ClearMessages();

        if (string.IsNullOrWhiteSpace(MasterPassword))
        {
            ErrorMessage = "Lütfen ana kasa parolanızı girin.";
            return;
        }

        IsBusy = true;
        try
        {
            StatusMessage = "Argon2id anahtarı türetiliyor ve kasa senkronize ediliyor...";
            string passphrase = MasterPassword;
            bool saveForBiometric = EnableBiometricUnlock;

            await _vaultSession.UnlockAsync(passphrase, rememberForBackground: saveForBiometric);
            MasterPassword = string.Empty;

            if (!saveForBiometric)
            {
                TryRemoveStoredPassphrase();
            }

            _lockManager.IsBiometricUnlockEnabled = saveForBiometric;
            HasStoredPassphrase = saveForBiometric && !string.IsNullOrWhiteSpace(await TryReadStoredPassphraseAsync());
            _lockManager.MarkUnlocked();

            StatusMessage = "Kasa açıldı. Dosyalara yönlendiriliyorsunuz...";
            await NavigateToFilesAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Vault unlock failed.");
            ErrorMessage = $"Kasa açılamadı: {ex.Message}";
            StatusMessage = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task UnlockWithBiometricsAsync()
    {
        if (IsBusy)
        {
            return;
        }

        ClearMessages();

        if (!IsBiometricAvailable || !HasStoredPassphrase)
        {
            ErrorMessage = "Biyometrik kilit açma kullanılamıyor veya kayıtlı kasa parolası bulunmuyor.";
            return;
        }

        IsBusy = true;
        try
        {
            bool authenticated = await _biometricAuth.AuthenticateAsync(
                "TelegramDrive Kasa Kilidi",
                "Şifreli kasanızı açmak için kimliğinizi doğrulayın");

            if (!authenticated)
            {
                StatusMessage = "Biyometrik doğrulama iptal edildi veya başarısız oldu.";
                return;
            }

            string? passphrase = await TryReadStoredPassphraseAsync();
            if (string.IsNullOrWhiteSpace(passphrase))
            {
                HasStoredPassphrase = false;
                ErrorMessage = "Kayıtlı kasa parolası bulunamadı. Lütfen ana parolanızı manuel girin.";
                return;
            }

            StatusMessage = "Kimlik doğrulandı. Kasa açılıyor...";
            await _vaultSession.UnlockAsync(passphrase, rememberForBackground: false);
            _lockManager.MarkUnlocked();

            StatusMessage = "Kasa açıldı. Dosyalara yönlendiriliyorsunuz...";
            await NavigateToFilesAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Biometric vault unlock failed.");
            ErrorMessage = $"Biyometrik kilit açma hatası: {ex.Message}";
            StatusMessage = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void EditApiConfig()
    {
        ClearMessages();
        CurrentStep = LoginVaultStep.ApiConfig;
    }

    [RelayCommand]
    private void BackToPhoneStep()
    {
        ClearMessages();
        VerificationCode = string.Empty;
        CurrentStep = LoginVaultStep.PhoneNumber;
    }

    private void HandleAuthState(AuthState state)
    {
        switch (state)
        {
            case AuthState.AwaitingVerificationCode:
                CurrentStep = LoginVaultStep.VerificationCode;
                StatusMessage = "Doğrulama kodu gönderildi. Lütfen kodu girin.";
                break;

            case AuthState.AwaitingTwoFactorPassword:
                CurrentStep = LoginVaultStep.TwoFactorPassword;
                StatusMessage = "Hesabınızda iki adımlı doğrulama etkin. Lütfen 2FA parolasını girin.";
                break;

            case AuthState.Authenticated:
                CurrentStep = LoginVaultStep.MasterPassword;
                StatusMessage = "Telegram oturumu doğrulandı. Şimdi ana kasa parolanızı girin.";
                break;

            default:
                ErrorMessage = $"Beklenmeyen oturum durumu: {state}";
                StatusMessage = string.Empty;
                break;
        }
    }

    private void ClearMessages()
    {
        ErrorMessage = string.Empty;
        WarningMessage = string.Empty;
        StatusMessage = string.Empty;
    }

    private void OnRateLimitStatusChanged(bool isPaused, int remainingSeconds)
    {
        RunOnMain(() => UpdateFloodWait(isPaused, remainingSeconds));
    }

    private void UpdateFloodWait(bool isPaused, int remainingSeconds)
    {
        bool active = isPaused && remainingSeconds > 0;
        IsFloodWaitActive = active;
        FloodWaitText = active
            ? $"Telegram hız sınırı (FloodWait): {remainingSeconds} sn bekleniyor..."
            : string.Empty;
    }

    private async Task<string?> TryReadStoredPassphraseAsync()
    {
        try
        {
            return await SecureStorage.Default.GetAsync(SecurePassphraseKey);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Unable to read stored vault passphrase.");
            return null;
        }
    }

    private void TryRemoveStoredPassphrase()
    {
        try
        {
            SecureStorage.Default.Remove(SecurePassphraseKey);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Unable to remove stored vault passphrase.");
        }
    }

    private static async Task NavigateToFilesAsync()
    {
        try
        {
            if (Shell.Current is null)
            {
                return;
            }

            await MainThread.InvokeOnMainThreadAsync(() => Shell.Current.GoToAsync("//files"));
        }
        catch (NotImplementedException)
        {
            // Ignore outside MAUI UI host (e.g., unit tests).
        }
    }

    private static void RunOnMain(Action action)
    {
        try
        {
            if (MainThread.IsMainThread)
            {
                action();
                return;
            }

            MainThread.BeginInvokeOnMainThread(action);
        }
        catch (NotImplementedException)
        {
            action();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_rateLimiter is not null)
        {
            _rateLimiter.OnRateLimitStatusChanged -= OnRateLimitStatusChanged;
        }
    }
}
