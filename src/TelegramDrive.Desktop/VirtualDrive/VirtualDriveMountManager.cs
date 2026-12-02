using System.Runtime.InteropServices;
using Fsp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;

namespace TelegramDrive.Desktop.VirtualDrive;

/// <summary>
/// Manages WinFsp installation detection, drive mounting, and unmounting.
/// </summary>
public sealed class VirtualDriveMountManager : IVirtualDriveMountManager
{
    private readonly TelegramDriveFileSystem _fileSystem;
    private readonly ILogger<VirtualDriveMountManager> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private FileSystemHost? _host;
    private bool _disposed;

    public bool IsMounted { get; private set; }

    public string? MountedDriveLetter { get; private set; }

    public bool IsWinFspInstalled => CheckWinFspInstalled();

    public event EventHandler<bool>? MountStateChanged;

    public VirtualDriveMountManager(
        TelegramDriveFileSystem fileSystem,
        ILogger<VirtualDriveMountManager>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        _fileSystem = fileSystem;
        _logger = logger ?? NullLogger<VirtualDriveMountManager>.Instance;
    }

    public async Task MountAsync(string driveLetter, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string letter = NormalizeDriveLetter(driveLetter);

        if (!IsWinFspInstalled)
        {
            throw new InvalidOperationException(
                "WinFsp yüklü değil. Sanal sürücü bağlayabilmek için lütfen WinFsp'yi (https://winfsp.dev) kurun ve uygulamayı yeniden başlatın.");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsMounted && string.Equals(MountedDriveLetter, letter, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (_host is not null)
            {
                await UnmountInternalAsync().ConfigureAwait(false);
            }

            string mountPoint = $"{letter}:";
            FileSystemHost? host = null;

            try
            {
                host = new FileSystemHost(_fileSystem);
                int status = await Task.Run(() => host.Mount(mountPoint, null, true, 0), ct)
                    .ConfigureAwait(false);

                if (status < 0)
                {
                    host.Dispose();
                    throw new InvalidOperationException(
                        $"Sanal sürücü ({mountPoint}\\) bağlanamadı. WinFsp hata kodu: 0x{status:X8}.");
                }

                _host = host;
                MountedDriveLetter = letter;
                IsMounted = true;
                NotifyShellDriveChanged(isAdded: true, letter);
                _logger.LogInformation("TelegramDrive virtual drive mounted at {MountPoint}\\", mountPoint);
            }
            catch
            {
                if (_host != host)
                {
                    host?.Dispose();
                }

                throw;
            }
        }
        finally
        {
            _gate.Release();
        }

        MountStateChanged?.Invoke(this, true);
    }

    public async Task UnmountAsync()
    {
        if (_disposed)
        {
            return;
        }

        bool stateChanged = false;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            stateChanged = await UnmountInternalAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        if (stateChanged)
        {
            MountStateChanged?.Invoke(this, false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await UnmountAsync().ConfigureAwait(false);
        _disposed = true;
        _gate.Dispose();
    }

    private async Task<bool> UnmountInternalAsync()
    {
        if (_host is null)
        {
            IsMounted = false;
            MountedDriveLetter = null;
            return false;
        }

        FileSystemHost host = _host;
        string? previousLetter = MountedDriveLetter;
        _host = null;
        IsMounted = false;
        MountedDriveLetter = null;

        await Task.Run(() =>
        {
            try
            {
                host.Unmount();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error while unmounting WinFsp host for {DriveLetter}:\\", previousLetter);
            }
            finally
            {
                host.Dispose();
            }
        }).ConfigureAwait(false);

        if (previousLetter is not null)
        {
            NotifyShellDriveChanged(isAdded: false, previousLetter);
        }

        _logger.LogInformation("TelegramDrive virtual drive unmounted from {DriveLetter}:\\", previousLetter);
        return true;
    }

    private static void NotifyShellDriveChanged(bool isAdded, string driveLetter)
    {
        try
        {
            const uint SHCNE_DRIVEADD = 0x00000100;
            const uint SHCNE_DRIVEREMOVED = 0x00000080;
            const uint SHCNF_PATHW = 0x0005;

            SHChangeNotify(
                isAdded ? SHCNE_DRIVEADD : SHCNE_DRIVEREMOVED,
                SHCNF_PATHW,
                $"{driveLetter}:\\",
                IntPtr.Zero);
        }
        catch
        {
            // Best-effort shell notification.
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, string dwItem1, IntPtr dwItem2);

    private static string NormalizeDriveLetter(string driveLetter)
    {
        if (string.IsNullOrWhiteSpace(driveLetter))
        {
            throw new ArgumentException("Sürücü harfi boş olamaz.", nameof(driveLetter));
        }

        string trimmed = driveLetter.Trim().TrimEnd('\\', ':').ToUpperInvariant();
        if (trimmed.Length != 1 || trimmed[0] < 'A' || trimmed[0] > 'Z')
        {
            throw new ArgumentException(
                $"Geçersiz sürücü harfi: '{driveLetter}'. A-Z arasında tek bir harf olmalıdır.",
                nameof(driveLetter));
        }

        return trimmed;
    }

    private static bool CheckWinFspInstalled()
    {
        try
        {
            using RegistryKey? hklm64 = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WinFsp", writable: false);
            if (hklm64 is not null)
            {
                return true;
            }

            using RegistryKey? hklm32 = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\WinFsp", writable: false);
            if (hklm32 is not null)
            {
                return true;
            }
        }
        catch
        {
            // Fall through to DLL checks.
        }

        string systemDll = Path.Combine(Environment.SystemDirectory, "winfsp-x64.dll");
        if (File.Exists(systemDll))
        {
            return true;
        }

        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrEmpty(programFilesX86) &&
            File.Exists(Path.Combine(programFilesX86, "WinFsp", "bin", "winfsp-x64.dll")))
        {
            return true;
        }

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrEmpty(programFiles) &&
            File.Exists(Path.Combine(programFiles, "WinFsp", "bin", "winfsp-x64.dll")))
        {
            return true;
        }

        if (NativeLibrary.TryLoad("winfsp-x64.dll", out nint handle))
        {
            NativeLibrary.Free(handle);
            return true;
        }

        return false;
    }
}
