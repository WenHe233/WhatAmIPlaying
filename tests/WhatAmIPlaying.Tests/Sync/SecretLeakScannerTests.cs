namespace WhatAmIPlaying.Tests.Sync;

using System.Text.Json;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Rules;
using WhatAmIPlaying.Core.Serialization;
using WhatAmIPlaying.Sync;
using Xunit;

public sealed class SecretLeakScannerTests
{
    private const string FakeJwt = "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiI3NjU2MTE5ODAxMjM0NTY3OCIsImV4cCI6MTg5MzQ1NjAwMH0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c";
    private const string FakeFineGrainedPat = "github_pat_11ABCDEFG0123456789_xyzABCDEFGHIJKLMNOPQRSTUVWXYZ012345";
    private const string FakeClassicPat = "ghp_1234567890abcdefghijklmnopqrstuvwxyzABCD";
    private const string FakeGitLabPat = "glpat-AbCdEfGhIjKlMnOpQrStUvWx";

    [Fact]
    public void Scan_CleanAppConfigAndEmptyInputs_PassesWithZeroHits()
    {
        Assert.False(SecretLeakScanner.Scan(null).HasLeaks);
        Assert.Empty(SecretLeakScanner.Scan(null).MatchedRuleIds);
        Assert.False(SecretLeakScanner.ContainsPotentialSecret(string.Empty));

        AppConfig cleanConfig = AppConfig.CreateDefault("zh-CN", "dev-1", new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero)) with
        {
            AllowedMediaSources = ["spotify.exe", "musicbee.exe", "com.netease.cloudmusic"],
            CustomRules =
            [
                new Rule(
                    RuleId: "rule-1",
                    Platform: PlatformKind.Windows,
                    TargetPlatformId: "starrail.exe",
                    Tier: PriorityTier.NonSteamGame,
                    TrackingMode: TrackingMode.ProcessLifetime,
                    DisplayTemplate: "崩坏：星穹铁道",
                    PathContains: "Star Rail",
                    WindowTitleRegex: "^Honkai: Star Rail$",
                    JvmMainTargetRegex: null,
                    AllowRawWindowTitle: false,
                    Enabled: true,
                    UpdatedAtUtc: new DateTimeOffset(2026, 11, 28, 11, 0, 0, TimeSpan.Zero))
            ],
            PresetOverrides =
            [
                new RuleOverride("preset-minecraft", true, "Minecraft", null, new DateTimeOffset(2026, 11, 28, 11, 30, 0, TimeSpan.Zero))
            ],
            DisabledPresetCategories = [PresetCategories.AnimeGame, PresetCategories.Dev]
        };

        string cleanJson = JsonSerializer.Serialize(cleanConfig, WaipConfigJsonContext.Default.AppConfig);
        SecretScanResult result = SecretLeakScanner.Scan(cleanJson);

