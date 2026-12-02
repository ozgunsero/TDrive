using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Domain.Enums;
using TelegramDrive.Mobile.Models;
using TelegramDrive.Mobile.Services;

namespace TelegramDrive.Mobile.ViewModels;

/// <summary>
/// Presentation wrapper around <see cref="DriveItemModel"/> with offline-pin state and progress.
/// </summary>
public sealed partial class FileItemViewModel : ObservableObject
{
    public DriveItemModel Model { get; }

    public Guid Id => Model.NodeId;

    public DriveNode Node => Model.Node;

    public string Name => Model.Name;

    public bool IsFolder => Model.IsFolder;

    public bool IsFile => !Model.IsFolder;

    public bool IsMedia => Model.IsMedia;

    public bool IsStreamable => Model.IsStreamable;

    public bool IsPlayerSupported =>
        !Model.IsFolder &&
        (MediaFileClassifier.IsImage(Model.Name) ||
         MediaFileClassifier.IsVideo(Model.Name) ||
         MediaFileClassifier.IsAudio(Model.Name));

    public string IconGlyph => Model.IconGlyph;

    public string Subtitle => Model.Subtitle;

    [ObservableProperty]
    private bool _isPinned;

    [ObservableProperty]
    private bool _isPinning;

    [ObservableProperty]
    private double _pinProgress;

    public string PinActionText => IsPinned ? "Sabiti Kaldır" : "Çevrimdışı Sabitle";

    public FileItemViewModel(DriveItemModel model, bool isPinned)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        _isPinned = isPinned;
    }

    partial void OnIsPinnedChanged(bool value)
    {
        OnPropertyChanged(nameof(PinActionText));
    }
}

/// <summary>
/// ViewModel for hierarchical encrypted file browsing, search, multi-upload, folder/file mutations, offline pinning, and FloodWait feedback.
/// </summary>
public sealed partial class FilesViewModel : ObservableObject, IDisposable
{
    private readonly IDriveService _driveService;
    private readonly IDriveRepository _repository;
    private readonly IMobileVaultSession _vaultSession;
    private readonly IOfflinePinService _offlinePinService;
    private readonly ITelegramRateLimiter? _rateLimiter;
    private readonly ILogger<FilesViewModel>? _logger;

    private readonly Stack<(Guid? Id, string Name)> _breadcrumbs = new();
    private readonly List<FileItemViewModel> _allFolderItems = [];
    private Guid? _currentFolderId;
    private bool _disposed;

    public ObservableCollection<FileItemViewModel> Items { get; } = [];

    [ObservableProperty]
    private string _currentPath = "/";

    [ObservableProperty]
    private string _currentFolderTitle = "Dosyalarım";

    [ObservableProperty]
    private bool _canNavigateUp;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isVaultUnlocked;

    [ObservableProperty]
    private string _newFolderName = string.Empty;

    [ObservableProperty]
    private string _statusMessage = "Hazır";

    [ObservableProperty]
    private bool _isRateLimited;

    [ObservableProperty]
    private string _floodWaitText = string.Empty;

    [ObservableProperty]
    private bool _isEmpty;

    public FilesViewModel(
        IDriveService driveService,
        IDriveRepository repository,
        IMobileVaultSession vaultSession,
        IOfflinePinService offlinePinService,
        ITelegramRateLimiter? rateLimiter = null,
        ILogger<FilesViewModel>? logger = null)
    {
        _driveService = driveService ?? throw new ArgumentNullException(nameof(driveService));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _vaultSession = vaultSession ?? throw new ArgumentNullException(nameof(vaultSession));
        _offlinePinService = offlinePinService ?? throw new ArgumentNullException(nameof(offlinePinService));
        _rateLimiter = rateLimiter;
        _logger = logger;

        _breadcrumbs.Push((null, string.Empty));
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
        ApplyFilter();
    }

