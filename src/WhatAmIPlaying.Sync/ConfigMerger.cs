namespace WhatAmIPlaying.Sync;

using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Rules;

/// <summary>
/// Result of a deterministic 3-way configuration merge (<c>base</c>, <c>local</c>, <c>remote</c>).
/// </summary>
public sealed record ConfigMergeResult(
    AppConfig MergedConfig,
    bool HasLocalChangesToPersist,
    bool HasRemoteChangesToPush,
    int RulesAdded,
    int RulesUpdated,
    int RulesDeleted
);

/// <summary>
/// Deterministic 3-way merger for <see cref="AppConfig"/> covering <c>CustomRules</c> (by <c>RuleId</c>
/// with 90-day <see cref="DeletionTombstone"/> precedence and <c>UpdatedAtUtc</c> LWW + <c>LastModifiedByTag</c> tie-break),
/// <c>PresetOverrides</c> (by <c>PresetId</c>), and scalar settings.
/// </summary>
public static class ConfigMerger
{
    public static readonly TimeSpan TombstoneRetention = TimeSpan.FromDays(90);

    public static ConfigMergeResult Merge(
        AppConfig? baseConfig,
        AppConfig localConfig,
        AppConfig remoteConfig,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(localConfig);
        ArgumentNullException.ThrowIfNull(remoteConfig);

        AppConfigJsonCodec.ValidateAppConfigSchemaVersion(localConfig.SchemaVersion);
        AppConfigJsonCodec.ValidateAppConfigSchemaVersion(remoteConfig.SchemaVersion);
        if (baseConfig is not null)
            AppConfigJsonCodec.ValidateAppConfigSchemaVersion(baseConfig.SchemaVersion);

        AppConfig local = localConfig.WithClampedTimings();
        AppConfig remote = remoteConfig.WithClampedTimings();
        AppConfig? ancestor = baseConfig?.WithClampedTimings();

        (List<Rule> mergedRules, List<DeletionTombstone> mergedTombstones) = MergeRulesAndTombstones(ancestor, local, remote, nowUtc);
        List<RuleOverride> mergedOverrides = MergePresetOverrides(ancestor, local, remote);

        string broadcastLanguage = MergeScalar(ancestor, local, remote, static c => c.BroadcastLanguage, StringComparer.Ordinal);
        PersonaOnlineMode personaOnlineMode = MergeScalar(ancestor, local, remote, static c => c.PersonaOnlineMode);
        MusicDisplayMode musicDisplayMode = MergeScalar(ancestor, local, remote, static c => c.MusicDisplayMode);
        string musicTemplate = MergeScalar(ancestor, local, remote, static c => c.MusicTemplate, StringComparer.Ordinal);
        string musicStaticTemplate = MergeScalar(ancestor, local, remote, static c => c.MusicStaticTemplate, StringComparer.Ordinal);
        IReadOnlyList<string> allowedMediaSources = MergeMediaSources(ancestor is not null, ancestor?.AllowedMediaSources, local.AllowedMediaSources, remote.AllowedMediaSources, local, remote);
        IReadOnlyList<string> disabledPresetCategories = MergeDisabledPresetCategories(ancestor is not null, ancestor?.DisabledPresetCategories, local.DisabledPresetCategories, remote.DisabledPresetCategories, local, remote);
        int entryDebounceSeconds = MergeScalar(ancestor, local, remote, static c => c.EntryDebounceSeconds);
        int exitGraceSeconds = MergeScalar(ancestor, local, remote, static c => c.ExitGraceSeconds);
        int mediaTrackDebounceSeconds = MergeScalar(ancestor, local, remote, static c => c.MediaTrackDebounceSeconds);
        int windowsAfkMinutes = MergeScalar(ancestor, local, remote, static c => c.WindowsAfkMinutes);
        int windowsFullscreenAfkMinutes = MergeScalar(ancestor, local, remote, static c => c.WindowsFullscreenAfkMinutes);

        var candidate = new AppConfig(
            SchemaVersion: AppConfig.CurrentSchemaVersion,
            BroadcastLanguage: broadcastLanguage,
            PersonaOnlineMode: personaOnlineMode,
            MusicDisplayMode: musicDisplayMode,
            MusicTemplate: musicTemplate,
            MusicStaticTemplate: musicStaticTemplate,
            AllowedMediaSources: allowedMediaSources,
            EntryDebounceSeconds: entryDebounceSeconds,
            ExitGraceSeconds: exitGraceSeconds,
            MediaTrackDebounceSeconds: mediaTrackDebounceSeconds,
            WindowsAfkMinutes: windowsAfkMinutes,
            WindowsFullscreenAfkMinutes: windowsFullscreenAfkMinutes,
            CustomRules: mergedRules,
            PresetOverrides: mergedOverrides,
            Tombstones: mergedTombstones,
            LastModifiedUtc: local.LastModifiedUtc,
            LastModifiedByTag: local.LastModifiedByTag,
            DisabledPresetCategories: disabledPresetCategories).WithClampedTimings();

        bool hasLocalChanges = !SemanticEquals(local, candidate);
        bool hasRemoteChanges = !SemanticEquals(remote, candidate);

        (DateTimeOffset finalModifiedUtc, string finalModifiedTag) = DetermineFinalMetadata(
            local, remote, nowUtc, hasLocalChanges, hasRemoteChanges);

        AppConfig merged = candidate with
        {
            LastModifiedUtc = finalModifiedUtc,
            LastModifiedByTag = finalModifiedTag
        };

        (int added, int updated, int deleted) = ComputeRuleDiff(local.CustomRules, merged.CustomRules);

        return new ConfigMergeResult(
            MergedConfig: merged,
            HasLocalChangesToPersist: hasLocalChanges,
            HasRemoteChangesToPush: hasRemoteChanges,
            RulesAdded: added,
            RulesUpdated: updated,
            RulesDeleted: deleted);
    }

