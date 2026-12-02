using System.Security.Cryptography;
using System.Text;
using TelegramDrive.Core.Configuration;
using TelegramDrive.Core.Crypto;
using Xunit;

namespace TelegramDrive.Core.Tests.Crypto;

public sealed class CryptoServiceTests
{
    private static AesGcmCryptoService CreateService() =>
        new(new TelegramDriveOptions
        {
            Argon2 = new Argon2Options { MemorySizeKb = 1024, Iterations = 1, DegreeOfParallelism = 1 }
        });

    [Fact]
    public void DeriveMasterKey_IsDeterministicForSameSalt_AndDistinctForDifferentSalts()
    {
        AesGcmCryptoService crypto = CreateService();
        byte[] salt1 = crypto.GenerateSalt();
        byte[] salt2 = crypto.GenerateSalt();

        byte[] key1a = crypto.DeriveMasterKey("SuperSecretPass!", salt1);
        byte[] key1b = crypto.DeriveMasterKey("SuperSecretPass!", salt1);
        byte[] key2 = crypto.DeriveMasterKey("SuperSecretPass!", salt2);

        Assert.Equal(32, key1a.Length);
        Assert.Equal(key1a, key1b);
        Assert.NotEqual(key1a, key2);
    }

    [Fact]
    public void VerifyMasterKey_SucceedsForValidKey_AndFailsForWrongPassphrase()
    {
        AesGcmCryptoService crypto = CreateService();
        byte[] salt = crypto.GenerateSalt();
        byte[] rightKey = crypto.DeriveMasterKey("RightPassphrase", salt);
        byte[] wrongKey = crypto.DeriveMasterKey("WrongPassphrase", salt);

        byte[] verifier = crypto.CreateKeyVerifier(rightKey);

        Assert.True(crypto.VerifyMasterKey(rightKey, verifier));
        Assert.False(crypto.VerifyMasterKey(wrongKey, verifier));
    }

    [Fact]
    public void WrapAndUnwrapDek_RoundTrips_AndRejectsWrongMasterKey()
    {
        AesGcmCryptoService crypto = CreateService();
        byte[] master = crypto.GenerateFileDek();
        byte[] wrongMaster = crypto.GenerateFileDek();
        byte[] dek = crypto.GenerateFileDek();

        byte[] wrapped = crypto.WrapDek(dek, master);
        byte[] unwrapped = crypto.UnwrapDek(wrapped, master);

        Assert.Equal(dek, unwrapped);
        Assert.ThrowsAny<CryptographicException>(() => crypto.UnwrapDek(wrapped, wrongMaster));
    }

    [Fact]
    public void EncryptAndDecryptChunk_RoundTrips_AndDetectsTampering()
    {
        AesGcmCryptoService crypto = CreateService();
        byte[] dek = crypto.GenerateFileDek();
        byte[] nonce = crypto.GenerateNonce();
        byte[] plaintext = Encoding.UTF8.GetBytes("Hello Zero-Knowledge TelegramDrive chunk!");

        byte[] encrypted = crypto.EncryptChunk(plaintext, dek, nonce, chunkIndex: 3);
        byte[] decrypted = crypto.DecryptChunk(encrypted, dek, nonce, chunkIndex: 3);
        Assert.Equal(plaintext, decrypted);

        // Wrong chunkIndex (AAD mismatch) must throw.
        Assert.ThrowsAny<CryptographicException>(() => crypto.DecryptChunk(encrypted, dek, nonce, chunkIndex: 4));

        // Tampered ciphertext must throw.
        byte[] tampered = [.. encrypted];
        tampered[^1] ^= 0xFF;
        Assert.ThrowsAny<CryptographicException>(() => crypto.DecryptChunk(tampered, dek, nonce, chunkIndex: 3));
    }
}
