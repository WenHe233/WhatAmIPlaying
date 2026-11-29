namespace WhatAmIPlaying.Core.Rules;

using System.Text.RegularExpressions;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Sanitization;

public sealed record RuleCandidate(
    PriorityTier Tier,
    string DisplayText,
    string RuleOrSourceId,
    string PlatformId,
    bool IsMedia,
    long ProcessKey,
    bool IsHeldByTransientGrace
);

public sealed record RuleEvaluationResult(
    RuleCandidate? Candidate,
    MatchExplanation Explanation
);

/// <summary>
/// Deterministic rule evaluator implementing privacy gates, linear-time regex matching,
/// unified Android ScreenOff / ScreenOffMediaOnly / StandbySleeping semantics ([P1-4]),
/// Android 45s call hold &amp; 20s full-screen quick-switch hold, media transient/pause graces,
/// and 5-stage MatchExplanation projection.
/// </summary>
public sealed class RuleEngine
{
    public static readonly TimeSpan AndroidCallHoldDuration = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan AndroidQuickSwitchHoldDuration = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan AndroidScreenOffGraceDuration = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MediaTransientNullGraceDuration = TimeSpan.FromMilliseconds(4500);

    private readonly TimeProvider _time;
    private readonly SafeRegexCompiler _regexCompiler;

    // Stateful monotonic hold trackers
    private RuleCandidate? _lastActiveCandidateBeforeScreenOff;
    private RuleCandidate? _lastActiveAndroidTier3;
    private long? _callHoldStartedTs;
    private long? _quickSwitchHoldStartedTs;

    private RuleCandidate? _lastActiveMedia;
    private long? _mediaTransientGapStartedTs;
    private long? _mediaPausedStartedTs;

    public RuleEngine(TimeProvider time, SafeRegexCompiler? regexCompiler = null)
    {
        _time = time;
        _regexCompiler = regexCompiler ?? new SafeRegexCompiler();
    }

    public void ResetTransientHolds()
    {
        _lastActiveCandidateBeforeScreenOff = null;
        _lastActiveAndroidTier3 = null;
        _callHoldStartedTs = null;
        _quickSwitchHoldStartedTs = null;
        _lastActiveMedia = null;
        _mediaTransientGapStartedTs = null;
        _mediaPausedStartedTs = null;
    }

