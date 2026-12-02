using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging.Abstractions;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Core.Domain.Enums;
using TelegramDrive.Core.Domain.ValueObjects;
using TelegramDrive.Core.Persistence;
using TelegramDrive.Desktop.Cache;
using TelegramDrive.Desktop.Services;
using TelegramDrive.Desktop.Streaming;
using TelegramDrive.Desktop.ViewModels;
using TelegramDrive.Desktop.VirtualDrive;
using Xunit;

namespace TelegramDrive.Desktop.Tests.ViewModels;

public sealed class MainViewModelTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"td_vm_test_{Guid.NewGuid():N}");

    private SqliteDriveRepository _repository = null!;
    private LruDiskCache _cache = null!;
    private LocalHttpStreamingProxy _proxy = null!;
    private WindowsConfigStore _configStore = null!;
    private WindowsAutoStartService _autoStart = null!;
    private TelegramDriveOptions _options = null!;
    private FakeDriveService _driveService = null!;
    private FakeTelegramTransport _transport = null!;
    private FakeTransferQueue _transferQueue = null!;
    private FakeVirtualDriveMountManager _mountManager = null!;
    private FakeThemeService _themeService = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);

        _options = new TelegramDriveOptions
        {
            DataDirectory = _tempDir,
            DatabasePath = Path.Combine(_tempDir, "test.db")
        };

        _repository = new SqliteDriveRepository(_options);
        await _repository.InitializeAsync();

        _cache = new LruDiskCache(Path.Combine(_tempDir, "cache"), maxSizeBytes: 1024 * 1024);
        _driveService = new FakeDriveService();
        _transport = new FakeTelegramTransport();
        _transferQueue = new FakeTransferQueue();
        _mountManager = new FakeVirtualDriveMountManager();
        _themeService = new FakeThemeService();
        _configStore = new WindowsConfigStore(Path.Combine(_tempDir, "config.json"));
        _autoStart = new WindowsAutoStartService();
        _proxy = new LocalHttpStreamingProxy(
            _repository,
            _driveService,
            _cache,
            NullLogger<LocalHttpStreamingProxy>.Instance,
            port: 0);
    }

    public async Task DisposeAsync()
    {
        await _proxy.DisposeAsync();
        await _repository.DisposeAsync();

        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private MainViewModel CreateViewModel(ITelegramRateLimiter? rateLimiter = null) =>
        new(
            _driveService,
            _transport,
            _transferQueue,
            _mountManager,
            _cache,
            _proxy,
            _configStore,
            _autoStart,
            _themeService,
            _options,
            dispatch: action => action(),
            rateLimiter: rateLimiter);

    [Fact]
    public async Task ToggleThemeCommand_FlipsIsDarkThemeAndUpdatesThemeService()
    {
        MainViewModel vm = CreateViewModel();
        bool initialDark = vm.IsDarkTheme;

        await ExecuteCommandAsync(vm.ToggleThemeCommand);

        Assert.Equal(!initialDark, vm.IsDarkTheme);
        Assert.Equal(!initialDark, _themeService.IsDarkTheme);
        Assert.True(_themeService.ApplyCallCount >= 1);

        await ExecuteCommandAsync(vm.ToggleThemeCommand);

        Assert.Equal(initialDark, vm.IsDarkTheme);
        Assert.Equal(initialDark, _themeService.IsDarkTheme);
    }

    [Fact]
    public async Task ClearCacheCommand_EmptiesLruDiskCache()
    {
        await _cache.PutAsync("cache-entry-1", new byte[1024]);
        await _cache.PutAsync("cache-entry-2", new byte[2048]);
        Assert.Equal(3072, _cache.CurrentSizeBytes);
        Assert.Equal(2, _cache.EntryCount);

        MainViewModel vm = CreateViewModel();

        await ExecuteCommandAsync(vm.ClearCacheCommand);

        Assert.Equal(0, _cache.CurrentSizeBytes);
        Assert.Equal(0, _cache.EntryCount);
    }

    [Fact]
    public async Task ToggleMountCommand_MountsThenUnmountsAndUpdatesIsMounted()
    {
        MainViewModel vm = CreateViewModel();
        if (string.IsNullOrWhiteSpace(vm.SelectedDriveLetter))
        {
            vm.SelectedDriveLetter = "T";
        }

        Assert.False(vm.IsMounted);

        await ExecuteCommandAsync(vm.ToggleMountCommand);

        Assert.Equal(1, _mountManager.MountCallCount);
        Assert.Equal(0, _mountManager.UnmountCallCount);
        Assert.True(_mountManager.IsMounted);
        Assert.True(vm.IsMounted);

        await ExecuteCommandAsync(vm.ToggleMountCommand);

        Assert.Equal(1, _mountManager.MountCallCount);
        Assert.Equal(1, _mountManager.UnmountCallCount);
        Assert.False(_mountManager.IsMounted);
        Assert.False(vm.IsMounted);
    }

    [Fact]
    public void TransferQueueProgressChanged_PopulatesTransfersCollection()
    {
        MainViewModel vm = CreateViewModel();
        Assert.Empty(vm.Transfers);

        Guid transferId = Guid.NewGuid();
        _transferQueue.RaiseProgress(new TransferProgress(
            TransferId: transferId,
            Direction: TransferDirection.Download,
            FileName: "video.mp4",
            BytesTransferred: 512,
            TotalBytes: 2048,
            BytesPerSecond: 1024,
            Priority: TransferPriority.Interactive,
            Status: "Downloading"));

        Assert.Single(vm.Transfers);

        // Raising another progress event for the same transfer ID should update in place rather than duplicate.
        _transferQueue.RaiseProgress(new TransferProgress(
            TransferId: transferId,
            Direction: TransferDirection.Download,
            FileName: "video.mp4",
            BytesTransferred: 1024,
            TotalBytes: 2048,
            BytesPerSecond: 2048,
            Priority: TransferPriority.Interactive,
            Status: "Downloading"));

        Assert.Single(vm.Transfers);

        _transferQueue.RaiseProgress(new TransferProgress(
            TransferId: Guid.NewGuid(),
            Direction: TransferDirection.Upload,
            FileName: "notes.txt",
            BytesTransferred: 100,
            TotalBytes: 400,
            BytesPerSecond: 500,
            Priority: TransferPriority.Normal,
            Status: "Uploading"));

        Assert.Equal(2, vm.Transfers.Count);
    }

    [Fact]
    public void RateLimiter_OnRateLimitStatusChanged_UpdatesFloodWaitCountdownText()
    {
        var fakeRateLimiter = new FakeRateLimiter();
        MainViewModel vm = CreateViewModel(fakeRateLimiter);

        Assert.False(vm.IsRateLimited);
        Assert.Equal(string.Empty, vm.FloodWaitText);

        fakeRateLimiter.RaiseStatus(true, 42);
        Assert.True(vm.IsRateLimited);
        Assert.Equal("Telegram hız sınırı: 42 sn sonra devam edilecek...", vm.FloodWaitText);

        fakeRateLimiter.RaiseStatus(false, 0);
        Assert.False(vm.IsRateLimited);
        Assert.Equal(string.Empty, vm.FloodWaitText);
    }

    private sealed class FakeRateLimiter : ITelegramRateLimiter
    {
        public event Action<bool, int>? OnRateLimitStatusChanged;
        public bool IsPaused { get; private set; }
        public int RemainingWaitSeconds { get; private set; }

        public void RaiseStatus(bool isPaused, int waitSeconds)
        {
            IsPaused = isPaused;
            RemainingWaitSeconds = waitSeconds;
            OnRateLimitStatusChanged?.Invoke(isPaused, waitSeconds);
        }

        public Task<T> ExecuteAsync<T>(TelegramRequestKind kind, TelegramRequestPriority priority, Func<CancellationToken, Task<T>> action, CancellationToken ct = default)
            => action(ct);

        public Task ExecuteAsync(TelegramRequestKind kind, TelegramRequestPriority priority, Func<CancellationToken, Task> action, CancellationToken ct = default)
            => action(ct);

        public void TriggerGlobalPause(TimeSpan waitDuration) { }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task ExecuteCommandAsync(ICommand command, object? parameter = null)
    {
        if (command is IAsyncRelayCommand asyncCommand)
        {
            await asyncCommand.ExecuteAsync(parameter);
        }
        else
        {
            command.Execute(parameter);
        }
    }

    private sealed class FakeThemeService : IThemeService
    {
        public bool IsDarkTheme { get; private set; } = true;
        public int ApplyCallCount { get; private set; }

        public void ApplyTheme(bool dark)
        {
            IsDarkTheme = dark;
            ApplyCallCount++;
        }
    }

    private sealed class FakeVirtualDriveMountManager : IVirtualDriveMountManager
    {
        public bool IsMounted { get; private set; }
        public string? MountedDriveLetter { get; private set; }
        public bool IsWinFspInstalled => true;
        public int MountCallCount { get; private set; }
        public int UnmountCallCount { get; private set; }

        public event EventHandler<bool>? MountStateChanged;

        public Task MountAsync(string driveLetter, CancellationToken ct = default)
        {
            MountCallCount++;
            IsMounted = true;
            MountedDriveLetter = driveLetter;
            MountStateChanged?.Invoke(this, true);
            return Task.CompletedTask;
        }

        public Task UnmountAsync()
        {
            UnmountCallCount++;
            IsMounted = false;
            MountedDriveLetter = null;
            MountStateChanged?.Invoke(this, false);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeTransferQueue : ITransferQueue
    {
        public event EventHandler<TransferProgress>? ProgressChanged;

        public int PendingCount => 0;
        public DateTimeOffset? FloodWaitUntilUtc => null;

        public void RaiseProgress(TransferProgress progress) =>
            ProgressChanged?.Invoke(this, progress);

        public Task<T> EnqueueAsync<T>(
            TransferPriority priority,
            TransferDirection direction,
            string description,
            Func<CancellationToken, Task<T>> work,
            CancellationToken ct = default) =>
            work(ct);

        public Task EnqueueAsync(
            TransferPriority priority,
            TransferDirection direction,
            string description,
            Func<CancellationToken, Task> work,
            CancellationToken ct = default) =>
            work(ct);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeDriveService : IDriveService
    {
        public bool IsUnlocked => true;

        public Task InitializeVaultAsync(string passphrase, CancellationToken ct = default) => Task.CompletedTask;
        public Task<DriveNode> CreateFolderAsync(Guid? parentId, string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DriveNode> UploadFileAsync(Guid? parentId, string fileName, Stream content, long length, Stream? thumbnailSource = null, TransferPriority priority = TransferPriority.Normal, Action<long, long>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DownloadFileAsync(Guid nodeId, Stream destination, TransferPriority priority = TransferPriority.Interactive, Action<long, long>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> ReadRangeAsync(Guid nodeId, long offset, Memory<byte> buffer, TransferPriority priority = TransferPriority.Streaming, CancellationToken ct = default) => Task.FromResult(0);
        public Task<DriveNode> RenameAsync(Guid nodeId, string newName, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DriveNode> MoveAsync(Guid nodeId, Guid? newParentId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAsync(Guid nodeId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DriveNode>> ListChildrenAsync(Guid? parentId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DriveNode>>([]);
        public Task<DriveNode?> ResolvePathAsync(string path, CancellationToken ct = default) => Task.FromResult<DriveNode?>(null);
        public Task<int> SyncNowAsync(CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class FakeTelegramTransport : ITelegramTransport
    {
        public Task<AuthState> LoginWithPhoneAsync(string phoneNumber, CancellationToken ct = default) => Task.FromResult(AuthState.Authenticated);
        public Task<AuthState> SubmitVerificationCodeAsync(string code, CancellationToken ct = default) => Task.FromResult(AuthState.Authenticated);
        public Task<AuthState> SubmitTwoFactorPasswordAsync(string password, CancellationToken ct = default) => Task.FromResult(AuthState.Authenticated);
        public Task<QrLoginToken> ExportQrLoginTokenAsync(CancellationToken ct = default) => Task.FromResult(new QrLoginToken("tg://login?token=test", [1, 2, 3], DateTime.UtcNow.AddMinutes(5)));
        public Task<bool> IsAuthenticatedAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<IReadOnlyList<TelegramChannelRef>> GetChannelsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TelegramChannelRef>>([]);
        public Task<TelegramChannelRef> CreatePrivateChannelAsync(string title, string about, CancellationToken ct = default) => Task.FromResult(new TelegramChannelRef(1, 1, title));
        public Task<long> SendTextMessageAsync(TelegramChannelRef channel, string text, CancellationToken ct = default) => Task.FromResult(1L);
        public Task<long> UploadDocumentAsync(TelegramChannelRef channel, Stream content, string fileName, string? caption = null, Action<long, long>? progress = null, CancellationToken ct = default) => Task.FromResult(1L);
        public Task<IReadOnlyList<TelegramMessageEnvelope>> GetMessagesAfterAsync(TelegramChannelRef channel, long minMessageId, int limit = 100, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TelegramMessageEnvelope>>([]);
        public Task<TelegramMessageEnvelope?> GetPinnedMessageAsync(TelegramChannelRef channel, CancellationToken ct = default) => Task.FromResult<TelegramMessageEnvelope?>(null);
        public Task PinMessageAsync(TelegramChannelRef channel, long messageId, CancellationToken ct = default) => Task.CompletedTask;
        public Task DownloadDocumentAsync(TelegramChannelRef channel, long messageId, Stream destination, Action<long, long>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task<byte[]> DownloadDocumentBytesAsync(TelegramChannelRef channel, long messageId, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
