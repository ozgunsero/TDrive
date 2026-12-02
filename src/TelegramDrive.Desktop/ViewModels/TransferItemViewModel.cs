using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using TelegramDrive.Core.Domain.Enums;
using TelegramDrive.Core.Domain.ValueObjects;

namespace TelegramDrive.Desktop.ViewModels;

/// <summary>
/// ViewModel representing a single active or recent transfer item in the UI.
/// </summary>
public sealed partial class TransferItemViewModel : ObservableObject
{
    public Guid TransferId { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DirectionText))]
    private TransferDirection _direction;

    [ObservableProperty]
    private string _fileName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressPercent))]
    [NotifyPropertyChangedFor(nameof(SizeProgressText))]
    private long _bytesTransferred;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressPercent))]
    [NotifyPropertyChangedFor(nameof(SizeProgressText))]
    private long _totalBytes;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpeedText))]
    private double _bytesPerSecond;

    [ObservableProperty]
    private TransferPriority _priority;

    [ObservableProperty]
    private string _status = string.Empty;

    [ObservableProperty]
    private DateTimeOffset _updatedAtUtc;

    public double ProgressPercent =>
        TotalBytes > 0
            ? Math.Clamp((double)BytesTransferred / TotalBytes * 100.0, 0.0, 100.0)
            : 0.0;

    public string DirectionText =>
        Direction == TransferDirection.Upload ? "Yükleme" : "İndirme";

    public string SpeedText => $"{FormatBytes(BytesPerSecond)}/s";

    public string SizeProgressText =>
        TotalBytes > 0
            ? $"{FormatBytes(BytesTransferred)} / {FormatBytes(TotalBytes)}"
            : FormatBytes(BytesTransferred);

    public TransferItemViewModel(TransferProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        TransferId = progress.TransferId;
        UpdateFrom(progress);
    }

    public void UpdateFrom(TransferProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        Direction = progress.Direction;
        FileName = progress.FileName;
        BytesTransferred = progress.BytesTransferred;
        TotalBytes = progress.TotalBytes;
        BytesPerSecond = progress.BytesPerSecond;
        Priority = progress.Priority;
        Status = progress.Status;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    internal static string FormatBytes(double bytes)
    {
        if (bytes < 0 || double.IsNaN(bytes) || double.IsInfinity(bytes))
        {
            return "0 B";
        }

        string[] units = ["B", "KB", "MB", "GB", "TB"];
        int unitIndex = 0;
        double value = bytes;

        while (value >= 1024.0 && unitIndex < units.Length - 1)
        {
            value /= 1024.0;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{value.ToString("0", CultureInfo.InvariantCulture)} {units[unitIndex]}"
            : $"{value.ToString("0.##", CultureInfo.InvariantCulture)} {units[unitIndex]}";
    }
}
