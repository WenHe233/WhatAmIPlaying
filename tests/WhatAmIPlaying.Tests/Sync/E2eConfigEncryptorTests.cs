namespace WhatAmIPlaying.Tests.Sync;

using System.Security.Cryptography;
using System.Text;
using WhatAmIPlaying.Sync;
using WhatAmIPlaying.Sync.Crypto;
using Xunit;

public sealed class E2eConfigEncryptorTests
{
    private const string SamplePlaintext = """{"schemaVersion":1,"broadcastLanguage":"zh-CN","customRules":[{"ruleId":"r1","displayTemplate":"星穹铁道"}]}""";
    private const string Passphrase = "CorrectHorseBatteryStaple!2026";

    [Fact]
    public void EncryptAndDecrypt_Default600kIterations_RoundtripsExactUtf8Plaintext()
    {
        EncryptedConfigEnvelope envelope = E2eConfigEncryptor.Encrypt(SamplePlaintext, Passphrase);

        Assert.Equal(E2eConfigEncryptor.CurrentSchemaVersion, envelope.WaipEncryptedSchema);
        Assert.Equal(E2eConfigEncryptor.ExpectedKdf, envelope.Kdf);
        Assert.Equal(E2eConfigEncryptor.DefaultIterations, envelope.Iterations);
        Assert.Equal(E2eConfigEncryptor.ExpectedCipher, envelope.Cipher);
        Assert.Equal(E2eConfigEncryptor.SaltSizeBytes, Convert.FromBase64String(envelope.SaltB64).Length);
        Assert.Equal(E2eConfigEncryptor.NonceSizeBytes, Convert.FromBase64String(envelope.NonceB64).Length);
        Assert.Equal(E2eConfigEncryptor.TagSizeBytes, Convert.FromBase64String(envelope.TagB64).Length);

        string decrypted = E2eConfigEncryptor.Decrypt(envelope, Passphrase);
        Assert.Equal(SamplePlaintext, decrypted);

        string envelopeJson = E2eConfigEncryptor.EncryptToJson(SamplePlaintext, Passphrase, iterations: 100_000);
        Assert.True(E2eConfigEncryptor.LooksLikeEncryptedEnvelope(envelopeJson));
        Assert.DoesNotContain("星穹铁道", envelopeJson, StringComparison.Ordinal);

        bool ok = E2eConfigEncryptor.TryDecryptFromJson(envelopeJson, Passphrase, out string? roundtripped, out string status);
        Assert.True(ok);
        Assert.Equal(E2eConfigEncryptor.StatusOk, status);
        Assert.Equal(SamplePlaintext, roundtripped);
    }

    [Fact]
    public void Decrypt_WrongOrEmptyPassphrase_FailsCleanlyWithWrongPassphraseStatus()
    {
        EncryptedConfigEnvelope envelope = E2eConfigEncryptor.Encrypt(SamplePlaintext, Passphrase, iterations: 100_000);

        bool okWrong = E2eConfigEncryptor.TryDecrypt(envelope, "WrongPassphrase!2026", out string? plainWrong, out string statusWrong);
        Assert.False(okWrong);
        Assert.Null(plainWrong);
        Assert.Equal(E2eConfigEncryptor.StatusWrongPassphrase, statusWrong);

        Assert.Throws<AuthenticationTagMismatchException>(() => E2eConfigEncryptor.Decrypt(envelope, "WrongPassphrase!2026"));

        bool okEmpty = E2eConfigEncryptor.TryDecrypt(envelope, string.Empty, out string? plainEmpty, out string statusEmpty);
        Assert.False(okEmpty);
        Assert.Null(plainEmpty);
        Assert.Equal(E2eConfigEncryptor.StatusWrongPassphrase, statusEmpty);

        bool okNull = E2eConfigEncryptor.TryDecrypt(envelope, (string?)null, out string? plainNull, out string statusNull);
        Assert.False(okNull);
        Assert.Null(plainNull);
        Assert.Equal(E2eConfigEncryptor.StatusWrongPassphrase, statusNull);
    }

