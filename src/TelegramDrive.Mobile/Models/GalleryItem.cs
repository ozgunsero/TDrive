using CommunityToolkit.Mvvm.ComponentModel;
using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Mobile.Services;

namespace TelegramDrive.Mobile.Models;

/// <summary>
/// Presentation model for a photo or video tile in the mobile gallery grid.
/// </summary>
public sealed partial class GalleryItem : ObservableObject
{
    public DriveNode Node { get; }

    public Guid NodeId => Node.Id;

    public string Name => Node.Name;

    public bool IsVideo { get; }

    public string ExtensionBadge { get; }

    public string DisplaySize { get; }

    public DateTime ModifiedLocal { get; }

    [ObservableProperty]
    private string? _thumbnailPath;

    [ObservableProperty]
    private bool _isLoadingThumbnail;

    public bool HasThumbnail => !string.IsNullOrEmpty(ThumbnailPath);

    public GalleryItem(DriveNode node)
    {
        Node = node ?? throw new ArgumentNullException(nameof(node));
        IsVideo = MediaFileClassifier.IsVideo(node.Name);
        ExtensionBadge = Path.GetExtension(node.Name).TrimStart('.').ToUpperInvariant();
        DisplaySize = MediaFileClassifier.FormatBytes(node.Size);
        ModifiedLocal = DateTimeOffset.FromUnixTimeMilliseconds(node.ModifiedAt).LocalDateTime;
    }

    partial void OnThumbnailPathChanged(string? value)
    {
        OnPropertyChanged(nameof(HasThumbnail));
    }
}