        Assert.False(result.HasLeaks);
        Assert.Empty(result.MatchedRuleIds);
        Assert.False(SecretLeakScanner.ContainsPotentialSecret(cleanJson));
    }

    [Fact]
    public void Scan_DetectsJwtPattern()
    {
        SecretScanResult result = SecretLeakScanner.Scan($"{{\"note\":\"{FakeJwt}\"}}");

        Assert.True(result.HasLeaks);
        Assert.Equal([SecretLeakScanner.RuleJwt], result.MatchedRuleIds);
    }

    [Theory]
    [InlineData(FakeFineGrainedPat)]
    [InlineData(FakeClassicPat)]
    [InlineData("gho_1234567890abcdefghijklmnop")]
    [InlineData("ghu_1234567890abcdefghijklmnop")]
    [InlineData("ghs_1234567890abcdefghijklmnop")]
    [InlineData("ghr_1234567890abcdefghijklmnop")]
    [InlineData(FakeGitLabPat)]
    public void Scan_DetectsVcsPatPatterns(string pat)
    {
        SecretScanResult result = SecretLeakScanner.Scan($"{{\"displayTemplate\":\"{pat}\"}}");

        Assert.True(result.HasLeaks);
        Assert.Contains(SecretLeakScanner.RuleVcsPat, result.MatchedRuleIds);
    }

    [Theory]
    [InlineData("Basic YWxpY2U6c3VwZXJzZWNyZXRwYXNz")]
    [InlineData("basic YWxpY2U6c3VwZXJzZWNyZXRwYXNz")]
    [InlineData("Bearer superSecretTokenValue_1234567890")]
    [InlineData("bearer another.secret-token_9876543210")]
    public void Scan_DetectsHttpAuthHeaders(string authHeaderValue)
    {
        SecretScanResult result = SecretLeakScanner.Scan($"{{\"displayTemplate\":\"{authHeaderValue}\"}}");

        Assert.True(result.HasLeaks);
        Assert.Contains(SecretLeakScanner.RuleHttpAuth, result.MatchedRuleIds);
    }

    [Theory]
    [InlineData("https://alice:hunter2@dav.example.com/waip/config.json")]
    [InlineData("http://user:pass123@nas.local/dav")]
    public void Scan_DetectsUrlEmbeddedCredentials(string urlWithCreds)
    {
        SecretScanResult result = SecretLeakScanner.Scan($"{{\"displayTemplate\":\"{urlWithCreds}\"}}");

        Assert.True(result.HasLeaks);
        Assert.Contains(SecretLeakScanner.RuleUrlCreds, result.MatchedRuleIds);
    }

    [Theory]
    [InlineData("\"refreshToken\": \"x\"")]
    [InlineData("\"refresh_token\": \"x\"")]
    [InlineData("\"accessToken\": \"x\"")]
    [InlineData("\"access_token\": \"x\"")]
    [InlineData("\"loginId\": 12345")]
    [InlineData("\"machineId\": \"AQID\"")]
    [InlineData("\"deviceTag\": 421")]
    [InlineData("\"steamId64\": 76561198012345678")]
    [InlineData("\"steam_id\": \"76561198012345678\"")]
    [InlineData("\"password\": \"secret\"")]
    [InlineData("\"client_secret\": \"secret\"")]
    [InlineData("\"webdavUrl\": \"https://dav.example.com\"")]
    [InlineData("\"webDavEndpointUrl\": \"https://dav.example.com\"")]
    [InlineData("\"gistId\": \"abc12345\"")]
    [InlineData("\"gitHubGistId\": \"abc12345\"")]
    [InlineData("\"e2ePassphrase\": \"phrase\"")]
    public void Scan_DetectsForbiddenJsonKeys(string jsonFragment)
    {
        SecretScanResult result = SecretLeakScanner.Scan("{" + jsonFragment + "}");

        Assert.True(result.HasLeaks);
        Assert.Contains(SecretLeakScanner.RuleForbiddenKeys, result.MatchedRuleIds);
    }

    [Theory]
    [InlineData(@"C:\Users\Alice\AppData\Local\Game\game.exe")]
    [InlineData(@"C:\\Users\\Alice\\Games\\game.exe")]
    [InlineData("D:/Users/Bob/Documents/game.exe")]
    [InlineData("/home/bob/.local/share/game")]
    [InlineData("/tmp/hsperfdata_alice/12345")]
    [InlineData("hsperfdata_charlie")]
    public void Scan_DetectsLocalPathsAcrossWindowsLinuxAndHsperfdata(string localPath)
    {
        SecretScanResult result = SecretLeakScanner.Scan($"{{\"pathContains\":\"{localPath}\"}}");

        Assert.True(result.HasLeaks);
        Assert.Contains(SecretLeakScanner.RuleLocalPaths, result.MatchedRuleIds);
    }

    [Fact]
    public void Scan_AndSecretLeakBlockedException_TriggerAll6RulesAndNeverEchoSecretValues()
    {
        const string authSecret = "Basic YWxpY2U6c3VwZXJzZWNyZXRwYXNz";
        const string urlSecret = "https://alice:TopSecret99@dav.example.com/waip";
        const string userPath = @"C:\\Users\\SecretUsername\\Games";

        string poisonedPayload = $$"""
            {
              "refreshToken": "{{FakeJwt}}",
              "pat": "{{FakeFineGrainedPat}}",
              "hdr": "{{authSecret}}",
              "url": "{{urlSecret}}",
              "path": "{{userPath}}"
            }
            """;

        SecretScanResult result = SecretLeakScanner.Scan(poisonedPayload);

        Assert.True(result.HasLeaks);
        Assert.Equal(6, result.MatchedRuleIds.Count);
        Assert.Contains(SecretLeakScanner.RuleJwt, result.MatchedRuleIds);
        Assert.Contains(SecretLeakScanner.RuleVcsPat, result.MatchedRuleIds);
        Assert.Contains(SecretLeakScanner.RuleHttpAuth, result.MatchedRuleIds);
        Assert.Contains(SecretLeakScanner.RuleUrlCreds, result.MatchedRuleIds);
        Assert.Contains(SecretLeakScanner.RuleForbiddenKeys, result.MatchedRuleIds);
        Assert.Contains(SecretLeakScanner.RuleLocalPaths, result.MatchedRuleIds);

        var ex = new SecretLeakBlockedException(result.MatchedRuleIds);
        Assert.Equal("BLOCKED_SECRET_LEAK", ex.StatusCode);

        string combinedOutput = string.Join('|', result.MatchedRuleIds) + "|" + ex.Message;
        Assert.DoesNotContain(FakeJwt, combinedOutput, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeFineGrainedPat, combinedOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("YWxpY2U6c3VwZXJzZWNyZXRwYXNz", combinedOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("TopSecret99", combinedOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("SecretUsername", combinedOutput, StringComparison.Ordinal);
    }
}
