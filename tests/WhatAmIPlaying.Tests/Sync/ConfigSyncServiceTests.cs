namespace WhatAmIPlaying.Tests.Sync;

using System.Net;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.Sync;
using WhatAmIPlaying.Sync.Crypto;
using WhatAmIPlaying.Sync.Http;
using WhatAmIPlaying.Sync.Providers;
using Xunit;

public sealed class ConfigSyncServiceTests : IDisposable
{
    private const string Passphrase = "UnitTestSyncPassphrase!2026";
    private const string FakePat = "github_pat_11ABCDEFG0123456789_xyzABCDEFGHIJKLMNOPQRSTUVWXYZ012345";

    private readonly string _tempDir;
    private readonly FakeTimeProvider _time;

    public ConfigSyncServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"waip-sync-svc-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static Rule MakeRule(string id, string display, DateTimeOffset updatedAt, string? pathContains = null) =>
        new(
            RuleId: id,
            Platform: PlatformKind.Windows,
            TargetPlatformId: "game.exe",
            Tier: PriorityTier.NonSteamGame,
            TrackingMode: TrackingMode.ProcessLifetime,
            DisplayTemplate: display,
            PathContains: pathContains,
            WindowTitleRegex: null,
            JvmMainTargetRegex: null,
            AllowRawWindowTitle: false,
            Enabled: true,
            UpdatedAtUtc: updatedAt);

    [Fact]
    public async Task ExportAndImportJson_CleanConfigRoundtripsAndComputesRuleDiff()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var storeA = new LocalConfigStore(Path.Combine(_tempDir, "devA"), PlatformKind.Windows, _time);
        var storeB = new LocalConfigStore(Path.Combine(_tempDir, "devB"), PlatformKind.Android, _time);
        var creds = new InMemoryCredentialStore();

        var svcA = new ConfigSyncService(storeA, creds, new InMemoryRemoteProvider(), new InMemoryRemoteProvider(), _time);
        var svcB = new ConfigSyncService(storeB, creds, new InMemoryRemoteProvider(), new InMemoryRemoteProvider(), _time);

        AppConfig cfgA = AppConfig.CreateDefault("en-US", "dev-a", _time.GetUtcNow()) with
        {
            CustomRules =
            [
                MakeRule("r-1", "Honkai: Star Rail", _time.GetUtcNow()),
                MakeRule("r-2", "Zenless Zone Zero", _time.GetUtcNow())
            ]
        };
        await storeA.SaveAppConfigAsync(cfgA, ct);

        string exportedJson = await svcA.ExportSanitizedJsonAsync(ct);
        Assert.False(SecretLeakScanner.ContainsPotentialSecret(exportedJson));

        // Seed devB with r-1 (different name) and r-old (will be deleted on import).
        AppConfig cfgB = AppConfig.CreateDefault("zh-CN", "dev-b", _time.GetUtcNow()) with
        {
            CustomRules =
            [
                MakeRule("r-1", "Old Star Rail", _time.GetUtcNow().AddMinutes(-10)),
                MakeRule("r-old", "Removed Game", _time.GetUtcNow().AddMinutes(-10))
            ]
        };
        await storeB.SaveAppConfigAsync(cfgB, ct);

        SyncOperationResult importResult = await svcB.ImportJsonAsync(exportedJson, ct);
        Assert.True(importResult.Succeeded);
        Assert.Equal("OK", importResult.StatusCode);
        Assert.Equal(1, importResult.RulesAdded);   // r-2
        Assert.Equal(1, importResult.RulesUpdated); // r-1
        Assert.Equal(1, importResult.RulesDeleted); // r-old

