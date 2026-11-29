namespace WhatAmIPlaying.Core.Arbitration;

using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;

/// <summary>
/// Debounced local activity candidate submitted into ArbitrationStateMachine.
/// IsDeliberateNewAction MUST be true ONLY on a genuinely new local Tier 2/3 launch/focus transition,
/// NEVER on steady-state background processes, NEVER on Tier 1 Media track auto-advance, and NEVER on periodic ticks.
/// </summary>
public sealed record ActiveCandidate(
    PriorityTier Tier,
    string DisplayText,
    bool IsDeliberateNewAction,
    long CandidateInstanceId
);

/// <summary>
/// Pure serverless, zero-LAN 5-state Steam-native arbitration state machine.
/// Incorporates every audit invariant:
///   - [P0-1] Latched PendingGraceEcho + PresenceRateLimiter.ResetLocalState() on all passive/external/disconnect exits.
///   - [P0-3] Per-session PersonaOnlineMode.AutoOnlineWhenReporting default + Unknown-gate + Invisible(7) hard safety + 30s PersonaRevert on ALL ActiveOwner exits.
///   - [P1-1] Fallback Mode ExternalShortcut guard via ModIdCodec.Classify(..., modIdEchoVerified).
///   - [P1-2] 3-latch YieldedRealGame + _bootstrapElapsed AutoOnline recovery + unclean self-ghost recovery regardless of OnlineSessionInstances.
/// </summary>
public sealed class ArbitrationStateMachine : IAsyncDisposable
{
    public static readonly TimeSpan SelfEchoGraceDuration = TimeSpan.FromMilliseconds(2500);
    public static readonly TimeSpan ClearGraceDuration = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan RuleC1AntiFlapDuration = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan ExternalClearCooldownDuration = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan UncleanGhostWindowDuration = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan PersonaRevertDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan BootstrapTier3Delay = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan BootstrapTier2Delay = TimeSpan.FromMilliseconds(3500);
    public static readonly TimeSpan BootstrapTier1Delay = TimeSpan.FromMilliseconds(6000);
    public static readonly TimeSpan BootstrapIdleDelay = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan BootstrapMaxWaitDuration = TimeSpan.FromSeconds(4);

    private readonly ISteamPresencePort _port;
    private readonly PresenceRateLimiter _rateLimiter;
    private readonly TimeProvider _time;
    private readonly PlatformKind _platform;
    private readonly DiagnosticRingBuffer? _diagnostics;
    private readonly Func<int> _jitterMsProvider;
    private readonly SemaphoreSlim _fsmLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();

    private ushort _deviceTag;
    private ulong _constantGameId;

    // Core FSM state & latches
    private ArbitrationStateKind _state = ArbitrationStateKind.Disconnected;
    private bool _isConnected;
    private bool _playingSessionBlocked;
    private bool _localSteamGameRunning;
    private bool _observedRealSteamApp;
    private uint? _blockingRealSteamAppId;

    // Persona & AutoOnline state
    private PersonaOnlineMode _personaOnlineMode = PersonaOnlineMode.AutoOnlineWhenReporting;
    private ObservedPersonaKind _observedPersona = ObservedPersonaKind.Unknown;
    private uint _onlineSessionInstances;
    private bool _weRaisedAutoOnline;

    // ModID verification & Fallback state
    private bool _modIdEchoVerified;
    private bool _isFallbackMode;
    private bool _awaitingModIdVerification;

    // ActiveOwner dispatch & 2.5s grace state
    private bool _hasDispatchedCurrentReport;
    private bool _sawOwnEchoForCurrentSend;
    private long _lastDispatchedTs;
    private ulong _lastSentGameId;
    private string? _lastSentName;
    private SteamSessionEvent.OwnPersonaObserved? _pendingGraceEcho;

    // Peer yield & clear grace state
    private PeerGameIdClassification? _yieldedPeerKind;
    private PlatformKind? _yieldedPeerPlatform;
    private string? _observedPeerName;
    private long _yieldedAtTs;
    private bool _clearGracePending;

    // Bootstrap & external clear cooldown state
    private bool _bootstrapElapsed;
    private long _connectedAtTs;
    private long? _externalClearCooldownUntilTs;
    private long? _externalClearRetriedCandidateId;

    // Unclean disconnect self-ghost recovery state
    private bool _hasSentInThisProcess;
    private bool _lastSessionEndedUncleanly;
    private long _uncleanDisconnectTs;
    private (ulong GameId, string Name)? _lastActiveSentSignature;

    // Current local candidate
    private ActiveCandidate? _currentCandidate;

    // Deterministic TimeProvider timers
    private ITimer? _bootstrapTimer;
    private ITimer? _bootstrapMaxWaitTimer;
    private ITimer? _graceExpiryTimer;
    private ITimer? _clearGraceTimer;
    private ITimer? _externalClearCooldownTimer;
    private ITimer? _personaRevertTimer;
    private bool _disposed;

    public event Action? StateChanged;
    public event Action? DeviceTagCollisionDetected;

    public ArbitrationStateMachine(
        ISteamPresencePort port,
        PresenceRateLimiter rateLimiter,
        TimeProvider time,
        PlatformKind platform,
        ushort deviceTag,
        PersonaOnlineMode personaOnlineMode = PersonaOnlineMode.AutoOnlineWhenReporting,
        DiagnosticRingBuffer? diagnostics = null,
        Func<int>? jitterMsProvider = null)
    {
        _port = port;
        _rateLimiter = rateLimiter;
        _time = time;
        _platform = platform;
        _deviceTag = deviceTag;
        _constantGameId = ModIdCodec.EncodeConstantDeviceGameId(platform, deviceTag);
        _personaOnlineMode = personaOnlineMode;
        _diagnostics = diagnostics;
        _jitterMsProvider = jitterMsProvider ?? DefaultJitterMs;

        _rateLimiter.PresenceDispatched += OnPresenceDispatched;
    }

