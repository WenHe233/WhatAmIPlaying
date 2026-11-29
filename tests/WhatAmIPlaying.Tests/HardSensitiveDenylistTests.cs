namespace WhatAmIPlaying.Tests;

using Microsoft.Extensions.Time.Testing;
using WhatAmIPlaying.Core.Arbitration;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Rules;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.Tests.Arbitration;
using Xunit;

public sealed class HardSensitiveDenylistTests
{
    [Fact]
    public void StrictLowercaseInvariant_CiGuard_AcrossAllDenylistsBrowsersMediaAnd338Presets()
    {
        AssertAllLowercase(HardSensitiveDenylist.AndroidBlockedPackages, nameof(HardSensitiveDenylist.AndroidBlockedPackages));
        AssertAllLowercase(HardSensitiveDenylist.AndroidCallDialerPackages, nameof(HardSensitiveDenylist.AndroidCallDialerPackages));
        AssertAllLowercase(HardSensitiveDenylist.WindowsBlockedExecutables, nameof(HardSensitiveDenylist.WindowsBlockedExecutables));
        AssertAllLowercase(HardSensitiveDenylist.WindowsSessionLockExecutables, nameof(HardSensitiveDenylist.WindowsSessionLockExecutables));

        Assert.Equal(26, LauncherIgnoreList.Set.Count);
        AssertAllLowercase(LauncherIgnoreList.Set, nameof(LauncherIgnoreList));

        Assert.Equal(32, KnownBrowserExecutables.Set.Count);
        AssertAllLowercase(KnownBrowserExecutables.Set, nameof(KnownBrowserExecutables));

        Assert.NotEmpty(CuratedMediaPlayers.Set);
        AssertAllLowercase(CuratedMediaPlayers.Set, nameof(CuratedMediaPlayers));

        Assert.Equal(338, PresetCatalog.BuiltIn.Count);
        var seenPresetIds = new HashSet<string>(StringComparer.Ordinal);
        var categoryCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var byPlatformAndTarget = new Dictionary<(PlatformKind Platform, string TargetPlatformId), List<PresetRule>>();
        var regexCompiler = new SafeRegexCompiler();

        foreach (PresetRule preset in PresetCatalog.BuiltIn)
        {
            Assert.True(seenPresetIds.Add(preset.PresetId), $"Duplicate presetId '{preset.PresetId}'.");
            Assert.False(string.IsNullOrWhiteSpace(preset.TargetPlatformId));
            Assert.Equal(preset.TargetPlatformId.ToLowerInvariant(), preset.TargetPlatformId);
            Assert.False(
                HardSensitiveDenylist.IsBlockedApp(preset.Platform, preset.TargetPlatformId),
                $"Preset '{preset.PresetId}' conflicts with HardSensitiveDenylist.");
            Assert.False(
                LauncherIgnoreList.Contains(preset.TargetPlatformId),
                $"Preset '{preset.PresetId}' conflicts with LauncherIgnoreList.");
            Assert.False(
                KnownBrowserExecutables.Contains(preset.TargetPlatformId),
                $"Preset '{preset.PresetId}' conflicts with KnownBrowserExecutables.");

            if (preset.PathContains is not null)
                Assert.Equal(preset.PathContains.ToLowerInvariant(), preset.PathContains);

            if (!string.IsNullOrEmpty(preset.JvmMainTargetRegex))
            {
                var (compiled, err, msg) = regexCompiler.TryCompile(preset.JvmMainTargetRegex);
                Assert.True(compiled is not null, $"Preset '{preset.PresetId}' JvmMainTargetRegex failed: {err} ({msg})");
            }

            Assert.False(string.IsNullOrWhiteSpace(preset.Category));
            Assert.Equal(PresetCategories.Normalize(preset.Category), preset.Category);
            Assert.True(PresetCategories.IsKnown(preset.Category), $"Unknown preset category '{preset.Category}'.");
            Assert.NotEmpty(preset.DisplayNameI18n);

            categoryCounts[preset.Category] = categoryCounts.GetValueOrDefault(preset.Category) + 1;

            var key = (preset.Platform, preset.TargetPlatformId);
            if (!byPlatformAndTarget.TryGetValue(key, out List<PresetRule>? group))
            {
                group = [];
                byPlatformAndTarget[key] = group;
            }
            group.Add(preset);
        }

        Assert.Equal(PresetCategories.OrderedAll.Count, categoryCounts.Count);
        foreach (string category in PresetCategories.OrderedAll)
        {
            Assert.True(
                categoryCounts.TryGetValue(category, out int count) && count > 0,
                $"Expected built-in presets for category '{category}'.");
        }

        Assert.Equal(169, categoryCounts[PresetCategories.AnimeGame]);

        foreach (KeyValuePair<(PlatformKind Platform, string TargetPlatformId), List<PresetRule>> kv in byPlatformAndTarget)
        {
            if (kv.Value.Count <= 1)
                continue;

            var distinctPaths = new HashSet<string>(StringComparer.Ordinal);
            foreach (PresetRule duplicate in kv.Value)
            {
                Assert.False(
                    string.IsNullOrWhiteSpace(duplicate.PathContains),
                    $"Duplicate ({kv.Key.Platform}, {kv.Key.TargetPlatformId}) preset '{duplicate.PresetId}' must specify PathContains.");
                string normalizedPath = duplicate.PathContains.Replace('\\', '/');
                Assert.True(
                    distinctPaths.Add(normalizedPath),
                    $"Duplicate ({kv.Key.Platform}, {kv.Key.TargetPlatformId}) presets share PathContains '{duplicate.PathContains}'.");
            }
        }
    }

