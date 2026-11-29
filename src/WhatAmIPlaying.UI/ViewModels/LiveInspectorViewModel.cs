namespace WhatAmIPlaying.UI.ViewModels;

using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ursa.Controls;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.UI.Localization;
using WhatAmIPlaying.UI.Services;

/// <summary>
/// 5-stage live match explanation ViewModel ("Why isn't my game showing?").
/// Fully localized in zh-CN / en-US and refreshes live on UiLanguage switch.
/// </summary>
public sealed partial class LiveInspectorViewModel : ObservableObject, IDisposable
{
    private readonly IAppController _controller;
    private readonly UiToastService _toastService;
    private readonly Func<string, string?, Task> _openQuickAddEditor;
    private readonly PropertyChangedEventHandler _locChangedHandler;
    private bool _locSubscribed;

    public LiveInspectorViewModel(
        IAppController controller,
        UiToastService toastService,
        Func<string, string?, Task> openQuickAddEditor)
    {
        _controller = controller;
        _toastService = toastService;
        _openQuickAddEditor = openQuickAddEditor;

        _locChangedHandler = (_, _) => RecomputeProjections();
        AttachLocalization();
        RecomputeProjections();
    }

    public void AttachLocalization()
    {
        if (_locSubscribed)
            return;

        LocalizationService.Current.PropertyChanged += _locChangedHandler;
        _locSubscribed = true;
    }

    public void DetachLocalization()
    {
        if (!_locSubscribed)
            return;

        LocalizationService.Current.PropertyChanged -= _locChangedHandler;
        _locSubscribed = false;
    }

    public void Dispose() => DetachLocalization();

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

    // Structured telemetry fields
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
        string idleLabel = LocalizeIdleReason(m.CurrentIdleReason);
        string verdictLabel = LocalizeVerdict(m.Verdict);
        string arbLabel = LocalizeArbitration(m.ArbitrationState);
        string personaLabel = LocalizePersona(m.ObservedPersona);
        string policyLabel = LocalizePersonaPolicy(m.ConfiguredPersonaMode);

        // Stage 1: Capture
        bool hasFg = !string.IsNullOrWhiteSpace(m.ForegroundPlatformId);
        bool hasMedia = !string.IsNullOrWhiteSpace(m.ActiveMediaSource);
        Stage1Type = (hasFg || hasMedia) ? TimelineItemType.Success : TimelineItemType.Default;
        Stage1Detail = hasFg
            ? Loc.Format("Inspector.Stage1.Foreground", m.ForegroundDisplayLabel ?? m.ForegroundPlatformId!, m.ForegroundPlatformId!, idleLabel)
            : hasMedia
                ? Loc.Format("Inspector.Stage1.Media", m.ActiveMediaSource!, idleLabel)
                : Loc.Format("Inspector.Stage1.Idle", idleLabel, m.CurrentIdleDuration.TotalSeconds);

        // Stage 2: Privacy & Denylist Gate
        Stage2Type = m.Verdict switch
        {
            RuleVerdictKind.BlockedByHardDenylist or RuleVerdictKind.BlockedBySensitiveTitle => TimelineItemType.Error,
            RuleVerdictKind.PrivacyPaused or RuleVerdictKind.IgnoredLauncher => TimelineItemType.Warning,
            _ => TimelineItemType.Success
        };
        Stage2Detail = m.Verdict switch
        {
            RuleVerdictKind.BlockedByHardDenylist => Loc["Inspector.Stage2.HardDenied"],
            RuleVerdictKind.BlockedBySensitiveTitle => Loc["Inspector.Stage2.SensitiveTitle"],
            RuleVerdictKind.IgnoredLauncher => Loc["Inspector.Stage2.IgnoredLauncher"],
            RuleVerdictKind.PrivacyPaused => Loc["State.PrivacyPaused"],
            _ => Loc["Inspector.Stage2.Passed"]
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
                Loc.Format("Inspector.Stage3.Matched",
                    m.MatchedRuleId ?? "-",
                    m.ProposedDisplayText ?? "-",
                    Loc.GetPriorityTierLabel(m.ProposedTier)),
            RuleVerdictKind.RuleFaulted =>
                Loc.Format("Inspector.Stage3.Faulted", m.RuleFaultDetail ?? Loc["Inspector.Stage3.FaultDefault"]),
            RuleVerdictKind.NoRuleMatched =>
                Loc.Format("Inspector.Stage3.NoMatch", m.ForegroundPlatformId ?? "-"),
            _ => verdictLabel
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
            Stage4Detail = Loc["Inspector.Stage4.Settled"];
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
            ? Loc["Inspector.Echo.Fallback"]
            : m.ModIdEchoVerified
                ? Loc["Inspector.Echo.Verified"]
                : Loc["Inspector.Echo.Unverified"];
        string steamStatus = m.IsSteamConnected ? Loc["Inspector.Steam.Connected"] : Loc["Inspector.Steam.Offline"];
        string stage5Base = Loc.Format("Inspector.Stage5.Detail", arbLabel, steamStatus, echoMode);
        Stage5Detail = isActivePassiveOffline
            ? stage5Base + Loc["Inspector.Stage5.PassiveOfflineSuffix"]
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
            ? Loc["Inspector.Peer.ExternalShortcut"]
            : m.YieldedPeerPlatform switch
            {
                PlatformKind.Windows => Loc["Common.Windows"],
                PlatformKind.Android => Loc["Common.Android"],
                _ => Loc["Inspector.Peer.Unknown"]
            };
        PeerYieldExplanationText = Loc.Format("Inspector.PeerYieldExplainBody", peerDesc);

        ShowRealGameExplanation = m.ArbitrationState == ArbitrationStateKind.YieldedRealGame;
        RealGameExplanationText = Loc.Format("Inspector.RealGameExplainBody", m.BlockingRealSteamAppId?.ToString() ?? Loc["Inspector.RealGame.Local"]);

        // Telemetry values
        ForegroundSummary = hasFg ? $"{m.ForegroundDisplayLabel ?? m.ForegroundPlatformId} ({m.ForegroundPlatformId})" : "-";
        MediaSummary = hasMedia ? m.ActiveMediaSource! : "-";
        IdleSummary = $"{idleLabel} ({m.CurrentIdleDuration.TotalSeconds:F0}s)";
        VerdictSummary = verdictLabel;
        MatchedRuleSummary = string.IsNullOrWhiteSpace(m.MatchedRuleId) ? "-" : m.MatchedRuleId;
        ProposedTextSummary = string.IsNullOrWhiteSpace(m.ProposedDisplayText) ? "-" : m.ProposedDisplayText;
        ArbitrationSummary = m.IsStandbySleeping ? arbLabel + Loc["Inspector.Arb.StandbySuffix"] : arbLabel;
        PersonaSummary = $"{personaLabel} / {policyLabel}";
        ModIdSummary = echoMode;
    }