    public static (int Added, int Updated, int Deleted) ComputeRuleDiff(
        IReadOnlyList<Rule> beforeRules,
        IReadOnlyList<Rule> afterRules)
    {
        var beforeMap = IndexRules(beforeRules);
        var afterMap = IndexRules(afterRules);

        int added = 0;
        int updated = 0;
        int deleted = 0;

        foreach (KeyValuePair<string, Rule> kv in afterMap)
        {
            if (!beforeMap.TryGetValue(kv.Key, out Rule? prev))
                added++;
            else if (!RuleContentEquals(prev, kv.Value))
                updated++;
        }

        foreach (string ruleId in beforeMap.Keys)
        {
            if (!afterMap.ContainsKey(ruleId))
                deleted++;
        }

        return (added, updated, deleted);
    }

    private static (List<Rule> Rules, List<DeletionTombstone> Tombstones) MergeRulesAndTombstones(
        AppConfig? ancestor,
        AppConfig local,
        AppConfig remote,
        DateTimeOffset nowUtc)
    {
        Dictionary<string, Rule> baseMap = ancestor is not null ? IndexRules(ancestor.CustomRules) : new Dictionary<string, Rule>(StringComparer.Ordinal);
        Dictionary<string, Rule> localMap = IndexRules(local.CustomRules);
        Dictionary<string, Rule> remoteMap = IndexRules(remote.CustomRules);

        Dictionary<string, (DeletionTombstone Tombstone, string SourceTag)> tombMap = MergeIncomingTombstones(local, remote);

        var allRuleIds = new HashSet<string>(StringComparer.Ordinal);
        allRuleIds.UnionWith(baseMap.Keys);
        allRuleIds.UnionWith(localMap.Keys);
        allRuleIds.UnionWith(remoteMap.Keys);
        allRuleIds.UnionWith(tombMap.Keys);

        DateTimeOffset tombstoneCutoff = nowUtc - TombstoneRetention;
        var resolvedRules = new List<Rule>(allRuleIds.Count);
        var resolvedTombstones = new Dictionary<string, DeletionTombstone>(StringComparer.Ordinal);

        foreach (string ruleId in allRuleIds)
        {
            baseMap.TryGetValue(ruleId, out Rule? b);
            localMap.TryGetValue(ruleId, out Rule? l);
            remoteMap.TryGetValue(ruleId, out Rule? r);
            bool hasTomb = tombMap.TryGetValue(ruleId, out (DeletionTombstone Tombstone, string SourceTag) tombEntry);

            if (hasTomb)
            {
                DeletionTombstone tomb = tombEntry.Tombstone;
                Rule? survivingCandidate = ResolveRuleCandidateWithExplicitTombstone(b, l, r, local, remote);

                if (survivingCandidate is null)
                {
                    if (tomb.DeletedAtUtc >= tombstoneCutoff)
                        resolvedTombstones[ruleId] = tomb;
                    continue;
                }

                // Tombstone wins when DeletedAtUtc > otherSide.UpdatedAtUtc, or when the surviving rule
                // was untouched relative to base (or tie-broken by LastModifiedByTag on equal timestamp).
                bool tombstoneWins = tomb.DeletedAtUtc > survivingCandidate.UpdatedAtUtc
                    || (tomb.DeletedAtUtc == survivingCandidate.UpdatedAtUtc
                        && ((b is not null && RuleContentEquals(b, survivingCandidate))
                            || string.CompareOrdinal(tombEntry.SourceTag, GetRuleOwnerTag(survivingCandidate, l, r, local, remote)) > 0));

                if (tombstoneWins)
                {
                    if (tomb.DeletedAtUtc >= tombstoneCutoff)
                        resolvedTombstones[ruleId] = tomb;
                }
                else
                {
                    // Rule was modified/re-created strictly after the tombstone -> rule survives, stale tombstone dropped.
                    resolvedRules.Add(survivingCandidate);
                }
            }
            else
            {
                Rule? winner = ResolveCandidateWithoutTombstone(b, l, r, local, remote);
                if (winner is not null)
                {
                    resolvedRules.Add(winner);
                }
                else if (b is not null)
                {
                    // Implicit 3-way deletion (rule existed in base and was removed without explicit tombstone).
                    DateTimeOffset implicitDeletedAt = l is null && r is not null
                        ? local.LastModifiedUtc
                        : r is null && l is not null
                            ? remote.LastModifiedUtc
                            : local.LastModifiedUtc >= remote.LastModifiedUtc
                                ? local.LastModifiedUtc
                                : remote.LastModifiedUtc;

                    if (implicitDeletedAt >= tombstoneCutoff)
                        resolvedTombstones[ruleId] = new DeletionTombstone(ruleId, implicitDeletedAt);
                }
            }
        }

        resolvedRules.Sort(static (a, b) => string.CompareOrdinal(a.RuleId, b.RuleId));
        var tombList = new List<DeletionTombstone>(resolvedTombstones.Values);
        tombList.Sort(static (a, b) => string.CompareOrdinal(a.RuleId, b.RuleId));

        return (resolvedRules, tombList);
    }