    public ArbitrationStateKind State => _state;
    public ulong ConstantGameId => _constantGameId;
    public ushort DeviceTag => _deviceTag;
    public ObservedPersonaKind ObservedPersona => _observedPersona;
    public uint OnlineSessionInstances => _onlineSessionInstances;
    public PersonaOnlineMode PersonaOnlineMode => _personaOnlineMode;
    public bool ModIdEchoVerified => _modIdEchoVerified;
    public bool IsFallbackMode => _isFallbackMode;
    public PeerGameIdClassification? YieldedPeerKind => _yieldedPeerKind;
    public PlatformKind? YieldedPeerPlatform => _yieldedPeerPlatform;
    public string? ObservedPeerName => _observedPeerName;
    public uint? BlockingRealSteamAppId => _blockingRealSteamAppId;
    public string? LastSentName => _lastSentName;
    public ulong LastSentGameId => _lastSentGameId;
    public bool WeRaisedAutoOnline => _weRaisedAutoOnline;
    public ActiveCandidate? CurrentCandidate => _currentCandidate;

    public async Task SetPersonaOnlineModeAsync(PersonaOnlineMode mode, CancellationToken ct = default)
    {
        List<OutboxAction> actions = [];
        await _fsmLock.WaitAsync(ct);
        try
        {
            _personaOnlineMode = mode;

            if (_isConnected)
            {
                if (_state == ArbitrationStateKind.ActiveOwner)
                {
                    if (mode == PersonaOnlineMode.AutoOnlineWhenReporting)
                    {
                        if (!_weRaisedAutoOnline
                            && _observedPersona != ObservedPersonaKind.Unknown
                            && _observedPersona != ObservedPersonaKind.Invisible)
                        {
                            CancelTimer(ref _personaRevertTimer);
                            _weRaisedAutoOnline = true;
                            actions.Add(OutboxAction.SetPersona(online: true));

                            if (_currentCandidate is { } active)
                            {
                                CancelTimer(ref _graceExpiryTimer);
                                _pendingGraceEcho = null;
                                _hasDispatchedCurrentReport = false;
                                _sawOwnEchoForCurrentSend = false;
                                _rateLimiter.ResetLocalState();
                                EnqueueActiveReportLocked(active.DisplayText, actions);
                            }
                        }
                    }
                    else if (mode == PersonaOnlineMode.PassiveOnly && _weRaisedAutoOnline)
                    {
                        CancelTimer(ref _personaRevertTimer);
                        _weRaisedAutoOnline = false;
                        actions.Add(OutboxAction.SetPersona(online: false));
                    }
                }
                else if (_state == ArbitrationStateKind.Idle && _bootstrapElapsed)
                {
                    if (mode == PersonaOnlineMode.PassiveOnly && _weRaisedAutoOnline)
                    {
                        CancelTimer(ref _personaRevertTimer);
                        _weRaisedAutoOnline = false;
                        actions.Add(OutboxAction.SetPersona(online: false));
                    }

                    TryPromoteIdleToActiveOwnerLocked(actions);
                }
                else if (mode == PersonaOnlineMode.PassiveOnly && _weRaisedAutoOnline)
                {
                    CancelTimer(ref _personaRevertTimer);
                    _weRaisedAutoOnline = false;
                    actions.Add(OutboxAction.SetPersona(online: false));
                }
            }
        }
        finally
        {
            _fsmLock.Release();
        }

        await ExecuteOutboxAsync(actions, ct);
        StateChanged?.Invoke();
    }

    public async Task UpdateDeviceTagAsync(ushort newDeviceTag, CancellationToken ct = default)
    {
        await _fsmLock.WaitAsync(ct);
        try
        {
            _deviceTag = newDeviceTag;
            _constantGameId = ModIdCodec.EncodeConstantDeviceGameId(_platform, newDeviceTag);
            _modIdEchoVerified = false;
            _isFallbackMode = false;
            _awaitingModIdVerification = false;
        }
        finally
        {
            _fsmLock.Release();
        }
        StateChanged?.Invoke();
    }

    public async Task OnSteamConnectedAsync(CancellationToken ct = default)
    {
        await _fsmLock.WaitAsync(ct);
        try
        {
            _isConnected = true;
            _connectedAtTs = _time.GetTimestamp();
            _bootstrapElapsed = false;
            _playingSessionBlocked = false;
            _observedRealSteamApp = false;
            _observedPersona = ObservedPersonaKind.Unknown;
            _onlineSessionInstances = 0;
            _weRaisedAutoOnline = false;
            _clearGracePending = false;
            _pendingGraceEcho = null;
            _hasDispatchedCurrentReport = false;
            _sawOwnEchoForCurrentSend = false;

            CancelAllTimersLocked();

            if (_localSteamGameRunning)
            {
                TransitionToLocked(ArbitrationStateKind.YieldedRealGame, "STEAM_CONNECTED_LOCAL_REAL_GAME");
            }
            else
            {
                TransitionToLocked(ArbitrationStateKind.Idle, "STEAM_CONNECTED");
                ArmBootstrapTimerLocked();
            }
        }
        finally
        {
            _fsmLock.Release();
        }

        StateChanged?.Invoke();
    }

    public async Task OnSteamDisconnectedAsync(SteamDisconnectReason reason, CancellationToken ct = default)
    {
        await _fsmLock.WaitAsync(ct);
        try
        {
            ArbitrationStateKind prevState = _state;
            CancelAllTimersLocked();
            _rateLimiter.ResetLocalState(); // [P0-1]

            if (reason != SteamDisconnectReason.GracefulLocal
                && prevState == ArbitrationStateKind.ActiveOwner
                && _lastActiveSentSignature is not null)
            {
                _lastSessionEndedUncleanly = true;
                _uncleanDisconnectTs = _time.GetTimestamp();
            }
            else
            {
                _lastSessionEndedUncleanly = false;
                if (reason == SteamDisconnectReason.GracefulLocal)
                    _lastActiveSentSignature = null;
            }

            _isConnected = false;
            _playingSessionBlocked = false;
            _observedRealSteamApp = false;
            _blockingRealSteamAppId = _localSteamGameRunning ? 0u : null;
            _observedPersona = ObservedPersonaKind.Unknown;
            _onlineSessionInstances = 0;
            _weRaisedAutoOnline = false;
            _bootstrapElapsed = false;
            _pendingGraceEcho = null;
            _clearGracePending = false;
            _hasDispatchedCurrentReport = false;
            _sawOwnEchoForCurrentSend = false;
            _yieldedPeerKind = null;
            _yieldedPeerPlatform = null;
            _observedPeerName = null;

            TransitionToLocked(ArbitrationStateKind.Disconnected, $"STEAM_DISCONNECTED:{reason}");
        }
        finally
        {
            _fsmLock.Release();
        }

        StateChanged?.Invoke();
    }

