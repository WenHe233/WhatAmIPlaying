namespace WhatAmIPlaying.Sync.Crypto;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WhatAmIPlaying.Sync.Providers;

/// <summary>
/// Serialized E2E encrypted configuration envelope (<c>waip-config.enc.json</c>).
/// </summary>
public sealed record EncryptedConfigEnvelope(
    int WaipEncryptedSchema,
    string Kdf,
    int Iterations,
    string Cipher,
    string SaltB64,
    string NonceB64,
    string TagB64,
    string CiphertextB64
);

/// <summary>
/// Pure .NET 10 client-side E2E configuration encryptor (<c>PBKDF2-SHA256</c> + <c>AES-256-GCM</c>).
/// Binds dynamic header metadata via GCM AAD ([P2-2]) and immediately zeroizes key and passphrase buffers.
/// </summary>
public static class E2eConfigEncryptor
{
    public const int CurrentSchemaVersion = 1;
    public const string ExpectedKdf = "PBKDF2-SHA256";
    public const string ExpectedCipher = "AES-256-GCM";

    public const int DefaultIterations = 600_000;
    public const int MinIterations = 100_000;
    public const int MaxIterations = 2_000_000;

    public const int SaltSizeBytes = 16;
    public const int NonceSizeBytes = 12;
    public const int TagSizeBytes = 16;
    public const int KeySizeBytes = 32;

    public const string StatusOk = "OK";
    public const string StatusWrongPassphrase = "WRONG_PASSPHRASE";
    public const string StatusRejectedFutureSchema = FutureSchemaVersionException.CanonicalStatusCode;
    public const string StatusInvalidEnvelope = "INVALID_ENVELOPE";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Constructs dynamic GCM AAD binding envelope schema version, KDF, iteration count, and cipher ([P2-2]).
    /// </summary>
    public static byte[] BuildHeaderAad(int schemaVersion, string kdf, int iterations, string cipher)
        => Encoding.UTF8.GetBytes($"waip-e2e-v{schemaVersion}|{kdf}|{iterations}|{cipher}");

    public static byte[] BuildHeaderAad(EncryptedConfigEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        return BuildHeaderAad(envelope.WaipEncryptedSchema, envelope.Kdf, envelope.Iterations, envelope.Cipher);
    }

    public static bool LooksLikeEncryptedEnvelope(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return false;

        return AppConfigJsonCodec.HasObjectProperty(json, "waipEncryptedSchema");
    }

