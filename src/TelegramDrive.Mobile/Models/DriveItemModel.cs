using TelegramDrive.Core.Domain.Entities;
using TelegramDrive.Mobile.Services;

namespace TelegramDrive.Mobile.Models;

/// <summary>
/// Presentation model for a folder or file row in the mobile file explorer.
/// </summary>
public sealed class DriveItemModel
{
    public DriveNode Node { get; }

    public Guid NodeId => Node.Id;

    public string Name => Node.Name;

    public bool IsFolder => Node.IsFolder;

    public bool IsStreamable { get; }

    public bool IsMedia { get; }

    public string IconGlyph { get; }

    public string Subtitle { get; }

    public DriveItemModel(DriveNode node)
    {
        Node = node ?? throw new ArgumentNullException(nameof(node));
        IsStreamable = !node.IsFolder && MediaFileClassifier.IsStreamable(node.Name);
        IsMedia = !node.IsFolder && MediaFileClassifier.IsMedia(node.Name);

        IconGlyph = node.IsFolder
            ? "\U0001F4C1"
            : MediaFileClassifier.IsImage(node.Name)
                ? "\U0001F5BC"
                : MediaFileClassifier.IsVideo(node.Name)
                    ? "\U0001F3AC"
                    : MediaFileClassifier.IsAudio(node.Name)
                        ? "\U0001F3B5"
                        : "\U0001F4C4";

        DateTime modified = DateTimeOffset.FromUnixTimeMilliseconds(node.ModifiedAt).LocalDateTime;
        Subtitle = node.IsFolder
            ? $"Klasör • {modified:dd.MM.yyyy HH:mm}"
            : $"{MediaFileClassifier.FormatBytes(node.Size)} • {modified:dd.MM.yyyy HH:mm}";
    }
}