    /// <summary>
    /// Graceful local disconnect helper (e.g. Android StandbySleeping or app shutdown):
    /// performs emergency clear if ActiveOwner and immediately reverts AutoOnline before socket teardown.
    /// </summary>
    public async Task PrepareGracefulDisconnectAsync(CancellationToken ct = default)
    {
        List<OutboxAction> actions = [];
        await _fsmLock.WaitAsync(ct);
        try
        {
            CancelAllTimersLocked();
            if (_state == ArbitrationStateKind.ActiveOwner && _isConnected)
            {
                long clearEpoch = _rateLimiter.ReserveClearEpoch(isEmergency: true);
                actions.Add(OutboxAction.CompleteClear(clearEpoch));
                _lastActiveSentSignature = null;
                _lastSessionEndedUncleanly = false;
            }
            else
            {
                _rateLimiter.ResetLocalState();
            }

            if (_weRaisedAutoOnline && _isConnected)
            {
                _weRaisedAutoOnline = false;
                actions.Add(OutboxAction.SetPersona(online: false));
            }
        }
        finally
        {
            _fsmLock.Release();
        }

        await ExecuteOutboxAsync(actions, ct);
    }

    public async Task OnPlayingSessionChangedAsync(bool playingBlocked, uint playingAppId, CancellationToken ct = default)
    {
        List<OutboxAction> actions = [];
        await _fsmLock.WaitAsync(ct);
        try
        {
            _playingSessionBlocked = playingBlocked || playingAppId != 0;
            if (playingAppId != 0)
                _blockingRealSteamAppId = playingAppId;
            else if (!_playingSessionBlocked && !_observedRealSteamApp && !_localSteamGameRunning)
                _blockingRealSteamAppId = null;

            EvaluateRealGameLatchesLocked(actions, "PLAYING_SESSION_CHANGED");
        }
        finally
        {
            _fsmLock.Release();
        }

        await ExecuteOutboxAsync(actions, ct);
        StateChanged?.Invoke();
    }

    public async Task OnLocalSteamGameRunningAsync(bool isRunning, CancellationToken ct = default)
    {
        List<OutboxAction> actions = [];
        await _fsmLock.WaitAsync(ct);
        try
        {
            _localSteamGameRunning = isRunning;
            if (isRunning)
            {
                _blockingRealSteamAppId ??= 0u;
                if (_state == ArbitrationStateKind.Disconnected)
                {
                    TransitionToLocked(ArbitrationStateKind.YieldedRealGame, "LOCAL_STEAM_GAME_OFFLINE");
                }
                else
                {
                    EvaluateRealGameLatchesLocked(actions, "LOCAL_STEAM_GAME_RUNNING");
                }
            }
            else
            {
                if (!_playingSessionBlocked && !_observedRealSteamApp)
                    _blockingRealSteamAppId = null;

                if (_state == ArbitrationStateKind.YieldedRealGame && !_isConnected)
                {
                    TransitionToLocked(ArbitrationStateKind.Disconnected, "LOCAL_STEAM_GAME_ENDED_OFFLINE");
                }
                else
                {
                    EvaluateRealGameLatchesLocked(actions, "LOCAL_STEAM_GAME_ENDED");
                }
            }
        }
        finally
        {
            _fsmLock.Release();
        }

        await ExecuteOutboxAsync(actions, ct);
        StateChanged?.Invoke();
    }

    public async Task OnOwnPersonaObservedAsync(SteamSessionEvent.OwnPersonaObserved persona, CancellationToken ct = default)
    {
        List<OutboxAction> actions = [];
        bool tagCollision = false;

        await _fsmLock.WaitAsync(ct);
        try
        {
            ObservedPersonaKind prevPersona = _observedPersona;
            _observedPersona = persona.PersonaKind;
            _onlineSessionInstances = persona.OnlineSessionInstances;

            // [P0-3] Extra safety: if Invisible(7) is observed and we somehow raised AutoOnline, revert immediately
            if (_observedPersona == ObservedPersonaKind.Invisible && _weRaisedAutoOnline)
            {
                _weRaisedAutoOnline = false;
                CancelTimer(ref _personaRevertTimer);
                actions.Add(OutboxAction.SetPersona(online: false));
            }

            if (_isConnected && _state != ArbitrationStateKind.Disconnected)
            {
                // [P1-1] Classify with modIdEchoVerified gate
                bool verifiedForExternal = _modIdEchoVerified && !_isFallbackMode;
                DecodedPeerGameId decoded = ModIdCodec.Classify(
                    persona.GameId,
                    persona.GamePlayedAppId,
                    _platform,
                    _deviceTag,
                    modIdEchoVerified: verifiedForExternal);

                // [P1-2] Update 3rd latch: _observedRealSteamApp (BYPASSES 2.5s grace!)
                bool isRealSteamGame = decoded.Classification == PeerGameIdClassification.RealSteamApp;
                _observedRealSteamApp = isRealSteamGame;
                if (isRealSteamGame)
                {
                    if (persona.GamePlayedAppId != 0)
                        _blockingRealSteamAppId = persona.GamePlayedAppId;
                    else
                        _blockingRealSteamAppId = (uint)(persona.GameId & 0x00FF_FFFFUL);

                    EvaluateRealGameLatchesLocked(actions, "OWN_PERSONA_REAL_STEAM_APP");
                }
                else
                {
                    if (_state == ArbitrationStateKind.YieldedRealGame)
                    {
                        EvaluateRealGameLatchesLocked(actions, "OWN_PERSONA_REAL_GAME_CLEARED");
                    }

                    // Only process shortcut/peer persona when not blocked in YieldedRealGame
                    if (_state != ArbitrationStateKind.YieldedRealGame)
                    {
                        bool isEmptyPresence = persona.GameId == 0 && string.IsNullOrEmpty(persona.GameName);

                        switch (_state)
                        {
                            case ArbitrationStateKind.Idle:
                                HandleOwnPersonaInIdleLocked(persona, decoded, isEmptyPresence, prevPersona, actions, out tagCollision);
                                break;

                            case ArbitrationStateKind.ActiveOwner:
                                HandleOwnPersonaInActiveOwnerLocked(persona, decoded, isEmptyPresence, actions);
                                break;

                            case ArbitrationStateKind.YieldedToPeer:
                                HandleOwnPersonaInYieldedToPeerLocked(persona, decoded, isEmptyPresence);
                                break;
                        }
                    }
                }
            }
        }
        finally
        {
            _fsmLock.Release();
        }

        await ExecuteOutboxAsync(actions, ct);
        if (tagCollision)
            DeviceTagCollisionDetected?.Invoke();
        StateChanged?.Invoke();
    }

