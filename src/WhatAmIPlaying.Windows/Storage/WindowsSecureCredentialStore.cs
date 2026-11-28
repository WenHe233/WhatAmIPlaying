namespace WhatAmIPlaying.Windows.Storage;

using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Serialization;
using global::Windows.Win32;
using global::Windows.Win32.Foundation;
using global::Windows.Win32.Security.Credentials;
using global::Windows.Win32.Storage.FileSystem;

/// <summary>
/// Dual-mode Windows secure credential store implementing <see cref="ISecureCredentialStore"/>:
/// - Installed mode: Win32 Credential Manager (CredWriteW / CredReadW / CredDeleteW) keyed by accountId and SyncSecretKind.
/// - Portable mode (portable.flag): DPAPI CurrentUser encrypted blobs with owner-only FileSecurity DACL and atomic MoveFileExW.
/// Never collapses decryption or JSON corruption failures into NotFound.
/// </summary>
internal sealed class WindowsSecureCredentialStore : ISecureCredentialStore
{
    private const string SteamActiveIndexKey = "WhatAmIPlaying/steam/active";
    private const string SteamAccountKeyPrefix = "WhatAmIPlaying/steam/";
    private const string SyncSecretKeyPrefix = "WhatAmIPlaying/sync/";
    private const int MaxCredentialBlobBytes = 2560; // CRED_MAX_CREDENTIAL_BLOB_SIZE

    private static readonly byte[] PortableDpapiEntropy =
        "WhatAmIPlaying.Windows.Portable.Dpapi.v1"u8.ToArray();

    private readonly bool _isPortable;
    private readonly string _portableSecretsDirectory;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    public WindowsSecureCredentialStore(bool? isPortableOverride = null, string? portableSecretsDirectoryOverride = null)
    {
        _isPortable = isPortableOverride ?? WindowsPaths.IsPortableMode;
        _portableSecretsDirectory = portableSecretsDirectoryOverride ?? WindowsPaths.PortableSecretsDirectory;
    }

    public async Task<CredentialReadResult<SteamCredentials>> ReadSteamCredentialsAsync(CancellationToken ct)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            CredentialReadResult<byte[]> indexRaw = ReadSecretBytesLocked(SteamActiveIndexKey);
            if (indexRaw.Status == CredentialReadStatus.NotFound)
                return new CredentialReadResult<SteamCredentials>(CredentialReadStatus.NotFound, null);
            if (indexRaw.Status == CredentialReadStatus.Corrupted || indexRaw.Value is null)
                return new CredentialReadResult<SteamCredentials>(CredentialReadStatus.Corrupted, null, indexRaw.DiagnosticCode ?? "STEAM_INDEX_CORRUPTED");

            string accountId;
            try
            {
                accountId = Encoding.UTF8.GetString(indexRaw.Value).Trim();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(indexRaw.Value);
            }

            if (string.IsNullOrWhiteSpace(accountId))
                return new CredentialReadResult<SteamCredentials>(CredentialReadStatus.Corrupted, null, "STEAM_INDEX_EMPTY");