    public RuleEvaluationResult Evaluate(
        ActivitySnapshot? activity,
        MediaSnapshot? media,
        IdleState idle,
        PrivacyPauseState pause,
        AppConfig config,
        LocalDeviceConfig local,
        IReadOnlyList<PresetRule>? presets = null)
    {
        long nowTs = _time.GetTimestamp();
        IReadOnlyList<PresetRule> presetList = presets ?? PresetCatalog.BuiltIn;
        PlatformKind platform = activity?.Platform ?? PlatformKind.Unknown;

        ObservedApp? fg = activity?.ForegroundApp;
        string? fgId = string.IsNullOrWhiteSpace(fg?.PlatformId) ? null : fg.PlatformId.ToLowerInvariant();
        string? fgLabel = fg?.DisplayLabel;
        string? mediaSource = string.IsNullOrWhiteSpace(media?.SourceAppId) ? null : media.SourceAppId.ToLowerInvariant();

        // Gate 0a: Monotonic Privacy Pause
        if (pause.IsActiveAt(nowTs))
        {
            ResetTransientHolds();
            return BuildResult(
                candidate: null,
                verdict: RuleVerdictKind.PrivacyPaused,
                fgId: fgId,
                fgLabel: fgLabel,
                mediaSource: mediaSource,
                idle: idle,
                config: config,
                quickAddId: null,
                faultDetail: null,
                holdingCall: false,
                holdingQuickSwitch: false);
        }

        // Gate 0b: Immediate hard clear surfaces (Windows lock/suspend, Android StandbySleeping, lockapp.exe/logonui.exe)
        if (idle.Reason is IdleReason.SessionLocked or IdleReason.SystemSuspending or IdleReason.StandbySleeping
            || HardSensitiveDenylist.IsSessionLockApp(platform, fgId))
        {
            ResetTransientHolds();
            var verdict = HardSensitiveDenylist.IsSessionLockApp(platform, fgId)
                ? RuleVerdictKind.BlockedByHardDenylist
                : RuleVerdictKind.NoActivityDetected;

            return BuildResult(
                candidate: null,
                verdict: verdict,
                fgId: fgId,
                fgLabel: fgLabel,
                mediaSource: mediaSource,
                idle: idle,
                config: config,
                quickAddId: null,
                faultDetail: null,
                holdingCall: false,
                holdingQuickSwitch: false);
        }

        // Gate 0c: Unified Android ScreenOff 0..60s grace ([P1-4])
        if (idle.Reason == IdleReason.ScreenOff)
        {
            if (idle.IdleDuration < AndroidScreenOffGraceDuration)
            {
                if (_lastActiveCandidateBeforeScreenOff is { } heldBeforeOff)
                {
                    var held = heldBeforeOff with { IsHeldByTransientGrace = true };
                    return BuildResult(
                        candidate: held,
                        verdict: held.IsMedia ? RuleVerdictKind.MatchedMedia : RuleVerdictKind.MatchedRule,
                        fgId: fgId,
                        fgLabel: fgLabel,
                        mediaSource: mediaSource,
                        idle: idle,
                        config: config,
                        quickAddId: null,
                        faultDetail: null,
                        holdingCall: false,
                        holdingQuickSwitch: false);
                }

                return BuildResult(
                    candidate: null,
                    verdict: RuleVerdictKind.NoActivityDetected,
                    fgId: fgId,
                    fgLabel: fgLabel,
                    mediaSource: mediaSource,
                    idle: idle,
                    config: config,
                    quickAddId: null,
                    faultDetail: null,
                    holdingCall: false,
                    holdingQuickSwitch: false);
            }

            // >= 60s under ScreenOff falls through to ScreenOffMediaOnly / Standby behavior
            idle = idle with
            {
                Reason = local.ScreenOffMusicContinuity ? IdleReason.ScreenOffMediaOnly : IdleReason.StandbySleeping
            };
            if (idle.Reason == IdleReason.StandbySleeping)
            {
                ResetTransientHolds();
                return BuildResult(
                    candidate: null,
                    verdict: RuleVerdictKind.NoActivityDetected,
                    fgId: fgId,
                    fgLabel: fgLabel,
                    mediaSource: mediaSource,
                    idle: idle,
                    config: config,
                    quickAddId: null,
                    faultDetail: null,
                    holdingCall: false,
                    holdingQuickSwitch: false);
            }
        }

        bool allowAppTiers = idle.Reason == IdleReason.Active;
        bool allowMediaTier = local.MediaSyncEnabled && idle.Reason switch
        {
            IdleReason.Active => true,
            IdleReason.UserInputIdle => true,
            IdleReason.ScreenOffMediaOnly => local.ScreenOffMusicContinuity,
            IdleReason.DisplayOffIdle => local.ScreenOffMusicContinuity,
            _ => false
        };

        // Step 1: Evaluate Tier 3 & Tier 2 applications (preserving background ProcessLifetime games when foreground is 1Password [P2-5])
        string? ruleFaultDetail = null;
        bool fgBlockedByHardDenylist = fgId is not null && HardSensitiveDenylist.IsBlockedApp(platform, fgId);
        bool fgIgnoredLauncher = fgId is not null && LauncherIgnoreList.Contains(fgId);
        bool fgBlockedBySensitiveTitle = fg?.WindowTitle is not null && HardSensitiveDenylist.ContainsSensitiveTitle(fg.WindowTitle);

        RuleCandidate? bestAppCandidate = null;
        if (allowAppTiers && activity is not null)
        {
            List<EffectiveRule> activeRules = BuildEffectiveRules(platform, config, presetList);
            bestAppCandidate = MatchBestAppCandidate(activity, activeRules, ref ruleFaultDetail);
        }

        // Step 2: Android 45s Call Hold & 20s Full-Screen Quick-Switch Hold ([UX P1-4] & [UX P2-2])
        bool holdingCall = false;
        bool holdingQuickSwitch = false;
        if (allowAppTiers && platform == PlatformKind.Android)
        {
            if (bestAppCandidate is { Tier: PriorityTier.NonSteamGame })
            {
                _lastActiveAndroidTier3 = bestAppCandidate;
                _callHoldStartedTs = null;
                _quickSwitchHoldStartedTs = null;
            }
            else if (bestAppCandidate is not null)
            {
                // Switched to another whitelisted Tier 2 app -> drop previous Tier 3 hold
                _lastActiveAndroidTier3 = null;
                _callHoldStartedTs = null;
                _quickSwitchHoldStartedTs = null;
            }
            else if (_lastActiveAndroidTier3 is { } prevTier3)
            {
                bool isCallInterruption = activity?.Interruption == TransientInterruptionKind.CallOrDialer
                                          || HardSensitiveDenylist.IsCallOrDialerPackage(fgId);
                if (isCallInterruption)
                {
                    _quickSwitchHoldStartedTs = null;
                    _callHoldStartedTs ??= nowTs;
                    if (_time.GetElapsedTime(_callHoldStartedTs.Value) < AndroidCallHoldDuration)
                    {
                        bestAppCandidate = prevTier3 with { IsHeldByTransientGrace = true };
                        holdingCall = true;
                    }
                    else
                    {
                        _lastActiveAndroidTier3 = null;
                        _callHoldStartedTs = null;
                    }
                }
                else
                {
                    // Full-screen quick-switch to an unwhitelisted app (split-screen stays in RunningApps with IsVisibleSplitScreen=true!)
                    _callHoldStartedTs = null;
                    _quickSwitchHoldStartedTs ??= nowTs;
                    if (_time.GetElapsedTime(_quickSwitchHoldStartedTs.Value) < AndroidQuickSwitchHoldDuration)
                    {
                        bestAppCandidate = prevTier3 with { IsHeldByTransientGrace = true };
                        holdingQuickSwitch = true;
                    }
                    else
                    {
                        _lastActiveAndroidTier3 = null;
                        _quickSwitchHoldStartedTs = null;
                    }
                }
            }
        }
        else if (!allowAppTiers)
        {
            _lastActiveAndroidTier3 = null;
            _callHoldStartedTs = null;
            _quickSwitchHoldStartedTs = null;
        }

        // Step 3: Resolve Tier 1 Media if no Tier 3/2 candidate won
        RuleCandidate? finalCandidate = bestAppCandidate;
        RuleVerdictKind finalVerdict;

        if (finalCandidate is not null)
        {
            finalVerdict = RuleVerdictKind.MatchedRule;
            // Keep media state updated passively so pause grace doesn't go stale
            if (allowMediaTier)
                EvaluateMediaCandidate(platform, media, config, local, nowTs);
        }
        else if (allowMediaTier)
        {
            RuleCandidate? mediaCandidate = EvaluateMediaCandidate(platform, media, config, local, nowTs);
            if (mediaCandidate is not null)
            {
                finalCandidate = mediaCandidate;
                finalVerdict = RuleVerdictKind.MatchedMedia;
            }
            else
            {
                finalVerdict = ResolveUnmatchedVerdict(
                    fgId, fgBlockedByHardDenylist, fgBlockedBySensitiveTitle, fgIgnoredLauncher, ruleFaultDetail);
            }
        }
        else
        {
            _lastActiveMedia = null;
            _mediaTransientGapStartedTs = null;
            _mediaPausedStartedTs = null;
            finalVerdict = ResolveUnmatchedVerdict(
                fgId, fgBlockedByHardDenylist, fgBlockedBySensitiveTitle, fgIgnoredLauncher, ruleFaultDetail);
        }

        // Remember last active candidate so an accidental Android ScreenOff can hold for <= 60s
        if (idle.Reason == IdleReason.Active)
            _lastActiveCandidateBeforeScreenOff = finalCandidate;

        string? quickAddId = finalVerdict == RuleVerdictKind.NoRuleMatched
                             && fgId is not null
                             && !fgBlockedByHardDenylist
                             && !fgIgnoredLauncher
            ? fgId
            : null;

        return BuildResult(
            candidate: finalCandidate,
            verdict: finalVerdict,
            fgId: fgId,
            fgLabel: fgLabel,
            mediaSource: mediaSource,
            idle: idle,
            config: config,
            quickAddId: quickAddId,
            faultDetail: ruleFaultDetail,
            holdingCall: holdingCall,
            holdingQuickSwitch: holdingQuickSwitch);
    }

