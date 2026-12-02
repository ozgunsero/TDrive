namespace TelegramDrive.Core.Domain.Entities;

/// <summary>
/// Represents a single encrypted chunk of a file stored in #TelegramDrive-Vault.
/// </summary>
public sealed class FileChunk
{
    public Guid NodeId { get; init; }

    public int ChunkIndex { get; init; }

    public long TelegramMsgId { get; init; }

    public int ChunkSize { get; init; }

    public required byte[] Nonce { get; init; }
}