    private static Rule? ResolveRuleCandidateWithExplicitTombstone(
        Rule? baseRule,
        Rule? localRule,
        Rule? remoteRule,
        AppConfig localConfig,
        AppConfig remoteConfig)
    {
        if (localRule is not null && remoteRule is not null)
        {
            if (RuleContentEquals(localRule, remoteRule))
            {
                return PickByLww(
                    localRule, localRule.UpdatedAtUtc, localConfig.LastModifiedByTag,
                    remoteRule, remoteRule.UpdatedAtUtc, remoteConfig.LastModifiedByTag);
            }

            if (baseRule is not null)
            {
                bool localChanged = !RuleContentEquals(baseRule, localRule);
                bool remoteChanged = !RuleContentEquals(baseRule, remoteRule);

                if (localChanged && !remoteChanged)
                    return localRule;
                if (remoteChanged && !localChanged)
                    return remoteRule;
            }

            return PickByLww(
                localRule, localRule.UpdatedAtUtc, localConfig.LastModifiedByTag,
                remoteRule, remoteRule.UpdatedAtUtc, remoteConfig.LastModifiedByTag);
        }

        // When an explicit tombstone exists, return the surviving rule directly so its UpdatedAtUtc
        // is compared against tomb.DeletedAtUtc rather than an unrelated config-level LastModifiedUtc.
        return localRule ?? remoteRule;
    }

