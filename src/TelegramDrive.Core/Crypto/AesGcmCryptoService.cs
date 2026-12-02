using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;
using TelegramDrive.Core.Abstractions;
using TelegramDrive.Core.Configuration;

namespace TelegramDrive.Core.Crypto;

/// <summary>
/// Zero-Knowledge cryptographic service backed by Argon2id and AES-256-GCM.
/// </summary>
public sealed class AesGcmCryptoService : ICryptoService
{
    private const byte EnvelopeVersion = 1;
    private const int KeySizeBytes = 32;
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;

    private static readonly byte[] KeyCheckPlaintext = "TELEGRAMDRIVE-KEY-CHECK-V1"u8.ToArray();
    private static readonly byte[] KeyCheckAad = "KEY-VERIFY-V1"u8.ToArray();
    private static readonly byte[] DekWrapAad = "DEK-WRAP-V1"u8.ToArray();

    private readonly TelegramDriveOptions _options;

    public AesGcmCryptoService(TelegramDriveOptions options)
    {
        _options = options;
    }

    public byte[] GenerateSalt(int length = 16)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 16);
        return RandomNumberGenerator.GetBytes(length);
    }

    public byte[] DeriveMasterKey(string passphrase, byte[] salt)
    {
        ArgumentException.ThrowIfNullOrEmpty(passphrase);
        ArgumentNullException.ThrowIfNull(salt);
        if (salt.Length < 16)
        {
            throw new ArgumentException("Salt must be at least 16 bytes.", nameof(salt));
        }

        byte[] passphraseBytes = Encoding.UTF8.GetBytes(passphrase);
        try
        {
            using var argon2 = new Argon2id(passphraseBytes)
            {
                Salt = salt,
                MemorySize = _options.Argon2.MemorySizeKb,
                Iterations = _options.Argon2.Iterations,
                DegreeOfParallelism = _options.Argon2.DegreeOfParallelism
            };
            return argon2.GetBytes(KeySizeBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passphraseBytes);
        }
    }

    public byte[] CreateKeyVerifier(byte[] masterKey) =>
        EncryptPayload(KeyCheckPlaintext, masterKey, KeyCheckAad);

    public bool VerifyMasterKey(byte[] masterKey, byte[] verifier)
    {
        try
        {
            byte[] decrypted = DecryptPayload(verifier, masterKey, KeyCheckAad);
            bool match = CryptographicOperations.FixedTimeEquals(decrypted, KeyCheckPlaintext);
            CryptographicOperations.ZeroMemory(decrypted);
            return match;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public byte[] GenerateFileDek() => RandomNumberGenerator.GetBytes(KeySizeBytes);

    public byte[] GenerateNonce() => RandomNumberGenerator.GetBytes(NonceSizeBytes);

    public byte[] WrapDek(byte[] dek, byte[] masterKey)
    {
        ValidateKey(dek, nameof(dek));
        ValidateKey(masterKey, nameof(masterKey));
        return EncryptPayload(dek, masterKey, DekWrapAad);
    }

    public byte[] UnwrapDek(byte[] wrappedDek, byte[] masterKey)
    {
        ValidateKey(masterKey, nameof(masterKey));
        return DecryptPayload(wrappedDek, masterKey, DekWrapAad);
    }

    public byte[] EncryptPayload(ReadOnlySpan<byte> plaintext, byte[] key, ReadOnlySpan<byte> associatedData = default)
    {
        ValidateKey(key, nameof(key));

        // Layout: [version:1][nonce:12][tag:16][ciphertext:N]
        byte[] output = new byte[1 + NonceSizeBytes + TagSizeBytes + plaintext.Length];
        output[0] = EnvelopeVersion;

        Span<byte> nonceSpan = output.AsSpan(1, NonceSizeBytes);
        RandomNumberGenerator.Fill(nonceSpan);

        Span<byte> tagSpan = output.AsSpan(1 + NonceSizeBytes, TagSizeBytes);
        Span<byte> cipherSpan = output.AsSpan(1 + NonceSizeBytes + TagSizeBytes);

        using var aes = new AesGcm(key, TagSizeBytes);
        aes.Encrypt(nonceSpan, plaintext, cipherSpan, tagSpan, associatedData);
        return output;
    }

    public byte[] DecryptPayload(ReadOnlySpan<byte> envelope, byte[] key, ReadOnlySpan<byte> associatedData = default)
    {
        ValidateKey(key, nameof(key));

        int headerLength = 1 + NonceSizeBytes + TagSizeBytes;
        if (envelope.Length < headerLength)
        {
            throw new CryptographicException("Encrypted envelope is too short.");
        }

        if (envelope[0] != EnvelopeVersion)
        {
            throw new CryptographicException($"Unsupported envelope version: {envelope[0]}.");
        }

        ReadOnlySpan<byte> nonceSpan = envelope.Slice(1, NonceSizeBytes);
        ReadOnlySpan<byte> tagSpan = envelope.Slice(1 + NonceSizeBytes, TagSizeBytes);
        ReadOnlySpan<byte> cipherSpan = envelope.Slice(headerLength);

        byte[] plaintext = new byte[cipherSpan.Length];
        using var aes = new AesGcm(key, TagSizeBytes);
        aes.Decrypt(nonceSpan, cipherSpan, tagSpan, plaintext, associatedData);
        return plaintext;
    }

    public byte[] EncryptChunk(ReadOnlySpan<byte> plaintext, byte[] dek, byte[] nonce, int chunkIndex)
    {
        ValidateKey(dek, nameof(dek));
        ValidateNonce(nonce);

        // Layout: [tag:16][ciphertext:N]
        byte[] output = new byte[TagSizeBytes + plaintext.Length];
        Span<byte> tagSpan = output.AsSpan(0, TagSizeBytes);
        Span<byte> cipherSpan = output.AsSpan(TagSizeBytes);

        Span<byte> aad = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(aad, chunkIndex);

        using var aes = new AesGcm(dek, TagSizeBytes);
        aes.Encrypt(nonce, plaintext, cipherSpan, tagSpan, aad);
        return output;
    }

    public byte[] DecryptChunk(ReadOnlySpan<byte> encryptedChunk, byte[] dek, byte[] nonce, int chunkIndex)
    {
        ValidateKey(dek, nameof(dek));
        ValidateNonce(nonce);

        if (encryptedChunk.Length < TagSizeBytes)
        {
            throw new CryptographicException("Encrypted chunk is missing authentication tag.");
        }

        ReadOnlySpan<byte> tagSpan = encryptedChunk.Slice(0, TagSizeBytes);
        ReadOnlySpan<byte> cipherSpan = encryptedChunk.Slice(TagSizeBytes);

        Span<byte> aad = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(aad, chunkIndex);

        byte[] plaintext = new byte[cipherSpan.Length];
        using var aes = new AesGcm(dek, TagSizeBytes);
        aes.Decrypt(nonce, cipherSpan, tagSpan, plaintext, aad);
        return plaintext;
    }

    public async Task<string> ComputeSha256HexAsync(Stream stream, CancellationToken ct = default)
    {
        byte[] hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static void ValidateKey(byte[] key, string paramName)
    {
        ArgumentNullException.ThrowIfNull(key, paramName);
        if (key.Length != KeySizeBytes)
        {
            throw new ArgumentException($"Key must be {KeySizeBytes} bytes (256-bit).", paramName);
        }
    }

    private static void ValidateNonce(byte[] nonce)
    {
        ArgumentNullException.ThrowIfNull(nonce);
        if (nonce.Length != NonceSizeBytes)
        {
            throw new ArgumentException($"Nonce must be {NonceSizeBytes} bytes.", nameof(nonce));
        }
    }
}
