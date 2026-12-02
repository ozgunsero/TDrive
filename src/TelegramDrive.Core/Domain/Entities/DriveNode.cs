namespace TelegramDrive.Core.Domain.Entities;

/// <summary>
/// Represents a file or folder node stored in the local SQLite index.
/// </summary>
public sealed class DriveNode
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid? ParentId { get; set; }

    public required string Name { get; set; }

    public bool IsFolder { get; init; }

    public long Size { get; set; }

    public string? ContentHash { get; set; }

    public long? ThumbMsgId { get; set; }

    public byte[]? EncryptionKey { get; set; }

    public long ModifiedAt { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public bool IsDeleted { get; set; }

    public long LastMsgId { get; set; }

    public string? LastDeviceName { get; set; }
}