    [Theory]
    [InlineData("com.eg.android.alipaygphone")]
    [InlineData("Com.Eg.Android.AlipayGphone")] // Mixed-case P0-6 regression guard
    [InlineData("com.bankcomm.bankcomm")]
    [InlineData("com.bankcomm.Bankcomm")]       // Mixed-case P0-6 regression guard
    [InlineData("com.google.android.apps.walletnfcrel")]
    [InlineData("com.samsung.android.spay")]
    [InlineData("com.android.incallui")]
    [InlineData("com.google.android.dialer")]
    [InlineData("com.samsung.android.incallui")]
    [InlineData("com.android.phone")]
    [InlineData("com.android.server.telecom")]
    [InlineData("com.miui.voip")]
    [InlineData("com.example.bank.mobile")]     // Android package heuristic
    [InlineData("com.example.banking.app")]     // Android package heuristic
    [InlineData("com.acme.walletplus")]         // Android package heuristic
    [InlineData("org.demo.authenticator")]      // Android package heuristic
    public void IsBlockedApp_Android_BlocksBankingWalletPayDialerAndHeuristics(string packageName)
    {
        Assert.True(HardSensitiveDenylist.IsBlockedApp(PlatformKind.Android, packageName));
    }

    [Theory]
    [InlineData("com.android.incallui")]
    [InlineData("com.android.dialer")]
    [InlineData("com.google.android.dialer")]
    [InlineData("com.samsung.android.incallui")]
    [InlineData("com.samsung.android.dialer")]
    [InlineData("com.miui.incallui")]
    [InlineData("com.oplus.dialer")]
    [InlineData("com.coloros.incallui")]
    [InlineData("com.vivo.dialer")]
    [InlineData("com.huawei.contacts")]
    [InlineData("com.android.phone")]
    [InlineData("com.android.server.telecom")]
    [InlineData("com.miui.voip")]
    public void IsCallOrDialerPackage_MatchesAllDialerAndInCallUiPackages(string packageName)
    {
        Assert.True(HardSensitiveDenylist.IsCallOrDialerPackage(packageName));
        Assert.True(HardSensitiveDenylist.IsCallOrDialerPackage(packageName.ToUpperInvariant()));
        Assert.True(HardSensitiveDenylist.IsBlockedApp(PlatformKind.Android, packageName));
    }

    [Theory]
    [InlineData("com.android.chrome")]
    [InlineData("org.mozilla.firefox")]
    [InlineData("com.microsoft.emmx")]
    [InlineData("com.brave.browser")]
    [InlineData("com.opera.browser")]
    [InlineData("com.sec.android.app.sbrowser")]
    [InlineData("com.android.browser")]
    [InlineData("com.mi.globalbrowser")]
    [InlineData("mark.via")]
    [InlineData("com.quark.browser")]
    [InlineData("com.ucmobile")]
    [InlineData("com.kiwibrowser.browser")]
    public void KnownBrowserExecutables_IncludesCommonAndroidBrowsers(string packageName)
    {
        Assert.True(KnownBrowserExecutables.Contains(packageName));
        Assert.True(KnownBrowserExecutables.Contains(packageName.ToUpperInvariant()));
    }

