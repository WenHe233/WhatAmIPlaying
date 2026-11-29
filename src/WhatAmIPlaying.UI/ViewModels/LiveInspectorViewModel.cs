namespace WhatAmIPlaying.UI.ViewModels;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ursa.Controls;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.UI.Localization;
using WhatAmIPlaying.UI.Services;

/// <summary>
/// 5-stage live match explanation ViewModel ("Why isn't my game showing?").
/// </summary>
public sealed partial class LiveInspectorViewModel : ObservableObject
{
    private readonly IAppController _controller;
    private readonly UiToastService _toastService;
    private readonly Func<string, string?, Task> _openQuickAddEditor;

    public LiveInspectorViewModel(
        IAppController controller,
        UiToastService toastService,
        Func<string, string?, Task> openQuickAddEditor)
    {
        _controller = controller;
        _toastService = toastService;
        _openQuickAddEditor = openQuickAddEditor;

        LocalizationService.Current.PropertyChanged += (_, _) => RecomputeProjections();
        RecomputeProjections();
    }

    public LocalizationService Loc => LocalizationService.Current;

    private MatchExplanation _match = MatchExplanation.Initial;

    [ObservableProperty] private TimelineItemType _stage1Type = TimelineItemType.Default;
    [ObservableProperty] private string _stage1Detail = string.Empty;

    [ObservableProperty] private TimelineItemType _stage2Type = TimelineItemType.Default;
    [ObservableProperty] private string _stage2Detail = string.Empty;

    [ObservableProperty] private TimelineItemType _stage3Type = TimelineItemType.Default;
    [ObservableProperty] private string _stage3Detail = string.Empty;

    [ObservableProperty] private TimelineItemType _stage4Type = TimelineItemType.Default;
    [ObservableProperty] private string _stage4Detail = string.Empty;

    [ObservableProperty] private TimelineItemType _stage5Type = TimelineItemType.Default;
    [ObservableProperty] private string _stage5Detail = string.Empty;

    [ObservableProperty] private bool _canQuickAdd;
    [ObservableProperty] private string? _quickAddPlatformId;
    [ObservableProperty] private string? _quickAddDisplayLabel;

    [ObservableProperty] private bool _isDebouncing;
    [ObservableProperty] private double _debouncePercent;
    [ObservableProperty] private string _debounceText = string.Empty;

    [ObservableProperty] private bool _isHoldingCall;
    [ObservableProperty] private bool _isHoldingQuickSwitch;

    [ObservableProperty] private bool _showInvisibleExplanation;
    [ObservableProperty] private bool _showPassiveOfflineWarning;
    [ObservableProperty] private bool _showPeerYieldExplanation;
    [ObservableProperty] private string _peerYieldExplanationText = string.Empty;
    [ObservableProperty] private bool _showRealGameExplanation;
    [ObservableProperty] private string _realGameExplanationText = string.Empty;

    // Descriptions fields
    [ObservableProperty] private string _foregroundSummary = "-";
    [ObservableProperty] private string _mediaSummary = "-";
    [ObservableProperty] private string _idleSummary = "-";
    [ObservableProperty] private string _verdictSummary = "-";
    [ObservableProperty] private string _matchedRuleSummary = "-";
    [ObservableProperty] private string _proposedTextSummary = "-";
    [ObservableProperty] private string _arbitrationSummary = "-";
    [ObservableProperty] private string _personaSummary = "-";
    [ObservableProperty] private string _modIdSummary = "-";

    public void ApplySnapshot(DashboardSnapshot snapshot)
    {
        _match = snapshot.LiveMatch;
        RecomputeProjections();
    }

