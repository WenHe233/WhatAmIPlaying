namespace WhatAmIPlaying.Tests;

using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using WhatAmIPlaying.Core.Arbitration;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.Core.Serialization;
using Xunit;

public sealed class LogSanitizerAndSecretTests
{
    private const string FakeJwt = "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiI3NjU2MTE5ODAxMjM0NTY3OCJ9.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c";
    private const string FakeFineGrainedPat = "github_pat_11ABCDEFG0123456789_xyzABCDEFGHIJKLMNOPQRSTUVWXYZ012345";
    private const string FakeClassicPat = "ghp_1234567890abcdefghijklmnopqrstuvwxyzABCD";
    private const string FakePassphrase = "CorrectHorseBatteryStaple!2026";
    private const ulong FakeSteamId = 76561198012345678UL;

    [Fact]
    public void SecretAndAuthRecords_ToString_NeverExposesSensitiveFields()
    {
        var steamCreds = new SteamCredentials(
            AccountId: "steam:acct1",
            AccountName: "player_one",
            SteamId64: FakeSteamId,
            RefreshToken: FakeJwt,
            ExpiresAtUnixSec: 1893456000);

        string steamCredsStr = steamCreds.ToString();
        Assert.DoesNotContain(FakeJwt, steamCredsStr, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeSteamId.ToString(), steamCredsStr, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", steamCredsStr, StringComparison.Ordinal);

        foreach (SyncSecretKind kind in Enum.GetValues<SyncSecretKind>())
        {
            var secret = new SyncSecret(kind, FakeFineGrainedPat);
            string s = secret.ToString();
            Assert.DoesNotContain(FakeFineGrainedPat, s, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", s, StringComparison.Ordinal);
        }

        var vault = new SecureVaultDocument(
            SecureVaultDocument.CurrentVaultSchemaVersion,
            steamCreds,
            [new SyncSecret(SyncSecretKind.E2ePassphrase, FakePassphrase)]);
        string vaultStr = vault.ToString();
        Assert.DoesNotContain(FakeJwt, vaultStr, StringComparison.Ordinal);
        Assert.DoesNotContain(FakePassphrase, vaultStr, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeSteamId.ToString(), vaultStr, StringComparison.Ordinal);

        var confirmed = new AuthProgress.Confirmed(steamCreds);
        string confirmedStr = confirmed.ToString();
        Assert.DoesNotContain(FakeJwt, confirmedStr, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeSteamId.ToString(), confirmedStr, StringComparison.Ordinal);

        var rotated = new SteamSessionEvent.RefreshTokenRotated(FakeJwt, 1900000000);
        string rotatedStr = rotated.ToString();
        Assert.DoesNotContain(FakeJwt, rotatedStr, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", rotatedStr, StringComparison.Ordinal);

        char[] passwordBuf = "MyUltraSecretPassword!".ToCharArray();
        var ipcLogin = new IpcCredentialLoginPayload("secret_user", passwordBuf);
        string ipcLoginStr = ipcLogin.ToString();
        Assert.DoesNotContain("secret_user", ipcLoginStr, StringComparison.Ordinal);
        Assert.DoesNotContain("MyUltraSecretPassword!", ipcLoginStr, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", ipcLoginStr, StringComparison.Ordinal);
        ipcLogin.ClearPassword();
        Assert.All(passwordBuf, c => Assert.Equal('\0', c));

        var challengeReply = new SubmitAuthChallengeCodeRequest("chg-123", "A1B2C");
        string challengeStr = challengeReply.ToString();
        Assert.DoesNotContain("A1B2C", challengeStr, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", challengeStr, StringComparison.Ordinal);

        var profile = new AccountProfile("steam:1", "player_one", FakeSteamId, "Player One", DateTimeOffset.UtcNow);
        Assert.DoesNotContain(FakeSteamId.ToString(), profile.ToString(), StringComparison.Ordinal);

        var identity = new DeviceIdentity(
            Guid.NewGuid(),
            LoginId: 0x12345678u,
            MachineId: [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20],
            DeviceTag: 0x1A5,
            MachineName: "WhatAmIPlaying (Windows)",
            MachineBindingHash: "deadbeefcafebabe1234567890");
        string idStr = identity.ToString();
        Assert.DoesNotContain("deadbeefcafebabe", idStr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("305419896", idStr, StringComparison.Ordinal);
    }

    [Fact]
    public void ScrubForExport_RedactsSecretsUrlsIdsIpsAndPaths_WhilePreservingAllowlistedPublicUrls()
    {
        string raw = string.Join('\n',
            $"jwt={FakeJwt}",
            $"pat1={FakeFineGrainedPat}",
            $"pat2={FakeClassicPat}",
            "hdr1=Authorization: Bearer abcdefghijklmnop123456",
            "hdr2=Basic YWxpY2U6c3VwZXJzZWNyZXRwYXNz",
            "hdr3=Bearer mySecretTokenValue987654321",
            "credUrl=https://alice:hunter2@dav.private-nas.example/waip/config.json",
            "gistBare=gist.github.com/alice/0123456789abcdef0123456789abcdef",
            "gistFull=https://gist.github.com/alice/abcdef0123456789abcdef0123456789",
            "webdav=https://nas.home.example/remote.php/dav/files/alice/waip-config.json",
            "allowSteam=https://api.steampowered.com/ISteamUser/GetPlayerSummaries/v2/",
            "allowRepo=https://github.com/WhatAmIPlaying/WhatAmIPlaying/releases/latest",
            $"steamId={FakeSteamId}",
            "ipv4=192.168.1.42",
            "ipv6Full=2001:0db8:85a3:0000:0000:8a2e:0370:7334",
            "ipv6Loop=::1",
            "ipv6Compressed=2001:db8::42",
            "ipv6LinkLocal=fe80::a1b2",
            "ipv6Imds=fd00:ec2::254",
            "ipv6Mapped=::ffff:127.0.0.1",
            @"winPath=C:\Users\Alice\AppData\Local\WhatAmIPlaying\local-device.json",
            "linuxPath=/home/bob/.config/waip/config.json",
            "jvmPerf=/tmp/hsperfdata_alice/12345");

        string scrubbed = LogSanitizer.ScrubForExport(raw);

        // Secrets & private data MUST be completely absent
        Assert.DoesNotContain(FakeJwt, scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeFineGrainedPat, scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeClassicPat, scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("YWxpY2U6c3VwZXJzZWNyZXRwYXNz", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("mySecretTokenValue987654321", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("alice:hunter2", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("0123456789abcdef0123456789abcdef", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("abcdef0123456789abcdef0123456789", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("nas.home.example", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeSteamId.ToString(), scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("192.168.1.42", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("2001:0db8:85a3", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("::1", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("2001:db8", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("fe80::a1b2", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("fd00:ec2::254", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("::ffff:", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("127.0.0.1", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\Users\Alice", scrubbed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/home/bob", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("hsperfdata_alice", scrubbed, StringComparison.Ordinal);

        // Redaction markers present
        Assert.Contains("[REDACTED_JWT]", scrubbed, StringComparison.Ordinal);
        Assert.Contains("[REDACTED_TOKEN]", scrubbed, StringComparison.Ordinal);
        Assert.Contains("[REDACTED_AUTH]", scrubbed, StringComparison.Ordinal);
        Assert.Contains("[REDACTED_GIST]", scrubbed, StringComparison.Ordinal);
        Assert.Contains("https://[REDACTED_HOST]/...", scrubbed, StringComparison.Ordinal);
        Assert.Contains("[REDACTED_STEAMID]", scrubbed, StringComparison.Ordinal);
        Assert.Contains("[REDACTED_IP]", scrubbed, StringComparison.Ordinal);
        Assert.Contains("[REDACTED_USER_PATH]", scrubbed, StringComparison.Ordinal);

        // Allowlisted public URLs MUST be preserved!
        Assert.Contains("https://api.steampowered.com/ISteamUser/GetPlayerSummaries/v2/", scrubbed, StringComparison.Ordinal);
        Assert.Contains("https://github.com/WhatAmIPlaying/WhatAmIPlaying/releases/latest", scrubbed, StringComparison.Ordinal);
    }

    [Fact]
    public void SummarizePrivateText_AndDiagnosticRingBuffer_PreservesTimestampsAndRedactsContent()
    {
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 11, 28, 15, 42, 43, TimeSpan.Zero));
        string summary1 = LogSanitizer.SummarizePrivateText(PriorityTier.Media, "🎵 Secret Song - Artist");
        string summary2 = LogSanitizer.SummarizePrivateText(PriorityTier.Media, "🎵 Secret Song - Artist");

        Assert.Equal(summary1, summary2);
        Assert.DoesNotContain("Secret Song", summary1, StringComparison.Ordinal);
        Assert.StartsWith("<redacted:tier=1,len=", summary1, StringComparison.Ordinal);

        var ring = new DiagnosticRingBuffer(fakeTime, capacity: 3);
        ring.Record(DiagnosticLevel.Info, "Auth", "E1", $"token={FakeClassicPat}");
        ring.Record(DiagnosticLevel.Info, "Sync", "E2", "url=https://nas.private.local/dav/file.json");
        ring.Record(DiagnosticLevel.Warning, "Rules", "E3", "msg3", summary1);
        ring.Record(DiagnosticLevel.Error, "FSM", "E4", $"user=C:\\Users\\Bob\\file steam={FakeSteamId}");

        var snapshot = ring.Snapshot();
        Assert.Equal(3, snapshot.Count);
        Assert.Equal("E2", snapshot[0].EventCode);
        Assert.Equal("E4", snapshot[2].EventCode);

        string report = ring.BuildSanitizedReport("1.0.0", PlatformKind.Windows, MatchExplanation.Initial);
        Assert.DoesNotContain("nas.private.local", report, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeSteamId.ToString(), report, StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\Users\Bob", report, StringComparison.OrdinalIgnoreCase);
        // ISO-8601 timestamp MUST NOT be corrupted by IPv6 regex!
        Assert.Contains("2026-11-28T15:42:43", report, StringComparison.Ordinal);

        // Full 500-event ring buffer report scrubs cleanly without RegexMatchTimeoutException ([#138]).
        var fullRing = new DiagnosticRingBuffer(fakeTime, capacity: DiagnosticRingBuffer.DefaultCapacity);
        for (int i = 0; i < DiagnosticRingBuffer.DefaultCapacity; i++)
        {
            fullRing.Record(
                DiagnosticLevel.Info,
                "Steam",
                "STEAM_DIR_FETCH_OK",
                $"Loaded 120 Steam CM server candidates (seq={i}, url=https://api.steampowered.com/ISteamDirectory/GetCMListForConnect/v1/).");
        }

        string largeReport = fullRing.BuildSanitizedReport("0.1.0", PlatformKind.Android, MatchExplanation.Initial);
        Assert.Contains("STEAM_DIR_FETCH_OK", largeReport, StringComparison.Ordinal);
        Assert.DoesNotContain("[REDACTED_SCRUB_TIMEOUT]", largeReport, StringComparison.Ordinal);
    }

    [Fact]
    public void StjAotJsonContexts_RoundtripPolymorphicUiAuthProgressAndSecureVaultDocument_P0_3()
    {
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var profile = new AccountProfile("steam:1", "player_one", FakeSteamId, "Player One", now.AddDays(180));

        UiAuthProgress[] variants =
        [
            new UiAuthProgress.Connecting(),
            new UiAuthProgress.QrCodeReady("https://s.team/q/1/123456", now.AddSeconds(30)),
            new UiAuthProgress.WaitingForChallenge("chg-42", AuthChallengeKind.DeviceTotpCode, "p***@example.com", true),
            new UiAuthProgress.Confirmed(profile),
            new UiAuthProgress.Failed("AUTH_EXPIRED", IsExpiredOrCancelled: true)
        ];

        string[] expectedDiscriminators = ["connecting", "qrReady", "challenge", "confirmed", "failed"];

        for (int i = 0; i < variants.Length; i++)
        {
            string json = JsonSerializer.Serialize(variants[i], WaipIpcJsonContext.Default.UiAuthProgress);
            Assert.Contains($"\"$type\":\"{expectedDiscriminators[i]}\"", json, StringComparison.Ordinal);

            UiAuthProgress? roundtripped = JsonSerializer.Deserialize(json, WaipIpcJsonContext.Default.UiAuthProgress);
            Assert.NotNull(roundtripped);
            Assert.Equal(variants[i].GetType(), roundtripped.GetType());
            Assert.Equal(variants[i], roundtripped);
        }

        // SecureVaultDocument roundtrip via WaipSecretJsonContext
        var vaultDoc = new SecureVaultDocument(
            VaultSchemaVersion: SecureVaultDocument.CurrentVaultSchemaVersion,
            Steam: new SteamCredentials("steam:1", "player_one", FakeSteamId, FakeJwt, 1893456000),
            SyncSecrets:
            [
                new SyncSecret(SyncSecretKind.WebDavPassword, "dav-pass-123"),
                new SyncSecret(SyncSecretKind.GitHubGistPat, FakeFineGrainedPat),
                new SyncSecret(SyncSecretKind.E2ePassphrase, FakePassphrase)
            ]);

        string vaultJson = JsonSerializer.Serialize(vaultDoc, WaipSecretJsonContext.Default.SecureVaultDocument);
        SecureVaultDocument? restoredVault = JsonSerializer.Deserialize(vaultJson, WaipSecretJsonContext.Default.SecureVaultDocument);

        Assert.NotNull(restoredVault);
        Assert.Equal(vaultDoc.VaultSchemaVersion, restoredVault.VaultSchemaVersion);
        Assert.Equal(vaultDoc.Steam, restoredVault.Steam);
        Assert.Equal(3, restoredVault.SyncSecrets.Count);
        Assert.Equal(vaultDoc.SyncSecrets, restoredVault.SyncSecrets);

        // Verify all 5 IPC request DTOs + LocalDeviceConfig ([P1-7]) roundtrip via source-gen contexts
        var quickAdd = new QuickAddRuleRequest("starrail.exe", "Honkai: Star Rail", PriorityTier.NonSteamGame);
        Assert.Equal(quickAdd, JsonSerializer.Deserialize(
            JsonSerializer.Serialize(quickAdd, WaipIpcJsonContext.Default.QuickAddRuleRequest),
            WaipIpcJsonContext.Default.QuickAddRuleRequest));

        var pauseReq = new SetPrivacyPauseRequest(TimeSpan.FromMinutes(30), true);
        Assert.Equal(pauseReq, JsonSerializer.Deserialize(
            JsonSerializer.Serialize(pauseReq, WaipIpcJsonContext.Default.SetPrivacyPauseRequest),
            WaipIpcJsonContext.Default.SetPrivacyPauseRequest));

        var submitReq = new SubmitAuthChallengeCodeRequest("chg-42", "54321");
        Assert.Equal(submitReq, JsonSerializer.Deserialize(
            JsonSerializer.Serialize(submitReq, WaipIpcJsonContext.Default.SubmitAuthChallengeCodeRequest),
            WaipIpcJsonContext.Default.SubmitAuthChallengeCodeRequest));

        var localCfg = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Windows)) with
        {
            EnableNetEaseFallback = true,
            EnableFoobar2000Fallback = true,
            EnableLxMusicFallback = true,
            LastWindowBounds = new WindowBounds(100, 120, 1280, 720)
        };
        string localJson = JsonSerializer.Serialize(localCfg, WaipLocalDeviceJsonContext.Default.LocalDeviceConfig);
        LocalDeviceConfig? restoredLocal = JsonSerializer.Deserialize(localJson, WaipLocalDeviceJsonContext.Default.LocalDeviceConfig);
        Assert.NotNull(restoredLocal);
        Assert.True(restoredLocal.EnableNetEaseFallback);
        Assert.True(restoredLocal.EnableFoobar2000Fallback);
        Assert.True(restoredLocal.EnableLxMusicFallback);
        Assert.Equal(new WindowBounds(100, 120, 1280, 720), restoredLocal.LastWindowBounds);
    }
}