    [Fact]
    public void Decrypt_TamperedCiphertextTagNonceOrAadHeader_IsRejected()
    {
        EncryptedConfigEnvelope envelope = E2eConfigEncryptor.Encrypt(SamplePlaintext, Passphrase, iterations: 120_000);

        // 1. Tampered ciphertext bit
        byte[] badCipher = Convert.FromBase64String(envelope.CiphertextB64);
        badCipher[0] ^= 0x01;
        Assert.False(E2eConfigEncryptor.TryDecrypt(
            envelope with { CiphertextB64 = Convert.ToBase64String(badCipher) },
            Passphrase,
            out _,
            out string cipherStatus));
        Assert.Equal(E2eConfigEncryptor.StatusWrongPassphrase, cipherStatus);

        // 2. Tampered GCM authentication tag bit
        byte[] badTag = Convert.FromBase64String(envelope.TagB64);
        badTag[^1] ^= 0x80;
        Assert.False(E2eConfigEncryptor.TryDecrypt(
            envelope with { TagB64 = Convert.ToBase64String(badTag) },
            Passphrase,
            out _,
            out string tagStatus));
        Assert.Equal(E2eConfigEncryptor.StatusWrongPassphrase, tagStatus);

        // 3. Tampered nonce bit
        byte[] badNonce = Convert.FromBase64String(envelope.NonceB64);
        badNonce[0] ^= 0xFF;
        Assert.False(E2eConfigEncryptor.TryDecrypt(
            envelope with { NonceB64 = Convert.ToBase64String(badNonce) },
            Passphrase,
            out _,
            out string nonceStatus));
        Assert.Equal(E2eConfigEncryptor.StatusWrongPassphrase, nonceStatus);

        // 4. Tampered header AAD (changed valid iterations count from 120_000 to 120_001)
        Assert.False(E2eConfigEncryptor.TryDecrypt(
            envelope with { Iterations = 120_001 },
            Passphrase,
            out _,
            out string iterStatus));
        Assert.Equal(E2eConfigEncryptor.StatusWrongPassphrase, iterStatus);

        // 5. Tampered KDF / Cipher header metadata
        Assert.False(E2eConfigEncryptor.TryDecrypt(
            envelope with { Kdf = "PBKDF2-SHA512" },
            Passphrase,
            out _,
            out string kdfStatus));
        Assert.Equal(E2eConfigEncryptor.StatusInvalidEnvelope, kdfStatus);

        Assert.False(E2eConfigEncryptor.TryDecrypt(
            envelope with { Cipher = "AES-128-GCM" },
            Passphrase,
            out _,
            out string cipherAlgStatus));
        Assert.Equal(E2eConfigEncryptor.StatusInvalidEnvelope, cipherAlgStatus);
    }

    [Fact]
    public void DynamicHeaderAad_P2_2_RoundtripsNon600kIterationsAndRejectsMismatchedAad()
    {
        const int customIterations = 120_000;

        byte[] expectedAad = Encoding.UTF8.GetBytes("waip-e2e-v1|PBKDF2-SHA256|120000|AES-256-GCM");
        Assert.Equal(expectedAad, E2eConfigEncryptor.BuildHeaderAad(1, "PBKDF2-SHA256", customIterations, "AES-256-GCM"));

        // Valid 120_000-iteration envelope roundtrips via dynamic AAD.
        EncryptedConfigEnvelope validEnvelope = E2eConfigEncryptor.Encrypt(SamplePlaintext, Passphrase, customIterations);
        Assert.Equal(customIterations, validEnvelope.Iterations);
        Assert.Equal(expectedAad, E2eConfigEncryptor.BuildHeaderAad(validEnvelope));
        Assert.Equal(SamplePlaintext, E2eConfigEncryptor.Decrypt(validEnvelope, Passphrase));

        // Prove AAD actually binds header fields (not just PBKDF2 key divergence):
        // encrypt with the exact same 120_000-iteration derived key & nonce, but bind a mismatched 600_000 AAD!
        byte[] salt = RandomNumberGenerator.GetBytes(E2eConfigEncryptor.SaltSizeBytes);
        byte[] nonce = RandomNumberGenerator.GetBytes(E2eConfigEncryptor.NonceSizeBytes);
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(Passphrase),
            salt,
            customIterations,
            HashAlgorithmName.SHA256,
            E2eConfigEncryptor.KeySizeBytes);
        byte[] plaintextBytes = Encoding.UTF8.GetBytes(SamplePlaintext);
        byte[] ciphertext = new byte[plaintextBytes.Length];
        byte[] tag = new byte[E2eConfigEncryptor.TagSizeBytes];

        byte[] mismatchedAad = E2eConfigEncryptor.BuildHeaderAad(1, "PBKDF2-SHA256", 600_000, "AES-256-GCM");
        using (var aes = new AesGcm(key, E2eConfigEncryptor.TagSizeBytes))
        {
            aes.Encrypt(nonce, plaintextBytes, ciphertext, tag, mismatchedAad);
        }

