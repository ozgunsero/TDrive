using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Mobile.Models;
using TelegramDrive.Mobile.Services;

namespace TelegramDrive.Mobile.ViewModels;

/// <summary>
/// Presentation wrapper around <see cref="GalleryItem"/> adding offline-pin badge state.
/// </summary>
public sealed partial class GalleryTileItem : ObservableObject
{
    public GalleryItem Model { get; }

    public Guid Id => Model.NodeId;

    public DriveNode Node => Model.Node;

    public string Name => Model.Name;

    public bool IsVideo => Model.IsVideo;

    public string ExtensionBadge => Model.ExtensionBadge;

    public string DisplaySize => Model.DisplaySize;

    public DateTime ModifiedLocal => Model.ModifiedLocal;

    public string? ThumbnailPath
    {
        get => Model.ThumbnailPath;
        set => Model.ThumbnailPath = value;
    }

    public bool IsLoadingThumbnail
    {
        get => Model.IsLoadingThumbnail;
        set => Model.IsLoadingThumbnail = value;
    }

    public bool HasThumbnail => Model.HasThumbnail;

    [ObservableProperty]
    private bool _isPinned;

    public GalleryTileItem(GalleryItem model, bool isPinned)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        _isPinned = isPinned;
        Model.PropertyChanged += OnModelPropertyChanged;
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(GalleryItem.ThumbnailPath)
            or nameof(GalleryItem.HasThumbnail)
            or nameof(GalleryItem.IsLoadingThumbnail)
            or null)
        {
            OnPropertyChanged(e.PropertyName);
        }
    }
}

/// <summary>
/// ViewModel for the encrypted photo &amp; video gallery backed by #TelegramDrive-Thumbs and offline pins.
/// </summary>
public sealed partial class GalleryViewModel : ObservableObject, IDisposable
{
    private const int ThumbnailLoadConcurrency = 4;

    private readonly IDriveRepository _repository;
    private readonly IMobileVaultSession _vaultSession;
    private readonly IThumbnailCacheService _thumbnailCache;
    private readonly IOfflinePinService _offlinePinService;
    private readonly ITelegramRateLimiter? _rateLimiter;
    private readonly IDriveService? _driveService;
    private readonly ILogger<GalleryViewModel>? _logger;

    private readonly List<GalleryTileItem> _allMediaItems = [];
    private CancellationTokenSource? _thumbLoadCts;
    private bool _disposed;

    public ObservableCollection<GalleryTileItem> MediaItems { get; } = [];

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isVaultUnlocked;

    [ObservableProperty]
    private string _vaultPassphrase = string.Empty;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private string _statusMessage = "Kasa kilitli. Medyaları görüntülemek için parolanızı girin.";

    [ObservableProperty]
    private bool _isRateLimited;

    [ObservableProperty]
    private string _floodWaitText = string.Empty;

    [ObservableProperty]
    private bool _isEmpty;

    public GalleryViewModel(
        IDriveRepository repository,
        IMobileVaultSession vaultSession,
        IThumbnailCacheService thumbnailCache,
        IOfflinePinService offlinePinService,
        ITelegramRateLimiter? rateLimiter = null,
        IDriveService? driveService = null,
        ILogger<GalleryViewModel>? logger = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _vaultSession = vaultSession ?? throw new ArgumentNullException(nameof(vaultSession));
        _thumbnailCache = thumbnailCache ?? throw new ArgumentNullException(nameof(thumbnailCache));
        _offlinePinService = offlinePinService ?? throw new ArgumentNullException(nameof(offlinePinService));
        _rateLimiter = rateLimiter;
        _driveService = driveService;
        _logger = logger;

        _vaultSession.StateChanged += OnVaultStateChanged;

        if (_rateLimiter is not null)
        {
            _rateLimiter.OnRateLimitStatusChanged += OnRateLimitStatusChanged;
            if (_rateLimiter.IsPaused)
            {
                OnRateLimitStatusChanged(true, _rateLimiter.RemainingWaitSeconds);
            }
        }
    }

    partial void OnSearchQueryChanged(string value)
    {
        DispatchToMain(ApplyFilterCore);
    }