    private string LocalizeIdleReason(IdleReason reason) => reason switch
    {
        IdleReason.Active => Loc["Inspector.Idle.Active"],
        IdleReason.UserInputIdle => Loc["Inspector.Idle.UserInputIdle"],
        IdleReason.SessionLocked => Loc["Inspector.Idle.SessionLocked"],
        IdleReason.DisplayOffIdle => Loc["Inspector.Idle.DisplayOffIdle"],
        IdleReason.ScreenOff => Loc["Inspector.Idle.ScreenOff"],
        IdleReason.SystemSuspending => Loc["Inspector.Idle.SystemSuspending"],
        IdleReason.StandbySleeping => Loc["Inspector.Idle.StandbySleeping"],
        IdleReason.ScreenOffMediaOnly => Loc["Inspector.Idle.ScreenOffMediaOnly"],
        _ => Loc["Inspector.Idle.Active"]
    };

    private string LocalizeVerdict(RuleVerdictKind verdict) => verdict switch
    {
        RuleVerdictKind.BlockedByHardDenylist => Loc["Inspector.Verdict.HardDenied"],
        RuleVerdictKind.BlockedBySensitiveTitle => Loc["Inspector.Verdict.SensitiveTitle"],
        RuleVerdictKind.IgnoredLauncher => Loc["Inspector.Verdict.IgnoredLauncher"],
        RuleVerdictKind.PrivacyPaused => Loc["Inspector.Verdict.PrivacyPaused"],
        RuleVerdictKind.NoRuleMatched => Loc["Inspector.Verdict.NoRuleMatched"],
        RuleVerdictKind.RuleFaulted => Loc["Inspector.Verdict.RuleFaulted"],
        RuleVerdictKind.MatchedRule => Loc["Inspector.Verdict.MatchedRule"],
        RuleVerdictKind.MatchedMedia => Loc["Inspector.Verdict.MatchedMedia"],
        _ => Loc["Inspector.Verdict.NoActivity"]
    };

    private string LocalizeArbitration(ArbitrationStateKind arb) => arb switch
    {
        ArbitrationStateKind.Disconnected => Loc["Inspector.Arb.Disconnected"],
        ArbitrationStateKind.YieldedRealGame => Loc["Inspector.Arb.YieldedRealGame"],
        ArbitrationStateKind.Idle => Loc["Inspector.Arb.Idle"],
        ArbitrationStateKind.ActiveOwner => Loc["Inspector.Arb.ActiveOwner"],
        ArbitrationStateKind.YieldedToPeer => Loc["Inspector.Arb.YieldedToPeer"],
        _ => Loc["Inspector.Arb.Idle"]
    };

    private string LocalizePersona(ObservedPersonaKind persona) => persona switch
    {
        ObservedPersonaKind.Offline => Loc["Inspector.Persona.Offline"],
        ObservedPersonaKind.Online => Loc["Inspector.Persona.Online"],
        ObservedPersonaKind.Invisible => Loc["Inspector.Persona.Invisible"],
        _ => Loc["Inspector.Persona.Unknown"]
    };

    private string LocalizePersonaPolicy(PersonaOnlineMode policy) => policy switch
    {
        PersonaOnlineMode.PassiveOnly => Loc["Inspector.PersonaPolicy.PassiveOnly"],
        _ => Loc["Inspector.PersonaPolicy.AutoOnline"]
    };
}
