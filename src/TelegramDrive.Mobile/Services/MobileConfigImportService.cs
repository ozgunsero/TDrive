using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Storage;
using TelegramDrive.Core.Configuration;

namespace TelegramDrive.Mobile.Services;

public sealed record ConfigImportResult(
    bool Success,
    int? ApiId,
    string? ApiHash,
    bool RequiresManualApiHash,
    string Message);

/// <summary>
/// Manages Telegram API credentials in Android Keystore-backed <see cref="SecureStorage"/>
/// and imports desktop-exported <c>config.json</c> files.
/// </summary>
public sealed class MobileConfigImportService
{
    public const string SecureApiIdKey = "telegramdrive_api_id";
    public const string SecureApiHashKey = "telegramdrive_api_hash";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly FilePickerFileType JsonFileTypes = new(new Dictionary<DevicePlatform, IEnumerable<string>>
    {
        { DevicePlatform.Android, ["application/json", "text/plain", "application/octet-stream"] },
        { DevicePlatform.WinUI, [".json"] },
        { DevicePlatform.macOS, ["json", "public.json"] },
        { DevicePlatform.iOS, ["public.json"] }
    });

    private readonly TelegramDriveOptions _options;
    private readonly ILogger<MobileConfigImportService>? _logger;

    public MobileConfigImportService(
        TelegramDriveOptions options,
        ILogger<MobileConfigImportService>? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger;
    }

    public bool HasConfiguredCredentials =>
        _options.ApiId > 0 && !string.IsNullOrWhiteSpace(_options.ApiHash);

    public async Task SaveCredentialsAsync(int apiId, string apiHash, CancellationToken ct = default)
    {
        if (apiId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(apiId), "API_ID pozitif bir tam sayı olmalıdır.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(apiHash);
        ct.ThrowIfCancellationRequested();

        string trimmedHash = apiHash.Trim();

        await TrySetSecureAsync(SecureApiIdKey, apiId.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
        await TrySetSecureAsync(SecureApiHashKey, trimmedHash).ConfigureAwait(false);

        _options.ApiId = apiId;
        _options.ApiHash = trimmedHash;
    }

    public async Task<(int ApiId, string ApiHash)> LoadCredentialsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        string? storedApiId = await TryGetSecureAsync(SecureApiIdKey).ConfigureAwait(false);
        string? storedApiHash = await TryGetSecureAsync(SecureApiHashKey).ConfigureAwait(false);

        if (int.TryParse(storedApiId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int apiId) && apiId > 0)
        {
            _options.ApiId = apiId;
        }

        if (!string.IsNullOrWhiteSpace(storedApiHash))
        {
            _options.ApiHash = storedApiHash.Trim();
        }

        return (_options.ApiId, _options.ApiHash);
    }

    public Task ClearCredentialsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        TryRemoveSecure(SecureApiIdKey);
        TryRemoveSecure(SecureApiHashKey);

        _options.ApiId = 0;
        _options.ApiHash = string.Empty;
        return Task.CompletedTask;
    }

    public async Task<ConfigImportResult> ImportFromFilePickerAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        FileResult? pickedFile;
        try
        {
            pickedFile = await FilePicker.Default.PickAsync(new PickOptions
            {
                PickerTitle = "Masaüstü config.json dosyasını seçin",
                FileTypes = JsonFileTypes
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "FilePicker failed while picking config.json.");
            return new ConfigImportResult(false, null, null, false, $"Dosya seçici açılamadı: {ex.Message}");
        }

        if (pickedFile is null)
        {
            return new ConfigImportResult(false, null, null, false, "Dosya seçimi iptal edildi.");
        }

        await using Stream stream = await pickedFile.OpenReadAsync().ConfigureAwait(false);
        return await ImportFromStreamAsync(stream, ct).ConfigureAwait(false);
    }

    public async Task<ConfigImportResult> ImportFromStreamAsync(Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ct.ThrowIfCancellationRequested();

        AppConfig? config;
        try
        {
            config = await JsonSerializer.DeserializeAsync<AppConfig>(stream, JsonOptions, ct).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            _logger?.LogWarning(ex, "Invalid JSON in imported config.json.");
            return new ConfigImportResult(false, null, null, false, "Seçilen config.json dosyası geçerli bir JSON formatında değil.");
        }

        if (config is null || config.ApiId <= 0)
        {
            return new ConfigImportResult(false, null, null, false, "config.json içinde geçerli bir apiId değeri bulunamadı.");
        }

        _options.ApiId = config.ApiId;
        await TrySetSecureAsync(SecureApiIdKey, config.ApiId.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(config.ApiHash))
        {
            string trimmedHash = config.ApiHash.Trim();
            await SaveCredentialsAsync(config.ApiId, trimmedHash, ct).ConfigureAwait(false);
            return new ConfigImportResult(
                Success: true,
                ApiId: config.ApiId,
                ApiHash: trimmedHash,
                RequiresManualApiHash: false,
                Message: "API_ID ve API_HASH config.json dosyasından başarıyla içe aktarıldı.");
        }

        if (!string.IsNullOrWhiteSpace(config.ApiHashProtected))
        {
            return new ConfigImportResult(
                Success: true,
                ApiId: config.ApiId,
                ApiHash: null,
                RequiresManualApiHash: true,
                Message: "API_ID içe aktarıldı; ancak config.json içindeki apiHashProtected Windows DPAPI ile şifrelendiği için Android üzerinde çözülemez. Lütfen API_HASH değerini manuel olarak girin.");
        }

        return new ConfigImportResult(
            Success: true,
            ApiId: config.ApiId,
            ApiHash: null,
            RequiresManualApiHash: true,
            Message: "API_ID içe aktarıldı; ancak config.json içinde apiHash bulunamadı. Lütfen API_HASH değerini manuel olarak girin.");
    }

    private async Task TrySetSecureAsync(string key, string value)
    {
        try
        {
            await SecureStorage.Default.SetAsync(key, value).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "SecureStorage.SetAsync failed for key {Key}.", key);
        }
    }

    private async Task<string?> TryGetSecureAsync(string key)
    {
        try
        {
            return await SecureStorage.Default.GetAsync(key).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "SecureStorage.GetAsync unavailable for key {Key}.", key);
            return null;
        }
    }

    private void TryRemoveSecure(string key)
    {
        try
        {
            SecureStorage.Default.Remove(key);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "SecureStorage.Remove unavailable for key {Key}.", key);
        }
    }
}
