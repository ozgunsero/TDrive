using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Mobile.Services;

namespace TelegramDrive.Mobile.ViewModels;

/// <summary>
/// ViewModel for in-app encrypted media playback (video, audio, image) backed by MobileStreamingProxy and offline pins.
/// </summary>
[QueryProperty(nameof(NodeIdText), "nodeId")]
public sealed partial class MediaPlayerViewModel : ObservableObject, IDisposable
{
    private readonly IDriveRepository _repository;
    private readonly MobileStreamingProxy _streamingProxy;
    private readonly IOfflinePinService _offlinePinService;
    private readonly ITelegramRateLimiter? _rateLimiter;
    private readonly ILogger<MediaPlayerViewModel>? _logger;

    private DriveNode? _currentNode;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _pinCts;
    private bool _isRateLimiterSubscribed;
    private bool _disposed;

    [ObservableProperty]
    private string? _nodeIdText;

    [ObservableProperty]
    private string? _mediaUrl;

    [ObservableProperty]
    private string _title = "Medya Oynatıcı";

    [ObservableProperty]
    private string _sizeText = string.Empty;

    [ObservableProperty]
    private string _mediaTypeLabel = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStreamMedia))]
    private bool _isVideo;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStreamMedia))]
    private bool _isAudio;

    [ObservableProperty]
    private bool _isImage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinActionText))]
    private bool _isOfflinePinned;

    [ObservableProperty]
    private bool _isRateLimited;

    [ObservableProperty]
    private string _floodWaitText = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTogglePin))]
    private bool _isPinBusy;

    [ObservableProperty]
    private double _pinProgress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? _errorMessage;

    public bool IsStreamMedia => IsVideo || IsAudio;

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool CanTogglePin => _currentNode is not null && !IsPinBusy;

    public string PinActionText => IsOfflinePinned ? "Sabitlemeyi Kaldır" : "Çevrimdışı Sabitle";

    public MediaPlayerViewModel(
        IDriveRepository repository,
        MobileStreamingProxy streamingProxy,
        IOfflinePinService offlinePinService,
        ITelegramRateLimiter? rateLimiter = null,
        ILogger<MediaPlayerViewModel>? logger = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _streamingProxy = streamingProxy ?? throw new ArgumentNullException(nameof(streamingProxy));
        _offlinePinService = offlinePinService ?? throw new ArgumentNullException(nameof(offlinePinService));
        _rateLimiter = rateLimiter;
        _logger = logger;

        EnsureRateLimiterSubscribed();
    }

    public void EnsureRateLimiterSubscribed()
    {
        if (_disposed || _rateLimiter is null)
        {
            return;
        }

        if (!_isRateLimiterSubscribed)
        {
            _rateLimiter.OnRateLimitStatusChanged += HandleRateLimitStatusChanged;
            _isRateLimiterSubscribed = true;
        }

        UpdateRateLimitState(_rateLimiter.IsPaused, _rateLimiter.RemainingWaitSeconds);
    }

    partial void OnNodeIdTextChanged(string? value)
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _loadCts = cts;
        _ = LoadFromQueryAsync(value, cts.Token);
    }

    private async Task LoadFromQueryAsync(string rawNodeId, CancellationToken ct)
    {
        try
        {
            string decoded = Uri.UnescapeDataString(rawNodeId.Trim());
            if (!Guid.TryParse(decoded, out Guid nodeId))
            {
                RunOnMainThread(() =>
                {
                    ResetMediaState();
                    ErrorMessage = "Geçersiz medya kimliği.";
                });
                return;
            }

            await LoadAsync(nodeId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Unexpected failure loading media from query '{NodeIdText}'.", rawNodeId);
            RunOnMainThread(() =>
            {
                IsBusy = false;
                ErrorMessage = $"Medya yüklenemedi: {ex.Message}";
            });
        }
    }

    public async Task LoadAsync(Guid nodeId, CancellationToken ct = default)
    {
        RunOnMainThread(() =>
        {
            IsBusy = true;
            ErrorMessage = null;
        });

        try
        {
            await _repository.InitializeAsync(ct).ConfigureAwait(false);
            DriveNode? node = await _repository.GetNodeByIdAsync(nodeId, ct: ct).ConfigureAwait(false);

            if (node is null || node.IsFolder)
            {
                RunOnMainThread(() =>
                {
                    _currentNode = null;
                    ResetMediaState();
                    Title = "Medya Bulunamadı";
                    ErrorMessage = "İstenen medya dosyası bulunamadı veya bir klasör.";
                    OnPropertyChanged(nameof(CanTogglePin));
                });
                return;
            }

            bool isPinned = await _offlinePinService.IsPinnedAsync(node.Id, ct).ConfigureAwait(false);

            if (!_streamingProxy.IsRunning)
            {
                await _streamingProxy.StartAsync(ct).ConfigureAwait(false);
            }

            string streamUrl = _streamingProxy.BuildStreamUrl(node.Id);
            bool isVideo = MediaFileClassifier.IsVideo(node.Name);
            bool isAudio = MediaFileClassifier.IsAudio(node.Name);
            bool isImage = MediaFileClassifier.IsImage(node.Name);
            string sizeText = MediaFileClassifier.FormatBytes(node.Size);
            string mediaTypeLabel = isVideo ? "Video" : isAudio ? "Ses" : isImage ? "Görsel" : "Dosya";

            RunOnMainThread(() =>
            {
                _currentNode = node;
                Title = node.Name;
                SizeText = sizeText;
                MediaTypeLabel = mediaTypeLabel;
                IsVideo = isVideo;
                IsAudio = isAudio;
                IsImage = isImage;
                IsOfflinePinned = isPinned;
                MediaUrl = (isVideo || isAudio || isImage) ? streamUrl : null;
                ErrorMessage = (isVideo || isAudio || isImage)
                    ? null
                    : "Bu dosya türü uygulama içi medya oynatıcı tarafından desteklenmiyor.";
                OnPropertyChanged(nameof(CanTogglePin));
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to load media node {NodeId}.", nodeId);
            RunOnMainThread(() =>
            {
                ResetMediaState();
                ErrorMessage = $"Medya hazırlanamadı: {ex.Message}";
            });
        }
        finally
        {
            RunOnMainThread(() => IsBusy = false);
        }
    }

    [RelayCommand]
    private async Task ToggleOfflinePinAsync()
    {
        DriveNode? node = _currentNode;
        if (node is null || IsPinBusy)
        {
            return;
        }

        _pinCts?.Cancel();
        _pinCts?.Dispose();
        _pinCts = new CancellationTokenSource();
        CancellationToken ct = _pinCts.Token;

        RunOnMainThread(() =>
        {
            IsPinBusy = true;
            PinProgress = 0;
            ErrorMessage = null;
        });

        try
        {
            if (IsOfflinePinned)
            {
                await _offlinePinService.UnpinFileAsync(node.Id, ct).ConfigureAwait(false);
                RunOnMainThread(() => IsOfflinePinned = false);
            }
            else
            {
                var progress = new Progress<double>(value =>
                    RunOnMainThread(() => PinProgress = Math.Clamp(value, 0.0, 1.0)));

                await _offlinePinService.PinFileAsync(node, progress, ct).ConfigureAwait(false);
                RunOnMainThread(() =>
                {
                    PinProgress = 1.0;
                    IsOfflinePinned = true;
                });
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Offline pin toggle failed for node {NodeId}.", node.Id);
            RunOnMainThread(() => ErrorMessage = $"Çevrimdışı sabitleme hatası: {ex.Message}");
        }
        finally
        {
            RunOnMainThread(() => IsPinBusy = false);
        }
    }

    public void CancelPendingOperations()
    {
        _loadCts?.Cancel();
        _pinCts?.Cancel();
    }

    private void HandleRateLimitStatusChanged(bool isPaused, int remainingSeconds)
    {
        RunOnMainThread(() => UpdateRateLimitState(isPaused, remainingSeconds));
    }

    private void UpdateRateLimitState(bool isPaused, int remainingSeconds)
    {
        IsRateLimited = isPaused;
        FloodWaitText = isPaused
            ? $"Telegram hız sınırı (FLOOD_WAIT): {Math.Max(0, remainingSeconds)} sn bekleniyor..."
            : string.Empty;
    }

    private void ResetMediaState()
    {
        MediaUrl = null;
        IsVideo = false;
        IsAudio = false;
        IsImage = false;
        MediaTypeLabel = string.Empty;
        SizeText = string.Empty;
        IsOfflinePinned = false;
    }

    private static void RunOnMainThread(Action action)
    {
        if (MainThread.IsMainThread)
        {
            action();
        }
        else
        {
            MainThread.BeginInvokeOnMainThread(action);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelPendingOperations();
        _loadCts?.Dispose();
        _loadCts = null;
        _pinCts?.Dispose();
        _pinCts = null;

        if (_rateLimiter is not null && _isRateLimiterSubscribed)
        {
            _rateLimiter.OnRateLimitStatusChanged -= HandleRateLimitStatusChanged;
            _isRateLimiterSubscribed = false;
        }
    }
}