    public async Task OnCandidateChangedAsync(ActiveCandidate candidate, CancellationToken ct = default)
    {
        List<OutboxAction> actions = [];
        await _fsmLock.WaitAsync(ct);
        try
        {
            _currentCandidate = candidate;

            if (!_isConnected || _state is ArbitrationStateKind.Disconnected or ArbitrationStateKind.YieldedRealGame)
                return;

            switch (_state)
            {
                case ArbitrationStateKind.Idle:
                    TryPromoteIdleToActiveOwnerLocked(actions);
                    break;

                case ArbitrationStateKind.ActiveOwner:
                    // Direct in-place update under the EXACT SAME constant device game_id (zero Clear gap, zero toasts!)
                    if (!string.Equals(_lastSentName, candidate.DisplayText, StringComparison.Ordinal))
                    {
                        EnqueueActiveReportLocked(candidate.DisplayText, actions);
                    }
                    break;

                case ArbitrationStateKind.YieldedToPeer:
                    // Rule C.1: Latest Deliberate Tier 2/3 Action Wins (NEVER ExternalShortcut, NEVER Tier 1 Media, >= 20s AntiFlap)
                    if (_yieldedPeerKind != PeerGameIdClassification.ExternalShortcut
                        && candidate.Tier >= PriorityTier.WhitelistedApp
                        && candidate.IsDeliberateNewAction
                        && _time.GetElapsedTime(_yieldedAtTs) >= RuleC1AntiFlapDuration)
                    {
                        CancelTimer(ref _clearGraceTimer);
                        _clearGracePending = false;
                        EnterActiveOwnerLocked(candidate.DisplayText, actions, "RULE_C1_DELIBERATE_TAKEOVER");
                    }
                    break;
            }
        }
        finally
        {
            _fsmLock.Release();
        }

        await ExecuteOutboxAsync(actions, ct);
        StateChanged?.Invoke();
    }

    public async Task OnCandidateClearedAsync(bool isEmergency, CancellationToken ct = default)
    {
        List<OutboxAction> actions = [];
        await _fsmLock.WaitAsync(ct);
        try
        {
            _currentCandidate = null;
            _externalClearRetriedCandidateId = null;

            if (_state == ArbitrationStateKind.ActiveOwner)
            {
                CancelTimer(ref _graceExpiryTimer);
                _pendingGraceEcho = null;
                _hasDispatchedCurrentReport = false;
                _sawOwnEchoForCurrentSend = false;
                _lastActiveSentSignature = null;
                _lastSessionEndedUncleanly = false;

                long clearEpoch = _rateLimiter.ReserveClearEpoch(isEmergency);
                actions.Add(OutboxAction.CompleteClear(clearEpoch));

                TransitionToLocked(ArbitrationStateKind.Idle, isEmergency ? "EMERGENCY_CLEAR_LOCAL" : "CANDIDATE_CLEARED");
                SchedulePersonaRevertIfRaisedLocked();
            }
        }
        finally
        {
            _fsmLock.Release();
        }

        await ExecuteOutboxAsync(actions, ct);
        StateChanged?.Invoke();
    }