            string targetKey = BuildSteamAccountKey(accountId);
            return ReadJsonSecretLocked(targetKey, WaipSecretJsonContext.Default.SteamCredentials);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task WriteSteamCredentialsAsync(SteamCredentials credentials, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        if (string.IsNullOrWhiteSpace(credentials.AccountId))
            throw new ArgumentException("AccountId cannot be empty.", nameof(credentials));

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Clean up previous account key if switching accounts
            CredentialReadResult<byte[]> prevIndex = ReadSecretBytesLocked(SteamActiveIndexKey);
            if (prevIndex.Status == CredentialReadStatus.Found && prevIndex.Value is not null)
            {
                string prevAccountId;
                try
                {
                    prevAccountId = Encoding.UTF8.GetString(prevIndex.Value).Trim();
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(prevIndex.Value);
                }

                if (!string.IsNullOrWhiteSpace(prevAccountId)
                    && !string.Equals(prevAccountId, credentials.AccountId, StringComparison.Ordinal))
                {
                    DeleteSecretLocked(BuildSteamAccountKey(prevAccountId));
                }
            }

            byte[] payloadUtf8 = JsonSerializer.SerializeToUtf8Bytes(credentials, WaipSecretJsonContext.Default.SteamCredentials);
            byte[] indexUtf8 = Encoding.UTF8.GetBytes(credentials.AccountId);
            try
            {
                WriteSecretBytesLocked(BuildSteamAccountKey(credentials.AccountId), credentials.AccountName, payloadUtf8);
                WriteSecretBytesLocked(SteamActiveIndexKey, credentials.AccountId, indexUtf8);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(payloadUtf8);
                CryptographicOperations.ZeroMemory(indexUtf8);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task DeleteSteamCredentialsAsync(CancellationToken ct)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            CredentialReadResult<byte[]> indexRaw = ReadSecretBytesLocked(SteamActiveIndexKey);
            if (indexRaw.Status == CredentialReadStatus.Found && indexRaw.Value is not null)
            {
                string accountId;
                try
                {
                    accountId = Encoding.UTF8.GetString(indexRaw.Value).Trim();
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(indexRaw.Value);
                }

                if (!string.IsNullOrWhiteSpace(accountId))
                    DeleteSecretLocked(BuildSteamAccountKey(accountId));
            }

            DeleteSecretLocked(SteamActiveIndexKey);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<CredentialReadResult<SyncSecret>> ReadSyncSecretAsync(SyncSecretKind kind, CancellationToken ct)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return ReadJsonSecretLocked(BuildSyncSecretKey(kind), WaipSecretJsonContext.Default.SyncSecret);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task WriteSyncSecretAsync(SyncSecret secret, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(secret);
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            byte[] payloadUtf8 = JsonSerializer.SerializeToUtf8Bytes(secret, WaipSecretJsonContext.Default.SyncSecret);
            try
            {
                WriteSecretBytesLocked(BuildSyncSecretKey(secret.Kind), secret.Kind.ToString(), payloadUtf8);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(payloadUtf8);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task DeleteSyncSecretAsync(SyncSecretKind kind, CancellationToken ct)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            DeleteSecretLocked(BuildSyncSecretKey(kind));
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private static string BuildSteamAccountKey(string accountId) => SteamAccountKeyPrefix + accountId;
    private static string BuildSyncSecretKey(SyncSecretKind kind) => SyncSecretKeyPrefix + kind;

    private CredentialReadResult<T> ReadJsonSecretLocked<T>(string targetKey, JsonTypeInfo<T> typeInfo)
    {
        CredentialReadResult<byte[]> raw = ReadSecretBytesLocked(targetKey);
        if (raw.Status != CredentialReadStatus.Found || raw.Value is null)
            return new CredentialReadResult<T>(raw.Status, default, raw.DiagnosticCode);

        try
        {
            T? parsed = JsonSerializer.Deserialize(raw.Value, typeInfo);
            if (parsed is null)
                return new CredentialReadResult<T>(CredentialReadStatus.Corrupted, default, "JSON_NULL");

            return new CredentialReadResult<T>(CredentialReadStatus.Found, parsed);
        }
        catch (JsonException)
        {
            return new CredentialReadResult<T>(CredentialReadStatus.Corrupted, default, "JSON_CORRUPTED");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw.Value);
        }
    }

    private CredentialReadResult<byte[]> ReadSecretBytesLocked(string targetKey)
        => _isPortable ? ReadPortableDpapiLocked(targetKey) : ReadCredManLocked(targetKey);

    private void WriteSecretBytesLocked(string targetKey, string userNameHint, byte[] plaintextUtf8)
    {
        if (_isPortable)
            WritePortableDpapiLocked(targetKey, plaintextUtf8);
        else
            WriteCredManLocked(targetKey, userNameHint, plaintextUtf8);
    }

    private void DeleteSecretLocked(string targetKey)
    {
        if (_isPortable)
            DeletePortableDpapiLocked(targetKey);
        else
            DeleteCredManLocked(targetKey);
    }

    // =========================================================================
    // Installed Mode: Win32 Credential Manager (CsWin32, allowMarshaling=false)
    // =========================================================================

    private static unsafe CredentialReadResult<byte[]> ReadCredManLocked(string targetKey)
    {
        CREDENTIALW* pCred = null;
        fixed (char* pTarget = targetKey)
        {
            BOOL ok = PInvoke.CredReadW(new PCWSTR(pTarget), CRED_TYPE.CRED_TYPE_GENERIC, 0, &pCred);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == (int)WIN32_ERROR.ERROR_NOT_FOUND)
                    return new CredentialReadResult<byte[]>(CredentialReadStatus.NotFound, null);

                return new CredentialReadResult<byte[]>(CredentialReadStatus.Corrupted, null, $"CREDREAD_WIN32_{err}");
            }
        }

        try
        {
            if (pCred is null || pCred->CredentialBlob is null || pCred->CredentialBlobSize == 0)
                return new CredentialReadResult<byte[]>(CredentialReadStatus.Corrupted, null, "CREDREAD_EMPTY_BLOB");

            int length = checked((int)pCred->CredentialBlobSize);
            byte[] copy = new byte[length];
            new ReadOnlySpan<byte>(pCred->CredentialBlob, length).CopyTo(copy);
            return new CredentialReadResult<byte[]>(CredentialReadStatus.Found, copy);
        }
        finally
        {
            if (pCred is not null)
                PInvoke.CredFree(pCred);
        }
    }

    private static unsafe void WriteCredManLocked(string targetKey, string userNameHint, byte[] plaintextUtf8)
    {
        if (plaintextUtf8.Length > MaxCredentialBlobBytes)
            throw new InvalidOperationException($"Credential payload ({plaintextUtf8.Length} B) exceeds Win32 CredMan limit ({MaxCredentialBlobBytes} B).");

        fixed (char* pTarget = targetKey)
        fixed (char* pUser = userNameHint)
        fixed (byte* pBlob = plaintextUtf8)
        {
            var cred = new CREDENTIALW
            {
                Type = CRED_TYPE.CRED_TYPE_GENERIC,
                TargetName = new PWSTR(pTarget),
                UserName = new PWSTR(pUser),
                CredentialBlobSize = (uint)plaintextUtf8.Length,
                CredentialBlob = pBlob,
                Persist = CRED_PERSIST.CRED_PERSIST_LOCAL_MACHINE
            };

            if (!PInvoke.CredWriteW(&cred, 0))
            {
                int err = Marshal.GetLastWin32Error();
                throw new IOException($"CredWriteW failed with Win32 error {err}.");
            }
        }
    }

    private static unsafe void DeleteCredManLocked(string targetKey)
    {
        fixed (char* pTarget = targetKey)
        {
            PInvoke.CredDeleteW(new PCWSTR(pTarget), CRED_TYPE.CRED_TYPE_GENERIC, 0);
        }
    }

    // =========================================================================
    // Portable Mode: DPAPI CurrentUser + Owner-Only FileSecurity DACL + MoveFileExW
    // =========================================================================

    private string GetPortableBlobPath(string targetKey)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(targetKey));
        return Path.Combine(_portableSecretsDirectory, $"{Convert.ToHexStringLower(hash)}.bin");
    }

    private CredentialReadResult<byte[]> ReadPortableDpapiLocked(string targetKey)
    {
        string path = GetPortableBlobPath(targetKey);
        if (!File.Exists(path))
            return new CredentialReadResult<byte[]>(CredentialReadStatus.NotFound, null);

        try
        {
            byte[] protectedBytes = File.ReadAllBytes(path);
            if (protectedBytes.Length == 0)
                return new CredentialReadResult<byte[]>(CredentialReadStatus.Corrupted, null, "DPAPI_EMPTY_FILE");

            byte[] plain = ProtectedData.Unprotect(protectedBytes, PortableDpapiEntropy, DataProtectionScope.CurrentUser);
            return new CredentialReadResult<byte[]>(CredentialReadStatus.Found, plain);
        }
        catch (CryptographicException)
        {
            return new CredentialReadResult<byte[]>(CredentialReadStatus.Corrupted, null, "DPAPI_UNPROTECT_FAILED");
        }
        catch (IOException)
        {
            return new CredentialReadResult<byte[]>(CredentialReadStatus.Corrupted, null, "DPAPI_IO_ERROR");
        }
        catch (UnauthorizedAccessException)
        {
            return new CredentialReadResult<byte[]>(CredentialReadStatus.Corrupted, null, "DPAPI_ACCESS_DENIED");
        }
    }

    private unsafe void WritePortableDpapiLocked(string targetKey, byte[] plaintextUtf8)
    {
        Directory.CreateDirectory(_portableSecretsDirectory);
        ApplyOwnerOnlyDirectoryDacl(_portableSecretsDirectory);

        byte[] protectedBytes = ProtectedData.Protect(plaintextUtf8, PortableDpapiEntropy, DataProtectionScope.CurrentUser);
        string targetPath = GetPortableBlobPath(targetKey);
        string tempPath = Path.Combine(_portableSecretsDirectory, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");

        FileSecurity ownerOnlyFileSecurity = BuildOwnerOnlyFileSecurity();
        try
        {
            using (var fs = FileSystemAclExtensions.Create(
                new FileInfo(tempPath),
                FileMode.CreateNew,
                FileSystemRights.Write | FileSystemRights.Read | FileSystemRights.Delete | FileSystemRights.ChangePermissions,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.None,
                ownerOnlyFileSecurity))
            {
                fs.Write(protectedBytes, 0, protectedBytes.Length);
                fs.Flush(flushToDisk: true);
            }

            fixed (char* pSrc = tempPath)
            fixed (char* pDst = targetPath)
            {
                if (!PInvoke.MoveFileExW(
                    new PCWSTR(pSrc),
                    new PCWSTR(pDst),
                    MOVE_FILE_FLAGS.MOVEFILE_REPLACE_EXISTING | MOVE_FILE_FLAGS.MOVEFILE_WRITE_THROUGH))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new IOException($"MoveFileExW failed with Win32 error {err}.");
                }
            }
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    private void DeletePortableDpapiLocked(string targetKey)
    {
        string path = GetPortableBlobPath(targetKey);
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    private static FileSecurity BuildOwnerOnlyFileSecurity()
    {
        SecurityIdentifier userSid = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Unable to determine current Windows user SID.");

        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            userSid,
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        return security;
    }

    private static void ApplyOwnerOnlyDirectoryDacl(string directoryPath)
    {
        try
        {
            SecurityIdentifier? userSid = WindowsIdentity.GetCurrent().User;
            if (userSid is null)
                return;

            var dirSecurity = new DirectorySecurity();
            dirSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            dirSecurity.AddAccessRule(new FileSystemAccessRule(
                userSid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));

            new DirectoryInfo(directoryPath).SetAccessControl(dirSecurity);
        }
        catch
        {
            // Individual secret files still carry strict owner-only FileSecurity DACLs.
        }
    }
}