        AppConfig reloadedB = await storeB.LoadAppConfigAsync(ct);
        Assert.Equal("en-US", reloadedB.BroadcastLanguage);
        Assert.Equal(2, reloadedB.CustomRules.Count);
        Assert.Single(await storeB.ListAppConfigBackupsAsync(ct));
    }

    [Fact]
    public async Task ExportSanitizedJsonAsync_BlocksPoisonedConfigViaSecretLeakScannerWithoutEchoingSecret()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new LocalConfigStore(_tempDir, PlatformKind.Windows, _time);
        var creds = new InMemoryCredentialStore();
        var diag = new DiagnosticRingBuffer(_time);
        var service = new ConfigSyncService(store, creds, new InMemoryRemoteProvider(), new InMemoryRemoteProvider(), _time, diag);

        AppConfig poisoned = AppConfig.CreateDefault("zh-CN", "dev-win", _time.GetUtcNow()) with
        {
            CustomRules =
            [
                MakeRule("r-poison", $"Token {FakePat}", _time.GetUtcNow(), pathContains: @"C:\Users\Alice\Games")
            ]
        };
        await store.SaveAppConfigAsync(poisoned, ct);

        SecretLeakBlockedException ex = await Assert.ThrowsAsync<SecretLeakBlockedException>(
            () => service.ExportSanitizedJsonAsync(ct));

        Assert.Equal("BLOCKED_SECRET_LEAK", ex.StatusCode);
        Assert.Contains(SecretLeakScanner.RuleVcsPat, ex.MatchedRuleIds);
        Assert.Contains(SecretLeakScanner.RuleLocalPaths, ex.MatchedRuleIds);
        Assert.DoesNotContain(FakePat, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Alice", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImportJsonAsync_RejectsSchemaVersion2WithoutModifyingExistingConfig()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new LocalConfigStore(_tempDir, PlatformKind.Windows, _time);
        var creds = new InMemoryCredentialStore();
        var service = new ConfigSyncService(store, creds, new InMemoryRemoteProvider(), new InMemoryRemoteProvider(), _time);

        AppConfig existing = AppConfig.CreateDefault("zh-CN", "dev-win", _time.GetUtcNow()) with
        {
            CustomRules = [MakeRule("r-keep", "Original Game", _time.GetUtcNow())]
        };
        await store.SaveAppConfigAsync(existing, ct);
        byte[] beforeBytes = await File.ReadAllBytesAsync(store.AppConfigPath, ct);

        const string futureV2Json = """
            {
              "schemaVersion": 2,
              "broadcastLanguage": "en-US",
              "futureExperimentalFeature": true
            }
            """;

        SyncOperationResult res = await service.ImportJsonAsync(futureV2Json, ct);
        Assert.False(res.Succeeded);
        Assert.Equal("REJECTED_FUTURE_SCHEMA", res.StatusCode);

        // Existing waip-config.json MUST remain untouched and no rolling backup created.
        Assert.Equal(beforeBytes, await File.ReadAllBytesAsync(store.AppConfigPath, ct));
        Assert.Empty(await store.ListAppConfigBackupsAsync(ct));
    }

    [Fact]
    public async Task ImportJsonAsync_EncryptedEnvelopeRoundtrip_HandlesValidWrongMissingAndFutureSchema()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var storeA = new LocalConfigStore(Path.Combine(_tempDir, "encA"), PlatformKind.Windows, _time);
        var storeB = new LocalConfigStore(Path.Combine(_tempDir, "encB"), PlatformKind.Android, _time);
        var creds = new InMemoryCredentialStore();

        var svcA = new ConfigSyncService(storeA, creds, new InMemoryRemoteProvider(), new InMemoryRemoteProvider(), _time);
        var svcB = new ConfigSyncService(storeB, creds, new InMemoryRemoteProvider(), new InMemoryRemoteProvider(), _time);

        AppConfig cfgA = AppConfig.CreateDefault("ja-JP", "dev-a", _time.GetUtcNow()) with
        {
            CustomRules = [MakeRule("r-secret-game", "Encrypted Roundtrip Game", _time.GetUtcNow())]
        };
        await storeA.SaveAppConfigAsync(cfgA, ct);

        string plaintextJson = await svcA.ExportSanitizedJsonAsync(ct);
        string encryptedJson = E2eConfigEncryptor.EncryptToJson(plaintextJson, Passphrase, iterations: 100_000);

        // Seed devB with a distinct baseline config to verify failures never touch it.
        await storeB.SaveAppConfigAsync(AppConfig.CreateDefault("zh-CN", "dev-b", _time.GetUtcNow()), ct);
        byte[] beforeBytes = await File.ReadAllBytesAsync(storeB.AppConfigPath, ct);

        // 1. Missing passphrase -> WRONG_PASSPHRASE, disk untouched.
        SyncOperationResult missingPassRes = await svcB.ImportJsonAsync(encryptedJson, ct);
        Assert.False(missingPassRes.Succeeded);
        Assert.Equal("WRONG_PASSPHRASE", missingPassRes.StatusCode);
        Assert.Equal(beforeBytes, await File.ReadAllBytesAsync(storeB.AppConfigPath, ct));

        // 2. Wrong passphrase -> WRONG_PASSPHRASE, disk untouched.
        await creds.WriteSyncSecretAsync(new SyncSecret(SyncSecretKind.E2ePassphrase, "NotTheRightPassphrase!"), ct);
        SyncOperationResult wrongPassRes = await svcB.ImportJsonAsync(encryptedJson, ct);
        Assert.False(wrongPassRes.Succeeded);
        Assert.Equal("WRONG_PASSPHRASE", wrongPassRes.StatusCode);
        Assert.Equal(beforeBytes, await File.ReadAllBytesAsync(storeB.AppConfigPath, ct));

        // 3. Future encrypted envelope schema v2 -> REJECTED_FUTURE_SCHEMA, disk untouched.
        const string futureEncJson = """{"waipEncryptedSchema":2,"kdf":"PBKDF2-SHA256","iterations":600000,"cipher":"AES-256-GCM"}""";
        SyncOperationResult futureEncRes = await svcB.ImportJsonAsync(futureEncJson, ct);
        Assert.False(futureEncRes.Succeeded);
        Assert.Equal("REJECTED_FUTURE_SCHEMA", futureEncRes.StatusCode);
        Assert.Equal(beforeBytes, await File.ReadAllBytesAsync(storeB.AppConfigPath, ct));

        // 4. Correct passphrase -> succeeds and restores exact AppConfig!
        await creds.WriteSyncSecretAsync(new SyncSecret(SyncSecretKind.E2ePassphrase, Passphrase), ct);
        SyncOperationResult okRes = await svcB.ImportJsonAsync(encryptedJson, ct);
        Assert.True(okRes.Succeeded);
        Assert.Equal("OK", okRes.StatusCode);
        Assert.Equal(1, okRes.RulesAdded);

        AppConfig imported = await storeB.LoadAppConfigAsync(ct);
        Assert.Equal("ja-JP", imported.BroadcastLanguage);
        Assert.Single(imported.CustomRules);
        Assert.Equal("Encrypted Roundtrip Game", imported.CustomRules[0].DisplayTemplate);
    }

    [Fact]
    public async Task ImportJsonAsync_RejectsEmptyMalformedAndOversizePayloads()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new LocalConfigStore(_tempDir, PlatformKind.Windows, _time);
        var service = new ConfigSyncService(store, new InMemoryCredentialStore(), new InMemoryRemoteProvider(), new InMemoryRemoteProvider(), _time);

        SyncOperationResult emptyRes = await service.ImportJsonAsync("   ", ct);
        Assert.False(emptyRes.Succeeded);
        Assert.Equal("INVALID_JSON", emptyRes.StatusCode);

        SyncOperationResult badRes = await service.ImportJsonAsync("{not json", ct);
        Assert.False(badRes.Succeeded);
        Assert.Equal("INVALID_JSON", badRes.StatusCode);

        string oversize = new('x', 1_048_577);
        SyncOperationResult bigRes = await service.ImportJsonAsync(oversize, ct);
        Assert.False(bigRes.Succeeded);
        Assert.Equal("PAYLOAD_TOO_LARGE", bigRes.StatusCode);
    }

    [Fact]
    public async Task SyncNowAsync_EncryptedEndToEndAcrossTwoDevices_BlocksSecretPushAndRejectsFutureRemoteSchema()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var remoteWebDav = new InMemoryRemoteProvider();
        var storeWin = new LocalConfigStore(Path.Combine(_tempDir, "win"), PlatformKind.Windows, _time);
        var storeAnd = new LocalConfigStore(Path.Combine(_tempDir, "and"), PlatformKind.Android, _time);
        var creds = new InMemoryCredentialStore();
        await creds.WriteSyncSecretAsync(new SyncSecret(SyncSecretKind.E2ePassphrase, Passphrase), ct);

        SyncTargetConfig target = new(
            Provider: SyncProviderKind.WebDav,
            WebDavEndpointUrl: "https://dav.example.com/waip/",
            WebDavUsername: "alice",
            AllowPrivateLanWebDav: false,
            GitHubGistId: null,
            E2eEncryptionEnabled: true,
            LastSyncedUtc: null,
            LastSyncedRemoteEtag: null);

        LocalDeviceConfig winDev = await storeWin.LoadLocalDeviceConfigAsync(ct);
        await storeWin.SaveLocalDeviceConfigAsync(winDev with { SyncTarget = target }, ct);
        LocalDeviceConfig andDev = await storeAnd.LoadLocalDeviceConfigAsync(ct);
        await storeAnd.SaveLocalDeviceConfigAsync(andDev with { SyncTarget = target }, ct);

        var winSync = new ConfigSyncService(storeWin, creds, remoteWebDav, new InMemoryRemoteProvider(), _time);
        var andSync = new ConfigSyncService(storeAnd, creds, remoteWebDav, new InMemoryRemoteProvider(), _time);

        // 1. Poisoned config MUST be blocked by SecretLeakScanner even with E2E encryption enabled (never pushed!).
        await storeWin.SaveAppConfigAsync(
            AppConfig.CreateDefault("zh-CN", "dev-win", _time.GetUtcNow()) with
            {
                CustomRules = [MakeRule("r-bad", $"leak {FakePat}", _time.GetUtcNow())]
            },
            ct);

        SyncOperationResult blockedPush = await winSync.SyncNowAsync(ct);
        Assert.False(blockedPush.Succeeded);
        Assert.Equal("BLOCKED_SECRET_LEAK", blockedPush.StatusCode);
        Assert.Equal(0, remoteWebDav.PushCount);

        // 2. Clean config pushes encrypted envelope to waip-config.enc.json.
        await storeWin.SaveAppConfigAsync(
            AppConfig.CreateDefault("en-US", "dev-win", _time.GetUtcNow()) with
            {
                CustomRules = [MakeRule("r-win", "Windows Game", _time.GetUtcNow())]
            },
            ct);

        SyncOperationResult pushRes = await winSync.SyncNowAsync(ct);
        Assert.True(pushRes.Succeeded);
        Assert.Equal("OK", pushRes.StatusCode);
        Assert.Equal(1, remoteWebDav.PushCount);
        Assert.Equal(ConfigSyncService.EncryptedRemoteFileName, remoteWebDav.LastFileName);
        Assert.NotNull(remoteWebDav.StoredPayload);
        Assert.True(E2eConfigEncryptor.LooksLikeEncryptedEnvelope(remoteWebDav.StoredPayload));
        Assert.DoesNotContain("Windows Game", remoteWebDav.StoredPayload, StringComparison.Ordinal);

        // 3. Second device (Android) with its own rule pulls, decrypts, 3-way merges, and pushes merged encrypted envelope.
        _time.Advance(TimeSpan.FromMinutes(2));
        await storeAnd.SaveAppConfigAsync(
            AppConfig.CreateDefault("en-US", "dev-and", _time.GetUtcNow()) with
            {
                CustomRules = [MakeRule("r-and", "Android Game", _time.GetUtcNow())]
            },
            ct);

        SyncOperationResult mergeRes = await andSync.SyncNowAsync(ct);
        Assert.True(mergeRes.Succeeded);
        Assert.Equal("MERGED", mergeRes.StatusCode);
        Assert.Equal(1, mergeRes.RulesAdded);

        AppConfig androidMerged = await storeAnd.LoadAppConfigAsync(ct);
        Assert.Equal(["r-and", "r-win"], androidMerged.CustomRules.Select(r => r.RuleId).ToArray());

        // 4. Remote returning encrypted v2 config is rejected without modifying local Android config.
        byte[] androidBeforeBytes = await File.ReadAllBytesAsync(storeAnd.AppConfigPath, ct);
        remoteWebDav.StoredPayload = E2eConfigEncryptor.EncryptToJson(
            """{"schemaVersion":2,"broadcastLanguage":"fr-FR"}""",
            Passphrase,
            iterations: 100_000);

        SyncOperationResult futureRes = await andSync.SyncNowAsync(ct);
        Assert.False(futureRes.Succeeded);
        Assert.Equal("REJECTED_FUTURE_SCHEMA", futureRes.StatusCode);
        Assert.Equal(androidBeforeBytes, await File.ReadAllBytesAsync(storeAnd.AppConfigPath, ct));
    }

    [Fact]
    public async Task WebDavSyncProvider_RejectsRedirectsAndSsrfUrls_AndSendsPerRequestBasicAuth()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string? capturedAuth = null;
        string? capturedIfMatch = null;

        var provider = new WebDavSyncProvider(_ => new HttpClient(new StubHttpMessageHandler(req =>
        {
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedIfMatch = req.Headers.TryGetValues("If-Match", out var vals) ? string.Join(",", vals) : null;

            if (req.RequestUri!.AbsolutePath.EndsWith("/redirect/waip-config.json", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.Found);

            if (req.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            var ok = new HttpResponseMessage(HttpStatusCode.Created);
            ok.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"etag-new\"");
            return ok;
        })));

        // 1. SSRF URL blocked before touching HttpClient
        SyncTargetConfig ssrfTarget = SyncTargetConfig.Empty with
        {
            Provider = SyncProviderKind.WebDav,
            WebDavEndpointUrl = "https://[fd00:ec2::254]/dav/",
            AllowPrivateLanWebDav = true
        };
        RemoteConfigFetchResult ssrfFetch = await provider.FetchAsync(ssrfTarget, null, "waip-config.json", ct);
        Assert.False(ssrfFetch.Succeeded);
        Assert.Equal("SSRF_BLOCKED", ssrfFetch.StatusCode);

        // 2. HTTP 302 Redirect refused as SSRF_BLOCKED
        SyncTargetConfig redirectTarget = SyncTargetConfig.Empty with
        {
            Provider = SyncProviderKind.WebDav,
            WebDavEndpointUrl = "https://dav.example.com/redirect/"
        };
        RemoteConfigFetchResult redirectFetch = await provider.FetchAsync(redirectTarget, null, "waip-config.json", ct);
        Assert.False(redirectFetch.Succeeded);
        Assert.Equal("SSRF_BLOCKED", redirectFetch.StatusCode);

        // 3. 404 returns Succeeded=true, Exists=false; PUT sends per-request Basic Auth & If-Match
        SyncTargetConfig okTarget = SyncTargetConfig.Empty with
        {
            Provider = SyncProviderKind.WebDav,
            WebDavEndpointUrl = "https://dav.example.com/waip/",
            WebDavUsername = "alice"
        };
        var secret = new SyncSecret(SyncSecretKind.WebDavPassword, "s3cr3t");

        RemoteConfigFetchResult notFound = await provider.FetchAsync(okTarget, secret, "waip-config.json", ct);
        Assert.True(notFound.Succeeded);
        Assert.False(notFound.Exists);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:s3cr3t")), capturedAuth);

        RemoteConfigPushResult putRes = await provider.PushAsync(okTarget, secret, "waip-config.json", "{}", "\"etag-old\"", ct);
        Assert.True(putRes.Succeeded);
        Assert.Equal("\"etag-new\"", putRes.NewEtag);
        Assert.Equal("\"etag-old\"", capturedIfMatch);
    }

    [Fact]
    public async Task WebDavAndGistProviders_DnsRebindingViaHardenedSyncHttpFactory_ReturnsSsrfBlockedStatus()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Func<bool, HttpClient> rebindingFactory = allowLan => HardenedSyncHttpFactory.Create(
            allowLan,
            dnsResolver: (_, _) => Task.FromResult(new[]
            {
                IPAddress.Parse("93.184.216.34"),
                IPAddress.Parse("fd00:ec2::254")
            }));

        var webDav = new WebDavSyncProvider(rebindingFactory);
        SyncTargetConfig webDavTarget = SyncTargetConfig.Empty with
        {
            Provider = SyncProviderKind.WebDav,
            WebDavEndpointUrl = "https://rebind-test.example/waip/",
            AllowPrivateLanWebDav = true
        };

        RemoteConfigFetchResult davFetch = await webDav.FetchAsync(webDavTarget, null, "waip-config.json", ct);
        Assert.False(davFetch.Succeeded);
        Assert.Equal("SSRF_BLOCKED", davFetch.StatusCode);

        var gist = new GitHubGistSyncProvider(rebindingFactory);
        SyncTargetConfig gistTarget = SyncTargetConfig.Empty with
        {
            Provider = SyncProviderKind.GitHubGist,
            GitHubGistId = "0123456789abcdef"
        };
        var pat = new SyncSecret(SyncSecretKind.GitHubGistPat, FakePat);

        RemoteConfigFetchResult gistFetch = await gist.FetchAsync(gistTarget, pat, "waip-config.json", ct);
        Assert.False(gistFetch.Succeeded);
        Assert.Equal("SSRF_BLOCKED", gistFetch.StatusCode);
    }

    [Fact]
    public async Task GitHubGistSyncProvider_ValidatesGistIdAuthRedirectsAndTruncation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        bool? allowPrivateLanSeen = null;

        var provider = new GitHubGistSyncProvider(allowPrivateLan =>
        {
            allowPrivateLanSeen = allowPrivateLan;
            return new HttpClient(new StubHttpMessageHandler(req =>
            {
                if (req.RequestUri!.AbsoluteUri.Contains("redirect1234", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.MovedPermanently);

                if (req.RequestUri.AbsoluteUri.Contains("truncated1234", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"id":"truncated1234","files":{"waip-config.json":{"content":"{}","truncated":true}}}""",
                            Encoding.UTF8,
                            "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(
                        """{"id":"createdgist123456","public":false,"updated_at":"2026-11-28T12:00:00Z"}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }));
        });

        Assert.True(GitHubGistSyncProvider.IsValidGistId("0123456789abcdef"));
        Assert.False(GitHubGistSyncProvider.IsValidGistId("../evil"));
        Assert.False(GitHubGistSyncProvider.IsValidGistId("short"));

        var pat = new SyncSecret(SyncSecretKind.GitHubGistPat, FakePat);

        // Missing PAT -> AUTH_MISSING
        RemoteConfigFetchResult noAuth = await provider.FetchAsync(SyncTargetConfig.Empty, null, "waip-config.json", ct);
        Assert.False(noAuth.Succeeded);
        Assert.Equal("AUTH_MISSING", noAuth.StatusCode);

        // Invalid Gist ID -> INVALID_GIST_ID
        RemoteConfigFetchResult badId = await provider.FetchAsync(
            SyncTargetConfig.Empty with { GitHubGistId = "../escape" }, pat, "waip-config.json", ct);
        Assert.False(badId.Succeeded);
        Assert.Equal("INVALID_GIST_ID", badId.StatusCode);

        // Redirect refused & private LAN always forced to false for GitHub API
        RemoteConfigFetchResult redirect = await provider.FetchAsync(
            SyncTargetConfig.Empty with { GitHubGistId = "redirect1234", AllowPrivateLanWebDav = true }, pat, "waip-config.json", ct);
        Assert.False(redirect.Succeeded);
        Assert.Equal("SSRF_BLOCKED", redirect.StatusCode);
        Assert.False(allowPrivateLanSeen);

        // Truncated gist file rejected cleanly
        RemoteConfigFetchResult trunc = await provider.FetchAsync(
            SyncTargetConfig.Empty with { GitHubGistId = "truncated1234" }, pat, "waip-config.json", ct);
        Assert.False(trunc.Succeeded);
        Assert.Equal("HTTP_ERROR", trunc.StatusCode);

        // Create new secret gist returns CreatedResourceId
        RemoteConfigPushResult created = await provider.PushAsync(
            SyncTargetConfig.Empty with { Provider = SyncProviderKind.GitHubGist }, pat, "waip-config.json", "{}", null, ct);
        Assert.True(created.Succeeded);
        Assert.Equal("createdgist123456", created.CreatedResourceId);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class InMemoryCredentialStore : ISecureCredentialStore
    {
        private SteamCredentials? _steam;
        private readonly Dictionary<SyncSecretKind, SyncSecret> _secrets = [];

        public Task<CredentialReadResult<SteamCredentials>> ReadSteamCredentialsAsync(CancellationToken ct)
            => Task.FromResult(_steam is null
                ? new CredentialReadResult<SteamCredentials>(CredentialReadStatus.NotFound, null)
                : new CredentialReadResult<SteamCredentials>(CredentialReadStatus.Found, _steam));

        public Task WriteSteamCredentialsAsync(SteamCredentials credentials, CancellationToken ct)
        {
            _steam = credentials;
            return Task.CompletedTask;
        }

        public Task DeleteSteamCredentialsAsync(CancellationToken ct)
        {
            _steam = null;
            return Task.CompletedTask;
        }

        public Task<CredentialReadResult<SyncSecret>> ReadSyncSecretAsync(SyncSecretKind kind, CancellationToken ct)
            => Task.FromResult(_secrets.TryGetValue(kind, out SyncSecret? s)
                ? new CredentialReadResult<SyncSecret>(CredentialReadStatus.Found, s)
                : new CredentialReadResult<SyncSecret>(CredentialReadStatus.NotFound, null));

        public Task WriteSyncSecretAsync(SyncSecret secret, CancellationToken ct)
        {
            _secrets[secret.Kind] = secret;
            return Task.CompletedTask;
        }

        public Task DeleteSyncSecretAsync(SyncSecretKind kind, CancellationToken ct)
        {
            _secrets.Remove(kind);
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryRemoteProvider : ISyncRemoteProvider
    {
        public string? StoredPayload { get; set; }
        public string? StoredEtag { get; set; }
        public string? LastFileName { get; private set; }
        public int PushCount { get; private set; }

        public Task<RemoteConfigFetchResult> FetchAsync(
            SyncTargetConfig target,
            SyncSecret? authSecret,
            string fileName,
            CancellationToken ct)
        {
            LastFileName = fileName;
            return Task.FromResult(StoredPayload is null
                ? new RemoteConfigFetchResult(true, false, null, null, "OK")
                : new RemoteConfigFetchResult(true, true, StoredPayload, StoredEtag, "OK"));
        }

        public Task<RemoteConfigPushResult> PushAsync(
            SyncTargetConfig target,
            SyncSecret? authSecret,
            string fileName,
            string payloadJson,
            string? expectedEtag,
            CancellationToken ct)
        {
            PushCount++;
            LastFileName = fileName;
            StoredPayload = payloadJson;
            StoredEtag = $"\"etag-{PushCount}\"";
            return Task.FromResult(new RemoteConfigPushResult(true, StoredEtag, null, "OK"));
        }

        public Task<SyncOperationResult> TestConnectionAsync(
            SyncTargetConfig target,
            SyncSecret? authSecret,
            CancellationToken ct)
            => Task.FromResult(new SyncOperationResult(true, "OK", 0, 0, 0));
    }
}