    public static EncryptedConfigEnvelope Encrypt(
        string plaintextJson,
        string passphrase,
        int iterations = DefaultIterations)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        return Encrypt(plaintextJson, passphrase.AsSpan(), iterations);
    }

    public static EncryptedConfigEnvelope Encrypt(
        string plaintextJson,
        ReadOnlySpan<char> passphrase,
        int iterations = DefaultIterations)
    {
        ArgumentNullException.ThrowIfNull(plaintextJson);
        if (passphrase.IsEmpty)
            throw new ArgumentException("E2E encryption passphrase cannot be empty.", nameof(passphrase));
        if (iterations < MinIterations || iterations > MaxIterations)
            throw new ArgumentOutOfRangeException(nameof(iterations), iterations, $"PBKDF2 iterations must be in [{MinIterations}, {MaxIterations}].");

        byte[] salt = new byte[SaltSizeBytes];
        byte[] nonce = new byte[NonceSizeBytes];
        RandomNumberGenerator.Fill(salt);
        RandomNumberGenerator.Fill(nonce);

        byte[] passphraseBytes = new byte[Encoding.UTF8.GetByteCount(passphrase)];
        Encoding.UTF8.GetBytes(passphrase, passphraseBytes);

        byte[] plaintextBytes = Encoding.UTF8.GetBytes(plaintextJson);
        byte[] key = new byte[KeySizeBytes];
        byte[] ciphertext = new byte[plaintextBytes.Length];
        byte[] tag = new byte[TagSizeBytes];

        try
        {
            Rfc2898DeriveBytes.Pbkdf2(
                passphraseBytes,
                salt,
                key,
                iterations,
                HashAlgorithmName.SHA256);

            byte[] aad = BuildHeaderAad(CurrentSchemaVersion, ExpectedKdf, iterations, ExpectedCipher);
            using var aesGcm = new AesGcm(key, TagSizeBytes);
            aesGcm.Encrypt(nonce, plaintextBytes, ciphertext, tag, aad);

            return new EncryptedConfigEnvelope(
                WaipEncryptedSchema: CurrentSchemaVersion,
                Kdf: ExpectedKdf,
                Iterations: iterations,
                Cipher: ExpectedCipher,
                SaltB64: Convert.ToBase64String(salt),
                NonceB64: Convert.ToBase64String(nonce),
                TagB64: Convert.ToBase64String(tag),
                CiphertextB64: Convert.ToBase64String(ciphertext));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(passphraseBytes);
            CryptographicOperations.ZeroMemory(plaintextBytes);
        }
    }

    public static string EncryptToJson(
        string plaintextJson,
        string passphrase,
        int iterations = DefaultIterations)
    {
        EncryptedConfigEnvelope envelope = Encrypt(plaintextJson, passphrase, iterations);
        return JsonSerializer.Serialize(envelope, WaipSyncJsonContext.Default.EncryptedConfigEnvelope);
    }

    public static string EncryptToJson(
        string plaintextJson,
        ReadOnlySpan<char> passphrase,
        int iterations = DefaultIterations)
    {
        EncryptedConfigEnvelope envelope = Encrypt(plaintextJson, passphrase, iterations);
        return JsonSerializer.Serialize(envelope, WaipSyncJsonContext.Default.EncryptedConfigEnvelope);
    }

    public static string Decrypt(EncryptedConfigEnvelope envelope, string passphrase)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        return Decrypt(envelope, passphrase.AsSpan());
    }

    public static string Decrypt(EncryptedConfigEnvelope envelope, ReadOnlySpan<char> passphrase)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        if (envelope.WaipEncryptedSchema > CurrentSchemaVersion)
            throw new FutureSchemaVersionException(envelope.WaipEncryptedSchema, CurrentSchemaVersion, "waip-config.enc");

        if (!TryDecrypt(envelope, passphrase, out string? plaintextJson, out string statusCode))
        {
            if (statusCode == StatusWrongPassphrase)
                throw new AuthenticationTagMismatchException("Failed to authenticate encrypted configuration envelope.");

            throw new InvalidDataException($"Invalid encrypted configuration envelope ({statusCode}).");
        }

        return plaintextJson!;
    }

    public static bool TryDecrypt(
        EncryptedConfigEnvelope envelope,
        string? passphrase,
        out string? plaintextJson,
        out string statusCode)
        => TryDecrypt(envelope, passphrase is null ? ReadOnlySpan<char>.Empty : passphrase.AsSpan(), out plaintextJson, out statusCode);

    public static bool TryDecrypt(
        EncryptedConfigEnvelope envelope,
        ReadOnlySpan<char> passphrase,
        out string? plaintextJson,
        out string statusCode)
    {
        plaintextJson = null;

        if (envelope is null)
        {
            statusCode = StatusInvalidEnvelope;
            return false;
        }

        if (envelope.WaipEncryptedSchema > CurrentSchemaVersion)
        {
            statusCode = StatusRejectedFutureSchema;
            return false;
        }

        if (envelope.WaipEncryptedSchema != CurrentSchemaVersion
            || !string.Equals(envelope.Kdf, ExpectedKdf, StringComparison.Ordinal)
            || !string.Equals(envelope.Cipher, ExpectedCipher, StringComparison.Ordinal)
            || envelope.Iterations < MinIterations
            || envelope.Iterations > MaxIterations)
        {
            statusCode = StatusInvalidEnvelope;
            return false;
        }

        if (!TryDecodeFixedBase64(envelope.SaltB64, SaltSizeBytes, out byte[]? salt)
            || !TryDecodeFixedBase64(envelope.NonceB64, NonceSizeBytes, out byte[]? nonce)
            || !TryDecodeFixedBase64(envelope.TagB64, TagSizeBytes, out byte[]? tag)
            || !TryDecodeBase64(envelope.CiphertextB64, out byte[]? ciphertext))
        {
            statusCode = StatusInvalidEnvelope;
            return false;
        }

        if (passphrase.IsEmpty)
        {
            statusCode = StatusWrongPassphrase;
            return false;
        }

        byte[] passphraseBytes = new byte[Encoding.UTF8.GetByteCount(passphrase)];
        Encoding.UTF8.GetBytes(passphrase, passphraseBytes);

        byte[] key = new byte[KeySizeBytes];
        byte[] plaintextBytes = new byte[ciphertext!.Length];

        try
        {
            Rfc2898DeriveBytes.Pbkdf2(
                passphraseBytes,
                salt!,
                key,
                envelope.Iterations,
                HashAlgorithmName.SHA256);

            byte[] aad = BuildHeaderAad(envelope);
            using var aesGcm = new AesGcm(key, TagSizeBytes);
            aesGcm.Decrypt(nonce!, ciphertext, tag!, plaintextBytes, aad);

            plaintextJson = StrictUtf8.GetString(plaintextBytes);
            statusCode = StatusOk;
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            statusCode = StatusWrongPassphrase;
            return false;
        }
        catch (CryptographicException)
        {
            statusCode = StatusWrongPassphrase;
            return false;
        }
        catch (DecoderFallbackException)
        {
            statusCode = StatusInvalidEnvelope;
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(passphraseBytes);
            CryptographicOperations.ZeroMemory(plaintextBytes);
        }
    }

    public static bool TryDecryptFromJson(
        string envelopeJson,
        string? passphrase,
        out string? plaintextJson,
        out string statusCode)
        => TryDecryptFromJson(envelopeJson, passphrase is null ? ReadOnlySpan<char>.Empty : passphrase.AsSpan(), out plaintextJson, out statusCode);

    public static bool TryDecryptFromJson(
        string envelopeJson,
        ReadOnlySpan<char> passphrase,
        out string? plaintextJson,
        out string statusCode)
    {
        plaintextJson = null;

        if (string.IsNullOrWhiteSpace(envelopeJson))
        {
            statusCode = StatusInvalidEnvelope;
            return false;
        }

        try
        {
            int? peekedSchema = AppConfigJsonCodec.PeekIntProperty(envelopeJson, "waipEncryptedSchema");
            if (peekedSchema is int schema && schema > CurrentSchemaVersion)
            {
                statusCode = StatusRejectedFutureSchema;
                return false;
            }

            EncryptedConfigEnvelope? envelope = JsonSerializer.Deserialize(
                envelopeJson,
                WaipSyncJsonContext.Default.EncryptedConfigEnvelope);

            if (envelope is null)
            {
                statusCode = StatusInvalidEnvelope;
                return false;
            }

            return TryDecrypt(envelope, passphrase, out plaintextJson, out statusCode);
        }
        catch (JsonException)
        {
            statusCode = StatusInvalidEnvelope;
            return false;
        }
    }

    private static bool TryDecodeFixedBase64(string? b64, int expectedLength, out byte[]? bytes)
    {
        bytes = null;
        if (string.IsNullOrWhiteSpace(b64))
            return false;

        try
        {
            byte[] decoded = Convert.FromBase64String(b64);
            if (decoded.Length != expectedLength)
                return false;

            bytes = decoded;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool TryDecodeBase64(string? b64, out byte[]? bytes)
    {
        bytes = null;
        if (b64 is null)
            return false;

        try
        {
            bytes = Convert.FromBase64String(b64);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