    private void HandleOwnPersonaInIdleLocked(
        SteamSessionEvent.OwnPersonaObserved persona,
        DecodedPeerGameId decoded,
        bool isEmptyPresence,
        ObservedPersonaKind prevPersona,
        List<OutboxAction> actions,
        out bool tagCollision)
    {
        tagCollision = false;

        // Expire unclean disconnect window after 120s
        bool withinUncleanWindow = _lastSessionEndedUncleanly
                                   && _time.GetElapsedTime(_uncleanDisconnectTs) < UncleanGhostWindowDuration;
        if (_lastSessionEndedUncleanly && !withinUncleanWindow)
            _lastSessionEndedUncleanly = false;

        if (!isEmptyPresence)
        {
            if (decoded.Classification == PeerGameIdClassification.Self)
            {
                if (!_lastSessionEndedUncleanly && !_hasSentInThisProcess)
                {
                    // [P1-1 / S13] Cold-start Self-Tag collision (Portable clone / duplicate DeviceTag)
                    tagCollision = true;
                    CancelTimer(ref _bootstrapTimer);
                    CancelTimer(ref _bootstrapMaxWaitTimer);
                    _yieldedPeerKind = PeerGameIdClassification.SiblingPeer;
                    _yieldedPeerPlatform = decoded.PeerPlatform;
                    _observedPeerName = persona.GameName;
                    _yieldedAtTs = _time.GetTimestamp();
                    TransitionToLocked(ArbitrationStateKind.YieldedToPeer, "COLD_START_TAG_COLLISION");
                    return;
                }

                if (withinUncleanWindow)
                {
                    // [P1-2 / S07] Unclean reconnect own ghost (regardless of OnlineSessionInstances!)
                    _lastSessionEndedUncleanly = false;
                    if (_currentCandidate is null)
                    {
                        long clearEpoch = _rateLimiter.ReserveClearEpoch(isEmergency: false);
                        actions.Add(OutboxAction.CompleteClear(clearEpoch));
                        _lastActiveSentSignature = null;
                        RecordDiag(DiagnosticLevel.Info, "FSM_UNCLEAN_GHOST_PURGE", "Purging own stale shortcut echo after unclean disconnect.");
                    }
                    // If _currentCandidate != null, stay Idle until bootstrap completes and sends updated report!
                    return;
                }

                // Residual own echo after normal local clear -> ignore
                return;
            }

            // Fallback Mode unclean self-ghost ([P0-2 / S07])
            if (decoded.Classification == PeerGameIdClassification.FallbackUnknown
                && (_isFallbackMode || !_modIdEchoVerified)
                && withinUncleanWindow
                && _lastActiveSentSignature is { } sig
                && string.Equals(persona.GameName, sig.Name, StringComparison.Ordinal))
            {
                _lastSessionEndedUncleanly = false;
                if (_currentCandidate is null)
                {
                    long clearEpoch = _rateLimiter.ReserveClearEpoch(isEmergency: false);
                    actions.Add(OutboxAction.CompleteClear(clearEpoch));
                    _lastActiveSentSignature = null;
                    RecordDiag(DiagnosticLevel.Info, "FSM_FALLBACK_GHOST_PURGE", "Purging own fallback shortcut ghost after unclean disconnect.");
                }
                return;
            }

            // Genuine foreign peer (SiblingPeer / ExternalShortcut / FallbackUnknown) -> YieldedToPeer
            CancelTimer(ref _bootstrapTimer);
            CancelTimer(ref _bootstrapMaxWaitTimer);
            _yieldedPeerKind = decoded.Classification;
            _yieldedPeerPlatform = decoded.PeerPlatform == PlatformKind.Unknown ? null : decoded.PeerPlatform;
            _observedPeerName = persona.GameName;
            _yieldedAtTs = _time.GetTimestamp();
            TransitionToLocked(ArbitrationStateKind.YieldedToPeer, $"IDLE_FOREIGN_ECHO:{decoded.Classification}");
            return;
        }

        // [P1-2] Empty presence observed: if persona transitioned from Unknown -> Known after bootstrap elapsed, re-evaluate!
        if (prevPersona == ObservedPersonaKind.Unknown && _observedPersona != ObservedPersonaKind.Unknown && _bootstrapElapsed)
        {
            CancelTimer(ref _bootstrapMaxWaitTimer);
            TryPromoteIdleToActiveOwnerLocked(actions);
        }
    }

    private void HandleOwnPersonaInActiveOwnerLocked(
        SteamSessionEvent.OwnPersonaObserved persona,
        DecodedPeerGameId decoded,
        bool isEmptyPresence,
        List<OutboxAction> actions)
    {
        bool insideGrace = _hasDispatchedCurrentReport
                           && !_sawOwnEchoForCurrentSend
                           && _time.GetElapsedTime(_lastDispatchedTs) < SelfEchoGraceDuration;

        // External Clear (0, "")
        if (isEmptyPresence)
        {
            if (insideGrace || !_hasDispatchedCurrentReport)
                return; // Pre-send stale empty echo before our report echoed back

            // Outside grace OR after seeing our own echo -> External Clear! ([P0-2 / S06])
            CancelTimer(ref _graceExpiryTimer);
            _pendingGraceEcho = null;
            _hasDispatchedCurrentReport = false;
            _sawOwnEchoForCurrentSend = false;
            _rateLimiter.ResetLocalState(); // [P0-1] 0 fight-back packets!

            TransitionToLocked(ArbitrationStateKind.Idle, "STEAM_EXTERNAL_CLEAR");
            SchedulePersonaRevertIfRaisedLocked();

            long now = _time.GetTimestamp();
            _externalClearCooldownUntilTs = now + ToTimestampTicks(ExternalClearCooldownDuration);

            // Allow at most 1 single-shot re-establish retry per CandidateInstanceId after 15s cooldown
            if (_currentCandidate is { } active
                && _externalClearRetriedCandidateId != active.CandidateInstanceId)
            {
                ArmOneShotTimerLocked(ref _externalClearCooldownTimer, ExternalClearCooldownDuration, OnExternalClearCooldownTimerCallback);
            }
            return;
        }

        // Check if this echo matches our own current report
        bool matchesOwnSend = _hasDispatchedCurrentReport
                              && string.Equals(persona.GameName, _lastSentName, StringComparison.Ordinal)
                              && (decoded.Classification == PeerGameIdClassification.Self
                                  || (decoded.Classification == PeerGameIdClassification.FallbackUnknown
                                      && (_isFallbackMode || !_modIdEchoVerified)));

        if (matchesOwnSend)
        {
            if (_awaitingModIdVerification)
            {
                _awaitingModIdVerification = false;
                if (persona.GameId == _constantGameId)
                {
                    _modIdEchoVerified = true;
                    _isFallbackMode = false;
                }
                else
                {
                    _modIdEchoVerified = false;
                    _isFallbackMode = true;
                    RecordDiag(DiagnosticLevel.Warning, "MODID_FALLBACK_MODE",
                        "Steam CM normalized custom shortcut ModID; switched to game_name Fallback Mode.");
                }
            }

            _sawOwnEchoForCurrentSend = true;
            _pendingGraceEcho = null;
            CancelTimer(ref _graceExpiryTimer);
            return;
        }

        // In ModID-verified mode, a Self echo with an older game_name is simply our own earlier in-flight send
        if (_modIdEchoVerified && !_isFallbackMode && decoded.Classification == PeerGameIdClassification.Self)
            return;

        // Verified ExternalShortcut (manual Steam shortcut / Playnite / MuSync): BYPASS 2.5s grace! ([UX P2-5 / S03])
        if (decoded.Classification == PeerGameIdClassification.ExternalShortcut)
        {
            YieldActiveOwnerToPeerLocked(decoded.Classification, null, persona.GameName, "EXTERNAL_SHORTCUT_BYPASS_GRACE");
            return;
        }

        // Foreign SiblingPeer / FallbackUnknown echo
        if (insideGrace)
        {
            // [P0-1] LATCH — NEVER DROP! Evaluated when GraceExpiryTimer fires unless own echo arrives first.
            _pendingGraceEcho = persona;
            return;
        }

        // Outside grace OR ordered-stream fast-path (_sawOwnEchoForCurrentSend == true) OR pre-dispatch -> passive yield (0 packets!)
        YieldActiveOwnerToPeerLocked(
            decoded.Classification,
            decoded.PeerPlatform == PlatformKind.Unknown ? null : decoded.PeerPlatform,
            persona.GameName,
            _sawOwnEchoForCurrentSend ? "ORDERED_FASTPATH_YIELD" : "OUTSIDE_GRACE_YIELD");
    }

