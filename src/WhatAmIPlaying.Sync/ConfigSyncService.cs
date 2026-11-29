namespace WhatAmIPlaying.Sync;

using System.Net;
using System.Text;
using System.Text.Json;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.Sync.Crypto;
using WhatAmIPlaying.Sync.Http;
using WhatAmIPlaying.Sync.Providers;

/// <summary>
/// End-to-end configuration synchronization orchestrator implementing <see cref="IConfigSyncPort"/>.
/// Coordinates remote fetch, optional AES-256-GCM E2E decryption/encryption, hard forward-schema refusal,
/// 3-way merge via <see cref="ConfigMerger"/>, mandatory pre-push/pre-export <see cref="SecretLeakScanner"/> gating,
/// and atomic local persistence with rolling pre-overwrite backups.
/// </summary>
public sealed class ConfigSyncService : IConfigSyncPort
{
    public const string PlaintextRemoteFileName = "waip-config.json";
    public const string EncryptedRemoteFileName = "waip-config.enc.json";

    private readonly IConfigStore _configStore;
    private readonly ISecureCredentialStore _credentialStore;
    private readonly ISyncRemoteProvider _webDavProvider;
    private readonly ISyncRemoteProvider _gitHubGistProvider;
    private readonly TimeProvider _time;
    private readonly DiagnosticRingBuffer? _diagnostics;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    public ConfigSyncService(
        IConfigStore configStore,
        ISecureCredentialStore credentialStore,
        TimeProvider? timeProvider = null,
        DiagnosticRingBuffer? diagnostics = null,
        Func<bool, HttpClient>? httpClientFactory = null,
        Func<IWebProxy?>? systemProxyProvider = null)
        : this(
            configStore,
            credentialStore,
            new WebDavSyncProvider(ResolveHttpClientFactory(httpClientFactory, systemProxyProvider)),
            new GitHubGistSyncProvider(ResolveHttpClientFactory(httpClientFactory, systemProxyProvider)),
            timeProvider,
            diagnostics)
    {
    }

    private static Func<bool, HttpClient>? ResolveHttpClientFactory(
        Func<bool, HttpClient>? httpClientFactory,
        Func<IWebProxy?>? systemProxyProvider)
    {
        if (httpClientFactory is not null)
            return httpClientFactory;

        if (systemProxyProvider is not null)
            return allowPrivateLan => HardenedSyncHttpFactory.Create(allowPrivateLan, systemProxyProvider);

        return null;
    }