    private static Rule? ResolveCandidateWithoutTombstone(
        Rule? baseRule,
        Rule? localRule,
        Rule? remoteRule,
        AppConfig localConfig,
        AppConfig remoteConfig)
    {
        if (localRule is not null && remoteRule is not null)
        {
            if (RuleContentEquals(localRule, remoteRule))
            {
                return PickByLww(
                    localRule, localRule.UpdatedAtUtc, localConfig.LastModifiedByTag,
                    remoteRule, remoteRule.UpdatedAtUtc, remoteConfig.LastModifiedByTag);
            }

            if (baseRule is not null)
            {
                bool localChanged = !RuleContentEquals(baseRule, localRule);
                bool remoteChanged = !RuleContentEquals(baseRule, remoteRule);

                if (localChanged && !remoteChanged)
                    return localRule;
                if (remoteChanged && !localChanged)
                    return remoteRule;
            }

            return PickByLww(
                localRule, localRule.UpdatedAtUtc, localConfig.LastModifiedByTag,
                remoteRule, remoteRule.UpdatedAtUtc, remoteConfig.LastModifiedByTag);
        }

        if (localRule is not null)
        {
            if (baseRule is null)
                return localRule; // Added on local

            if (RuleContentEquals(baseRule, localRule))
                return null; // Unchanged on local, deleted on remote

            return localRule.UpdatedAtUtc >= remoteConfig.LastModifiedUtc ? localRule : null;
        }

        if (remoteRule is not null)
        {
            if (baseRule is null)
                return remoteRule; // Added on remote

            if (RuleContentEquals(baseRule, remoteRule))
                return null; // Unchanged on remote, deleted on local

            return remoteRule.UpdatedAtUtc >= localConfig.LastModifiedUtc ? remoteRule : null;
        }

        return null;
    }

    private static List<RuleOverride> MergePresetOverrides(
        AppConfig? ancestor,
        AppConfig local,
        AppConfig remote)
    {
        Dictionary<string, RuleOverride> baseMap = ancestor is not null
            ? IndexOverrides(ancestor.PresetOverrides)
            : new Dictionary<string, RuleOverride>(StringComparer.Ordinal);
        Dictionary<string, RuleOverride> localMap = IndexOverrides(local.PresetOverrides);
        Dictionary<string, RuleOverride> remoteMap = IndexOverrides(remote.PresetOverrides);

        var allPresetIds = new HashSet<string>(StringComparer.Ordinal);
        allPresetIds.UnionWith(baseMap.Keys);
        allPresetIds.UnionWith(localMap.Keys);
        allPresetIds.UnionWith(remoteMap.Keys);

        var merged = new List<RuleOverride>(allPresetIds.Count);
        foreach (string presetId in allPresetIds)
        {
            baseMap.TryGetValue(presetId, out RuleOverride? b);
            localMap.TryGetValue(presetId, out RuleOverride? l);
            remoteMap.TryGetValue(presetId, out RuleOverride? r);

            RuleOverride? winner = ResolveOverride(b, l, r, local, remote);
            if (winner is not null)
                merged.Add(winner);
        }

        merged.Sort(static (a, b) => string.CompareOrdinal(a.PresetId, b.PresetId));
        return merged;
    }

    private static RuleOverride? ResolveOverride(
        RuleOverride? baseOv,
        RuleOverride? localOv,
        RuleOverride? remoteOv,
        AppConfig localConfig,
        AppConfig remoteConfig)
    {
        if (localOv is not null && remoteOv is not null)
        {
            if (OverrideContentEquals(localOv, remoteOv))
            {
                return PickByLww(
                    localOv, localOv.UpdatedAtUtc, localConfig.LastModifiedByTag,
                    remoteOv, remoteOv.UpdatedAtUtc, remoteConfig.LastModifiedByTag);
            }

            if (baseOv is not null)
            {
                bool localChanged = !OverrideContentEquals(baseOv, localOv);
                bool remoteChanged = !OverrideContentEquals(baseOv, remoteOv);

                if (localChanged && !remoteChanged)
                    return localOv;
                if (remoteChanged && !localChanged)
                    return remoteOv;
            }

            return PickByLww(
                localOv, localOv.UpdatedAtUtc, localConfig.LastModifiedByTag,
                remoteOv, remoteOv.UpdatedAtUtc, remoteConfig.LastModifiedByTag);
        }

        if (localOv is not null)
        {
            if (baseOv is null)
                return localOv;
            if (OverrideContentEquals(baseOv, localOv))
                return null;
            return localOv.UpdatedAtUtc >= remoteConfig.LastModifiedUtc ? localOv : null;
        }

        if (remoteOv is not null)
        {
            if (baseOv is null)
                return remoteOv;
            if (OverrideContentEquals(baseOv, remoteOv))
                return null;
            return remoteOv.UpdatedAtUtc >= localConfig.LastModifiedUtc ? remoteOv : null;
        }

        return null;
    }