    private void HandleOwnPersonaInYieldedToPeerLocked(
        SteamSessionEvent.OwnPersonaObserved persona,
        DecodedPeerGameId decoded,
        bool isEmptyPresence)
    {
        if (!isEmptyPresence)
        {
            // [P0-2 / S09] Non-empty echo cancels ClearGraceTimer immediately and refreshes peer metadata
            CancelTimer(ref _clearGraceTimer);
            _clearGracePending = false;
            _yieldedPeerKind = decoded.Classification;
            _yieldedPeerPlatform = decoded.PeerPlatform == PlatformKind.Unknown ? null : decoded.PeerPlatform;
            _observedPeerName = persona.GameName;
            return;
        }

        // Peer cleared (0, "") -> start 4s ClearGraceTimer if not already armed
        if (!_clearGracePending)
        {
            _clearGracePending = true;
            ArmOneShotTimerLocked(ref _clearGraceTimer, ClearGraceDuration, OnClearGraceTimerCallback);
        }
    }

    private void YieldActiveOwnerToPeerLocked(
        PeerGameIdClassification peerKind,
        PlatformKind? peerPlatform,
        string peerName,
        string reasonCode)
    {
        CancelTimer(ref _graceExpiryTimer);
        _pendingGraceEcho = null;
        _hasDispatchedCurrentReport = false;
        _sawOwnEchoForCurrentSend = false;
        _rateLimiter.ResetLocalState(); // [P0-1] 0 wire packets, clears coalesced slot & dedup cache!

        _yieldedPeerKind = peerKind;
        _yieldedPeerPlatform = peerPlatform;
        _observedPeerName = peerName;
        _yieldedAtTs = _time.GetTimestamp();
        _clearGracePending = false;

        TransitionToLocked(ArbitrationStateKind.YieldedToPeer, reasonCode);
        SchedulePersonaRevertIfRaisedLocked(); // [P0-3]
    }

    private void EvaluateRealGameLatchesLocked(List<OutboxAction> actions, string reasonCode)
    {
        bool anyLatchSet = _playingSessionBlocked || _localSteamGameRunning || _observedRealSteamApp;

        if (anyLatchSet)
        {
            if (_state == ArbitrationStateKind.YieldedRealGame)
                return;

            CancelTimer(ref _bootstrapTimer);
            CancelTimer(ref _bootstrapMaxWaitTimer);
            CancelTimer(ref _graceExpiryTimer);
            CancelTimer(ref _clearGraceTimer);
            CancelTimer(ref _externalClearCooldownTimer);
            _pendingGraceEcho = null;
            _clearGracePending = false;

            if (_state == ArbitrationStateKind.ActiveOwner)
            {
                _hasDispatchedCurrentReport = false;
                _sawOwnEchoForCurrentSend = false;
                _lastActiveSentSignature = null;
                long clearEpoch = _rateLimiter.ReserveClearEpoch(isEmergency: true);
                actions.Add(OutboxAction.CompleteClear(clearEpoch));
                SchedulePersonaRevertIfRaisedLocked(); // [P0-3]
            }
            else
            {
                _rateLimiter.ResetLocalState();
            }

            TransitionToLocked(ArbitrationStateKind.YieldedRealGame, reasonCode);
            return;
        }

        // All 3 latches clear!
        if (_state == ArbitrationStateKind.YieldedRealGame && _isConnected)
        {
            _blockingRealSteamAppId = null;
            TransitionToLocked(ArbitrationStateKind.Idle, "REAL_GAME_ALL_LATCHES_CLEAR");
            // Re-evaluate immediately if bootstrap already elapsed (or start quick promotion)
            _bootstrapElapsed = true;
            TryPromoteIdleToActiveOwnerLocked(actions);
        }
    }

    private void TryPromoteIdleToActiveOwnerLocked(List<OutboxAction> actions)
    {
        if (_state != ArbitrationStateKind.Idle || !_isConnected || !_bootstrapElapsed)
            return;

        if (_currentCandidate is not { } candidate)
            return;

        // Check ExternalClear 15s single-shot cooldown
        if (_externalClearCooldownUntilTs is { } cooldownUntil)
        {
            if (_time.GetTimestamp() < cooldownUntil)
                return;

            if (_externalClearRetriedCandidateId == candidate.CandidateInstanceId)
                return; // Already retried once for this exact candidate; do not loop!

            _externalClearCooldownUntilTs = null;
            _externalClearRetriedCandidateId = candidate.CandidateInstanceId;
        }

        // Persona visibility gate ([P0-3] & [P1-2])
        if (_personaOnlineMode == PersonaOnlineMode.AutoOnlineWhenReporting
            && _observedPersona == ObservedPersonaKind.Unknown)
        {
            // HARD GATE: Wait for first OwnPersonaObserved before promoting!
            return;
        }

        if (_personaOnlineMode == PersonaOnlineMode.PassiveOnly
            && _observedPersona == ObservedPersonaKind.Unknown
            && _time.GetElapsedTime(_connectedAtTs) < BootstrapMaxWaitDuration)
        {
            TimeSpan remain = BootstrapMaxWaitDuration - _time.GetElapsedTime(_connectedAtTs);
            if (remain < TimeSpan.FromMilliseconds(10))
                remain = TimeSpan.FromMilliseconds(10);
            ArmOneShotTimerLocked(ref _bootstrapMaxWaitTimer, remain, OnBootstrapTimerCallback);
            return;
        }

        EnterActiveOwnerLocked(candidate.DisplayText, actions, "IDLE_PROMOTE_ACTIVE_OWNER");
    }

