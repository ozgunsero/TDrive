namespace TelegramDrive.Core.Abstractions;

/// <summary>
/// Provides Zero-Knowledge key derivation, DEK wrapping, AES-256-GCM encryption, and SHA-256 hashing.
/// </summary>
public interface ICryptoService
{
    byte[] GenerateSalt(int length = 16);

    byte[] DeriveMasterKey(string passphrase, byte[] salt);

    byte[] CreateKeyVerifier(byte[] masterKey);

    bool VerifyMasterKey(byte[] masterKey, byte[] verifier);

    byte[] GenerateFileDek();

    byte[] GenerateNonce();

    byte[] WrapDek(byte[] dek, byte[] masterKey);

    byte[] UnwrapDek(byte[] wrappedDek, byte[] masterKey);

    byte[] EncryptPayload(ReadOnlySpan<byte> plaintext, byte[] key, ReadOnlySpan<byte> associatedData = default);

    byte[] DecryptPayload(ReadOnlySpan<byte> envelope, byte[] key, ReadOnlySpan<byte> associatedData = default);

    byte[] EncryptChunk(ReadOnlySpan<byte> plaintext, byte[] dek, byte[] nonce, int chunkIndex);

    byte[] DecryptChunk(ReadOnlySpan<byte> encryptedChunk, byte[] dek, byte[] nonce, int chunkIndex);

    Task<string> ComputeSha256HexAsync(Stream stream, CancellationToken ct = default);
}
