namespace WhatAmIPlaying.Tests;

using Microsoft.Extensions.Time.Testing;
using WhatAmIPlaying.Core.Arbitration;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Rules;
using Xunit;

public sealed class RuleEngineTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PriorityLadder_SelectsTier3OverTier2OverTier1_WithDeterministicTieBreakers()
    {
        var fakeTime = new FakeTimeProvider(BaseUtc);
        var engine = new RuleEngine(fakeTime);

        var config = AppConfig.CreateDefault(broadcastLanguage: "en-US", nowUtc: BaseUtc);
        var local = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Windows)) with
        {
            MediaSyncEnabled = true
        };

        var vscodeFg = new ObservedApp(
            "code.exe", "Visual Studio Code", "App.cs - Visual Studio Code", null, null,
            IsForeground: true, IsVisibleSplitScreen: false, IsFullscreen: false, IsAudioActive: false, ProcessKey: 100);
        var genshinBg = new ObservedApp(
            "genshinimpact.exe", "Genshin Impact", "Genshin Impact", null, null,
            IsForeground: false, IsVisibleSplitScreen: false, IsFullscreen: false, IsAudioActive: true, ProcessKey: 200);
        var spotify = new MediaSnapshot(
            BaseUtc, fakeTime.GetTimestamp(), "spotify.exe", "Spotify", "Song A", "Artist A", null, IsPlaying: true, IsTransientGap: false);

        // Tier 3 background ProcessLifetime game beats Tier 2 foreground app AND Tier 1 media!
        var snap1 = new ActivitySnapshot(BaseUtc, fakeTime.GetTimestamp(), PlatformKind.Windows, vscodeFg, [vscodeFg, genshinBg], TransientInterruptionKind.None);
        var res1 = engine.Evaluate(snap1, spotify, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);
        Assert.Equal(RuleVerdictKind.MatchedRule, res1.Explanation.Verdict);
        Assert.Equal(PriorityTier.NonSteamGame, res1.Candidate!.Tier);
        Assert.Equal("Genshin Impact", res1.Candidate.DisplayText);

        // Remove Tier 3 -> Tier 2 foreground app beats Tier 1 media!
        var snap2 = snap1 with { RunningApps = [vscodeFg] };
        var res2 = engine.Evaluate(snap2, spotify, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);
        Assert.Equal(RuleVerdictKind.MatchedRule, res2.Explanation.Verdict);
        Assert.Equal(PriorityTier.WhitelistedApp, res2.Candidate!.Tier);
        Assert.Equal("Visual Studio Code", res2.Candidate.DisplayText);

        // Remove Tier 2 -> Tier 1 curated media wins!
        var unwhitelistedFg = vscodeFg with { PlatformId = "explorer.exe", DisplayLabel = "Explorer" };
        var snap3 = new ActivitySnapshot(BaseUtc, fakeTime.GetTimestamp(), PlatformKind.Windows, unwhitelistedFg, [unwhitelistedFg], TransientInterruptionKind.None);
        var res3 = engine.Evaluate(snap3, spotify, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);
        Assert.Equal(RuleVerdictKind.MatchedMedia, res3.Explanation.Verdict);
        Assert.Equal(PriorityTier.Media, res3.Candidate!.Tier);
        Assert.Equal("🎵 Song A - Artist A", res3.Candidate.DisplayText);
    }

    [Fact]
    public void Android45sCallHold_HoldsTier3GameUpTo45SecondsAndReleasesAt45s()
    {
        var fakeTime = new FakeTimeProvider(BaseUtc);
        var engine = new RuleEngine(fakeTime);
        var config = AppConfig.CreateDefault(broadcastLanguage: "en-US", nowUtc: BaseUtc);
        var local = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Android));

        var arknights = new ObservedApp(
            "com.hypergryph.arknights", "Arknights", null, null, null,
            IsForeground: true, IsVisibleSplitScreen: false, IsFullscreen: true, IsAudioActive: true, ProcessKey: 0);
        var dialer = new ObservedApp(
            "com.google.android.dialer", "Phone", null, null, null,
            IsForeground: true, IsVisibleSplitScreen: false, IsFullscreen: true, IsAudioActive: false, ProcessKey: 0);

        // 1. Active Tier 3 game
        var r0 = engine.Evaluate(
            new ActivitySnapshot(fakeTime.GetUtcNow(), fakeTime.GetTimestamp(), PlatformKind.Android, arknights, [arknights], TransientInterruptionKind.None),
            null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);
        Assert.Equal("Arknights", r0.Candidate!.DisplayText);
        Assert.False(r0.Explanation.IsHoldingTransientCall);

        // 2. Incoming call interrupts game at t=0s -> held
        var callSnap = () => new ActivitySnapshot(
            fakeTime.GetUtcNow(), fakeTime.GetTimestamp(), PlatformKind.Android, dialer, [dialer], TransientInterruptionKind.CallOrDialer);

        var rCall0 = engine.Evaluate(callSnap(), null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);
        Assert.Equal("Arknights", rCall0.Candidate!.DisplayText);
        Assert.True(rCall0.Candidate.IsHeldByTransientGrace);
        Assert.True(rCall0.Explanation.IsHoldingTransientCall);

        // 3. At t=44s -> STILL held!
        fakeTime.Advance(TimeSpan.FromSeconds(44));
        var rCall44 = engine.Evaluate(callSnap(), null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);
        Assert.Equal("Arknights", rCall44.Candidate!.DisplayText);
        Assert.True(rCall44.Explanation.IsHoldingTransientCall);

        // 4. At t=45s -> hold expires! Dialer itself is hard-denied (never broadcast!)
        fakeTime.Advance(TimeSpan.FromSeconds(1));
        var rCall45 = engine.Evaluate(callSnap(), null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);
        Assert.Null(rCall45.Candidate);
        Assert.False(rCall45.Explanation.IsHoldingTransientCall);
        Assert.Equal(RuleVerdictKind.BlockedByHardDenylist, rCall45.Explanation.Verdict);
    }

    [Fact]
    public void Android20sQuickSwitchHold_AndSplitScreenContinuousVisibility()
    {
        var fakeTime = new FakeTimeProvider(BaseUtc);
        var engine = new RuleEngine(fakeTime);
        var config = AppConfig.CreateDefault(broadcastLanguage: "en-US", nowUtc: BaseUtc);
        var local = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Android));

        var arknights = new ObservedApp(
            "com.hypergryph.arknights", "Arknights", null, null, null,
            IsForeground: true, IsVisibleSplitScreen: false, IsFullscreen: true, IsAudioActive: true, ProcessKey: 0);
        var chat = new ObservedApp(
            "com.tencent.mm", "WeChat", null, null, null,
            IsForeground: true, IsVisibleSplitScreen: false, IsFullscreen: true, IsAudioActive: false, ProcessKey: 0);

        // Activate Tier 3 game
        var rActive = engine.Evaluate(
            new ActivitySnapshot(fakeTime.GetUtcNow(), fakeTime.GetTimestamp(), PlatformKind.Android, arknights, [arknights], TransientInterruptionKind.None),
            null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);
        Assert.Equal("Arknights", rActive.Candidate!.DisplayText);

        // Split-screen: chat is foreground, game is visible in split screen -> stays matched past 60s with NO quick-switch timer!
        var splitGame = arknights with { IsForeground = false, IsVisibleSplitScreen = true };
        fakeTime.Advance(TimeSpan.FromSeconds(60));
        var rSplit = engine.Evaluate(
            new ActivitySnapshot(fakeTime.GetUtcNow(), fakeTime.GetTimestamp(), PlatformKind.Android, chat, [chat, splitGame], TransientInterruptionKind.None),
            null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);
        Assert.Equal("Arknights", rSplit.Candidate!.DisplayText);
        Assert.False(rSplit.Candidate.IsHeldByTransientGrace);
        Assert.False(rSplit.Explanation.IsHoldingQuickSwitch);

        // Full-screen quick-switch to unwhitelisted chat -> held for 20s!
        var fullSwitchSnap = () => new ActivitySnapshot(
            fakeTime.GetUtcNow(), fakeTime.GetTimestamp(), PlatformKind.Android, chat, [chat], TransientInterruptionKind.None);

        var rSwitch0 = engine.Evaluate(fullSwitchSnap(), null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);
        Assert.Equal("Arknights", rSwitch0.Candidate!.DisplayText);
        Assert.True(rSwitch0.Explanation.IsHoldingQuickSwitch);

        fakeTime.Advance(TimeSpan.FromSeconds(15));
        var rSwitch15 = engine.Evaluate(fullSwitchSnap(), null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);
        Assert.Equal("Arknights", rSwitch15.Candidate!.DisplayText);
        Assert.True(rSwitch15.Explanation.IsHoldingQuickSwitch);

        // At 20s -> hold releases, exposes QuickAddPlatformId for unmatched chat app!
        fakeTime.Advance(TimeSpan.FromSeconds(5));
        var rSwitch20 = engine.Evaluate(fullSwitchSnap(), null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);
        Assert.Null(rSwitch20.Candidate);
        Assert.False(rSwitch20.Explanation.IsHoldingQuickSwitch);
        Assert.Equal(RuleVerdictKind.NoRuleMatched, rSwitch20.Explanation.Verdict);
        Assert.Equal("com.tencent.mm", rSwitch20.Explanation.QuickAddPlatformId);
    }

    [Fact]
    public void IdleReasonMatrix_ScreenOff60sGrace_Vs_ScreenOffMediaOnly_Vs_StandbySleeping_Vs_SessionLocked_P1_4()
    {
        var fakeTime = new FakeTimeProvider(BaseUtc);
        var engine = new RuleEngine(fakeTime);
        var config = AppConfig.CreateDefault(broadcastLanguage: "en-US", nowUtc: BaseUtc);
        var localDefault = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Android)) with
        {
            MediaSyncEnabled = true,
            ScreenOffMusicContinuity = false
        };
        var localMusicContinuity = localDefault with { ScreenOffMusicContinuity = true };

        var arknights = new ObservedApp(
            "com.hypergryph.arknights", "Arknights", null, null, null,
            IsForeground: true, IsVisibleSplitScreen: false, IsFullscreen: true, IsAudioActive: true, ProcessKey: 0);
        var spotify = new MediaSnapshot(
            BaseUtc, fakeTime.GetTimestamp(), "com.spotify.music", "Spotify", "Nightcall", "Kavinsky", null, IsPlaying: true, IsTransientGap: false);
        var activeSnap = new ActivitySnapshot(BaseUtc, fakeTime.GetTimestamp(), PlatformKind.Android, arknights, [arknights], TransientInterruptionKind.None);

        // Prime active game before screen-off
        var prime = engine.Evaluate(activeSnap, spotify, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, localDefault);
        Assert.Equal("Arknights", prime.Candidate!.DisplayText);

        // 1. ScreenOff at 30s (< 60s grace): holds last active candidate with ZERO flap!
        var screenOff30 = new IdleState(true, IdleReason.ScreenOff, TimeSpan.FromSeconds(30), fakeTime.GetTimestamp());
        var resOff30 = engine.Evaluate(activeSnap, spotify, screenOff30, PrivacyPauseState.Inactive, config, localDefault);
        Assert.NotNull(resOff30.Candidate);
        Assert.Equal("Arknights", resOff30.Candidate.DisplayText);
        Assert.True(resOff30.Candidate.IsHeldByTransientGrace);

        // 2. ScreenOff at 60s with ScreenOffMusicContinuity == false -> StandbySleeping -> clears immediately!
        var screenOff60 = new IdleState(true, IdleReason.ScreenOff, TimeSpan.FromSeconds(60), fakeTime.GetTimestamp());
        var resOff60Default = engine.Evaluate(activeSnap, spotify, screenOff60, PrivacyPauseState.Inactive, config, localDefault);
        Assert.Null(resOff60Default.Candidate);
        Assert.Equal(IdleReason.StandbySleeping, resOff60Default.Explanation.CurrentIdleReason);

        // 3. ScreenOff at 60s with ScreenOffMusicContinuity == true -> ScreenOffMediaOnly -> suppresses Tier 3, allows Tier 1 Media!
        var resOff60Music = engine.Evaluate(activeSnap, spotify, screenOff60, PrivacyPauseState.Inactive, config, localMusicContinuity);
        Assert.NotNull(resOff60Music.Candidate);
        Assert.Equal(PriorityTier.Media, resOff60Music.Candidate.Tier);
        Assert.Equal(RuleVerdictKind.MatchedMedia, resOff60Music.Explanation.Verdict);
        Assert.Equal("🎵 Nightcall - Kavinsky", resOff60Music.Candidate.DisplayText);

        // 4. Explicit ScreenOffMediaOnly: blocked if ScreenOffMusicContinuity == false, allowed if true
        var explicitMediaOnly = new IdleState(true, IdleReason.ScreenOffMediaOnly, TimeSpan.FromSeconds(90), fakeTime.GetTimestamp());
        Assert.Null(engine.Evaluate(activeSnap, spotify, explicitMediaOnly, PrivacyPauseState.Inactive, config, localDefault).Candidate);
        var resExplicitAllowed = engine.Evaluate(activeSnap, spotify, explicitMediaOnly, PrivacyPauseState.Inactive, config, localMusicContinuity);
        Assert.Equal(PriorityTier.Media, resExplicitAllowed.Candidate!.Tier);

        // 5. Explicit StandbySleeping -> always clears even if ScreenOffMusicContinuity == true
        var standby = new IdleState(true, IdleReason.StandbySleeping, TimeSpan.FromSeconds(61), fakeTime.GetTimestamp());
        Assert.Null(engine.Evaluate(activeSnap, spotify, standby, PrivacyPauseState.Inactive, config, localMusicContinuity).Candidate);

        // 6. Explicit SessionLocked -> always clears immediately (Windows WTS_SESSION_LOCK)
        var locked = new IdleState(true, IdleReason.SessionLocked, TimeSpan.Zero, fakeTime.GetTimestamp());
        Assert.Null(engine.Evaluate(activeSnap, spotify, locked, PrivacyPauseState.Inactive, config, localMusicContinuity).Candidate);
    }

    [Fact]
    public void MediaGraces_TransientNull4500ms_PauseGrace60000ms_AndStaticAppMode()
    {
        var fakeTime = new FakeTimeProvider(BaseUtc);
        var engine = new RuleEngine(fakeTime);
        var config = AppConfig.CreateDefault(nowUtc: BaseUtc);
        var local = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Windows)) with
        {
            MediaSyncEnabled = true,
            MediaPauseGraceMs = 60_000
        };

        var playing = new MediaSnapshot(BaseUtc, fakeTime.GetTimestamp(), "spotify.exe", "Spotify", "Track 1", "Artist 1", null, IsPlaying: true, IsTransientGap: false);
        var r1 = engine.Evaluate(null, playing, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);
        Assert.Equal("🎵 Track 1 - Artist 1", r1.Candidate!.DisplayText);

        // Transient null gap held for < 4500ms
        var rNull0 = engine.Evaluate(null, null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);
        Assert.Equal("🎵 Track 1 - Artist 1", rNull0.Candidate!.DisplayText);
        fakeTime.Advance(TimeSpan.FromMilliseconds(4400));
        var rNull44 = engine.Evaluate(null, null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);
        Assert.Equal("🎵 Track 1 - Artist 1", rNull44.Candidate!.DisplayText);

        // Resume, then pause -> held for 60s default pause grace
        var rResume = engine.Evaluate(null, playing, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);
        Assert.False(rResume.Candidate!.IsHeldByTransientGrace);

        var paused = playing with { IsPlaying = false };
        var rPause0 = engine.Evaluate(null, paused, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);
        Assert.Equal("🎵 Track 1 - Artist 1", rPause0.Candidate!.DisplayText);

        fakeTime.Advance(TimeSpan.FromSeconds(59));
        var rPause59 = engine.Evaluate(null, paused, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);
        Assert.Equal("🎵 Track 1 - Artist 1", rPause59.Candidate!.DisplayText);

        fakeTime.Advance(TimeSpan.FromSeconds(1));
        var rPause60 = engine.Evaluate(null, paused, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);
        Assert.Null(rPause60.Candidate);

        // StaticApp display mode
        var staticConfig = config with { MusicDisplayMode = MusicDisplayMode.StaticApp };
        var rStatic = engine.Evaluate(null, playing, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, staticConfig, local);
        Assert.Equal("🎵 Listening on Spotify", rStatic.Candidate!.DisplayText);
    }

    [Fact]
    public void MatchExplanation_5StageProjection_PopulatesLauncherQuickAddAndFaultDetailAccurately()
    {
        var fakeTime = new FakeTimeProvider(BaseUtc);
        var engine = new RuleEngine(fakeTime);
        var local = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Windows));

        // 1. Ignored launcher -> IgnoredLauncher verdict, QuickAddPlatformId MUST be null
        var steamLauncher = new ObservedApp(
            "epicgameslauncher.exe", "Epic Games", "Epic Games Launcher", null, null,
            IsForeground: true, IsVisibleSplitScreen: false, IsFullscreen: false, IsAudioActive: false, ProcessKey: 1);
        var launcherRes = engine.Evaluate(
            new ActivitySnapshot(BaseUtc, fakeTime.GetTimestamp(), PlatformKind.Windows, steamLauncher, [steamLauncher], TransientInterruptionKind.None),
            null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive,
            AppConfig.CreateDefault(nowUtc: BaseUtc), local);
        Assert.Equal(RuleVerdictKind.IgnoredLauncher, launcherRes.Explanation.Verdict);
        Assert.Null(launcherRes.Explanation.QuickAddPlatformId);

        // 2. Unmatched benign app -> NoRuleMatched + QuickAddPlatformId populated for 1-click "+ Add Rule"
        var indieApp = steamLauncher with { PlatformId = "myindiegame.exe", DisplayLabel = "My Indie Game" };
        var unmatchedRes = engine.Evaluate(
            new ActivitySnapshot(BaseUtc, fakeTime.GetTimestamp(), PlatformKind.Windows, indieApp, [indieApp], TransientInterruptionKind.None),
            null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive,
            AppConfig.CreateDefault(nowUtc: BaseUtc), local);
        Assert.Equal(RuleVerdictKind.NoRuleMatched, unmatchedRes.Explanation.Verdict);
        Assert.Equal("myindiegame.exe", unmatchedRes.Explanation.QuickAddPlatformId);
        Assert.Equal("My Indie Game", unmatchedRes.Explanation.ForegroundDisplayLabel);

        // 3. Rule with invalid lookahead regex -> RuleFaulted + non-empty RuleFaultDetail
        var badRule = new Rule(
            "bad-regex-rule", PlatformKind.Windows, "myindiegame.exe", PriorityTier.NonSteamGame,
            TrackingMode.ForegroundOnly, "Game", null, "(?=lookahead)foo", null, false, true, BaseUtc);
        var badConfig = AppConfig.CreateDefault(nowUtc: BaseUtc) with { CustomRules = [badRule] };
        var faultRes = engine.Evaluate(
            new ActivitySnapshot(BaseUtc, fakeTime.GetTimestamp(), PlatformKind.Windows, indieApp, [indieApp], TransientInterruptionKind.None),
            null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive,
            badConfig, local);
        Assert.Equal(RuleVerdictKind.RuleFaulted, faultRes.Explanation.Verdict);
        Assert.NotNull(faultRes.Explanation.RuleFaultDetail);
        Assert.Contains("UnsupportedNonBacktracking", faultRes.Explanation.RuleFaultDetail, StringComparison.Ordinal);
        Assert.Null(faultRes.Explanation.QuickAddPlatformId);
    }

    [Fact]
    public void PresetCategories_NormalizationAndAppConfigHelpers_WorkDeterministically()
    {
        Assert.Equal(
            [PresetCategories.AnimeGame, PresetCategories.Game, PresetCategories.Emulator, PresetCategories.Creative, PresetCategories.Dev],
            PresetCategories.OrderedAll);

        Assert.Equal("anime_game", PresetCategories.Normalize("  ANIME_GAME \t"));
        Assert.Equal(string.Empty, PresetCategories.Normalize(null));
        Assert.Equal(string.Empty, PresetCategories.Normalize("   "));

        Assert.True(PresetCategories.IsKnown("anime_game"));
        Assert.True(PresetCategories.IsKnown(" Dev "));
        Assert.False(PresetCategories.IsKnown("unknown_category"));
        Assert.False(PresetCategories.IsKnown(null));

        Assert.Empty(PresetCategories.NormalizeCategoryList(null));
        Assert.Empty(PresetCategories.NormalizeCategoryList(["", "   "]));
        Assert.Equal(
            ["anime_game", "dev", "game"],
            PresetCategories.NormalizeCategoryList([" Game ", "ANIME_GAME", "", "dev", "DEV", "  "]));

        AppConfig def = AppConfig.CreateDefault(nowUtc: BaseUtc);
        Assert.NotNull(def.DisabledPresetCategories);
        Assert.Empty(def.DisabledPresetCategories);
        Assert.False(def.IsPresetCategoryDisabled(PresetCategories.AnimeGame));

        AppConfig unnormalized = def with { DisabledPresetCategories = [" Dev ", "ANIME_GAME", "dev"] };
        Assert.True(unnormalized.IsPresetCategoryDisabled("anime_game"));
        Assert.True(unnormalized.IsPresetCategoryDisabled("DEV"));
        Assert.False(unnormalized.IsPresetCategoryDisabled("game"));
        Assert.False(unnormalized.IsPresetCategoryDisabled(null));

        AppConfig clamped = unnormalized.WithClampedTimings();
        Assert.Equal(["anime_game", "dev"], clamped.DisabledPresetCategories);

        AppConfig nullDisabledClamped = (def with { DisabledPresetCategories = null }).WithClampedTimings();
        Assert.NotNull(nullDisabledClamped.DisabledPresetCategories);
        Assert.Empty(nullDisabledClamped.DisabledPresetCategories);
    }

    [Fact]
    public void DisabledPresetCategories_SkipsBuiltInPresetsEvenWithOverrides_KeepsCustomRules_AndRestoresOverridesWhenReEnabled()
    {
        var fakeTime = new FakeTimeProvider(BaseUtc);
        var engine = new RuleEngine(fakeTime);
        var local = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Windows));

        var genshin = new ObservedApp(
            "genshinimpact.exe", "Genshin Impact", "Genshin Impact", null, null,
            IsForeground: true, IsVisibleSplitScreen: false, IsFullscreen: true, IsAudioActive: true, ProcessKey: 301);
        var valorant = new ObservedApp(
            "valorant-win64-shipping.exe", "VALORANT", "VALORANT", null, null,
            IsForeground: true, IsVisibleSplitScreen: false, IsFullscreen: true, IsAudioActive: true, ProcessKey: 302);
        var customApp = new ObservedApp(
            "mycustomanime.exe", "My Custom Anime", "My Custom Anime", null, null,
            IsForeground: true, IsVisibleSplitScreen: false, IsFullscreen: false, IsAudioActive: true, ProcessKey: 303);

        var presetOverride = new RuleOverride(
            PresetId: "genshin-impact-win-global",
            Enabled: true,
            DisplayTemplateOverride: "Teyvat Adventure",
            TrackingModeOverride: null,
            UpdatedAtUtc: BaseUtc);

        var customRule = new Rule(
            RuleId: "custom-anime-rule",
            Platform: PlatformKind.Windows,
            TargetPlatformId: "mycustomanime.exe",
            Tier: PriorityTier.NonSteamGame,
            TrackingMode: TrackingMode.ProcessLifetime,
            DisplayTemplate: "Custom Anime Title",
            PathContains: null,
            WindowTitleRegex: null,
            JvmMainTargetRegex: null,
            AllowRawWindowTitle: false,
            Enabled: true,
            UpdatedAtUtc: BaseUtc);

        // 1. Disable anime_game category (even with mixed case/whitespace) while keeping PresetOverrides and CustomRules.
        AppConfig disabledAnimeConfig = AppConfig.CreateDefault(broadcastLanguage: "en-US", nowUtc: BaseUtc) with
        {
            DisabledPresetCategories = [" Anime_Game "],
            PresetOverrides = [presetOverride],
            CustomRules = [customRule]
        };

        // Built-in anime_game preset is skipped even though PresetOverride has Enabled=true & DisplayTemplateOverride!
        var disabledGenshinRes = engine.Evaluate(
            new ActivitySnapshot(BaseUtc, fakeTime.GetTimestamp(), PlatformKind.Windows, genshin, [genshin], TransientInterruptionKind.None),
            null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, disabledAnimeConfig, local);
        Assert.Null(disabledGenshinRes.Candidate);
        Assert.Equal(RuleVerdictKind.NoRuleMatched, disabledGenshinRes.Explanation.Verdict);

        // Other built-in categories (e.g. game) continue matching normally.
        var enabledValorantRes = engine.Evaluate(
            new ActivitySnapshot(BaseUtc, fakeTime.GetTimestamp(), PlatformKind.Windows, valorant, [valorant], TransientInterruptionKind.None),
            null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, disabledAnimeConfig, local);
        Assert.NotNull(enabledValorantRes.Candidate);
        Assert.Equal("VALORANT", enabledValorantRes.Candidate.DisplayText);
        Assert.Equal("preset:valorant-win", enabledValorantRes.Candidate.RuleOrSourceId);

        // User CustomRules remain completely unaffected by DisabledPresetCategories.
        var customRuleRes = engine.Evaluate(
            new ActivitySnapshot(BaseUtc, fakeTime.GetTimestamp(), PlatformKind.Windows, customApp, [customApp], TransientInterruptionKind.None),
            null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, disabledAnimeConfig, local);
        Assert.NotNull(customRuleRes.Candidate);
        Assert.Equal("Custom Anime Title", customRuleRes.Candidate.DisplayText);
        Assert.Equal("custom-anime-rule", customRuleRes.Candidate.RuleOrSourceId);

        // A custom rule explicitly targeting the same exe as a disabled preset still works independently.
        AppConfig customOnGenshinConfig = disabledAnimeConfig with
        {
            CustomRules =
            [
                customRule with
                {
                    RuleId = "custom-genshin",
                    TargetPlatformId = "genshinimpact.exe",
                    DisplayTemplate = "My Custom Genshin Rule"
                }
            ]
        };
        var customOnGenshinRes = engine.Evaluate(
            new ActivitySnapshot(BaseUtc, fakeTime.GetTimestamp(), PlatformKind.Windows, genshin, [genshin], TransientInterruptionKind.None),
            null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, customOnGenshinConfig, local);
        Assert.NotNull(customOnGenshinRes.Candidate);
        Assert.Equal("My Custom Genshin Rule", customOnGenshinRes.Candidate.DisplayText);
        Assert.Equal("custom-genshin", customOnGenshinRes.Candidate.RuleOrSourceId);

        // 2. Re-enable anime_game category -> preserved PresetOverrides automatically take effect again!
        AppConfig reEnabledConfig = disabledAnimeConfig with { DisabledPresetCategories = [] };
        var restoredGenshinRes = engine.Evaluate(
            new ActivitySnapshot(BaseUtc, fakeTime.GetTimestamp(), PlatformKind.Windows, genshin, [genshin], TransientInterruptionKind.None),
            null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, reEnabledConfig, local);
        Assert.NotNull(restoredGenshinRes.Candidate);
        Assert.Equal("preset:genshin-impact-win-global", restoredGenshinRes.Candidate.RuleOrSourceId);
        Assert.Equal("Teyvat Adventure", restoredGenshinRes.Candidate.DisplayText);
    }

    [Theory]
    [InlineData(@"D:\Games\Snowbreak\snow\data\game\Game.exe")]
    [InlineData("d:/games/snowbreak/snow/data/game/game.exe")]
    [InlineData(@"D:\Games\Snowbreak\SNOW/Data\Game\game.exe")]
    public void PathContains_TreatsBackslashAndForwardSlashEquivalently_MatchesSnowbreakWinGlobal(string pathHint)
    {
        var fakeTime = new FakeTimeProvider(BaseUtc);
        var engine = new RuleEngine(fakeTime);
        var config = AppConfig.CreateDefault(broadcastLanguage: "zh-CN", nowUtc: BaseUtc);
        var local = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Windows));

        var snowbreakGlobal = new ObservedApp(
            "game.exe", "Game", "Snowbreak", pathHint, null,
            IsForeground: true, IsVisibleSplitScreen: false, IsFullscreen: true, IsAudioActive: true, ProcessKey: 401);

        var res = engine.Evaluate(
            new ActivitySnapshot(BaseUtc, fakeTime.GetTimestamp(), PlatformKind.Windows, snowbreakGlobal, [snowbreakGlobal], TransientInterruptionKind.None),
            null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local);

        Assert.Equal(RuleVerdictKind.MatchedRule, res.Explanation.Verdict);
        Assert.NotNull(res.Candidate);
        Assert.Equal("preset:snowbreak-win-global", res.Candidate.RuleOrSourceId);
        Assert.Equal("尘白禁区", res.Candidate.DisplayText);
    }

    [Fact]
    public void PathContains_CustomRulesWithForwardOrBackSlashes_MatchAcrossOppositeSeparators()
    {
        var fakeTime = new FakeTimeProvider(BaseUtc);
        var engine = new RuleEngine(fakeTime);
        var local = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Windows));

        var forwardSlashRule = new Rule(
            RuleId: "r-forward",
            Platform: PlatformKind.Windows,
            TargetPlatformId: "launcher-game.exe",
            Tier: PriorityTier.NonSteamGame,
            TrackingMode: TrackingMode.ProcessLifetime,
            DisplayTemplate: "Snow Forward Rule",
            PathContains: "snow/data/game",
            WindowTitleRegex: null,
            JvmMainTargetRegex: null,
            AllowRawWindowTitle: false,
            Enabled: true,
            UpdatedAtUtc: BaseUtc);

        var backslashRule = forwardSlashRule with
        {
            RuleId = "r-back",
            TargetPlatformId = "other-game.exe",
            DisplayTemplate = "Backslash Rule",
            PathContains = @"alpha\beta\gamma"
        };

        var config = AppConfig.CreateDefault(nowUtc: BaseUtc) with
        {
            CustomRules = [forwardSlashRule, backslashRule]
        };

        var appBackslashPath = new ObservedApp(
            "launcher-game.exe", "Game", "Game", @"E:\Library\Snow\Data\Game\launcher-game.exe", null,
            IsForeground: true, IsVisibleSplitScreen: false, IsFullscreen: false, IsAudioActive: true, ProcessKey: 501);
        var r1 = engine.Evaluate(
            new ActivitySnapshot(BaseUtc, fakeTime.GetTimestamp(), PlatformKind.Windows, appBackslashPath, [appBackslashPath], TransientInterruptionKind.None),
            null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local, presets: []);
        Assert.Equal("Snow Forward Rule", r1.Candidate?.DisplayText);

        var appForwardPath = new ObservedApp(
            "other-game.exe", "Other", "Other", "e:/library/alpha/beta/gamma/other-game.exe", null,
            IsForeground: true, IsVisibleSplitScreen: false, IsFullscreen: false, IsAudioActive: true, ProcessKey: 502);
        var r2 = engine.Evaluate(
            new ActivitySnapshot(BaseUtc, fakeTime.GetTimestamp(), PlatformKind.Windows, appForwardPath, [appForwardPath], TransientInterruptionKind.None),
            null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local, presets: []);
        Assert.Equal("Backslash Rule", r2.Candidate?.DisplayText);

        var nonMatchingApp = appBackslashPath with { PathHintNormalized = @"E:\Library\Other\launcher-game.exe" };
        var r3 = engine.Evaluate(
            new ActivitySnapshot(BaseUtc, fakeTime.GetTimestamp(), PlatformKind.Windows, nonMatchingApp, [nonMatchingApp], TransientInterruptionKind.None),
            null, IdleState.CreateActive(fakeTime.GetTimestamp()), PrivacyPauseState.Inactive, config, local, presets: []);
        Assert.Null(r3.Candidate);
    }
}
