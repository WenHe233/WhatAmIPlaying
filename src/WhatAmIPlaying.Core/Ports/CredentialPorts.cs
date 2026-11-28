namespace WhatAmIPlaying.Core.Ports;

public enum CredentialReadStatus : byte
{
    Found = 0,
    NotFound = 1,
    /// <summary>DPAPI machine mismatch or Android Keystore AEADBadTagException -&gt; triggers urgent alert &amp; clean wipe.</summary>
    Corrupted = 2
}

public sealed record CredentialReadResult<T>(
    CredentialReadStatus Status,
    T? Value,
    string? DiagnosticCode = null
);

/// <summary>
/// Auth-only Steam credentials (device identity lives exclusively in LocalDeviceConfig.Identity).
/// Overrides ToString() so RefreshToken and SteamId64 never leak into logs or exception messages.
/// </summary>
public sealed record SteamCredentials(
    string AccountId,
    string AccountName,
    ulong SteamId64,
    string RefreshToken,
    long ExpiresAtUnixSec
)
{
    public override string ToString()
        => $"SteamCredentials(AccountId={AccountId}, SteamId64=[REDACTED], RefreshToken=[REDACTED], ExpiresAt={ExpiresAtUnixSec})";
}

public enum SyncSecretKind : byte
{
    WebDavPassword = 1,
    GitHubGistPat = 2,
    E2ePassphrase = 3
}

/// <summary>
/// Overrides ToString() so sync passwords, PATs, and E2E passphrases never leak into logs or exception messages.
/// </summary>
public sealed record SyncSecret(
    SyncSecretKind Kind,
    string SecretValue
)
{
    public override string ToString()
        => $"SyncSecret(Kind={Kind}, SecretValue=[REDACTED])";
}

/// <summary>
/// Unified encrypted vault container used by single-file encrypted stores (e.g., AndroidKeyStore waip_vault.enc) ([P0-3]).
/// Overrides ToString() to prevent secret exposure.
/// </summary>
public sealed record SecureVaultDocument(
    int VaultSchemaVersion,
    SteamCredentials? Steam,
    IReadOnlyList<SyncSecret> SyncSecrets
)
{
    public const int CurrentVaultSchemaVersion = 1;

    public static SecureVaultDocument Empty { get; } = new(CurrentVaultSchemaVersion, null, []);

    public override string ToString()
        => $"SecureVaultDocument(v={VaultSchemaVersion}, HasSteam={Steam is not null}, SyncSecrets={SyncSecrets.Count})";
}

public interface ISecureCredentialStore
{
    Task<CredentialReadResult<SteamCredentials>> ReadSteamCredentialsAsync(CancellationToken ct);
    Task WriteSteamCredentialsAsync(SteamCredentials credentials, CancellationToken ct);
    Task DeleteSteamCredentialsAsync(CancellationToken ct);

    Task<CredentialReadResult<SyncSecret>> ReadSyncSecretAsync(SyncSecretKind kind, CancellationToken ct);
    Task WriteSyncSecretAsync(SyncSecret secret, CancellationToken ct);
    Task DeleteSyncSecretAsync(SyncSecretKind kind, CancellationToken ct);
}