    private static T MergeScalar<T>(
        AppConfig? ancestor,
        AppConfig localConfig,
        AppConfig remoteConfig,
        Func<AppConfig, T> selector,
        IEqualityComparer<T>? comparer = null)
    {
        IEqualityComparer<T> cmp = comparer ?? EqualityComparer<T>.Default;
        T localValue = selector(localConfig);
        T remoteValue = selector(remoteConfig);
        if (cmp.Equals(localValue, remoteValue))
            return localValue;

        if (ancestor is not null)
        {
            T baseValue = selector(ancestor);
            bool localChanged = !cmp.Equals(baseValue, localValue);
            bool remoteChanged = !cmp.Equals(baseValue, remoteValue);

            if (localChanged && !remoteChanged)
                return localValue;
            if (remoteChanged && !localChanged)
                return remoteValue;
        }

        return PickByLww(
            localValue, localConfig.LastModifiedUtc, localConfig.LastModifiedByTag,
            remoteValue, remoteConfig.LastModifiedUtc, remoteConfig.LastModifiedByTag);
    }

    private static IReadOnlyList<string> MergeMediaSources(
        bool hasBase,
        IReadOnlyList<string>? baseList,
        IReadOnlyList<string> localList,
        IReadOnlyList<string> remoteList,
        AppConfig localConfig,
        AppConfig remoteConfig)
    {
        List<string> normLocal = NormalizeMediaSources(localList);
        List<string> normRemote = NormalizeMediaSources(remoteList);

        if (normLocal.SequenceEqual(normRemote, StringComparer.Ordinal))
            return normLocal;

        if (hasBase && baseList is not null)
        {
            List<string> normBase = NormalizeMediaSources(baseList);
            bool localChanged = !normBase.SequenceEqual(normLocal, StringComparer.Ordinal);
            bool remoteChanged = !normBase.SequenceEqual(normRemote, StringComparer.Ordinal);

            if (localChanged && !remoteChanged)
                return normLocal;
            if (remoteChanged && !localChanged)
                return normRemote;
        }

        return PickByLww(
            normLocal, localConfig.LastModifiedUtc, localConfig.LastModifiedByTag,
            normRemote, remoteConfig.LastModifiedUtc, remoteConfig.LastModifiedByTag);
    }

    private static IReadOnlyList<string> MergeDisabledPresetCategories(
        bool hasBase,
        IReadOnlyList<string>? baseList,
        IReadOnlyList<string>? localList,
        IReadOnlyList<string>? remoteList,
        AppConfig localConfig,
        AppConfig remoteConfig)
    {
        IReadOnlyList<string> normLocal = PresetCategories.NormalizeCategoryList(localList);
        IReadOnlyList<string> normRemote = PresetCategories.NormalizeCategoryList(remoteList);

        if (normLocal.SequenceEqual(normRemote, StringComparer.Ordinal))
            return normLocal;

        if (hasBase)
        {
            IReadOnlyList<string> normBase = PresetCategories.NormalizeCategoryList(baseList);
            bool localChanged = !normBase.SequenceEqual(normLocal, StringComparer.Ordinal);
            bool remoteChanged = !normBase.SequenceEqual(normRemote, StringComparer.Ordinal);

            if (localChanged && !remoteChanged)
                return normLocal;
            if (remoteChanged && !localChanged)
                return normRemote;
        }

        return PickByLww(
            normLocal, localConfig.LastModifiedUtc, localConfig.LastModifiedByTag,
            normRemote, remoteConfig.LastModifiedUtc, remoteConfig.LastModifiedByTag);
    }