    private void EnterActiveOwnerLocked(string displayText, List<OutboxAction> actions, string reasonCode)
    {
        CancelTimer(ref _bootstrapTimer);
        CancelTimer(ref _bootstrapMaxWaitTimer);
        CancelTimer(ref _personaRevertTimer);

        _yieldedPeerKind = null;
        _yieldedPeerPlatform = null;
        _observedPeerName = null;
        _pendingGraceEcho = null;
        _hasDispatchedCurrentReport = false;
        _sawOwnEchoForCurrentSend = false;

        // [P0-3] Per-session EPersonaState visibility policy:
        // Every separate SteamKit2 CM session starts Offline even when Desktop Steam is Online;
        // raise THIS session Online (persona_set_by_user=false) unless Unknown or Invisible(7).
        if (_personaOnlineMode == PersonaOnlineMode.AutoOnlineWhenReporting)
        {
            if (!_weRaisedAutoOnline
                && _observedPersona != ObservedPersonaKind.Unknown
                && _observedPersona != ObservedPersonaKind.Invisible)
            {
                _weRaisedAutoOnline = true;
                actions.Add(OutboxAction.SetPersona(online: true));
            }
        }

        TransitionToLocked(ArbitrationStateKind.ActiveOwner, reasonCode);
        EnqueueActiveReportLocked(displayText, actions);
    }

    private void EnqueueActiveReportLocked(string displayText, List<OutboxAction> actions)
    {
        if (!_modIdEchoVerified && !_isFallbackMode)
            _awaitingModIdVerification = true;

        _hasSentInThisProcess = true;
        _lastActiveSentSignature = (_constantGameId, displayText);
        actions.Add(OutboxAction.Report(_constantGameId, displayText));
    }

    private void SchedulePersonaRevertIfRaisedLocked()
    {
        if (!_weRaisedAutoOnline || !_isConnected)
            return;

        ArmOneShotTimerLocked(ref _personaRevertTimer, PersonaRevertDelay, OnPersonaRevertTimerCallback);
    }

    private void ArmBootstrapTimerLocked()
    {
        TimeSpan baseDelay = _currentCandidate?.Tier switch
        {
            PriorityTier.NonSteamGame => BootstrapTier3Delay,
            PriorityTier.WhitelistedApp => BootstrapTier2Delay,
            PriorityTier.Media => BootstrapTier1Delay,
            _ => BootstrapIdleDelay
        };

        int jitterMs = Math.Clamp(_jitterMsProvider(), 0, 500);
        TimeSpan delay = baseDelay + TimeSpan.FromMilliseconds(jitterMs);
        ArmOneShotTimerLocked(ref _bootstrapTimer, delay, OnBootstrapTimerCallback);
    }

    private void OnPresenceDispatched(ulong gameId, string extraInfo, long sentAtTs)
    {
        _ = HandlePresenceDispatchedAsync(gameId, extraInfo, sentAtTs);
    }