    private RuleCandidate? MatchBestAppCandidate(
        ActivitySnapshot activity,
        List<EffectiveRule> activeRules,
        ref string? ruleFaultDetail)
    {
        if (activeRules.Count == 0)
            return null;

        var rulesByTarget = new Dictionary<string, List<EffectiveRule>>(StringComparer.Ordinal);
        foreach (EffectiveRule rule in activeRules)
        {
            if (!rulesByTarget.TryGetValue(rule.TargetPlatformId, out var list))
            {
                list = [];
                rulesByTarget[rule.TargetPlatformId] = list;
            }
            list.Add(rule);
        }

        // Collect all observed apps (ForegroundApp + RunningApps, avoiding duplicate evaluation of same instance)
        var observed = new List<ObservedApp>(activity.RunningApps.Count + 1);
        if (activity.ForegroundApp is not null)
            observed.Add(activity.ForegroundApp);

        foreach (ObservedApp app in activity.RunningApps)
        {
            if (activity.ForegroundApp is not null
                && app.ProcessKey != 0
                && app.ProcessKey == activity.ForegroundApp.ProcessKey
                && string.Equals(app.PlatformId, activity.ForegroundApp.PlatformId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (activity.ForegroundApp is not null
                && app.ProcessKey == 0
                && app.IsForeground
                && string.Equals(app.PlatformId, activity.ForegroundApp.PlatformId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            observed.Add(app);
        }

        ScoredCandidate? best = null;
        int orderIndex = 0;

        foreach (ObservedApp app in observed)
        {
            orderIndex++;
            if (string.IsNullOrWhiteSpace(app.PlatformId))
                continue;

            string id = app.PlatformId.ToLowerInvariant();
            if (HardSensitiveDenylist.IsBlockedApp(activity.Platform, id) || LauncherIgnoreList.Contains(id))
                continue;

            if (!rulesByTarget.TryGetValue(id, out var matchingRules))
                continue;

            bool isBrowser = KnownBrowserExecutables.Contains(id);
            bool titleRedacted = app.WindowTitle is not null && HardSensitiveDenylist.ContainsSensitiveTitle(app.WindowTitle);

            // Private/incognito/banking browser tabs MUST NEVER match or broadcast
            if (isBrowser && titleRedacted)
                continue;

            string? normalizedAppPath = string.IsNullOrEmpty(app.PathHintNormalized)
                ? null
                : NormalizePathSlashes(app.PathHintNormalized);

            foreach (EffectiveRule rule in matchingRules)
            {
                TrackingMode effectiveTracking = isBrowser ? TrackingMode.ForegroundOnly : rule.TrackingMode;
                if (effectiveTracking == TrackingMode.ForegroundOnly && !app.IsForeground && !app.IsVisibleSplitScreen)
                    continue;

                if (!string.IsNullOrEmpty(rule.PathContains))
                {
                    if (normalizedAppPath is null
                        || !normalizedAppPath.Contains(rule.PathContains, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                // [P0-4] JvmMainTargetRegex is STRICTLY a boolean match predicate — capture groups are NEVER extracted!
                if (!string.IsNullOrEmpty(rule.JvmMainTargetRegex))
                {
                    if (string.IsNullOrEmpty(app.JvmMainTarget))
                        continue;

                    var (jvmRegex, jvmErr, jvmMsg) = _regexCompiler.TryCompile(rule.JvmMainTargetRegex);
                    if (jvmRegex is null)
                    {
                        ruleFaultDetail ??= $"{rule.RuleId}: {jvmErr} ({jvmMsg})";
                        continue;
                    }

                    bool jvmMatched = SafeRegexCompiler.TryMatchSafe(jvmRegex, app.JvmMainTarget, out _, out bool jvmTimedOut);
                    if (jvmTimedOut)
                    {
                        ruleFaultDetail ??= $"{rule.RuleId}: JvmMainTargetRegex timed out";
                        continue;
                    }
                    if (!jvmMatched)
                        continue;
                }

                string[]? titleCaptures = null;
                if (!string.IsNullOrEmpty(rule.WindowTitleRegex))
                {
                    if (titleRedacted || string.IsNullOrEmpty(app.WindowTitle))
                        continue;

                    var (titleRegex, titleErr, titleMsg) = _regexCompiler.TryCompile(rule.WindowTitleRegex);
                    if (titleRegex is null)
                    {
                        ruleFaultDetail ??= $"{rule.RuleId}: {titleErr} ({titleMsg})";
                        continue;
                    }

                    bool titleMatched = SafeRegexCompiler.TryMatchSafe(titleRegex, app.WindowTitle, out Match? match, out bool titleTimedOut);
                    if (titleTimedOut)
                    {
                        ruleFaultDetail ??= $"{rule.RuleId}: WindowTitleRegex timed out";
                        continue;
                    }
                    if (!titleMatched || match is null)
                        continue;

                    // Capture groups {1}..{5} allowed ONLY when not browser and not sensitive
                    if (!isBrowser)
                    {
                        int count = Math.Min(SafeRegexCompiler.MaxCaptureGroups, match.Groups.Count - 1);
                        if (count > 0)
                        {
                            titleCaptures = new string[count];
                            for (int g = 1; g <= count; g++)
                                titleCaptures[g - 1] = match.Groups[g].Success ? match.Groups[g].Value : string.Empty;
                        }
                    }
                }

                bool allowRawTitle = !isBrowser && !titleRedacted && rule.AllowRawWindowTitle;
                string rendered = ExpandAppTemplate(rule.DisplayTemplate, app, id, allowRawTitle, titleCaptures);
                string sanitized = TextSanitizer.SanitizeForSteam(rendered);
                if (sanitized.Length == 0)
                    continue;

                var candidate = new RuleCandidate(
                    Tier: rule.Tier,
                    DisplayText: sanitized,
                    RuleOrSourceId: rule.RuleId,
                    PlatformId: id,
                    IsMedia: false,
                    ProcessKey: app.ProcessKey,
                    IsHeldByTransientGrace: false);

                var scored = new ScoredCandidate(
                    Candidate: candidate,
                    IsForeground: app.IsForeground,
                    IsCustomRule: rule.IsCustom,
                    ProcessKey: app.ProcessKey,
                    OrderIndex: orderIndex);

                if (best is null || IsBetterCandidate(scored, best.Value))
                    best = scored;
            }
        }

        return best?.Candidate;
    }

    private RuleCandidate? EvaluateMediaCandidate(
        PlatformKind platform,
        MediaSnapshot? media,
        AppConfig config,
        LocalDeviceConfig local,
        long nowTs)
    {
        TimeSpan pauseGrace = TimeSpan.FromMilliseconds(local.WithClampedTimings().MediaPauseGraceMs);

        if (media is null)
        {
            if (_lastActiveMedia is not null)
            {
                _mediaTransientGapStartedTs ??= nowTs;
                if (_time.GetElapsedTime(_mediaTransientGapStartedTs.Value) < MediaTransientNullGraceDuration)
                    return _lastActiveMedia with { IsHeldByTransientGrace = true };

                _lastActiveMedia = null;
                _mediaTransientGapStartedTs = null;
                _mediaPausedStartedTs = null;
            }
            return null;
        }

        string sourceId = media.SourceAppId.ToLowerInvariant();
        if (!CuratedMediaPlayers.IsAllowed(platform, sourceId, config.AllowedMediaSources))
        {
            _lastActiveMedia = null;
            _mediaTransientGapStartedTs = null;
            _mediaPausedStartedTs = null;
            return null;
        }

        if (media.IsTransientGap)
        {
            if (_lastActiveMedia is not null)
            {
                _mediaTransientGapStartedTs ??= nowTs;
                if (_time.GetElapsedTime(_mediaTransientGapStartedTs.Value) < MediaTransientNullGraceDuration)
                    return _lastActiveMedia with { IsHeldByTransientGrace = true };

                _lastActiveMedia = null;
                _mediaTransientGapStartedTs = null;
            }
            return null;
        }

        if (!media.IsPlaying)
        {
            if (_lastActiveMedia is not null)
            {
                _mediaPausedStartedTs ??= nowTs;
                if (_time.GetElapsedTime(_mediaPausedStartedTs.Value) < pauseGrace)
                    return _lastActiveMedia with { IsHeldByTransientGrace = true };

                _lastActiveMedia = null;
                _mediaPausedStartedTs = null;
            }
            return null;
        }

        // Playing & audible!
        _mediaTransientGapStartedTs = null;
        _mediaPausedStartedTs = null;

        string formatted = FormatMediaDisplayText(media, config);
        string sanitized = TextSanitizer.SanitizeForSteam(formatted);
        if (sanitized.Length == 0)
            return null;

        var candidate = new RuleCandidate(
            Tier: PriorityTier.Media,
            DisplayText: sanitized,
            RuleOrSourceId: $"media:{sourceId}",
            PlatformId: sourceId,
            IsMedia: true,
            ProcessKey: 0,
            IsHeldByTransientGrace: false);

        _lastActiveMedia = candidate;
        return candidate;
    }

    private static string FormatMediaDisplayText(MediaSnapshot media, AppConfig config)
    {
        if (config.MusicDisplayMode == MusicDisplayMode.StaticApp)
        {
            string sourceName = string.IsNullOrWhiteSpace(media.SourceDisplayName)
                ? media.SourceAppId
                : media.SourceDisplayName;
            return config.MusicStaticTemplate.Replace("{source}", sourceName, StringComparison.Ordinal);
        }

        string title = media.Title?.Trim() ?? string.Empty;
        string artist = media.Artist?.Trim() ?? string.Empty;
        string album = media.Album?.Trim() ?? string.Empty;
        string source = string.IsNullOrWhiteSpace(media.SourceDisplayName) ? media.SourceAppId : media.SourceDisplayName;

        if (title.Length == 0)
        {
            return config.MusicStaticTemplate.Replace("{source}", source, StringComparison.Ordinal);
        }

        string result = config.MusicTemplate;
        if (artist.Length == 0)
        {
            // Cleanly collapse common separators when artist metadata is absent
            result = result
                .Replace(" - {artist}", string.Empty, StringComparison.Ordinal)
                .Replace("- {artist}", string.Empty, StringComparison.Ordinal)
                .Replace(" — {artist}", string.Empty, StringComparison.Ordinal)
                .Replace(" by {artist}", string.Empty, StringComparison.Ordinal)
                .Replace("{artist}", string.Empty, StringComparison.Ordinal);
        }
        else
        {
            result = result.Replace("{artist}", artist, StringComparison.Ordinal);
        }

        result = result
            .Replace("{title}", title, StringComparison.Ordinal)
            .Replace("{album}", album, StringComparison.Ordinal)
            .Replace("{source}", source, StringComparison.Ordinal);

        return result;
    }

    private static string ExpandAppTemplate(
        string template,
        ObservedApp app,
        string normalizedId,
        bool allowRawTitle,
        string[]? captures)
    {
        string appName = string.IsNullOrWhiteSpace(app.DisplayLabel) ? normalizedId : app.DisplayLabel;
        string result = template.Replace("{app}", appName, StringComparison.Ordinal);

        if (result.Contains("{title}", StringComparison.Ordinal))
        {
            string titleReplacement = allowRawTitle && !string.IsNullOrWhiteSpace(app.WindowTitle)
                ? app.WindowTitle
                : string.Empty;
            result = result.Replace("{title}", titleReplacement, StringComparison.Ordinal);
        }

        for (int i = 1; i <= SafeRegexCompiler.MaxCaptureGroups; i++)
        {
            string placeholder = $"{{{i}}}";
            if (!result.Contains(placeholder, StringComparison.Ordinal))
                continue;

            string captureVal = captures is not null && i - 1 < captures.Length ? captures[i - 1] : string.Empty;
            result = result.Replace(placeholder, captureVal, StringComparison.Ordinal);
        }

        return result;
    }

    private static List<EffectiveRule> BuildEffectiveRules(
        PlatformKind platform,
        AppConfig config,
        IReadOnlyList<PresetRule> presets)
    {
        var list = new List<EffectiveRule>(config.CustomRules.Count + presets.Count);
        var overrideMap = new Dictionary<string, RuleOverride>(StringComparer.Ordinal);
        foreach (RuleOverride ov in config.PresetOverrides)
            overrideMap[ov.PresetId] = ov;

        HashSet<string>? disabledCategories = null;
        if (config.DisabledPresetCategories is { Count: > 0 } rawDisabled)
        {
            disabledCategories = new HashSet<string>(StringComparer.Ordinal);
            foreach (string? cat in rawDisabled)
            {
                string normalized = PresetCategories.Normalize(cat);
                if (normalized.Length > 0)
                    disabledCategories.Add(normalized);
            }
        }

        // Custom rules first (higher tie-break precedence)
        foreach (Rule rule in config.CustomRules)
        {
            if (!rule.Enabled || rule.Platform != platform || rule.Tier < PriorityTier.WhitelistedApp || rule.Tier > PriorityTier.NonSteamGame)
                continue;
            if (string.IsNullOrWhiteSpace(rule.TargetPlatformId))
                continue;

            list.Add(new EffectiveRule(
                RuleId: rule.RuleId,
                TargetPlatformId: rule.TargetPlatformId.ToLowerInvariant(),
                Tier: rule.Tier,
                TrackingMode: rule.TrackingMode,
                DisplayTemplate: rule.DisplayTemplate,
                PathContains: string.IsNullOrEmpty(rule.PathContains) ? null : NormalizePathSlashes(rule.PathContains).ToLowerInvariant(),
                WindowTitleRegex: rule.WindowTitleRegex,
                JvmMainTargetRegex: rule.JvmMainTargetRegex,
                AllowRawWindowTitle: rule.AllowRawWindowTitle,
                IsCustom: true));
        }

        // Built-in presets merged with overrides
        foreach (PresetRule preset in presets)
        {
            if (preset.Platform != platform)
                continue;

            if (disabledCategories is not null
                && disabledCategories.Contains(PresetCategories.Normalize(preset.Category)))
            {
                continue;
            }

            overrideMap.TryGetValue(preset.PresetId, out RuleOverride? ov);
            if (ov?.Enabled == false)
                continue;

            string displayTemplate = !string.IsNullOrWhiteSpace(ov?.DisplayTemplateOverride)
                ? ov.DisplayTemplateOverride
                : preset.ResolveLocalizedName(config.BroadcastLanguage);

            TrackingMode tracking = ov?.TrackingModeOverride ?? preset.TrackingMode;

            list.Add(new EffectiveRule(
                RuleId: $"preset:{preset.PresetId}",
                TargetPlatformId: preset.TargetPlatformId.ToLowerInvariant(),
                Tier: preset.Tier,
                TrackingMode: tracking,
                DisplayTemplate: displayTemplate,
                PathContains: string.IsNullOrEmpty(preset.PathContains) ? null : NormalizePathSlashes(preset.PathContains).ToLowerInvariant(),
                WindowTitleRegex: null,
                JvmMainTargetRegex: preset.JvmMainTargetRegex,
                AllowRawWindowTitle: false,
                IsCustom: false));
        }

        return list;
    }

    private static string NormalizePathSlashes(string path)
        => path.IndexOf('\\') >= 0 ? path.Replace('\\', '/') : path;

    private static bool IsBetterCandidate(ScoredCandidate contender, ScoredCandidate currentBest)
    {
        if (contender.Candidate.Tier != currentBest.Candidate.Tier)
            return contender.Candidate.Tier > currentBest.Candidate.Tier;
        if (contender.IsForeground != currentBest.IsForeground)
            return contender.IsForeground;
        if (contender.IsCustomRule != currentBest.IsCustomRule)
            return contender.IsCustomRule;
        if (contender.ProcessKey != currentBest.ProcessKey)
            return contender.ProcessKey > currentBest.ProcessKey;
        return contender.OrderIndex < currentBest.OrderIndex;
    }

    private static RuleVerdictKind ResolveUnmatchedVerdict(
        string? fgId,
        bool fgBlockedByHardDenylist,
        bool fgBlockedBySensitiveTitle,
        bool fgIgnoredLauncher,
        string? ruleFaultDetail)
    {
        if (fgId is null)
            return RuleVerdictKind.NoActivityDetected;
        if (fgBlockedByHardDenylist)
            return RuleVerdictKind.BlockedByHardDenylist;
        if (fgBlockedBySensitiveTitle)
            return RuleVerdictKind.BlockedBySensitiveTitle;
        if (fgIgnoredLauncher)
            return RuleVerdictKind.IgnoredLauncher;
        if (ruleFaultDetail is not null)
            return RuleVerdictKind.RuleFaulted;
        return RuleVerdictKind.NoRuleMatched;
    }

    private static RuleEvaluationResult BuildResult(
        RuleCandidate? candidate,
        RuleVerdictKind verdict,
        string? fgId,
        string? fgLabel,
        string? mediaSource,
        IdleState idle,
        AppConfig config,
        string? quickAddId,
        string? faultDetail,
        bool holdingCall,
        bool holdingQuickSwitch)
    {
        var explanation = MatchExplanation.Initial with
        {
            ForegroundPlatformId = fgId,
            ForegroundDisplayLabel = fgLabel,
            ActiveMediaSource = mediaSource,
            CurrentIdleReason = idle.Reason,
            CurrentIdleDuration = idle.IdleDuration,
            Verdict = verdict,
            MatchedRuleId = candidate?.RuleOrSourceId,
            ProposedDisplayText = candidate?.DisplayText,
            ProposedTier = candidate?.Tier ?? PriorityTier.Idle,
            QuickAddPlatformId = quickAddId,
            RuleFaultDetail = faultDetail,
            IsHoldingTransientCall = holdingCall,
            IsHoldingQuickSwitch = holdingQuickSwitch,
            ConfiguredPersonaMode = config.PersonaOnlineMode
        };

        return new RuleEvaluationResult(candidate, explanation);
    }

    private sealed record EffectiveRule(
        string RuleId,
        string TargetPlatformId,
        PriorityTier Tier,
        TrackingMode TrackingMode,
        string DisplayTemplate,
        string? PathContains,
        string? WindowTitleRegex,
        string? JvmMainTargetRegex,
        bool AllowRawWindowTitle,
        bool IsCustom
    );

    private readonly record struct ScoredCandidate(
        RuleCandidate Candidate,
        bool IsForeground,
        bool IsCustomRule,
        long ProcessKey,
        int OrderIndex
    );
}
