using System.Security.Cryptography;
using System.Text.Json;
using Android.Content;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.Core.Serialization;

namespace WhatAmIPlaying.Android.Storage;

/// <summary>
/// Hardware-backed AndroidKeyStore AES-256-GCM unified vault storing SteamCredentials &amp; SyncSecrets
/// inside Context.NoBackupFilesDir/waip_vault.enc ([P0-5]).
/// Strictly uses Javax.Crypto.Cipher("AES/GCM/NoPadding") so key material never leaves TEE/KeyMint/StrongBox.
/// </summary>
public sealed class AndroidSecureCredentialStore : ISecureCredentialStore, IDisposable
{
    private const string KeyStoreProvider = "AndroidKeyStore";
    private const string MasterKeyAlias = "waip_vault_master_v1";
    private const string CipherTransformation = "AES/GCM/NoPadding";
    private const string VaultFileName = "waip_vault.enc";
    private const byte VaultFormatVersion = 0x01;
    private const int GcmIvLengthBytes = 12;
    private const int GcmTagLengthBits = 128;
    private const int GcmTagLengthBytes = 16;

    private static readonly byte[] VaultAad = "waip:vault:v1"u8.ToArray();

    private readonly string _vaultDirectory;
    private readonly string _vaultPath;
    private readonly DiagnosticRingBuffer? _diagnostics;
    private readonly SemaphoreSlim _vaultLock = new(1, 1);

    public AndroidSecureCredentialStore(Context context, DiagnosticRingBuffer? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        _vaultDirectory = context.NoBackupFilesDir?.AbsolutePath
            ?? context.FilesDir?.AbsolutePath
            ?? throw new InvalidOperationException("Unable to resolve Android NoBackupFilesDir.");
        _vaultPath = Path.Combine(_vaultDirectory, VaultFileName);
        _diagnostics = diagnostics;
    }