    private async Task HandlePresenceDispatchedAsync(ulong gameId, string extraInfo, long sentAtTs)
    {
        try
        {
            await _fsmLock.WaitAsync(_disposeCts.Token);
            try
            {
                if (_state != ArbitrationStateKind.ActiveOwner || !_isConnected)
                    return;

                _lastDispatchedTs = sentAtTs;
                _lastSentGameId = gameId;
                _lastSentName = extraInfo;
                _hasDispatchedCurrentReport = true;
                _sawOwnEchoForCurrentSend = false;
                _pendingGraceEcho = null;
                _lastActiveSentSignature = (gameId, extraInfo);

                ArmOneShotTimerLocked(ref _graceExpiryTimer, SelfEchoGraceDuration, OnGraceExpiryTimerCallback);
            }
            finally
            {
                _fsmLock.Release();
            }

            StateChanged?.Invoke();
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnBootstrapTimerCallback(object? _) => _ = HandleBootstrapExpiredAsync();
    private void OnGraceExpiryTimerCallback(object? _) => _ = HandleGraceExpiryAsync();
    private void OnClearGraceTimerCallback(object? _) => _ = HandleClearGraceExpiredAsync();
    private void OnExternalClearCooldownTimerCallback(object? _) => _ = HandleExternalClearCooldownExpiredAsync();
    private void OnPersonaRevertTimerCallback(object? _) => _ = HandlePersonaRevertExpiredAsync();

    private async Task HandleBootstrapExpiredAsync()
    {
        List<OutboxAction> actions = [];
        try
        {
            await _fsmLock.WaitAsync(_disposeCts.Token);
            try
            {
                if (_state != ArbitrationStateKind.Idle || !_isConnected)
                    return;

                _bootstrapElapsed = true;
                TryPromoteIdleToActiveOwnerLocked(actions);
            }
            finally
            {
                _fsmLock.Release();
            }

            await ExecuteOutboxAsync(actions, _disposeCts.Token);
            StateChanged?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task HandleGraceExpiryAsync()
    {
        try
        {
            await _fsmLock.WaitAsync(_disposeCts.Token);
            try
            {
                if (_state != ArbitrationStateKind.ActiveOwner || !_isConnected)
                    return;

                if (_pendingGraceEcho is { } latched)
                {
                    bool verifiedForExternal = _modIdEchoVerified && !_isFallbackMode;
                    DecodedPeerGameId decoded = ModIdCodec.Classify(
                        latched.GameId,
                        latched.GamePlayedAppId,
                        _platform,
                        _deviceTag,
                        modIdEchoVerified: verifiedForExternal);

                    YieldActiveOwnerToPeerLocked(
                        decoded.Classification,
                        decoded.PeerPlatform == PlatformKind.Unknown ? null : decoded.PeerPlatform,
                        latched.GameName,
                        "GRACE_EXPIRY_PENDING_ECHO_YIELD");
                }
            }
            finally
            {
                _fsmLock.Release();
            }

            StateChanged?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task HandleClearGraceExpiredAsync()
    {
        List<OutboxAction> actions = [];
        try
        {
            await _fsmLock.WaitAsync(_disposeCts.Token);
            try
            {
                if (_state != ArbitrationStateKind.YieldedToPeer || !_clearGracePending || !_isConnected)
                    return;

                _clearGracePending = false;
                if (_currentCandidate is { } candidate)
                {
                    // Rule C.3 Reclaim!
                    EnterActiveOwnerLocked(candidate.DisplayText, actions, "RULE_C3_PEER_CLEARED_RECLAIM");
                }
                else
                {
                    _yieldedPeerKind = null;
                    _yieldedPeerPlatform = null;
                    _observedPeerName = null;
                    TransitionToLocked(ArbitrationStateKind.Idle, "PEER_CLEARED_NO_LOCAL_CANDIDATE");
                }
            }
            finally
            {
                _fsmLock.Release();
            }

            await ExecuteOutboxAsync(actions, _disposeCts.Token);
            StateChanged?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task HandleExternalClearCooldownExpiredAsync()
    {
        List<OutboxAction> actions = [];
        try
        {
            await _fsmLock.WaitAsync(_disposeCts.Token);
            try
            {
                if (_state != ArbitrationStateKind.Idle || !_isConnected)
                    return;

                TryPromoteIdleToActiveOwnerLocked(actions);
            }
            finally
            {
                _fsmLock.Release();
            }

            await ExecuteOutboxAsync(actions, _disposeCts.Token);
            StateChanged?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task HandlePersonaRevertExpiredAsync()
    {
        List<OutboxAction> actions = [];
        try
        {
            await _fsmLock.WaitAsync(_disposeCts.Token);
            try
            {
                if (_state != ArbitrationStateKind.ActiveOwner && _weRaisedAutoOnline && _isConnected)
                {
                    _weRaisedAutoOnline = false;
                    actions.Add(OutboxAction.SetPersona(online: false));
                    RecordDiag(DiagnosticLevel.Info, "PERSONA_AUTO_REVERT_OFFLINE",
                        "Reverted AutoOnline persona back to Offline after 30s outside ActiveOwner.");
                }
            }
            finally
            {
                _fsmLock.Release();
            }

            await ExecuteOutboxAsync(actions, _disposeCts.Token);
            StateChanged?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task ExecuteOutboxAsync(List<OutboxAction> actions, CancellationToken ct)
    {
        foreach (OutboxAction action in actions)
        {
            switch (action.Kind)
            {
                case OutboxKind.SetPersona:
                    await _port.SetPersonaStateAsync(action.PersonaOnline, ct);
                    break;
                case OutboxKind.Report:
                    await _rateLimiter.EnqueueReportAsync(action.GameId, action.DisplayText!, ct);
                    break;
                case OutboxKind.CompleteClear:
                    await _rateLimiter.CompleteClearAsync(action.ClearEpoch, ct);
                    break;
            }
        }
    }

    private void TransitionToLocked(ArbitrationStateKind next, string reasonCode)
    {
        ArbitrationStateKind prev = _state;
        _state = next;
        if (prev != next)
        {
            RecordDiag(DiagnosticLevel.Info, "FSM_TRANSITION", $"{prev} -> {next} ({reasonCode})");
        }
    }

    private void RecordDiag(DiagnosticLevel level, string eventCode, string message)
        => _diagnostics?.Record(level, "FSM", eventCode, message);

    private void ArmOneShotTimerLocked(ref ITimer? slot, TimeSpan delay, TimerCallback callback)
    {
        CancelTimer(ref slot);
        if (_disposed)
            return;
        slot = _time.CreateTimer(callback, null, delay, Timeout.InfiniteTimeSpan);
    }

    private void CancelAllTimersLocked()
    {
        CancelTimer(ref _bootstrapTimer);
        CancelTimer(ref _bootstrapMaxWaitTimer);
        CancelTimer(ref _graceExpiryTimer);
        CancelTimer(ref _clearGraceTimer);
        CancelTimer(ref _externalClearCooldownTimer);
        CancelTimer(ref _personaRevertTimer);
    }

    private static void CancelTimer(ref ITimer? timer)
    {
        if (timer is not null)
        {
            timer.Dispose();
            timer = null;
        }
    }

    private static int DefaultJitterMs() => Random.Shared.Next(0, 501);

    private long ToTimestampTicks(TimeSpan duration)
        => (long)Math.Round(duration.TotalSeconds * _time.TimestampFrequency);

    public async ValueTask DisposeAsync()
    {
        await _fsmLock.WaitAsync();
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            CancelAllTimersLocked();
        }
        finally
        {
            _fsmLock.Release();
        }

        _rateLimiter.PresenceDispatched -= OnPresenceDispatched;
        _disposeCts.Cancel();
        _disposeCts.Dispose();
        _fsmLock.Dispose();
    }

    private enum OutboxKind : byte
    {
        SetPersona = 0,
        Report = 1,
        CompleteClear = 2
    }

    private readonly record struct OutboxAction(
        OutboxKind Kind,
        ulong GameId,
        string? DisplayText,
        long ClearEpoch,
        bool PersonaOnline)
    {
        public static OutboxAction SetPersona(bool online)
            => new(OutboxKind.SetPersona, 0, null, 0, online);

        public static OutboxAction Report(ulong gameId, string displayText)
            => new(OutboxKind.Report, gameId, displayText, 0, false);

        public static OutboxAction CompleteClear(long clearEpoch)
            => new(OutboxKind.CompleteClear, 0, null, clearEpoch, false);
    }
}
