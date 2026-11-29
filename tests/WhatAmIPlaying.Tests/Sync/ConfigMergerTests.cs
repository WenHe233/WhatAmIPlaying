namespace WhatAmIPlaying.Tests.Sync;

using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Sync;
using Xunit;

public sealed class ConfigMergerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);

    private static Rule MakeRule(
        string id,
        string displayTemplate,
        DateTimeOffset updatedAt,
        string targetId = "game.exe",
        bool enabled = true) =>
        new(
            RuleId: id,
            Platform: PlatformKind.Windows,
            TargetPlatformId: targetId,
            Tier: PriorityTier.NonSteamGame,
            TrackingMode: TrackingMode.ProcessLifetime,
            DisplayTemplate: displayTemplate,
            PathContains: null,
            WindowTitleRegex: null,
            JvmMainTargetRegex: null,
            AllowRawWindowTitle: false,
            Enabled: enabled,
            UpdatedAtUtc: updatedAt);

    [Fact]
    public void ThreeWayMerge_CustomRules_CombinesIndependentAddsUpdatesAndDeletes()
    {
        Rule rKeep = MakeRule("r-keep", "Base Keep", T0);
        Rule rLocalEdit = MakeRule("r-local-edit", "Base Local", T0);
        Rule rRemoteEdit = MakeRule("r-remote-edit", "Base Remote", T0);
        Rule rLocalDel = MakeRule("r-local-del", "Base LocalDel", T0);
        Rule rRemoteDel = MakeRule("r-remote-del", "Base RemoteDel", T0);

        AppConfig baseCfg = AppConfig.CreateDefault("zh-CN", "base", T0) with
        {
            CustomRules = [rKeep, rLocalEdit, rRemoteEdit, rLocalDel, rRemoteDel]
        };

        DateTimeOffset tLocal = T0.AddHours(1);
        DateTimeOffset tRemote = T0.AddHours(2);
        DateTimeOffset now = T0.AddHours(3);

        // Local edits r-local-edit, deletes r-local-del (implicitly), adds r-local-add.
        AppConfig localCfg = baseCfg with
        {
            LastModifiedUtc = tLocal,
            LastModifiedByTag = "dev-a",
            CustomRules =
            [
                rKeep,
                rLocalEdit with { DisplayTemplate = "Local Updated", UpdatedAtUtc = tLocal },
                rRemoteEdit,
                rRemoteDel,
                MakeRule("r-local-add", "Added Locally", tLocal)
            ]
        };

        // Remote edits r-remote-edit, deletes r-remote-del (implicitly), adds r-remote-add.
        AppConfig remoteCfg = baseCfg with
        {
            LastModifiedUtc = tRemote,
            LastModifiedByTag = "dev-b",
            CustomRules =
            [
                rKeep,
                rLocalEdit,
                rRemoteEdit with { DisplayTemplate = "Remote Updated", UpdatedAtUtc = tRemote },
                rLocalDel,
                MakeRule("r-remote-add", "Added Remotely", tRemote)
            ]
        };

        ConfigMergeResult result = ConfigMerger.Merge(baseCfg, localCfg, remoteCfg, now);

        Assert.True(result.HasLocalChangesToPersist);
        Assert.True(result.HasRemoteChangesToPush);
        // Relative to local: r-remote-add added (1), r-remote-edit updated (1), r-remote-del deleted (1).
        Assert.Equal(1, result.RulesAdded);
        Assert.Equal(1, result.RulesUpdated);
        Assert.Equal(1, result.RulesDeleted);

        var rulesById = result.MergedConfig.CustomRules.ToDictionary(r => r.RuleId, StringComparer.Ordinal);
        Assert.Equal(5, rulesById.Count);
        Assert.Equal("Base Keep", rulesById["r-keep"].DisplayTemplate);
        Assert.Equal("Local Updated", rulesById["r-local-edit"].DisplayTemplate);
        Assert.Equal("Remote Updated", rulesById["r-remote-edit"].DisplayTemplate);
        Assert.Equal("Added Locally", rulesById["r-local-add"].DisplayTemplate);
        Assert.Equal("Added Remotely", rulesById["r-remote-add"].DisplayTemplate);
        Assert.DoesNotContain("r-local-del", rulesById.Keys);
        Assert.DoesNotContain("r-remote-del", rulesById.Keys);

        // Implicit 3-way deletions emit tombstones for propagation to other devices.
        var tombIds = result.MergedConfig.Tombstones.Select(t => t.RuleId).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("r-local-del", tombIds);
        Assert.Contains("r-remote-del", tombIds);
    }

    [Fact]
    public void TombstonePrecedence_NewerTombstoneDeletesOlderEdit_WhileNewerEditResurrectsAndDropsTombstone()
    {
        Rule rBase = MakeRule("r-del-wins", "V1", T0);
        Rule rResurrectBase = MakeRule("r-resurrect", "V1", T0);

        AppConfig baseCfg = AppConfig.CreateDefault("zh-CN", "base", T0) with
        {
            CustomRules = [rBase, rResurrectBase]
        };

        DateTimeOffset now = T0.AddDays(5);

        // Local edited r-del-wins at T0+1h, and edited/resurrected r-resurrect at T0+4h.
        AppConfig localCfg = baseCfg with
        {
            LastModifiedUtc = T0.AddHours(4),
            LastModifiedByTag = "dev-win",
            CustomRules =
            [
                rBase with { DisplayTemplate = "Older Edit", UpdatedAtUtc = T0.AddHours(1) },
                rResurrectBase with { DisplayTemplate = "Resurrected Edit", UpdatedAtUtc = T0.AddHours(4) }
            ]
        };

        // Remote tombstoned r-del-wins at T0+2h (newer than local edit T0+1h -> tombstone wins!)
        // and tombstoned r-resurrect at T0+2h (older than local edit T0+4h -> newer edit resurrects!)
        AppConfig remoteCfg = baseCfg with
        {
            LastModifiedUtc = T0.AddHours(2),
            LastModifiedByTag = "dev-android",
            CustomRules = [],
            Tombstones =
            [
                new DeletionTombstone("r-del-wins", T0.AddHours(2)),
                new DeletionTombstone("r-resurrect", T0.AddHours(2))
            ]
        };

        ConfigMergeResult result = ConfigMerger.Merge(baseCfg, localCfg, remoteCfg, now);

        Rule surviving = Assert.Single(result.MergedConfig.CustomRules);
        Assert.Equal("r-resurrect", surviving.RuleId);
        Assert.Equal("Resurrected Edit", surviving.DisplayTemplate);

        // Surviving tombstone only contains r-del-wins; stale tombstone for r-resurrect is dropped.
        DeletionTombstone remainingTomb = Assert.Single(result.MergedConfig.Tombstones);
        Assert.Equal("r-del-wins", remainingTomb.RuleId);
        Assert.Equal(T0.AddHours(2), remainingTomb.DeletedAtUtc);
    }

    [Fact]
    public void TombstoneRetention_PrunesExpiredBeyond90Days_RetainsExact90DayBoundary()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        DateTimeOffset exactBoundary = now - ConfigMerger.TombstoneRetention; // exactly 90 days ago
        DateTimeOffset expired = exactBoundary.AddSeconds(-1);                // 90 days + 1s ago
        DateTimeOffset recent = now.AddDays(-10);

        AppConfig localCfg = AppConfig.CreateDefault("zh-CN", "dev-a", now) with
        {
            Tombstones =
            [
                new DeletionTombstone("t-expired", expired),
                new DeletionTombstone("t-boundary", exactBoundary)
            ]
        };

        AppConfig remoteCfg = AppConfig.CreateDefault("zh-CN", "dev-b", now) with
        {
            Tombstones =
            [
                new DeletionTombstone("t-recent", recent)
            ]
        };

        ConfigMergeResult result = ConfigMerger.Merge(baseConfig: null, localCfg, remoteCfg, now);

        string[] retainedIds = result.MergedConfig.Tombstones.Select(t => t.RuleId).ToArray();
        Assert.Equal(["t-boundary", "t-recent"], retainedIds);
    }

    [Fact]
    public void ConcurrentLwwConflict_TieBreaksDeterministicallyByLastModifiedByTag_AndIsCommutative()
    {
        DateTimeOffset conflictTime = T0.AddHours(1);
        DateTimeOffset now = T0.AddHours(2);

        Rule baseRule = MakeRule("r-conflict", "Base", T0);
        AppConfig baseCfg = AppConfig.CreateDefault("zh-CN", "base", T0) with
        {
            CustomRules = [baseRule]
        };

        AppConfig deviceAlpha = baseCfg with
        {
            BroadcastLanguage = "en-US",
            EntryDebounceSeconds = 10,
            LastModifiedUtc = conflictTime,
            LastModifiedByTag = "device-alpha",
            CustomRules = [baseRule with { DisplayTemplate = "Alpha Title", UpdatedAtUtc = conflictTime }]
        };

        AppConfig deviceZeta = baseCfg with
        {
            BroadcastLanguage = "ja-JP",
            EntryDebounceSeconds = 20,
            LastModifiedUtc = conflictTime,
            LastModifiedByTag = "device-zeta",
            CustomRules = [baseRule with { DisplayTemplate = "Zeta Title", UpdatedAtUtc = conflictTime }]
        };

        // Regardless of which side is local vs remote, lexicographically greater tag ("device-zeta") wins!
        ConfigMergeResult mergeAB = ConfigMerger.Merge(baseCfg, deviceAlpha, deviceZeta, now);
        ConfigMergeResult mergeBA = ConfigMerger.Merge(baseCfg, deviceZeta, deviceAlpha, now);

        Assert.Equal("Zeta Title", mergeAB.MergedConfig.CustomRules[0].DisplayTemplate);
        Assert.Equal("Zeta Title", mergeBA.MergedConfig.CustomRules[0].DisplayTemplate);

        Assert.Equal("ja-JP", mergeAB.MergedConfig.BroadcastLanguage);
        Assert.Equal("ja-JP", mergeBA.MergedConfig.BroadcastLanguage);

        Assert.Equal(20, mergeAB.MergedConfig.EntryDebounceSeconds);
        Assert.Equal(20, mergeBA.MergedConfig.EntryDebounceSeconds);
    }

    [Fact]
    public void TombstoneEqualTimestampTieBreak_PrefersTombstoneWhenUntouchedOrHigherTag()
    {
        DateTimeOffset ts = T0.AddHours(1);
        DateTimeOffset now = T0.AddHours(2);

        Rule baseRule = MakeRule("r-same-ts", "Base", ts);
        AppConfig baseCfg = AppConfig.CreateDefault("zh-CN", "base", T0) with { CustomRules = [baseRule] };

        // Case 1: Rule modified with tag "dev-a" vs tombstone at identical timestamp with higher tag "dev-z" -> tombstone wins.
        AppConfig localModified = baseCfg with
        {
            LastModifiedUtc = ts,
            LastModifiedByTag = "dev-a",
            CustomRules = [baseRule with { DisplayTemplate = "Edited", UpdatedAtUtc = ts }]
        };
        AppConfig remoteTomb = baseCfg with
        {
            LastModifiedUtc = ts,
            LastModifiedByTag = "dev-z",
            CustomRules = [],
            Tombstones = [new DeletionTombstone("r-same-ts", ts)]
        };

        ConfigMergeResult tombWins = ConfigMerger.Merge(baseCfg, localModified, remoteTomb, now);
        Assert.Empty(tombWins.MergedConfig.CustomRules);
        Assert.Single(tombWins.MergedConfig.Tombstones);

        // Case 2: Rule modified with higher tag "dev-z" vs tombstone at identical timestamp with lower tag "dev-a" -> rule survives.
        ConfigMergeResult ruleWins = ConfigMerger.Merge(
            baseCfg,
            localModified with { LastModifiedByTag = "dev-z" },
            remoteTomb with { LastModifiedByTag = "dev-a" },
            now);
        Assert.Single(ruleWins.MergedConfig.CustomRules);
        Assert.Empty(ruleWins.MergedConfig.Tombstones);
    }

    [Fact]
    public void PresetOverridesAndScalars_ThreeWayMerge_PreservesSingleSideChangesAndResolvesConflictsByLww()
    {
        DateTimeOffset tLocal = T0.AddHours(1);
        DateTimeOffset tRemote = T0.AddHours(2);
        DateTimeOffset now = T0.AddHours(3);

        var ovKeep = new RuleOverride("p-keep", true, null, null, T0);
        var ovLocalMod = new RuleOverride("p-local-mod", true, "BaseName", null, T0);
        var ovConflict = new RuleOverride("p-conflict", true, "BaseConflict", null, T0);
        var ovRemoteDel = new RuleOverride("p-remote-del", false, null, null, T0);

        AppConfig baseCfg = AppConfig.CreateDefault("zh-CN", "base", T0) with
        {
            PersonaOnlineMode = PersonaOnlineMode.PassiveOnly,
            MusicDisplayMode = MusicDisplayMode.LiveTrack,
            AllowedMediaSources = ["spotify.exe"],
            WindowsAfkMinutes = 5,
            PresetOverrides = [ovKeep, ovLocalMod, ovConflict, ovRemoteDel]
        };

        AppConfig localCfg = baseCfg with
        {
            BroadcastLanguage = "en-US", // local changed only
            WindowsAfkMinutes = 10,      // both changed (local older)
            AllowedMediaSources = ["Spotify.exe", "foobar2000.exe"], // local changed only
            LastModifiedUtc = tLocal,
            LastModifiedByTag = "dev-local",
            PresetOverrides =
            [
                ovKeep,
                ovLocalMod with { DisplayTemplateOverride = "Local Override", UpdatedAtUtc = tLocal },
                ovConflict with { DisplayTemplateOverride = "Local Conflict", UpdatedAtUtc = tLocal },
                ovRemoteDel,
                new RuleOverride("p-local-add", false, null, TrackingMode.ForegroundOnly, tLocal)
            ]
        };

        AppConfig remoteCfg = baseCfg with
        {
            PersonaOnlineMode = PersonaOnlineMode.AutoOnlineWhenReporting, // remote changed only
            MusicDisplayMode = MusicDisplayMode.StaticApp,                 // remote changed only
            WindowsAfkMinutes = 25,                                        // both changed (remote newer -> wins)
            LastModifiedUtc = tRemote,
            LastModifiedByTag = "dev-remote",
            PresetOverrides =
            [
                ovKeep,
                ovLocalMod,
                ovConflict with { DisplayTemplateOverride = "Remote Conflict", UpdatedAtUtc = tRemote },
                new RuleOverride("p-remote-add", true, "Remote Added", null, tRemote)
            ]
        };

        ConfigMergeResult result = ConfigMerger.Merge(baseCfg, localCfg, remoteCfg, now);
        AppConfig merged = result.MergedConfig;

        Assert.Equal("en-US", merged.BroadcastLanguage);
        Assert.Equal(PersonaOnlineMode.AutoOnlineWhenReporting, merged.PersonaOnlineMode);
        Assert.Equal(MusicDisplayMode.StaticApp, merged.MusicDisplayMode);
        Assert.Equal(25, merged.WindowsAfkMinutes);
        Assert.Equal(["foobar2000.exe", "spotify.exe"], merged.AllowedMediaSources);

        var overridesById = merged.PresetOverrides.ToDictionary(o => o.PresetId, StringComparer.Ordinal);
        Assert.Equal(5, overridesById.Count);
        Assert.Equal("Local Override", overridesById["p-local-mod"].DisplayTemplateOverride);
        Assert.Equal("Remote Conflict", overridesById["p-conflict"].DisplayTemplateOverride);
        Assert.Contains("p-local-add", overridesById.Keys);
        Assert.Contains("p-remote-add", overridesById.Keys);
        Assert.DoesNotContain("p-remote-del", overridesById.Keys);
    }

    [Fact]
    public void IdenticalConfigs_ReportsNoLocalAndNoRemoteChanges_AndRejectsFutureSchema()
    {
        AppConfig cfg = AppConfig.CreateDefault("zh-CN", "dev-a", T0) with
        {
            CustomRules = [MakeRule("r1", "Game", T0)]
        };

        ConfigMergeResult noOp = ConfigMerger.Merge(cfg, cfg, cfg, T0.AddMinutes(5));
        Assert.False(noOp.HasLocalChangesToPersist);
        Assert.False(noOp.HasRemoteChangesToPush);
        Assert.Equal(0, noOp.RulesAdded);
        Assert.Equal(0, noOp.RulesUpdated);
        Assert.Equal(0, noOp.RulesDeleted);

        AppConfig futureV2 = cfg with { SchemaVersion = 2 };
        FutureSchemaVersionException ex = Assert.Throws<FutureSchemaVersionException>(
            () => ConfigMerger.Merge(cfg, cfg, futureV2, T0.AddMinutes(5)));
        Assert.Equal("REJECTED_FUTURE_SCHEMA", ex.StatusCode);
    }

    [Fact]
    public void DisabledPresetCategories_ThreeWayMerge_PreservesSingleSideChangesResolvesConflictsByLwwAndUpdatesSemanticEquals()
    {
        DateTimeOffset tLocal = T0.AddHours(1);
        DateTimeOffset tRemote = T0.AddHours(2);
        DateTimeOffset now = T0.AddHours(3);

        AppConfig baseCfg = AppConfig.CreateDefault("zh-CN", "base", T0) with
        {
            DisabledPresetCategories = []
        };

        // 1. Local disables anime_game (older), while remote only changes BroadcastLanguage (newer) -> BOTH preserved!
        AppConfig localChangedCategories = baseCfg with
        {
            DisabledPresetCategories = [" ANIME_GAME ", "anime_game"],
            LastModifiedUtc = tLocal,
            LastModifiedByTag = "dev-local"
        };
        AppConfig remoteChangedLangOnly = baseCfg with
        {
            BroadcastLanguage = "ja-JP",
            LastModifiedUtc = tRemote,
            LastModifiedByTag = "dev-remote"
        };

        ConfigMergeResult merge1 = ConfigMerger.Merge(baseCfg, localChangedCategories, remoteChangedLangOnly, now);
        Assert.Equal(["anime_game"], merge1.MergedConfig.DisabledPresetCategories);
        Assert.Equal("ja-JP", merge1.MergedConfig.BroadcastLanguage);
        Assert.True(merge1.HasLocalChangesToPersist);
        Assert.True(merge1.HasRemoteChangesToPush);

        // 2. Single-side re-enable: base had ["anime_game", "dev"], local re-enables "dev", remote untouched.
        AppConfig baseTwoDisabled = baseCfg with { DisabledPresetCategories = ["anime_game", "dev"] };
        AppConfig localReEnabledDev = baseTwoDisabled with
        {
            DisabledPresetCategories = ["anime_game"],
            LastModifiedUtc = tLocal,
            LastModifiedByTag = "dev-local"
        };
        ConfigMergeResult merge2 = ConfigMerger.Merge(baseTwoDisabled, localReEnabledDev, baseTwoDisabled, now);
        Assert.Equal(["anime_game"], merge2.MergedConfig.DisabledPresetCategories);
        Assert.False(merge2.HasLocalChangesToPersist);
        Assert.True(merge2.HasRemoteChangesToPush);

        // 3. SemanticEquals detects differences solely in DisabledPresetCategories.
        AppConfig remoteDisabledCreativeOnly = baseCfg with
        {
            DisabledPresetCategories = ["creative"],
            LastModifiedUtc = tRemote,
            LastModifiedByTag = "dev-remote"
        };
        ConfigMergeResult merge3 = ConfigMerger.Merge(baseCfg, baseCfg, remoteDisabledCreativeOnly, now);
        Assert.Equal(["creative"], merge3.MergedConfig.DisabledPresetCategories);
        Assert.True(merge3.HasLocalChangesToPersist);
        Assert.False(merge3.HasRemoteChangesToPush);

        // 4. SemanticEquals treats casing/order/duplicate differences as identical (no-op sync).
        AppConfig equivalentLocal = baseCfg with
        {
            DisabledPresetCategories = ["DEV", "anime_game", "dev", " "],
            LastModifiedUtc = tLocal,
            LastModifiedByTag = "dev-a"
        };
        AppConfig equivalentRemote = baseCfg with
        {
            DisabledPresetCategories = ["anime_game", "dev"],
            LastModifiedUtc = tRemote,
            LastModifiedByTag = "dev-b"
        };
        ConfigMergeResult noOpNormalized = ConfigMerger.Merge(baseCfg, equivalentLocal, equivalentRemote, now);
        Assert.Equal(["anime_game", "dev"], noOpNormalized.MergedConfig.DisabledPresetCategories);
        Assert.False(noOpNormalized.HasLocalChangesToPersist);
        Assert.False(noOpNormalized.HasRemoteChangesToPush);

        // 5. Concurrent conflicting changes resolve by newer timestamp, and equal-timestamp ties break commutatively by tag.
        AppConfig conflictOlder = baseCfg with
        {
            DisabledPresetCategories = ["anime_game"],
            LastModifiedUtc = tLocal,
            LastModifiedByTag = "dev-z"
        };
        AppConfig conflictNewer = baseCfg with
        {
            DisabledPresetCategories = ["emulator"],
            LastModifiedUtc = tRemote,
            LastModifiedByTag = "dev-a"
        };
        ConfigMergeResult newerWins = ConfigMerger.Merge(baseCfg, conflictOlder, conflictNewer, now);
        Assert.Equal(["emulator"], newerWins.MergedConfig.DisabledPresetCategories);

        AppConfig tieAlpha = baseCfg with
        {
            DisabledPresetCategories = ["anime_game"],
            LastModifiedUtc = tRemote,
            LastModifiedByTag = "device-alpha"
        };
        AppConfig tieZeta = baseCfg with
        {
            DisabledPresetCategories = ["dev", "game"],
            LastModifiedUtc = tRemote,
            LastModifiedByTag = "device-zeta"
        };
        ConfigMergeResult tieAB = ConfigMerger.Merge(baseCfg, tieAlpha, tieZeta, now);
        ConfigMergeResult tieBA = ConfigMerger.Merge(baseCfg, tieZeta, tieAlpha, now);
        Assert.Equal(["dev", "game"], tieAB.MergedConfig.DisabledPresetCategories);
        Assert.Equal(["dev", "game"], tieBA.MergedConfig.DisabledPresetCategories);
    }
}