    [RelayCommand]
    private async Task QuickAddDirectlyAsync()
    {
        if (string.IsNullOrWhiteSpace(QuickAddPlatformId))
            return;

        try
        {
            string displayName = string.IsNullOrWhiteSpace(QuickAddDisplayLabel)
                ? QuickAddPlatformId
                : QuickAddDisplayLabel;
            await _controller.QuickAddRuleAsync(QuickAddPlatformId, displayName, PriorityTier.NonSteamGame, CancellationToken.None);
            _toastService.ShowSuccess(Loc["Common.Saved"]);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    [RelayCommand]
    private async Task OpenRuleEditorForForegroundAsync()
    {
        if (string.IsNullOrWhiteSpace(QuickAddPlatformId))
            return;

        await _openQuickAddEditor(QuickAddPlatformId, QuickAddDisplayLabel);
    }

    [RelayCommand]
    private async Task EnableAutoOnlineAsync()
    {
        try
        {
            AppConfig current = await _controller.GetAppConfigAsync(CancellationToken.None);
            AppConfig updated = (current with
            {
                PersonaOnlineMode = PersonaOnlineMode.AutoOnlineWhenReporting,
                LastModifiedUtc = DateTimeOffset.UtcNow
            }).WithClampedTimings();

            await _controller.SaveAppConfigAsync(updated, CancellationToken.None);
            _match = _match with { ConfiguredPersonaMode = PersonaOnlineMode.AutoOnlineWhenReporting };
            RecomputeProjections();
            _toastService.ShowSuccess(Loc["Persona.AutoOnlineEnabledToast"]);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    private void RecomputeProjections()
    {
        MatchExplanation m = _match;

        // Stage 1: Capture
        bool hasFg = !string.IsNullOrWhiteSpace(m.ForegroundPlatformId);
        bool hasMedia = !string.IsNullOrWhiteSpace(m.ActiveMediaSource);
        Stage1Type = (hasFg || hasMedia) ? TimelineItemType.Success : TimelineItemType.Default;
        Stage1Detail = hasFg
            ? $"{m.ForegroundDisplayLabel ?? m.ForegroundPlatformId} ({m.ForegroundPlatformId}) | Idle: {m.CurrentIdleReason}"
            : hasMedia
                ? $"Media: {m.ActiveMediaSource} | Idle: {m.CurrentIdleReason}"
                : $"Idle: {m.CurrentIdleReason} ({m.CurrentIdleDuration.TotalSeconds:F0}s)";

        // Stage 2: Privacy & Denylist Gate
        Stage2Type = m.Verdict switch
        {
            RuleVerdictKind.BlockedByHardDenylist or RuleVerdictKind.BlockedBySensitiveTitle => TimelineItemType.Error,
            RuleVerdictKind.PrivacyPaused or RuleVerdictKind.IgnoredLauncher => TimelineItemType.Warning,
            _ => TimelineItemType.Success
        };
        Stage2Detail = m.Verdict switch
        {
            RuleVerdictKind.BlockedByHardDenylist => "Blocked by non-overridable HardSensitiveDenylist",
            RuleVerdictKind.BlockedBySensitiveTitle => "Blocked by sensitive/incognito window title gate",
            RuleVerdictKind.IgnoredLauncher => "Filtered by LauncherIgnoreList (26 game launchers)",
            RuleVerdictKind.PrivacyPaused => Loc["State.PrivacyPaused"],
            _ => "Passed privacy & launcher gates"
        };

        // Stage 3: Rule & Preset Match
        Stage3Type = m.Verdict switch
        {
            RuleVerdictKind.MatchedRule or RuleVerdictKind.MatchedMedia => TimelineItemType.Success,
            RuleVerdictKind.RuleFaulted => TimelineItemType.Error,
            RuleVerdictKind.NoRuleMatched => TimelineItemType.Warning,
            _ => TimelineItemType.Default
        };
        Stage3Detail = m.Verdict switch
        {
            RuleVerdictKind.MatchedRule or RuleVerdictKind.MatchedMedia =>
                $"{m.MatchedRuleId} -> \"{m.ProposedDisplayText}\" ({m.ProposedTier})",
            RuleVerdictKind.RuleFaulted => $"Rule fault: {m.RuleFaultDetail ?? "Regex validation/timeout"}",
            RuleVerdictKind.NoRuleMatched => $"No enabled rule matches {m.ForegroundPlatformId ?? "-"}",
            _ => m.Verdict.ToString()
        };

        // Stage 4: Debounce & Transient Holds
        IsDebouncing = m.IsDebouncing && m.DebounceRequired > TimeSpan.Zero;
        DebouncePercent = IsDebouncing
            ? Math.Clamp(m.DebounceElapsed.TotalMilliseconds / m.DebounceRequired.TotalMilliseconds * 100.0, 0, 100)
            : 0;
        DebounceText = IsDebouncing
            ? Loc.Format("Inspector.DebounceRunning", m.DebounceElapsed.TotalSeconds, m.DebounceRequired.TotalSeconds)
            : string.Empty;
        IsHoldingCall = m.IsHoldingTransientCall;
        IsHoldingQuickSwitch = m.IsHoldingQuickSwitch;

        if (IsDebouncing)
        {
            Stage4Type = TimelineItemType.Ongoing;
            Stage4Detail = DebounceText;
        }
        else if (IsHoldingCall)
        {
            Stage4Type = TimelineItemType.Warning;
            Stage4Detail = Loc["Inspector.HoldingCall"];
        }
        else if (IsHoldingQuickSwitch)
        {
            Stage4Type = TimelineItemType.Warning;
            Stage4Detail = Loc["Inspector.HoldingQuickSwitch"];
        }
        else
        {
            Stage4Type = (m.Verdict is RuleVerdictKind.MatchedRule or RuleVerdictKind.MatchedMedia)
                ? TimelineItemType.Success
                : TimelineItemType.Default;
            Stage4Detail = "Settled (no active debounce or transient hold)";
        }

        // Stage 5: Arbitration & Steam Echo
        bool isPassiveSessionOffline = m.IsSteamConnected
            && m.ConfiguredPersonaMode == PersonaOnlineMode.PassiveOnly
            && m.ObservedPersona == ObservedPersonaKind.Offline;
        bool isActivePassiveOffline = m.ArbitrationState == ArbitrationStateKind.ActiveOwner
            && m.ConfiguredPersonaMode == PersonaOnlineMode.PassiveOnly
            && m.ObservedPersona == ObservedPersonaKind.Offline;

        Stage5Type = m.ArbitrationState switch
        {
            ArbitrationStateKind.ActiveOwner when isActivePassiveOffline => TimelineItemType.Warning,
            ArbitrationStateKind.ActiveOwner => TimelineItemType.Success,
            ArbitrationStateKind.YieldedRealGame or ArbitrationStateKind.YieldedToPeer => TimelineItemType.Warning,
            ArbitrationStateKind.Disconnected => TimelineItemType.Error,
            _ => TimelineItemType.Default
        };
        string echoMode = m.IsFallbackMode
            ? "Fallback (game_name)"
            : m.ModIdEchoVerified
                ? "Verified ModID (0x5741)"
                : "Unverified";
        string stage5Base = $"{m.ArbitrationState} | Steam: {(m.IsSteamConnected ? "Connected" : "Offline")} | {echoMode}";
        Stage5Detail = isActivePassiveOffline
            ? $"{stage5Base} (Session Offline · PassiveOnly)"
            : stage5Base;

        // Quick-add banner
        QuickAddPlatformId = m.QuickAddPlatformId;
        QuickAddDisplayLabel = m.ForegroundDisplayLabel;
        CanQuickAdd = !string.IsNullOrWhiteSpace(m.QuickAddPlatformId);

        // Explanations
        ShowInvisibleExplanation = m.ObservedPersona == ObservedPersonaKind.Invisible;
        ShowPassiveOfflineWarning = isPassiveSessionOffline;
        ShowPeerYieldExplanation = m.ArbitrationState == ArbitrationStateKind.YieldedToPeer;
        string peerDesc = m.YieldedToExternalShortcut
            ? "Manual Steam Shortcut"
            : m.YieldedPeerPlatform?.ToString() ?? "Peer Device";
        PeerYieldExplanationText = Loc.Format("Inspector.PeerYieldExplainBody", peerDesc);

        ShowRealGameExplanation = m.ArbitrationState == ArbitrationStateKind.YieldedRealGame;
        RealGameExplanationText = Loc.Format("Inspector.RealGameExplainBody", m.BlockingRealSteamAppId?.ToString() ?? "Local");

        // Descriptions values
        ForegroundSummary = hasFg ? $"{m.ForegroundDisplayLabel ?? m.ForegroundPlatformId} ({m.ForegroundPlatformId})" : "-";
        MediaSummary = hasMedia ? m.ActiveMediaSource! : "-";
        IdleSummary = $"{m.CurrentIdleReason} ({m.CurrentIdleDuration.TotalSeconds:F0}s)";
        VerdictSummary = m.Verdict.ToString();
        MatchedRuleSummary = string.IsNullOrWhiteSpace(m.MatchedRuleId) ? "-" : m.MatchedRuleId;
        ProposedTextSummary = string.IsNullOrWhiteSpace(m.ProposedDisplayText) ? "-" : m.ProposedDisplayText;
        ArbitrationSummary = m.IsStandbySleeping ? $"{m.ArbitrationState} (StandbySleeping)" : m.ArbitrationState.ToString();
        PersonaSummary = $"{m.ObservedPersona} / {m.ConfiguredPersonaMode}";
        ModIdSummary = echoMode;
    }
}