    public async Task<CredentialReadResult<SteamCredentials>> ReadSteamCredentialsAsync(CancellationToken ct)
    {
        await _vaultLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (status, doc) = await ReadVaultLockedAsync(ct).ConfigureAwait(false);
            if (status == CredentialReadStatus.Corrupted)
                return new CredentialReadResult<SteamCredentials>(CredentialReadStatus.Corrupted, null, "KEYSTORE_CORRUPTED");

            if (status == CredentialReadStatus.NotFound || doc.Steam is null)
                return new CredentialReadResult<SteamCredentials>(CredentialReadStatus.NotFound, null);

            return new CredentialReadResult<SteamCredentials>(CredentialReadStatus.Found, doc.Steam);
        }
        finally
        {
            _vaultLock.Release();
        }
    }

    public async Task WriteSteamCredentialsAsync(SteamCredentials credentials, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(credentials);

        await _vaultLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (status, doc) = await ReadVaultLockedAsync(ct).ConfigureAwait(false);
            SecureVaultDocument current = status == CredentialReadStatus.Found ? doc : SecureVaultDocument.Empty;
            SecureVaultDocument updated = current with
            {
                VaultSchemaVersion = SecureVaultDocument.CurrentVaultSchemaVersion,
                Steam = credentials
            };

            await WriteVaultLockedAsync(updated, ct).ConfigureAwait(false);
        }
        finally
        {
            _vaultLock.Release();
        }
    }

    public async Task DeleteSteamCredentialsAsync(CancellationToken ct)
    {
        await _vaultLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (status, doc) = await ReadVaultLockedAsync(ct).ConfigureAwait(false);
            if (status != CredentialReadStatus.Found || doc.Steam is null)
                return;

            SecureVaultDocument updated = doc with { Steam = null };
            if (updated.Steam is null && updated.SyncSecrets.Count == 0)
            {
                TryDeleteFile(_vaultPath);
                return;
            }

            await WriteVaultLockedAsync(updated, ct).ConfigureAwait(false);
        }
        finally
        {
            _vaultLock.Release();
        }
    }

    public async Task<CredentialReadResult<SyncSecret>> ReadSyncSecretAsync(SyncSecretKind kind, CancellationToken ct)
    {
        await _vaultLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (status, doc) = await ReadVaultLockedAsync(ct).ConfigureAwait(false);
            if (status == CredentialReadStatus.Corrupted)
                return new CredentialReadResult<SyncSecret>(CredentialReadStatus.Corrupted, null, "KEYSTORE_CORRUPTED");

            if (status == CredentialReadStatus.NotFound)
                return new CredentialReadResult<SyncSecret>(CredentialReadStatus.NotFound, null);

            for (int i = 0; i < doc.SyncSecrets.Count; i++)
            {
                if (doc.SyncSecrets[i].Kind == kind)
                    return new CredentialReadResult<SyncSecret>(CredentialReadStatus.Found, doc.SyncSecrets[i]);
            }

            return new CredentialReadResult<SyncSecret>(CredentialReadStatus.NotFound, null);
        }
        finally
        {
            _vaultLock.Release();
        }
    }

    public async Task WriteSyncSecretAsync(SyncSecret secret, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(secret);

        await _vaultLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (status, doc) = await ReadVaultLockedAsync(ct).ConfigureAwait(false);
            SecureVaultDocument current = status == CredentialReadStatus.Found ? doc : SecureVaultDocument.Empty;

            var list = new List<SyncSecret>(current.SyncSecrets.Count + 1);
            for (int i = 0; i < current.SyncSecrets.Count; i++)
            {
                if (current.SyncSecrets[i].Kind != secret.Kind)
                    list.Add(current.SyncSecrets[i]);
            }
            list.Add(secret);

            SecureVaultDocument updated = current with
            {
                VaultSchemaVersion = SecureVaultDocument.CurrentVaultSchemaVersion,
                SyncSecrets = list
            };

            await WriteVaultLockedAsync(updated, ct).ConfigureAwait(false);
        }
        finally
        {
            _vaultLock.Release();
        }
    }

    public async Task DeleteSyncSecretAsync(SyncSecretKind kind, CancellationToken ct)
    {
        await _vaultLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (status, doc) = await ReadVaultLockedAsync(ct).ConfigureAwait(false);
            if (status != CredentialReadStatus.Found || doc.SyncSecrets.Count == 0)
                return;

            var list = new List<SyncSecret>(doc.SyncSecrets.Count);
            bool removed = false;
            for (int i = 0; i < doc.SyncSecrets.Count; i++)
            {
                if (doc.SyncSecrets[i].Kind == kind)
                    removed = true;
                else
                    list.Add(doc.SyncSecrets[i]);
            }

            if (!removed)
                return;

            SecureVaultDocument updated = doc with { SyncSecrets = list };
            if (updated.Steam is null && updated.SyncSecrets.Count == 0)
            {
                TryDeleteFile(_vaultPath);
                return;
            }

            await WriteVaultLockedAsync(updated, ct).ConfigureAwait(false);
        }
        finally
        {
            _vaultLock.Release();
        }
    }

    private async Task<(CredentialReadStatus Status, SecureVaultDocument Document)> ReadVaultLockedAsync(CancellationToken ct)
    {
        if (!File.Exists(_vaultPath))
            return (CredentialReadStatus.NotFound, SecureVaultDocument.Empty);

        byte[]? plainUtf8 = null;
        try
        {
            byte[] blob = await File.ReadAllBytesAsync(_vaultPath, ct).ConfigureAwait(false);
            ISecretKey key = GetExistingMasterKey()
                ?? throw new KeyStoreException("AndroidKeyStore master key alias missing while vault exists.");

            plainUtf8 = DecryptWithAndroidKeyStore(key, blob);
            SecureVaultDocument? parsed = JsonSerializer.Deserialize(
                plainUtf8,
                WaipSecretJsonContext.Default.SecureVaultDocument);

            if (parsed is null || parsed.VaultSchemaVersion != SecureVaultDocument.CurrentVaultSchemaVersion)
                throw new InvalidDataException("Invalid or unsupported SecureVaultDocument schema.");

            return (CredentialReadStatus.Found, parsed);
        }
        catch (Exception ex) when (ex is GeneralSecurityException or InvalidDataException or JsonException or CryptographicException)
        {
            _diagnostics?.Record(
                DiagnosticLevel.Error,
                "Auth",
                "KEYSTORE_CORRUPTED",
                $"AndroidKeyStore vault decrypt failed ({ex.GetType().Name}); wiping vault and regenerating key.");

            WipeVaultAndRegenerateKeyLocked();
            return (CredentialReadStatus.Corrupted, SecureVaultDocument.Empty);
        }
        finally
        {
            if (plainUtf8 is not null)
                CryptographicOperations.ZeroMemory(plainUtf8);
        }
    }

    private async Task WriteVaultLockedAsync(SecureVaultDocument document, CancellationToken ct)
    {
        byte[] plainUtf8 = JsonSerializer.SerializeToUtf8Bytes(
            document,
            WaipSecretJsonContext.Default.SecureVaultDocument);

        try
        {
            ISecretKey key = GetOrCreateMasterKey();
            byte[] encryptedBlob;
            try
            {
                encryptedBlob = EncryptWithAndroidKeyStore(key, plainUtf8);
            }
            catch (GeneralSecurityException)
            {
                // Key permanently invalidated (e.g., OEM TEE reset) -> regenerate once and retry encrypt
                key = RegenerateMasterKey();
                encryptedBlob = EncryptWithAndroidKeyStore(key, plainUtf8);
            }

            await WriteAtomicallyAsync(_vaultPath, encryptedBlob, ct).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainUtf8);
        }
    }

    private static ISecretKey? GetExistingMasterKey()
    {
        KeyStore keyStore = KeyStore.GetInstance(KeyStoreProvider)
            ?? throw new KeyStoreException("AndroidKeyStore provider unavailable.");
        keyStore.Load(null);

        if (!keyStore.ContainsAlias(MasterKeyAlias))
            return null;

        return keyStore.GetKey(MasterKeyAlias, null) as ISecretKey;
    }

    private static ISecretKey GetOrCreateMasterKey()
        => GetExistingMasterKey() ?? GenerateMasterKey();

    private static ISecretKey RegenerateMasterKey()
    {
        try
        {
            KeyStore keyStore = KeyStore.GetInstance(KeyStoreProvider)!;
            keyStore.Load(null);
            if (keyStore.ContainsAlias(MasterKeyAlias))
                keyStore.DeleteEntry(MasterKeyAlias);
        }
        catch (GeneralSecurityException)
        {
            // Proceed with fresh key generation
        }

        return GenerateMasterKey();
    }

    private static ISecretKey GenerateMasterKey()
    {
        KeyGenerator keyGenerator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, KeyStoreProvider)
            ?? throw new KeyStoreException("AES KeyGenerator unavailable for AndroidKeyStore.");

        using KeyGenParameterSpec spec = new KeyGenParameterSpec.Builder(
                MasterKeyAlias,
                KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
            .SetKeySize(256)
            .SetRandomizedEncryptionRequired(true)
            .Build();

        keyGenerator.Init(spec);
        return keyGenerator.GenerateKey()
            ?? throw new KeyStoreException("AndroidKeyStore returned null secret key.");
    }

    /// <summary>
    /// [P0-5] Hardware Keystore AES-256-GCM encryption: NEVER exports key bytes and NEVER supplies caller IV.
    /// Format: [0x01 version][12-byte Keystore-generated IV][ciphertext || 16-byte GCM auth tag].
    /// </summary>
    private static byte[] EncryptWithAndroidKeyStore(ISecretKey key, byte[] plainUtf8)
    {
        using Cipher cipher = Cipher.GetInstance(CipherTransformation)
            ?? throw new GeneralSecurityException("AES/GCM/NoPadding cipher unavailable.");

        cipher.Init(Javax.Crypto.CipherMode.EncryptMode, key);
        cipher.UpdateAAD(VaultAad);

        byte[] ciphertextWithTag = cipher.DoFinal(plainUtf8)
            ?? throw new GeneralSecurityException("Cipher.DoFinal returned null.");
        byte[] iv = cipher.GetIV()
            ?? throw new GeneralSecurityException("Cipher.GetIV returned null.");

        if (iv.Length != GcmIvLengthBytes)
            throw new InvalidDataException($"Unexpected AndroidKeyStore GCM IV length: {iv.Length}.");

        byte[] blob = new byte[1 + GcmIvLengthBytes + ciphertextWithTag.Length];
        blob[0] = VaultFormatVersion;
        Buffer.BlockCopy(iv, 0, blob, 1, GcmIvLengthBytes);
        Buffer.BlockCopy(ciphertextWithTag, 0, blob, 1 + GcmIvLengthBytes, ciphertextWithTag.Length);
        return blob;
    }

    private static byte[] DecryptWithAndroidKeyStore(ISecretKey key, byte[] blob)
    {
        if (blob.Length < 1 + GcmIvLengthBytes + GcmTagLengthBytes || blob[0] != VaultFormatVersion)
            throw new InvalidDataException("Invalid vault header or truncated GCM tag.");

        byte[] iv = blob[1..(1 + GcmIvLengthBytes)];
        byte[] ciphertextWithTag = blob[(1 + GcmIvLengthBytes)..];

        using Cipher cipher = Cipher.GetInstance(CipherTransformation)
            ?? throw new GeneralSecurityException("AES/GCM/NoPadding cipher unavailable.");
        using var gcmSpec = new GCMParameterSpec(GcmTagLengthBits, iv);

        cipher.Init(Javax.Crypto.CipherMode.DecryptMode, key, gcmSpec);
        cipher.UpdateAAD(VaultAad);
        return cipher.DoFinal(ciphertextWithTag)
            ?? throw new GeneralSecurityException("Cipher.DoFinal returned null on decrypt.");
    }

    private void WipeVaultAndRegenerateKeyLocked()
    {
        TryDeleteFile(_vaultPath);
        try
        {
            _ = RegenerateMasterKey();
        }
        catch (Exception)
        {
            // Next write will retry key creation
        }
    }

    private async Task WriteAtomicallyAsync(string targetPath, byte[] bytes, CancellationToken ct)
    {
        Directory.CreateDirectory(_vaultDirectory);
        string tempPath = Path.Combine(_vaultDirectory, $".{VaultFileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.Asynchronous))
            {
                await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        _vaultLock.Dispose();
    }
}