        var forgedHeaderEnvelope = new EncryptedConfigEnvelope(
            WaipEncryptedSchema: 1,
            Kdf: E2eConfigEncryptor.ExpectedKdf,
            Iterations: customIterations,
            Cipher: E2eConfigEncryptor.ExpectedCipher,
            SaltB64: Convert.ToBase64String(salt),
            NonceB64: Convert.ToBase64String(nonce),
            TagB64: Convert.ToBase64String(tag),
            CiphertextB64: Convert.ToBase64String(ciphertext));

        bool ok = E2eConfigEncryptor.TryDecrypt(forgedHeaderEnvelope, Passphrase, out _, out string status);
        Assert.False(ok);
        Assert.Equal(E2eConfigEncryptor.StatusWrongPassphrase, status);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(10_000)]
    [InlineData(99_999)]
    [InlineData(2_000_001)]
    [InlineData(int.MaxValue)]
    public void IterationsBounds_RejectsBelow100kAndAbove2M_OnEncryptAndDecrypt(int invalidIterations)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => E2eConfigEncryptor.Encrypt(SamplePlaintext, Passphrase, invalidIterations));

        var badEnvelope = new EncryptedConfigEnvelope(
            WaipEncryptedSchema: 1,
            Kdf: E2eConfigEncryptor.ExpectedKdf,
            Iterations: invalidIterations,
            Cipher: E2eConfigEncryptor.ExpectedCipher,
            SaltB64: Convert.ToBase64String(new byte[16]),
            NonceB64: Convert.ToBase64String(new byte[12]),
            TagB64: Convert.ToBase64String(new byte[16]),
            CiphertextB64: Convert.ToBase64String(new byte[16]));

        bool ok = E2eConfigEncryptor.TryDecrypt(badEnvelope, Passphrase, out string? plaintext, out string status);
        Assert.False(ok);
        Assert.Null(plaintext);
        Assert.Equal(E2eConfigEncryptor.StatusInvalidEnvelope, status);
    }

    [Fact]
    public void FutureEnvelopeSchema_ReturnsRejectedFutureSchemaAndThrowsOnDecrypt()
    {
        const string futureEnvelopeJson = """{"waipEncryptedSchema":2,"kdf":"Argon2id","iterations":600000,"cipher":"XChaCha20-Poly1305"}""";

        Assert.True(E2eConfigEncryptor.LooksLikeEncryptedEnvelope(futureEnvelopeJson));
        Assert.False(E2eConfigEncryptor.LooksLikeEncryptedEnvelope(SamplePlaintext));
        Assert.False(E2eConfigEncryptor.LooksLikeEncryptedEnvelope("{broken"));

        bool ok = E2eConfigEncryptor.TryDecryptFromJson(futureEnvelopeJson, Passphrase, out string? plaintext, out string status);
        Assert.False(ok);
        Assert.Null(plaintext);
        Assert.Equal("REJECTED_FUTURE_SCHEMA", status);

        var futureEnvelope = new EncryptedConfigEnvelope(
            WaipEncryptedSchema: 2,
            Kdf: E2eConfigEncryptor.ExpectedKdf,
            Iterations: 600_000,
            Cipher: E2eConfigEncryptor.ExpectedCipher,
            SaltB64: Convert.ToBase64String(new byte[16]),
            NonceB64: Convert.ToBase64String(new byte[12]),
            TagB64: Convert.ToBase64String(new byte[16]),
            CiphertextB64: Convert.ToBase64String(new byte[16]));

        FutureSchemaVersionException ex = Assert.Throws<FutureSchemaVersionException>(
            () => E2eConfigEncryptor.Decrypt(futureEnvelope, Passphrase));
        Assert.Equal("REJECTED_FUTURE_SCHEMA", ex.StatusCode);
    }

    [Fact]
    public void Encrypt_GeneratesFreshRandomSaltAndNonceOnEveryInvocation()
    {
        const int runs = 4;
        var salts = new HashSet<string>(StringComparer.Ordinal);
        var nonces = new HashSet<string>(StringComparer.Ordinal);
        var ciphertexts = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < runs; i++)
        {
            EncryptedConfigEnvelope env = E2eConfigEncryptor.Encrypt(SamplePlaintext, Passphrase, iterations: 100_000);
            salts.Add(env.SaltB64);
            nonces.Add(env.NonceB64);
            ciphertexts.Add(env.CiphertextB64);
            Assert.Equal(SamplePlaintext, E2eConfigEncryptor.Decrypt(env, Passphrase));
        }

        Assert.Equal(runs, salts.Count);
        Assert.Equal(runs, nonces.Count);
        Assert.Equal(runs, ciphertexts.Count);
    }
}