    [Theory]
    [InlineData("chrome_proxy.exe")]
    [InlineData("msedge_proxy.exe")]
    [InlineData("msedgewebview2.exe")]
    [InlineData("opera_gx.exe")]
    [InlineData("arc.exe")]
    [InlineData("zen.exe")]
    [InlineData("floorp.exe")]
    [InlineData("librewolf.exe")]
    [InlineData("waterfox.exe")]
    [InlineData("thorium.exe")]
    [InlineData("qqbrowser.exe")]
    [InlineData("360chrome.exe")]
    [InlineData("360se.exe")]
    [InlineData("quark.exe")]
    [InlineData("brave.exe")]
    [InlineData("vivaldi.exe")]
    public void KnownBrowserExecutables_IncludesPwasAndBrowserForks(string exeName)
    {
        Assert.True(KnownBrowserExecutables.Contains(exeName));
        Assert.True(KnownBrowserExecutables.Contains(exeName.ToUpperInvariant()));
    }

    [Theory]
    [InlineData("YouTube - Incognito")]
    [InlineData("Bing - InPrivate")]
    [InlineData("Firefox Private Browsing")]
    [InlineData("新标签页 - 无痕浏览")]
    [InlineData("隐私模式 - 浏览器")]
    [InlineData("無痕視窗")]
    [InlineData("隱私瀏覽")]
    [InlineData("隐身窗口")]
    [InlineData("小号窗口 - 360")]
    [InlineData("シークレット モード")]
    [InlineData("プライベート ブラウズ")]
    [InlineData("시크릿 창")]
    [InlineData("사생활 보호 모드")]
    [InlineData("Navigation privée - Firefox")]
    [InlineData("Modo Incógnito")]
    [InlineData("Инкогнито - Chrome")]
    [InlineData("Privatmodus - Vivaldi")]
    [InlineData("Inbox - Gmail")]
    [InlineData("网上银行 - 个人网银")]
    [InlineData("支付宝收银台")]
    [InlineData("微信支付")]
    [InlineData("1Password Vault")]
    public void ContainsSensitiveTitle_DetectsCjkAndEuropeanIncognitoAndBankingTitles(string title)
    {
        Assert.True(HardSensitiveDenylist.ContainsSensitiveTitle(title));
    }