    private static List<string> NormalizeMediaSources(IReadOnlyList<string> sources)
    {
        if (sources.Count == 0)
            return [];

        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (string item in sources)
        {
            if (string.IsNullOrWhiteSpace(item))
                continue;
            set.Add(item.Trim().ToLowerInvariant());
        }

        var list = new List<string>(set);
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    private static T PickByLww<T>(
        T localItem,
        DateTimeOffset localUpdatedAt,
        string localTag,
        T remoteItem,
        DateTimeOffset remoteUpdatedAt,
        string remoteTag)
    {
        int timeCmp = localUpdatedAt.CompareTo(remoteUpdatedAt);
        if (timeCmp > 0)
            return localItem;
        if (timeCmp < 0)
            return remoteItem;

        // Deterministic tie-breaker: lexicographically greater LastModifiedByTag wins.
        int tagCmp = string.CompareOrdinal(localTag, remoteTag);
        return tagCmp >= 0 ? localItem : remoteItem;
    }

    private static string GetRuleOwnerTag(Rule winner, Rule? localRule, Rule? remoteRule, AppConfig local, AppConfig remote)
    {
        if (ReferenceEquals(winner, localRule))
            return local.LastModifiedByTag;
        if (ReferenceEquals(winner, remoteRule))
            return remote.LastModifiedByTag;
        return string.CompareOrdinal(local.LastModifiedByTag, remote.LastModifiedByTag) >= 0
            ? local.LastModifiedByTag
            : remote.LastModifiedByTag;
    }

    private static Dictionary<string, (DeletionTombstone Tombstone, string SourceTag)> MergeIncomingTombstones(
        AppConfig local,
        AppConfig remote)
    {
        var map = new Dictionary<string, (DeletionTombstone Tombstone, string SourceTag)>(StringComparer.Ordinal);

        foreach (DeletionTombstone tomb in local.Tombstones)
        {
            if (string.IsNullOrWhiteSpace(tomb.RuleId))
                continue;
            if (!map.TryGetValue(tomb.RuleId, out var existing) || tomb.DeletedAtUtc > existing.Tombstone.DeletedAtUtc)
                map[tomb.RuleId] = (tomb, local.LastModifiedByTag);
        }

        foreach (DeletionTombstone tomb in remote.Tombstones)
        {
            if (string.IsNullOrWhiteSpace(tomb.RuleId))
                continue;
            if (!map.TryGetValue(tomb.RuleId, out var existing))
            {
                map[tomb.RuleId] = (tomb, remote.LastModifiedByTag);
            }
            else if (tomb.DeletedAtUtc > existing.Tombstone.DeletedAtUtc
                     || (tomb.DeletedAtUtc == existing.Tombstone.DeletedAtUtc
                         && string.CompareOrdinal(remote.LastModifiedByTag, existing.SourceTag) > 0))
            {
                map[tomb.RuleId] = (tomb, remote.LastModifiedByTag);
            }
        }

        return map;
    }

    private static Dictionary<string, Rule> IndexRules(IReadOnlyList<Rule> rules)
    {
        var map = new Dictionary<string, Rule>(rules.Count, StringComparer.Ordinal);
        foreach (Rule rule in rules)
        {
            if (string.IsNullOrWhiteSpace(rule.RuleId))
                continue;
            if (!map.TryGetValue(rule.RuleId, out Rule? existing) || rule.UpdatedAtUtc >= existing.UpdatedAtUtc)
                map[rule.RuleId] = rule;
        }

        return map;
    }

    private static Dictionary<string, RuleOverride> IndexOverrides(IReadOnlyList<RuleOverride> overrides)
    {
        var map = new Dictionary<string, RuleOverride>(overrides.Count, StringComparer.Ordinal);
        foreach (RuleOverride ov in overrides)
        {
            if (string.IsNullOrWhiteSpace(ov.PresetId))
                continue;
            if (!map.TryGetValue(ov.PresetId, out RuleOverride? existing) || ov.UpdatedAtUtc >= existing.UpdatedAtUtc)
                map[ov.PresetId] = ov;
        }

        return map;
    }

    private static (DateTimeOffset ModifiedUtc, string ModifiedTag) DetermineFinalMetadata(
        AppConfig local,
        AppConfig remote,
        DateTimeOffset nowUtc,
        bool hasLocalChanges,
        bool hasRemoteChanges)
    {
        if (!hasLocalChanges && !hasRemoteChanges)
        {
            return local.LastModifiedUtc >= remote.LastModifiedUtc
                ? (local.LastModifiedUtc, local.LastModifiedByTag)
                : (remote.LastModifiedUtc, remote.LastModifiedByTag);
        }

        if (hasLocalChanges && !hasRemoteChanges)
            return (remote.LastModifiedUtc, remote.LastModifiedByTag);

        if (!hasLocalChanges && hasRemoteChanges)
            return (local.LastModifiedUtc, local.LastModifiedByTag);

        DateTimeOffset maxExisting = local.LastModifiedUtc >= remote.LastModifiedUtc
            ? local.LastModifiedUtc
            : remote.LastModifiedUtc;
        DateTimeOffset mergedTimestamp = nowUtc >= maxExisting ? nowUtc : maxExisting;
        return (mergedTimestamp, local.LastModifiedByTag);
    }

    private static bool SemanticEquals(AppConfig a, AppConfig b)
    {
        if (a.SchemaVersion != b.SchemaVersion
            || !string.Equals(a.BroadcastLanguage, b.BroadcastLanguage, StringComparison.Ordinal)
            || a.PersonaOnlineMode != b.PersonaOnlineMode
            || a.MusicDisplayMode != b.MusicDisplayMode
            || !string.Equals(a.MusicTemplate, b.MusicTemplate, StringComparison.Ordinal)
            || !string.Equals(a.MusicStaticTemplate, b.MusicStaticTemplate, StringComparison.Ordinal)
            || a.EntryDebounceSeconds != b.EntryDebounceSeconds
            || a.ExitGraceSeconds != b.ExitGraceSeconds
            || a.MediaTrackDebounceSeconds != b.MediaTrackDebounceSeconds
            || a.WindowsAfkMinutes != b.WindowsAfkMinutes
            || a.WindowsFullscreenAfkMinutes != b.WindowsFullscreenAfkMinutes)
        {
            return false;
        }

        if (!NormalizeMediaSources(a.AllowedMediaSources).SequenceEqual(NormalizeMediaSources(b.AllowedMediaSources), StringComparer.Ordinal))
            return false;

        if (!PresetCategories.NormalizeCategoryList(a.DisabledPresetCategories)
            .SequenceEqual(PresetCategories.NormalizeCategoryList(b.DisabledPresetCategories), StringComparer.Ordinal))
        {
            return false;
        }

        Dictionary<string, Rule> rulesA = IndexRules(a.CustomRules);
        Dictionary<string, Rule> rulesB = IndexRules(b.CustomRules);
        if (rulesA.Count != rulesB.Count)
            return false;
        foreach (KeyValuePair<string, Rule> kv in rulesA)
        {
            if (!rulesB.TryGetValue(kv.Key, out Rule? other) || !RuleContentEquals(kv.Value, other))
                return false;
        }

        Dictionary<string, RuleOverride> ovA = IndexOverrides(a.PresetOverrides);
        Dictionary<string, RuleOverride> ovB = IndexOverrides(b.PresetOverrides);
        if (ovA.Count != ovB.Count)
            return false;
        foreach (KeyValuePair<string, RuleOverride> kv in ovA)
        {
            if (!ovB.TryGetValue(kv.Key, out RuleOverride? other) || !OverrideContentEquals(kv.Value, other))
                return false;
        }

        var tombsA = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (DeletionTombstone t in a.Tombstones)
            tombsA[t.RuleId] = t.DeletedAtUtc;

        var tombsB = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (DeletionTombstone t in b.Tombstones)
            tombsB[t.RuleId] = t.DeletedAtUtc;

        if (tombsA.Count != tombsB.Count)
            return false;
        foreach (KeyValuePair<string, DateTimeOffset> kv in tombsA)
        {
            if (!tombsB.TryGetValue(kv.Key, out DateTimeOffset otherDt) || kv.Value != otherDt)
                return false;
        }

        return true;
    }

    private static bool RuleContentEquals(Rule a, Rule b) =>
        string.Equals(a.RuleId, b.RuleId, StringComparison.Ordinal)
        && a.Platform == b.Platform
        && string.Equals(a.TargetPlatformId, b.TargetPlatformId, StringComparison.Ordinal)
        && a.Tier == b.Tier
        && a.TrackingMode == b.TrackingMode
        && string.Equals(a.DisplayTemplate, b.DisplayTemplate, StringComparison.Ordinal)
        && string.Equals(a.PathContains, b.PathContains, StringComparison.Ordinal)
        && string.Equals(a.WindowTitleRegex, b.WindowTitleRegex, StringComparison.Ordinal)
        && string.Equals(a.JvmMainTargetRegex, b.JvmMainTargetRegex, StringComparison.Ordinal)
        && a.AllowRawWindowTitle == b.AllowRawWindowTitle
        && a.Enabled == b.Enabled;

    private static bool OverrideContentEquals(RuleOverride a, RuleOverride b) =>
        string.Equals(a.PresetId, b.PresetId, StringComparison.Ordinal)
        && a.Enabled == b.Enabled
        && string.Equals(a.DisplayTemplateOverride, b.DisplayTemplateOverride, StringComparison.Ordinal)
        && a.TrackingModeOverride == b.TrackingModeOverride;
}
