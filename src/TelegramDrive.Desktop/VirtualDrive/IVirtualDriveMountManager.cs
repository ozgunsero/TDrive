namespace TelegramDrive.Desktop.VirtualDrive;

/// <summary>
/// Manages mounting and unmounting the TelegramDrive WinFsp virtual drive.
/// </summary>
public interface IVirtualDriveMountManager : IAsyncDisposable
{
    bool IsMounted { get; }
    string? MountedDriveLetter { get; }
    bool IsWinFspInstalled { get; }
    event EventHandler<bool>? MountStateChanged;
    Task MountAsync(string driveLetter, CancellationToken ct = default);
    Task UnmountAsync();
}
