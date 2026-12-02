using System.Drawing;
using System.Drawing.Drawing2D;
using WinForms = System.Windows.Forms;

namespace TelegramDrive.Desktop.Services;

/// <summary>
/// Manages the Windows System Tray (NotifyIcon) and context menu actions.
/// </summary>
public sealed class SystemTrayService : IDisposable
{
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly Icon _trayIcon;
    private readonly WinForms.ToolStripMenuItem _mountMenuItem;
    private bool _isMounted;
    private string? _driveLetter;
    private bool _wasRateLimited;

    public event EventHandler? ShowRequested;
    public event EventHandler? ToggleMountRequested;
    public event EventHandler? SyncRequested;
    public event EventHandler? ExitRequested;

    public SystemTrayService()
    {
        _trayIcon = LoadOrCreateBrandIcon();

        var menu = new WinForms.ContextMenuStrip();
        var showItem = new WinForms.ToolStripMenuItem("Göster");
        showItem.Click += (_, _) => ShowRequested?.Invoke(this, EventArgs.Empty);

        _mountMenuItem = new WinForms.ToolStripMenuItem("Sürücüyü Bağla");
        _mountMenuItem.Click += (_, _) => ToggleMountRequested?.Invoke(this, EventArgs.Empty);

        var syncItem = new WinForms.ToolStripMenuItem("Şimdi Senkronize Et");
        syncItem.Click += (_, _) => SyncRequested?.Invoke(this, EventArgs.Empty);

        var exitItem = new WinForms.ToolStripMenuItem("Çıkış");
        exitItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);

        menu.Items.Add(showItem);
        menu.Items.Add(_mountMenuItem);
        menu.Items.Add(syncItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _trayIcon,
            Text = "TelegramDrive",
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => ShowRequested?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateMountStatus(bool isMounted, string? driveLetter)
    {
        _isMounted = isMounted;
        _driveLetter = driveLetter;
        _mountMenuItem.Text = isMounted ? $"Sürücüyü Ayır ({driveLetter}:\\)" : "Sürücüyü Bağla";
        if (!_wasRateLimited)
        {
            _notifyIcon.Text = isMounted
                ? $"TelegramDrive — Bağlı ({driveLetter}:\\)"
                : "TelegramDrive — Bağlı Değil";
        }
    }

    public void UpdateRateLimitStatus(bool isPaused, int waitSeconds)
    {
        if (isPaused)
        {
            string tooltip = $"TelegramDrive — Hız sınırı: {waitSeconds} sn";
            _notifyIcon.Text = tooltip.Length <= 63 ? tooltip : tooltip[..63];
            if (!_wasRateLimited)
            {
                _wasRateLimited = true;
                ShowBalloon("Telegram Hız Sınırı", $"Telegram hız sınırı: {waitSeconds} sn sonra devam edilecek...");
            }
        }
        else if (_wasRateLimited)
        {
            _wasRateLimited = false;
            UpdateMountStatus(_isMounted, _driveLetter);
        }
    }

    public void ShowBalloon(string title, string message)
    {
        _notifyIcon.ShowBalloonTip(3000, title, message, WinForms.ToolTipIcon.Info);
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _trayIcon.Dispose();
    }

    private static Icon LoadOrCreateBrandIcon()
    {
        try
        {
            string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(iconPath))
            {
                return new Icon(iconPath, 32, 32);
            }
        }
        catch
        {
        }

        return CreateBrandIcon();
    }

    private static Icon CreateBrandIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using (var bgBrush = new SolidBrush(Color.FromArgb(42, 171, 238)))
        {
            g.FillEllipse(bgBrush, 1, 1, 30, 30);
        }

        using var font = new Font("Segoe UI", 11, FontStyle.Bold, GraphicsUnit.Pixel);
        using var textBrush = new SolidBrush(Color.White);
        using var sf = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center
        };
        g.DrawString("TD", font, textBrush, new RectangleF(0, 0, 32, 32), sf);

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