    [RelayCommand]
    public async Task InitializeAsync()
    {
        IsVaultUnlocked = _vaultSession.IsUnlocked;
        if (!IsVaultUnlocked)
        {
            try
            {
                await _vaultSession.TryAutoUnlockAsync().ConfigureAwait(false);
                DispatchToMain(() => IsVaultUnlocked = _vaultSession.IsUnlocked);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Auto-unlock skipped or failed.");
            }
        }

        await RefreshAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task UnlockVaultAsync()
    {
        if (string.IsNullOrWhiteSpace(VaultPassphrase))
        {
            SetStatus("Lütfen kasa parolasını girin.");
            return;
        }

        DispatchToMain(() => IsBusy = true);
        SetStatus("Kasa açılıyor ve indeks senkronize ediliyor...");
        try
        {
            await _vaultSession.UnlockAsync(VaultPassphrase, rememberForBackground: true).ConfigureAwait(false);
            DispatchToMain(() =>
            {
                IsVaultUnlocked = true;
                VaultPassphrase = string.Empty;
            });
            await LoadMediaNodesAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to unlock vault.");
            SetStatus($"Kasa açılamadı: {ex.Message}");
        }
        finally
        {
            DispatchToMain(() => IsBusy = false);
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsBusy)
        {
            return;
        }

        DispatchToMain(() => IsBusy = true);
        try
        {
            await _repository.InitializeAsync().ConfigureAwait(false);
            if (_vaultSession.IsUnlocked && _driveService is not null)
            {
                DispatchToMain(() => IsVaultUnlocked = true);
                SetStatus("Değişiklikler eşitleniyor...");
                await _driveService.SyncNowAsync().ConfigureAwait(false);
            }

            await LoadMediaNodesAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Gallery refresh failed.");
            SetStatus($"Yenileme hatası: {ex.Message}");
        }
        finally
        {
            DispatchToMain(() => IsBusy = false);
        }
    }

    [RelayCommand]
    private async Task OpenMediaAsync(GalleryTileItem? item)
    {
        if (item is null)
        {
            return;
        }

        bool isPinned = item.IsPinned || await _offlinePinService.IsPinnedAsync(item.Id).ConfigureAwait(false);
        if (!isPinned && !_vaultSession.IsUnlocked)
        {
            SetStatus("Önce kasa kilidini açmalısınız.");
            return;
        }

        try
        {
            if (Shell.Current is not null)
            {
                await MainThread.InvokeOnMainThreadAsync(
                    () => Shell.Current.GoToAsync($"player?nodeId={item.Id}")).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to navigate to player for {NodeId}.", item.Id);
            SetStatus($"Medya açılamadı: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task ToggleOfflinePinAsync(GalleryTileItem? item)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            if (await _offlinePinService.IsPinnedAsync(item.Id).ConfigureAwait(false))
            {
                await _offlinePinService.UnpinFileAsync(item.Id).ConfigureAwait(false);
                DispatchToMain(() => item.IsPinned = false);
                SetStatus($"'{item.Name}' çevrimdışı erişimden kaldırıldı.");
                return;
            }

            if (!_vaultSession.IsUnlocked)
            {
                SetStatus("Çevrimdışı sabitleme için önce kasa kilidini açın.");
                return;
            }

            SetStatus($"Çevrimdışı sabitleniyor: {item.Name}");
            await _offlinePinService.PinFileAsync(item.Node).ConfigureAwait(false);
            DispatchToMain(() => item.IsPinned = true);
            SetStatus($"'{item.Name}' çevrimdışı kullanım için sabitlendi.");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Gallery pin toggle failed for {NodeId}.", item.Id);
            SetStatus($"Sabitleme hatası: {ex.Message}");
        }
    }

    public async Task RefreshPinnedStatesAsync()
    {
        IReadOnlyList<Guid> pinnedIds = await _offlinePinService.GetPinnedNodeIdsAsync().ConfigureAwait(false);
        var pinnedSet = new HashSet<Guid>(pinnedIds);

        DispatchToMain(() =>
        {
            foreach (GalleryTileItem tile in _allMediaItems)
            {
                tile.IsPinned = pinnedSet.Contains(tile.Id);
            }
        });
    }

    private async Task LoadMediaNodesAsync()
    {
        _thumbLoadCts?.Cancel();
        _thumbLoadCts?.Dispose();
        _thumbLoadCts = new CancellationTokenSource();
        CancellationToken ct = _thumbLoadCts.Token;

        var discovered = new List<DriveNode>();
        var queue = new Queue<Guid?>();
        queue.Enqueue(null);

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            Guid? current = queue.Dequeue();
            IReadOnlyList<DriveNode> children = await _repository
                .ListChildrenAsync(current, includeDeleted: false, ct)
                .ConfigureAwait(false);

            foreach (DriveNode child in children)
            {
                if (child.IsFolder)
                {
                    queue.Enqueue(child.Id);
                }
                else if (MediaFileClassifier.IsMedia(child.Name))
                {
                    discovered.Add(child);
                }
            }
        }

        IReadOnlyList<Guid> pinnedIds = await _offlinePinService.GetPinnedNodeIdsAsync(ct).ConfigureAwait(false);
        var pinnedSet = new HashSet<Guid>(pinnedIds);

        List<GalleryTileItem> ordered = discovered
            .OrderByDescending(n => n.ModifiedAt)
            .Select(n => new GalleryTileItem(new GalleryItem(n), pinnedSet.Contains(n.Id)))
            .ToList();

        DispatchToMain(() =>
        {
            _allMediaItems.Clear();
            _allMediaItems.AddRange(ordered);
            ApplyFilterCore();

            StatusMessage = ordered.Count == 0
                ? "Henüz medya dosyası yok."
                : $"{ordered.Count} fotoğraf ve video listelendi.";
        });

        if (_vaultSession.IsUnlocked && ordered.Count > 0)
        {
            _ = HydrateThumbnailsAsync(ordered, ct);
        }
    }

    private async Task HydrateThumbnailsAsync(IReadOnlyList<GalleryTileItem> items, CancellationToken ct)
    {
        try
        {
            using var gate = new SemaphoreSlim(ThumbnailLoadConcurrency, ThumbnailLoadConcurrency);
            IEnumerable<Task> tasks = items
                .Where(i => i.Node.ThumbMsgId.HasValue)
                .Select(async item =>
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        DispatchToMain(() => item.IsLoadingThumbnail = true);
                        string? path = await _thumbnailCache.GetThumbnailPathAsync(item.Node, ct).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(path))
                        {
                            DispatchToMain(() => item.ThumbnailPath = path);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    finally
                    {
                        DispatchToMain(() => item.IsLoadingThumbnail = false);
                        gate.Release();
                    }
                });

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Thumbnail hydration failed.");
        }
    }

    private void ApplyFilterCore()
    {
        string query = SearchQuery?.Trim() ?? string.Empty;
        IEnumerable<GalleryTileItem> filtered = string.IsNullOrEmpty(query)
            ? _allMediaItems
            : _allMediaItems.Where(i => i.Name.Contains(query, StringComparison.OrdinalIgnoreCase));

        MediaItems.Clear();
        foreach (GalleryTileItem item in filtered)
        {
            MediaItems.Add(item);
        }

        IsEmpty = MediaItems.Count == 0;
    }

    private void OnVaultStateChanged(object? sender, EventArgs e)
    {
        bool unlocked = _vaultSession.IsUnlocked;
        DispatchToMain(() => IsVaultUnlocked = unlocked);
        if (unlocked && _allMediaItems.Count > 0)
        {
            _thumbLoadCts?.Cancel();
            _thumbLoadCts?.Dispose();
            _thumbLoadCts = new CancellationTokenSource();
            _ = HydrateThumbnailsAsync(_allMediaItems.ToList(), _thumbLoadCts.Token);
        }
    }

    private void OnRateLimitStatusChanged(bool isPaused, int waitSeconds)
    {
        DispatchToMain(() =>
        {
            IsRateLimited = isPaused;
            FloodWaitText = isPaused
                ? $"Telegram hız sınırı (FloodWait): {waitSeconds} sn sonra devam edilecek..."
                : string.Empty;
        });
    }

    private void SetStatus(string message) => DispatchToMain(() => StatusMessage = message);

    private static void DispatchToMain(Action action)
    {
        if (Application.Current is null)
        {
            action();
            return;
        }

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
        _thumbLoadCts?.Cancel();
        _thumbLoadCts?.Dispose();
        _vaultSession.StateChanged -= OnVaultStateChanged;
        if (_rateLimiter is not null)
        {
            _rateLimiter.OnRateLimitStatusChanged -= OnRateLimitStatusChanged;
        }
    }
}
