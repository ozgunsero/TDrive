namespace TelegramDrive.Core.Domain.ValueObjects;

/// <summary>
/// Zero-knowledge vault initialization metadata allowing new devices to verify the master passphrase.
/// </summary>
public sealed class VaultInitMetadata
{
    public int Version { get; set; } = 1;

    public byte[] Salt { get; set; } = [];

    public byte[] KeyVerifier { get; set; } = [];
}
