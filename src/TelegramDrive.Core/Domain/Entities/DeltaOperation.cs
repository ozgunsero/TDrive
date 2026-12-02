using TelegramDrive.Core.Domain.Enums;

namespace TelegramDrive.Core.Domain.Entities;

/// <summary>
/// Reference to a chunk carried inside an encrypted delta message.
/// </summary>
public sealed class DeltaChunkRef
{
    public int ChunkIndex { get; set; }

    public long TelegramMsgId { get; set; }

    public int ChunkSize { get; set; }

    public byte[] Nonce { get; set; } = [];
}

/// <summary>
/// Serializable delta log operation published to #TelegramDrive-Index.
/// </summary>
public sealed class DeltaOperation
{
    public int SchemaVersion { get; set; } = 1;

    public DeltaOperationType Type { get; set; }

    public string DeviceId { get; set; } = string.Empty;

    public string DeviceName { get; set; } = string.Empty;

    public long Timestamp { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public Guid NodeId { get; set; }

    public Guid? ParentId { get; set; }

    public string? Name { get; set; }

    public bool IsFolder { get; set; }

    public long Size { get; set; }

    public string? ContentHash { get; set; }

    public long? ThumbMsgId { get; set; }

    public byte[]? EncryptionKey { get; set; }

    public long BaseMsgId { get; set; }

    public List<DeltaChunkRef>? Chunks { get; set; }
}