    [Fact]
    public void SensitiveWindowTitle_AppliesToNonBrowserApps_RedactingRawTitleAndBlockingRegex()
    {
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var engine = new RuleEngine(fakeTime);

        var rawTitleRule = new Rule(
            RuleId: "notepad-raw",
            Platform: PlatformKind.Windows,
            TargetPlatformId: "notepad.exe",
            Tier: PriorityTier.WhitelistedApp,
            TrackingMode: TrackingMode.ForegroundOnly,
            DisplayTemplate: "Editing {title}",
            PathContains: null,
            WindowTitleRegex: null,
            JvmMainTargetRegex: null,
            AllowRawWindowTitle: true,
            Enabled: true,
            UpdatedAtUtc: fakeTime.GetUtcNow());

        var config = AppConfig.CreateDefault(nowUtc: fakeTime.GetUtcNow()) with { CustomRules = [rawTitleRule] };
        var local = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Windows));

        // Non-browser app with sensitive title (CJK incognito / webmail / EU privatmodus)
        var sensitiveNotepad = new ObservedApp(
            PlatformId: "notepad.exe",
            DisplayLabel: "Notepad",
            WindowTitle: "notes - Gmail - Privatmodus - 无痕",
            PathHintNormalized: null,
            JvmMainTarget: null,
            IsForeground: true,
            IsVisibleSplitScreen: false,
            IsFullscreen: false,
            IsAudioActive: false,
            ProcessKey: 55);

        var snap = new ActivitySnapshot(
            fakeTime.GetUtcNow(), fakeTime.GetTimestamp(), PlatformKind.Windows,
            sensitiveNotepad, [sensitiveNotepad], TransientInterruptionKind.None);

        var result = engine.Evaluate(snap, null, IdleState.CreateActive(fakeTime.GetTimestamp()),
            PrivacyPauseState.Inactive, config, local, presets: []);

        // Non-browser raw {title} MUST be stripped (not leaked!)
        Assert.NotNull(result.Candidate);
        Assert.Equal("Editing", result.Candidate.DisplayText);
        Assert.DoesNotContain("Gmail", result.Candidate.DisplayText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Privatmodus", result.Candidate.DisplayText, StringComparison.OrdinalIgnoreCase);

        // And when a non-browser rule requires WindowTitleRegex, sensitive title MUST block matching!
        var regexRule = rawTitleRule with { WindowTitleRegex = "notes - (.+)", DisplayTemplate = "Note: {1}" };
        var configWithRegex = config with { CustomRules = [regexRule] };
        var regexResult = engine.Evaluate(snap, null, IdleState.CreateActive(fakeTime.GetTimestamp()),
            PrivacyPauseState.Inactive, configWithRegex, local, presets: []);

        Assert.Null(regexResult.Candidate);
        Assert.Equal(RuleVerdictKind.BlockedBySensitiveTitle, regexResult.Explanation.Verdict);
    }

    [Fact]
    public void Foreground1Password_DoesNotKillBackgroundProcessLifetimeGame_P2_5()
    {
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var engine = new RuleEngine(fakeTime);

        var config = AppConfig.CreateDefault(broadcastLanguage: "en-US", nowUtc: fakeTime.GetUtcNow());
        var local = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Windows));

        var onePasswordFg = new ObservedApp(
            PlatformId: "1password.exe",
            DisplayLabel: "1Password",
            WindowTitle: "1Password Vault",
            PathHintNormalized: null,
            JvmMainTarget: null,
            IsForeground: true,
            IsVisibleSplitScreen: false,
            IsFullscreen: false,
            IsAudioActive: false,
            ProcessKey: 9001);

        var genshinBg = new ObservedApp(
            PlatformId: "genshinimpact.exe",
            DisplayLabel: "Genshin Impact",
            WindowTitle: "Genshin Impact",
            PathHintNormalized: null,
            JvmMainTarget: null,
            IsForeground: false,
            IsVisibleSplitScreen: false,
            IsFullscreen: false,
            IsAudioActive: true,
            ProcessKey: 9002);

        var snap = new ActivitySnapshot(
            fakeTime.GetUtcNow(),
            fakeTime.GetTimestamp(),
            PlatformKind.Windows,
            ForegroundApp: onePasswordFg,
            RunningApps: [onePasswordFg, genshinBg],
            Interruption: TransientInterruptionKind.None);

        var result = engine.Evaluate(
            snap,
            media: null,
            idle: IdleState.CreateActive(fakeTime.GetTimestamp()),
            pause: PrivacyPauseState.Inactive,
            config: config,
            local: local);

        // Background ProcessLifetime game MUST survive foreground 1Password!
        Assert.Equal(RuleVerdictKind.MatchedRule, result.Explanation.Verdict);
        Assert.NotNull(result.Candidate);
        Assert.Equal("Genshin Impact", result.Candidate.DisplayText);
        Assert.Equal(PriorityTier.NonSteamGame, result.Candidate.Tier);
        Assert.Equal("1password.exe", result.Explanation.ForegroundPlatformId);

        // Contrast: lockapp.exe MUST immediately clear even a background ProcessLifetime game!
        var lockAppFg = onePasswordFg with { PlatformId = "lockapp.exe", DisplayLabel = "LockApp" };
        var lockSnap = snap with { ForegroundApp = lockAppFg, RunningApps = [lockAppFg, genshinBg] };

        var lockResult = engine.Evaluate(
            lockSnap,
            media: null,
            idle: IdleState.CreateActive(fakeTime.GetTimestamp()),
            pause: PrivacyPauseState.Inactive,
            config: config,
            local: local);

        Assert.Null(lockResult.Candidate);
        Assert.Equal(RuleVerdictKind.BlockedByHardDenylist, lockResult.Explanation.Verdict);
    }

    [Fact]
    public async Task LocalAppController_QuickAddRule_RefusesHardSensitiveDenylistApps()
    {
        var ct = TestContext.Current.CancellationToken;
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var cm = new VirtualSteamCm(fakeTime);
        var port = cm.CreatePort("win");
        var activity = new TestActivityMonitor();
        var media = new TestMediaMonitor();
        var idle = new TestIdleMonitor();
        var localSteam = new TestLocalSteamDetector();
        var network = new TestNetworkMonitor();
        var creds = new InMemoryCredentialStore();
        var configStore = new InMemoryConfigStore(PlatformKind.Windows, fakeTime);
        var diag = new DiagnosticRingBuffer(fakeTime);

        await using var supervisor = new SteamSessionSupervisor(
            PlatformKind.Windows, port, activity, media, idle, localSteam, network, creds, configStore, fakeTime, diag);
        await using var controller = new LocalAppController(
            PlatformKind.Windows, supervisor, port, activity, creds, configStore, new NoOpConfigSyncPort(), diag, fakeTime);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            controller.QuickAddRuleAsync("1Password.exe", "1Password", PriorityTier.WhitelistedApp, ct));
    }

    private static void AssertAllLowercase(IEnumerable<string> entries, string sourceName)
    {
        foreach (string entry in entries)
        {
            Assert.False(string.IsNullOrEmpty(entry), $"{sourceName} contains empty entry.");
            Assert.True(
                string.Equals(entry, entry.ToLowerInvariant(), StringComparison.Ordinal),
                $"{sourceName} entry '{entry}' violates strict lowercase invariant.");
        }
    }
}