    public ConfigSyncService(
        IConfigStore configStore,
        ISecureCredentialStore credentialStore,
        ISyncRemoteProvider webDavProvider,
        ISyncRemoteProvider gitHubGistProvider,
        TimeProvider? timeProvider = null,
        DiagnosticRingBuffer? diagnostics = null)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _credentialStore = credentialStore ?? throw new ArgumentNullException(nameof(credentialStore));
        _webDavProvider = webDavProvider ?? throw new ArgumentNullException(nameof(webDavProvider));
        _gitHubGistProvider = gitHubGistProvider ?? throw new ArgumentNullException(nameof(gitHubGistProvider));
        _time = timeProvider ?? TimeProvider.System;
        _diagnostics = diagnostics;
    }

    public async Task<SyncOperationResult> SyncNowAsync(CancellationToken ct)
    {
        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            LocalDeviceConfig localDevice = await _configStore.LoadLocalDeviceConfigAsync(ct).ConfigureAwait(false);
            SyncTargetConfig target = localDevice.SyncTarget;

            ISyncRemoteProvider? provider = ResolveProvider(target.Provider);
            if (provider is null)
                return new SyncOperationResult(false, "NO_PROVIDER", 0, 0, 0, "No sync provider configured.");

            SyncSecret? authSecret = await ReadProviderSecretAsync(target.Provider, ct).ConfigureAwait(false);
            if (target.Provider == SyncProviderKind.GitHubGist && string.IsNullOrWhiteSpace(authSecret?.SecretValue))
                return new SyncOperationResult(false, "AUTH_MISSING", 0, 0, 0, "GitHub Gist token is not configured.");

            string? e2ePassphrase = null;
            if (target.E2eEncryptionEnabled)
            {
                CredentialReadResult<SyncSecret> passResult = await _credentialStore
                    .ReadSyncSecretAsync(SyncSecretKind.E2ePassphrase, ct)
                    .ConfigureAwait(false);

                if (passResult.Status != CredentialReadStatus.Found || string.IsNullOrEmpty(passResult.Value?.SecretValue))
                {
                    RecordDiag(DiagnosticLevel.Warning, "SYNC_MISSING_PASSPHRASE", "E2E encryption is enabled but passphrase is unavailable.");
                    return new SyncOperationResult(false, "WRONG_PASSPHRASE", 0, 0, 0, "E2E encryption passphrase is not configured.");
                }

                e2ePassphrase = passResult.Value.SecretValue;
            }

            AppConfig localConfig = await _configStore.LoadAppConfigAsync(ct).ConfigureAwait(false);
            AppConfig? baseConfig = await _configStore.LoadSyncBaseConfigAsync(ct).ConfigureAwait(false);
            string remoteFileName = target.E2eEncryptionEnabled ? EncryptedRemoteFileName : PlaintextRemoteFileName;

            RemoteConfigFetchResult fetch = await provider
                .FetchAsync(target, authSecret, remoteFileName, ct)
                .ConfigureAwait(false);

            if (!fetch.Succeeded)
            {
                RecordDiag(DiagnosticLevel.Warning, "SYNC_FETCH_FAILED", $"Remote fetch failed with status={fetch.StatusCode ?? "HTTP_ERROR"}.");
                return new SyncOperationResult(false, fetch.StatusCode ?? "HTTP_ERROR", 0, 0, 0, fetch.SanitizedErrorDetail);
            }

            AppConfig? remoteConfig = null;
            if (fetch.Exists && !string.IsNullOrWhiteSpace(fetch.PayloadJson))
            {
                (bool decoded, AppConfig? parsedRemote, SyncOperationResult? decodeFailure) = DecodeIncomingPayload(
                    fetch.PayloadJson,
                    target.E2eEncryptionEnabled,
                    e2ePassphrase);

                if (!decoded)
                    return decodeFailure!;

                remoteConfig = parsedRemote;
            }

            AppConfig mergedConfig;
            bool hasLocalChanges;
            bool hasRemoteChanges;
            int rulesAdded;
            int rulesUpdated;
            int rulesDeleted;

            DateTimeOffset nowUtc = _time.GetUtcNow();
            if (remoteConfig is null)
            {
                mergedConfig = localConfig.WithClampedTimings();
                hasLocalChanges = false;
                hasRemoteChanges = true;
                rulesAdded = 0;
                rulesUpdated = 0;
                rulesDeleted = 0;
            }
            else
            {
                ConfigMergeResult merge = ConfigMerger.Merge(baseConfig, localConfig, remoteConfig, nowUtc);
                mergedConfig = merge.MergedConfig;
                hasLocalChanges = merge.HasLocalChangesToPersist;
                hasRemoteChanges = merge.HasRemoteChangesToPush;
                rulesAdded = merge.RulesAdded;
                rulesUpdated = merge.RulesUpdated;
                rulesDeleted = merge.RulesDeleted;
            }

            string? finalEtag = fetch.Etag;
            string? finalGistId = target.GitHubGistId;

            if (hasRemoteChanges)
            {
                string plaintextToPush = AppConfigJsonCodec.SerializeAppConfig(mergedConfig);

                // Mandatory pre-push SecretLeakScanner gate runs on plaintext even when E2E encryption is enabled (§7.5).
                SecretScanResult scan = SecretLeakScanner.Scan(plaintextToPush);
                if (scan.HasLeaks)
                {
                    string ruleSummary = string.Join(", ", scan.MatchedRuleIds);
                    RecordDiag(DiagnosticLevel.Warning, "SYNC_PUSH_BLOCKED_SECRET", $"Blocked outgoing sync push due to secret rules: {ruleSummary}");
                    return new SyncOperationResult(
                        false,
                        SecretLeakBlockedException.CanonicalStatusCode,
                        0, 0, 0,
                        $"Blocked outgoing configuration due to secret leak rules: {ruleSummary}");
                }

                string wirePayload = target.E2eEncryptionEnabled
                    ? E2eConfigEncryptor.EncryptToJson(plaintextToPush, e2ePassphrase!)
                    : plaintextToPush;

                RemoteConfigPushResult push = await provider
                    .PushAsync(target, authSecret, remoteFileName, wirePayload, fetch.Etag, ct)
                    .ConfigureAwait(false);

                if (!push.Succeeded)
                {
                    RecordDiag(DiagnosticLevel.Warning, "SYNC_PUSH_FAILED", $"Remote push failed with status={push.StatusCode ?? "HTTP_ERROR"}.");
                    return new SyncOperationResult(false, push.StatusCode ?? "HTTP_ERROR", 0, 0, 0, push.SanitizedErrorDetail);
                }

                finalEtag = push.NewEtag ?? finalEtag;
                if (!string.IsNullOrWhiteSpace(push.CreatedResourceId))
                    finalGistId = push.CreatedResourceId;
            }

            // Persist locally only after remote validation/push succeeds.
            if (hasLocalChanges)
                await _configStore.SaveAppConfigAsync(mergedConfig, ct).ConfigureAwait(false);

            await _configStore.SaveSyncBaseConfigAsync(mergedConfig, ct).ConfigureAwait(false);

            LocalDeviceConfig updatedDevice = localDevice with
            {
                SyncTarget = target with
                {
                    GitHubGistId = finalGistId,
                    LastSyncedUtc = nowUtc,
                    LastSyncedRemoteEtag = finalEtag
                }
            };
            await _configStore.SaveLocalDeviceConfigAsync(updatedDevice, ct).ConfigureAwait(false);

            string statusCode = (!hasLocalChanges && !hasRemoteChanges)
                ? "NO_CHANGES"
                : remoteConfig is not null
                    ? "MERGED"
                    : "OK";

            RecordDiag(
                DiagnosticLevel.Info,
                "SYNC_COMPLETED",
                $"Sync completed with status={statusCode}, added={rulesAdded}, updated={rulesUpdated}, deleted={rulesDeleted}.");

            return new SyncOperationResult(true, statusCode, rulesAdded, rulesUpdated, rulesDeleted);
        }
        catch (FutureSchemaVersionException)
        {
            RecordDiag(DiagnosticLevel.Warning, "SYNC_FUTURE_SCHEMA", "Rejected configuration with unsupported future schemaVersion.");
            return new SyncOperationResult(
                false,
                FutureSchemaVersionException.CanonicalStatusCode,
                0, 0, 0,
                "Incoming configuration uses a newer schemaVersion than this build supports.");
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task<SyncOperationResult> TestConnectionAsync(
        SyncTargetConfig target,
        SyncSecret? authSecret,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);

        ISyncRemoteProvider? provider = ResolveProvider(target.Provider);
        if (provider is null)
            return new SyncOperationResult(false, "NO_PROVIDER", 0, 0, 0, "No sync provider configured.");

        SyncSecret? effectiveSecret = authSecret ?? await ReadProviderSecretAsync(target.Provider, ct).ConfigureAwait(false);
        return await provider.TestConnectionAsync(target, effectiveSecret, ct).ConfigureAwait(false);
    }

    public async Task<string> ExportSanitizedJsonAsync(CancellationToken ct)
    {
        AppConfig current = await _configStore.LoadAppConfigAsync(ct).ConfigureAwait(false);
        string json = AppConfigJsonCodec.SerializeAppConfig(current);

        SecretScanResult scan = SecretLeakScanner.Scan(json);
        if (scan.HasLeaks)
        {
            string ruleSummary = string.Join(", ", scan.MatchedRuleIds);
            RecordDiag(DiagnosticLevel.Warning, "SYNC_EXPORT_BLOCKED_SECRET", $"Blocked manual JSON export due to secret rules: {ruleSummary}");
            throw new SecretLeakBlockedException(scan.MatchedRuleIds);
        }

        return json;
    }

    public async Task<SyncOperationResult> ImportJsonAsync(string jsonPayload, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(jsonPayload))
            return new SyncOperationResult(false, "INVALID_JSON", 0, 0, 0, "Imported JSON payload is empty.");

        if (Encoding.UTF8.GetByteCount(jsonPayload) > HardenedSyncHttpFactory.MaxResponseBytes)
            return new SyncOperationResult(false, "PAYLOAD_TOO_LARGE", 0, 0, 0, "Imported JSON payload exceeds 1 MiB limit.");

        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool looksEncrypted = E2eConfigEncryptor.LooksLikeEncryptedEnvelope(jsonPayload);
            string? passphrase = null;
            if (looksEncrypted)
            {
                CredentialReadResult<SyncSecret> passResult = await _credentialStore
                    .ReadSyncSecretAsync(SyncSecretKind.E2ePassphrase, ct)
                    .ConfigureAwait(false);
                passphrase = passResult.Status == CredentialReadStatus.Found ? passResult.Value?.SecretValue : null;
            }

            (bool decoded, AppConfig? imported, SyncOperationResult? failure) = DecodeIncomingPayload(
                jsonPayload,
                expectEncrypted: looksEncrypted,
                e2ePassphrase: passphrase);

            if (!decoded || imported is null)
                return failure!;

            AppConfig existing = await _configStore.LoadAppConfigAsync(ct).ConfigureAwait(false);
            (int added, int updated, int deleted) = ConfigMerger.ComputeRuleDiff(existing.CustomRules, imported.CustomRules);

            // SaveAppConfigAsync validates schemaVersion <= 1 and creates a rolling backup before atomic overwrite.
            await _configStore.SaveAppConfigAsync(imported, ct).ConfigureAwait(false);

            RecordDiag(
                DiagnosticLevel.Info,
                "SYNC_IMPORT_OK",
                $"Imported configuration: added={added}, updated={updated}, deleted={deleted}.");

            return new SyncOperationResult(true, "OK", added, updated, deleted);
        }
        catch (FutureSchemaVersionException)
        {
            return new SyncOperationResult(
                false,
                FutureSchemaVersionException.CanonicalStatusCode,
                0, 0, 0,
                "Imported configuration uses a newer schemaVersion than this build supports.");
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private (bool Succeeded, AppConfig? Config, SyncOperationResult? Failure) DecodeIncomingPayload(
        string rawPayload,
        bool expectEncrypted,
        string? e2ePassphrase)
    {
        string plaintextJson;
        if (expectEncrypted)
        {
            if (!E2eConfigEncryptor.TryDecryptFromJson(rawPayload, e2ePassphrase, out string? decrypted, out string cryptoStatus))
            {
                string detail = cryptoStatus switch
                {
                    E2eConfigEncryptor.StatusRejectedFutureSchema => "Encrypted configuration uses an unsupported future schema version.",
                    E2eConfigEncryptor.StatusWrongPassphrase => "Failed to decrypt E2E configuration; check passphrase.",
                    _ => "Malformed E2E encrypted configuration envelope."
                };

                RecordDiag(DiagnosticLevel.Warning, "SYNC_DECRYPT_FAILED", $"E2E decryption rejected with status={cryptoStatus}.");
                return (false, null, new SyncOperationResult(false, cryptoStatus, 0, 0, 0, detail));
            }

            plaintextJson = decrypted!;
        }
        else
        {
            if (E2eConfigEncryptor.LooksLikeEncryptedEnvelope(rawPayload))
            {
                return (
                    false,
                    null,
                    new SyncOperationResult(
                        false,
                        E2eConfigEncryptor.StatusWrongPassphrase,
                        0, 0, 0,
                        "Payload is E2E encrypted; enable E2E encryption and configure the passphrase."));
            }

            plaintextJson = rawPayload;
        }

        try
        {
            AppConfig parsed = AppConfigJsonCodec.DeserializeAppConfig(plaintextJson);
            return (true, parsed, null);
        }
        catch (FutureSchemaVersionException)
        {
            RecordDiag(DiagnosticLevel.Warning, "SYNC_FUTURE_SCHEMA", "Rejected configuration with unsupported future schemaVersion.");
            return (
                false,
                null,
                new SyncOperationResult(
                    false,
                    FutureSchemaVersionException.CanonicalStatusCode,
                    0, 0, 0,
                    "Incoming configuration uses a newer schemaVersion than this build supports."));
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            RecordDiag(DiagnosticLevel.Warning, "SYNC_INVALID_JSON", "Rejected malformed configuration JSON payload.");
            return (false, null, new SyncOperationResult(false, "INVALID_JSON", 0, 0, 0, "Malformed waip-config.json payload."));
        }
    }

    private ISyncRemoteProvider? ResolveProvider(SyncProviderKind kind) => kind switch
    {
        SyncProviderKind.WebDav => _webDavProvider,
        SyncProviderKind.GitHubGist => _gitHubGistProvider,
        _ => null
    };

    private async Task<SyncSecret?> ReadProviderSecretAsync(SyncProviderKind kind, CancellationToken ct)
    {
        SyncSecretKind? secretKind = kind switch
        {
            SyncProviderKind.WebDav => SyncSecretKind.WebDavPassword,
            SyncProviderKind.GitHubGist => SyncSecretKind.GitHubGistPat,
            _ => null
        };

        if (secretKind is null)
            return null;

        CredentialReadResult<SyncSecret> read = await _credentialStore
            .ReadSyncSecretAsync(secretKind.Value, ct)
            .ConfigureAwait(false);

        if (read.Status == CredentialReadStatus.Corrupted)
            RecordDiag(DiagnosticLevel.Error, "SYNC_SECRET_CORRUPTED", $"Credential vault entry for {secretKind.Value} was corrupted.");

        return read.Status == CredentialReadStatus.Found ? read.Value : null;
    }

    private void RecordDiag(DiagnosticLevel level, string eventCode, string message)
        => _diagnostics?.Record(level, "Sync", eventCode, message);
}