    [RelayCommand]
    public async Task InitializeAsync()
    {
        IsVaultUnlocked = _vaultSession.IsUnlocked;
        await LoadChildrenAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task SyncAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            if (_vaultSession.IsUnlocked)
            {
                SetStatus("Telegram indeksinden güncellemeler çekiliyor...");
                int applied = await _driveService.SyncNowAsync().ConfigureAwait(false);
                SetStatus(applied > 0
                    ? $"{applied} yeni değişiklik uygulandı."
                    : "Klasör güncel.");
            }
            else
            {
                SetStatus("Çevrimiçi eşitleme için kasa kilidini açın.");
            }

            await LoadChildrenAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Files sync failed.");
            SetStatus($"Eşitleme hatası: {ex.Message}");
        }
        finally
        {
            DispatchToMain(() => IsBusy = false);
        }
    }

    [RelayCommand]
    private Task RefreshAsync() => SyncAsync();

    [RelayCommand]
    private async Task OpenItemAsync(FileItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        if (item.IsFolder)
        {
            _breadcrumbs.Push((item.Id, item.Name));
            _currentFolderId = item.Id;
            DispatchToMain(() =>
            {
                SearchQuery = string.Empty;
                UpdateBreadcrumbDisplay();
            });
            await LoadChildrenAsync().ConfigureAwait(false);
            return;
        }

        try
        {
            if (item.IsPlayerSupported)
            {
                bool isPinned = await _offlinePinService.IsPinnedAsync(item.Id).ConfigureAwait(false);
                if (!isPinned && !_vaultSession.IsUnlocked)
                {
                    SetStatus("Medyayı açmak için önce Galeri sekmesinden kasa kilidini açın.");
                    return;
                }

                SetStatus($"Oynatıcı açılıyor: {item.Name}");
                if (Shell.Current is not null)
                {
                    await MainThread.InvokeOnMainThreadAsync(
                        () => Shell.Current.GoToAsync($"player?nodeId={item.Id}")).ConfigureAwait(false);
                }

                return;
            }

            string? localPath = await _offlinePinService.TryGetLocalFilePathAsync(item.Id).ConfigureAwait(false);
            if (string.IsNullOrEmpty(localPath))
            {
                if (!_vaultSession.IsUnlocked)
                {
                    SetStatus("Dosyayı açmak için önce Galeri sekmesinden kasa kilidini açın.");
                    return;
                }

                localPath = await DownloadToCacheAsync(item).ConfigureAwait(false);
            }

            SetStatus($"Açılıyor: {item.Name}");
            await MainThread.InvokeOnMainThreadAsync(() =>
                Launcher.Default.OpenAsync(new OpenFileRequest(item.Name, new ReadOnlyFile(localPath)))).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to open item {Name}.", item.Name);
            SetStatus($"Dosya açılamadı: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task NavigateUpAsync()
    {
        if (_breadcrumbs.Count <= 1)
        {
            return;
        }

        _breadcrumbs.Pop();
        _currentFolderId = _breadcrumbs.Peek().Id;
        DispatchToMain(() =>
        {
            SearchQuery = string.Empty;
            UpdateBreadcrumbDisplay();
        });
        await LoadChildrenAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task CreateFolderAsync()
    {
        if (!_vaultSession.IsUnlocked)
        {
            SetStatus("Klasör oluşturmak için kasa kilidi açık olmalıdır.");
            return;
        }

        string name = NewFolderName.Trim();
        if (string.IsNullOrWhiteSpace(name) && Shell.Current is not null)
        {
            string? prompted = await MainThread.InvokeOnMainThreadAsync(() =>
                Shell.Current.DisplayPromptAsync(
                    "Yeni Klasör",
                    "Klasör adını girin:",
                    accept: "Oluştur",
                    cancel: "İptal",
                    placeholder: "Örn. Belgeler")).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(prompted))
            {
                return;
            }

            name = prompted.Trim();
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            SetStatus("Yeni klasör adı boş olamaz.");
            return;
        }

        DispatchToMain(() => IsBusy = true);
        try
        {
            await _driveService.CreateFolderAsync(_currentFolderId, name).ConfigureAwait(false);
            DispatchToMain(() => NewFolderName = string.Empty);
            SetStatus($"'{name}' klasörü oluşturuldu.");
            await LoadChildrenAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "CreateFolder failed.");
            SetStatus($"Klasör oluşturulamadı: {ex.Message}");
        }
        finally
        {
            DispatchToMain(() => IsBusy = false);
        }
    }

    [RelayCommand]
    private async Task UploadMultipleFilesAsync()
    {
        if (!_vaultSession.IsUnlocked)
        {
            SetStatus("Dosya yüklemek için kasa kilidi açık olmalıdır.");
            return;
        }

        try
        {
            IEnumerable<FileResult>? pickedFiles = await FilePicker.Default.PickMultipleAsync().ConfigureAwait(false);
            List<FileResult> fileList = pickedFiles?.Where(f => f is not null).ToList() ?? [];
            if (fileList.Count == 0)
            {
                return;
            }

            DispatchToMain(() => IsBusy = true);

            int uploadedCount = 0;
            for (int i = 0; i < fileList.Count; i++)
            {
                FileResult picked = fileList[i];
                int index = i + 1;
                SetStatus($"({index}/{fileList.Count}) Şifreleniyor: {picked.FileName}");

                await UploadSinglePickedFileAsync(picked, index, fileList.Count).ConfigureAwait(false);
                uploadedCount++;
            }

            SetStatus(uploadedCount == 1
                ? $"'{fileList[0].FileName}' yüklendi."
                : $"{uploadedCount} dosya başarıyla yüklendi.");

            await LoadChildrenAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Multi-file upload failed.");
            SetStatus($"Yükleme hatası: {ex.Message}");
        }
        finally
        {
            DispatchToMain(() => IsBusy = false);
        }
    }

    [RelayCommand]
    private async Task RenameItemAsync(FileItemViewModel? item)
    {
        if (item is null || !_vaultSession.IsUnlocked || Shell.Current is null)
        {
            return;
        }

        string? newName = await MainThread.InvokeOnMainThreadAsync(() =>
            Shell.Current.DisplayPromptAsync(
                "Yeniden Adlandır",
                "Yeni dosya veya klasör adını girin:",
                accept: "Kaydet",
                cancel: "İptal",
                initialValue: item.Name)).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(newName) || string.Equals(newName.Trim(), item.Name, StringComparison.Ordinal))
        {
            return;
        }

        DispatchToMain(() => IsBusy = true);
        try
        {
            string trimmed = newName.Trim();
            await _driveService.RenameAsync(item.Id, trimmed).ConfigureAwait(false);
            SetStatus($"'{trimmed}' olarak adlandırıldı.");
            await LoadChildrenAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Rename failed.");
            SetStatus($"Ad değiştirilemedi: {ex.Message}");
        }
        finally
        {
            DispatchToMain(() => IsBusy = false);
        }
    }

    [RelayCommand]
    private async Task MoveItemAsync(FileItemViewModel? item)
    {
        if (item is null || !_vaultSession.IsUnlocked)
        {
            return;
        }

        List<(Guid? FolderId, string DisplayPath)> targets = await BuildMoveTargetsAsync(item).ConfigureAwait(false);
        if (targets.Count == 0)
        {
            SetStatus("Taşınabilecek uygun hedef klasör bulunamadı.");
            return;
        }

        if (Shell.Current is null)
        {
            return;
        }

        string[] options = targets.Select(t => t.DisplayPath).ToArray();
        string? choice = await MainThread.InvokeOnMainThreadAsync(() =>
            Shell.Current.DisplayActionSheet(
                $"'{item.Name}' taşı:",
                "İptal",
                null,
                options)).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(choice) || string.Equals(choice, "İptal", StringComparison.Ordinal))
        {
            return;
        }

        int selectedIndex = Array.IndexOf(options, choice);
        if (selectedIndex < 0)
        {
            return;
        }

        (Guid? destinationId, string destinationPath) = targets[selectedIndex];

        DispatchToMain(() => IsBusy = true);
        try
        {
            await _driveService.MoveAsync(item.Id, destinationId).ConfigureAwait(false);
            SetStatus($"'{item.Name}' → '{destinationPath}' konumuna taşındı.");
            await LoadChildrenAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Move failed for {NodeId}.", item.Id);
            SetStatus($"Taşıma hatası: {ex.Message}");
        }
        finally
        {
            DispatchToMain(() => IsBusy = false);
        }
    }

    [RelayCommand]
    private async Task DeleteItemAsync(FileItemViewModel? item)
    {
        if (item is null || !_vaultSession.IsUnlocked)
        {
            return;
        }

        if (Shell.Current is not null)
        {
            bool confirmed = await MainThread.InvokeOnMainThreadAsync(() =>
                Shell.Current.DisplayAlert(
                    "Öğeyi Sil",
                    $"'{item.Name}' silinsin mi?",
                    "Sil",
                    "İptal")).ConfigureAwait(false);

            if (!confirmed)
            {
                return;
            }
        }

        DispatchToMain(() => IsBusy = true);
        try
        {
            await _driveService.DeleteAsync(item.Id).ConfigureAwait(false);
            await _offlinePinService.UnpinFileAsync(item.Id).ConfigureAwait(false);
            SetStatus($"'{item.Name}' silindi.");
            await LoadChildrenAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Delete failed.");
            SetStatus($"Silme hatası: {ex.Message}");
        }
        finally
        {
            DispatchToMain(() => IsBusy = false);
        }
    }

    [RelayCommand]
    private async Task ToggleOfflinePinAsync(FileItemViewModel? item)
    {
        if (item is null || item.IsFolder || item.IsPinning)
        {
            return;
        }

        try
        {
            if (await _offlinePinService.IsPinnedAsync(item.Id).ConfigureAwait(false))
            {
                await _offlinePinService.UnpinFileAsync(item.Id).ConfigureAwait(false);
                DispatchToMain(() =>
                {
                    item.IsPinned = false;
                    item.PinProgress = 0;
                });
                SetStatus($"'{item.Name}' çevrimdışı erişimden kaldırıldı.");
                return;
            }

            if (!_vaultSession.IsUnlocked)
            {
                SetStatus("Çevrimdışı sabitleme için önce kasa kilidini açın.");
                return;
            }

            DispatchToMain(() =>
            {
                item.IsPinning = true;
                item.PinProgress = 0;
            });
            SetStatus($"Çevrimdışı sabitleniyor: {item.Name}");

            var progress = new Progress<double>(ratio => DispatchToMain(() => item.PinProgress = ratio));
            await _offlinePinService.PinFileAsync(item.Node, progress).ConfigureAwait(false);

            DispatchToMain(() =>
            {
                item.IsPinned = true;
                item.PinProgress = 1d;
            });
            SetStatus($"'{item.Name}' çevrimdışı kullanım için sabitlendi.");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Toggle offline pin failed for {NodeId}.", item.Id);
            SetStatus($"Sabitleme hatası: {ex.Message}");
        }
        finally
        {
            DispatchToMain(() => item.IsPinning = false);
        }
    }

    [RelayCommand]
    private async Task DownloadAndShareAsync(FileItemViewModel? item)
    {
        if (item is null || item.IsFolder)
        {
            return;
        }

        DispatchToMain(() => IsBusy = true);
        try
        {
            string? localPath = await _offlinePinService.TryGetLocalFilePathAsync(item.Id).ConfigureAwait(false);
            if (string.IsNullOrEmpty(localPath))
            {
                if (!_vaultSession.IsUnlocked)
                {
                    SetStatus("Paylaşmak için önce kasa kilidini açın.");
                    return;
                }

                localPath = await DownloadToCacheAsync(item).ConfigureAwait(false);
            }

            await MainThread.InvokeOnMainThreadAsync(() =>
                Share.Default.RequestAsync(new ShareFileRequest
                {
                    Title = item.Name,
                    File = new ShareFile(localPath)
                })).ConfigureAwait(false);

            SetStatus($"'{item.Name}' paylaşıma hazır.");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Download/share failed for {Name}.", item.Name);
            SetStatus($"Paylaşım hatası: {ex.Message}");
        }
        finally
        {
            DispatchToMain(() => IsBusy = false);
        }
    }

    private async Task UploadSinglePickedFileAsync(FileResult picked, int index, int totalCount)
    {
        await using Stream pickedStream = await picked.OpenReadAsync().ConfigureAwait(false);

        Stream uploadStream = pickedStream;
        MemoryStream? bufferedCopy = null;
        long length;

        if (pickedStream.CanSeek)
        {
            length = pickedStream.Length;
        }
        else if (!string.IsNullOrWhiteSpace(picked.FullPath) && File.Exists(picked.FullPath))
        {
            length = new FileInfo(picked.FullPath).Length;
        }
        else
        {
            bufferedCopy = new MemoryStream();
            await pickedStream.CopyToAsync(bufferedCopy).ConfigureAwait(false);
            bufferedCopy.Position = 0;
            uploadStream = bufferedCopy;
            length = bufferedCopy.Length;
        }

        Stream? thumbStream = null;
        if (MediaFileClassifier.IsImage(picked.FileName))
        {
            thumbStream = await picked.OpenReadAsync().ConfigureAwait(false);
        }

        try
        {
            await _driveService.UploadFileAsync(
                _currentFolderId,
                picked.FileName,
                uploadStream,
                length,
                thumbStream,
                TransferPriority.Normal,
                (done, total) =>
                {
                    if (total > 0)
                    {
                        int pct = (int)(done * 100 / total);
                        SetStatus($"({index}/{totalCount}) {picked.FileName}: %{pct}");
                    }
                }).ConfigureAwait(false);
        }
        finally
        {
            if (thumbStream is not null)
            {
                await thumbStream.DisposeAsync().ConfigureAwait(false);
            }

            if (bufferedCopy is not null)
            {
                await bufferedCopy.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<string> DownloadToCacheAsync(FileItemViewModel item)
    {
        SetStatus($"İndiriliyor ve çözülüyor: {item.Name}");
        string tempDir = Path.Combine(FileSystem.CacheDirectory, "downloads");
        Directory.CreateDirectory(tempDir);

        string safeName = string.Concat(item.Name.Split(Path.GetInvalidFileNameChars()));
        if (string.IsNullOrWhiteSpace(safeName))
        {
            safeName = $"{item.Id:N}.bin";
        }

        string localPath = Path.Combine(tempDir, $"{item.Id:N}_{safeName}");
        if (File.Exists(localPath))
        {
            return localPath;
        }

        string tempPath = $"{localPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (FileStream fs = File.Create(tempPath))
            {
                await _driveService.DownloadFileAsync(
                    item.Id,
                    fs,
                    TransferPriority.Interactive,
                    (done, total) =>
                    {
                        if (total > 0)
                        {
                            int pct = (int)(done * 100 / total);
                            SetStatus($"İndiriliyor ({item.Name}): %{pct}");
                        }
                    }).ConfigureAwait(false);
            }

            File.Move(tempPath, localPath, overwrite: true);
            return localPath;
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    private async Task<List<(Guid? FolderId, string DisplayPath)>> BuildMoveTargetsAsync(FileItemViewModel item)
    {
        var results = new List<(Guid? FolderId, string DisplayPath)>();
        if (item.Node.ParentId is not null)
        {
            results.Add((null, "/ (Ana Dizin)"));
        }

        var queue = new Queue<(Guid? Id, string Path)>();
        queue.Enqueue((null, string.Empty));

        while (queue.Count > 0)
        {
            (Guid? folderId, string prefix) = queue.Dequeue();
            IReadOnlyList<DriveNode> children = await _repository
                .ListChildrenAsync(folderId, includeDeleted: false)
                .ConfigureAwait(false);

            foreach (DriveNode child in children.Where(c => c.IsFolder).OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
            {
                // Prevent moving a folder into itself or its descendants.
                if (item.IsFolder && child.Id == item.Id)
                {
                    continue;
                }

                string fullPath = $"{prefix}/{child.Name}";
                if (child.Id != item.Node.ParentId)
                {
                    results.Add((child.Id, fullPath));
                }

                queue.Enqueue((child.Id, fullPath));
            }
        }

        return results;
    }

    private async Task LoadChildrenAsync()
    {
        await _repository.InitializeAsync().ConfigureAwait(false);
        IReadOnlyList<DriveNode> nodes = await _repository
            .ListChildrenAsync(_currentFolderId, includeDeleted: false)
            .ConfigureAwait(false);

        IReadOnlyList<Guid> pinnedIds = await _offlinePinService.GetPinnedNodeIdsAsync().ConfigureAwait(false);
        var pinnedSet = new HashSet<Guid>(pinnedIds);

        List<FileItemViewModel> mapped = nodes
            .OrderByDescending(n => n.IsFolder)
            .ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
            .Select(n => new FileItemViewModel(new DriveItemModel(n), pinnedSet.Contains(n.Id)))
            .ToList();

        DispatchToMain(() =>
        {
            _allFolderItems.Clear();
            _allFolderItems.AddRange(mapped);
            IsVaultUnlocked = _vaultSession.IsUnlocked;
            ApplyFilterCore();
        });
    }

    private void ApplyFilter()
    {
        DispatchToMain(ApplyFilterCore);
    }

    private void ApplyFilterCore()
    {
        string query = SearchQuery?.Trim() ?? string.Empty;
        IEnumerable<FileItemViewModel> filtered = string.IsNullOrEmpty(query)
            ? _allFolderItems
            : _allFolderItems.Where(i => i.Name.Contains(query, StringComparison.OrdinalIgnoreCase));

        Items.Clear();
        foreach (FileItemViewModel item in filtered)
        {
            Items.Add(item);
        }

        IsEmpty = Items.Count == 0;
    }

    private void UpdateBreadcrumbDisplay()
    {
        string[] parts = _breadcrumbs
            .Reverse()
            .Where(x => !string.IsNullOrEmpty(x.Name))
            .Select(x => x.Name)
            .ToArray();

        CurrentPath = parts.Length == 0 ? "/" : "/" + string.Join('/', parts);
        CurrentFolderTitle = parts.Length == 0 ? "Dosyalarım" : parts[^1];
        CanNavigateUp = _breadcrumbs.Count > 1;
    }

    private void OnVaultStateChanged(object? sender, EventArgs e)
    {
        DispatchToMain(() => IsVaultUnlocked = _vaultSession.IsUnlocked);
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
        _vaultSession.StateChanged -= OnVaultStateChanged;
        if (_rateLimiter is not null)
        {
            _rateLimiter.OnRateLimitStatusChanged -= OnRateLimitStatusChanged;
        }
    }
}
