namespace WhatAmIPlaying.Core.Arbitration;

using System.Runtime.CompilerServices;
using System.Threading.Channels;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Rules;
using WhatAmIPlaying.Core.Sanitization;

/// <summary>
/// Central lifecycle coordinator uniting all 5 platform monitors, RuleEngine, Entry/Exit debouncing,
/// monotonic PrivacyPauseState, ArbitrationStateMachine, PresenceRateLimiter, reconnect backoff,
/// calm Tuesday maintenance grace, Android StandbySleeping &amp; Doze pause, and proactive JWT rotation.
/// </summary>
public sealed class SteamSessionSupervisor : IAsyncDisposable
{
    public static readonly TimeSpan[] ReconnectBackoffSchedule =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(16),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60)
    ];

    public const int CalmReconnectAttemptThreshold = 3;
    public static readonly TimeSpan MaxPersistedPrivacyPause = TimeSpan.FromHours(24);
    public static readonly TimeSpan JwtRotationCheckInterval = TimeSpan.FromDays(7);
    public static readonly TimeSpan JwtRotationLeadTime = TimeSpan.FromDays(30);
    public static readonly TimeSpan StandbyDisconnectFlushTimeout = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan SessionReplacedLoopWindow = TimeSpan.FromMinutes(5);

    private readonly PlatformKind _platform;
    private readonly ISteamPresencePort _steamPort;
    private readonly IActivityMonitor _activityMonitor;
    private readonly IMediaSessionMonitor _mediaMonitor;
    private readonly IIdleStateMonitor _idleMonitor;
    private readonly ILocalSteamDetector _localSteamDetector;
    private readonly INetworkStateMonitor _networkMonitor;
    private readonly ISecureCredentialStore _credentialStore;
    private readonly IConfigStore _configStore;
    private readonly TimeProvider _time;
    private readonly DiagnosticRingBuffer _diagnostics;
    private readonly string _appVersion;
    private readonly Func<double> _jitterFactorProvider;

    private readonly RuleEngine _ruleEngine;
    private readonly PresenceRateLimiter _rateLimiter;
    private ArbitrationStateMachine _fsm;

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _coordLock = new(1, 1);
    private readonly Lock _subscribersLock = new();
    private readonly List<Channel<DashboardSnapshot>> _dashboardSubscribers = [];
    private CancellationTokenSource? _monitorsCts;
    private CancellationTokenSource? _steamLoopCts;
    private CancellationToken _runToken = CancellationToken.None;

    private AppConfig _appConfig;
    private LocalDeviceConfig _localConfig;
    private SteamCredentials? _credentials;
    private AccountProfile? _signedInAccount;
    private PrivacyPauseState _privacyPause = PrivacyPauseState.Inactive;

    private ActivitySnapshot? _latestActivity;
    private MediaSnapshot? _latestMedia;
    private IdleState _latestIdle;
    private MatchExplanation _latestRuleExplanation = MatchExplanation.Initial;

    // Debounce & candidate tracking
    private RuleCandidate? _pendingCandidate;
    private long _pendingCandidateSinceTs;
    private TimeSpan _pendingDebounceRequired;
    private RuleCandidate? _committedCandidate;
    private long _committedCandidateInstanceId;
    private long _nextCandidateInstanceId = 1;
    private ITimer? _entryDebounceTimer;
    private ITimer? _exitGraceTimer;
    private ITimer? _privacyPauseExpiryTimer;

    // Reconnect, standby, Doze & JWT rotation state
    private bool _isRunning;
    private bool _isSteamConnected;
    private bool _isStandbySleeping;
    private bool _awaitingStandbyDisconnect;
    private bool _pendingWakeReconnectAfterStandbyDisconnect;
    private bool _isInDoze;
    private bool _isNetworkLost;
    private bool _isAuthExpired;
    private int _consecutiveReconnectAttempts;
    private TimeSpan? _nextReconnectIn;
    private long? _lastSessionReplacedTs;
    private long? _lastJwtRotationCheckTs;
    private ITimer? _reconnectTimer;
    private ITimer? _jwtRotationTimer;
    private Task? _monitorLoopsTask;
    private Task? _steamLoopTask;
    private bool _disposed;

    /// <summary>
    /// Raised for urgent platform notifications (Android waip_alerts / Windows NIF_INFO), e.g., "AUTH_EXPIRED", "CREDENTIAL_CORRUPTED", "SESSION_REPLACED_LOOP".
    /// </summary>
    public event Action<string>? UrgentAlertRaised;

    public SteamSessionSupervisor(
        PlatformKind platform,
        ISteamPresencePort steamPort,
        IActivityMonitor activityMonitor,
        IMediaSessionMonitor mediaMonitor,
        IIdleStateMonitor idleMonitor,
        ILocalSteamDetector localSteamDetector,
        INetworkStateMonitor networkMonitor,
        ISecureCredentialStore credentialStore,
        IConfigStore configStore,
        TimeProvider time,
        DiagnosticRingBuffer diagnostics,
        string appVersion = "0.1.0",
        Func<double>? jitterFactorProvider = null,
        Func<int>? fsmJitterMsProvider = null)
    {
        _platform = platform;
        _steamPort = steamPort;
        _activityMonitor = activityMonitor;
        _mediaMonitor = mediaMonitor;
        _idleMonitor = idleMonitor;
        _localSteamDetector = localSteamDetector;
        _networkMonitor = networkMonitor;
        _credentialStore = credentialStore;
        _configStore = configStore;
        _time = time;
        _diagnostics = diagnostics;
        _appVersion = appVersion;
        _jitterFactorProvider = jitterFactorProvider ?? DefaultJitterFactor;

        _latestIdle = IdleState.CreateActive(time.GetTimestamp());
        _appConfig = AppConfig.CreateDefault(nowUtc: time.GetUtcNow());
        _localConfig = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(platform));

        _ruleEngine = new RuleEngine(time);
        _rateLimiter = new PresenceRateLimiter(steamPort, time);
        _fsm = new ArbitrationStateMachine(
            steamPort,
            _rateLimiter,
            time,
            platform,
            _localConfig.Identity.DeviceTag,
            _appConfig.PersonaOnlineMode,
            diagnostics,
            fsmJitterMsProvider);

        _fsm.StateChanged += OnFsmStateChanged;
        _fsm.DeviceTagCollisionDetected += OnFsmDeviceTagCollision;
    }

    public ArbitrationStateMachine StateMachine => _fsm;
    public PresenceRateLimiter RateLimiter => _rateLimiter;
    public AppConfig CurrentAppConfig => _appConfig;
    public LocalDeviceConfig CurrentLocalConfig => _localConfig;
    public bool IsRunning => _isRunning;
    public bool IsSteamConnected => _isSteamConnected;

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            await _coordLock.WaitAsync(ct);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_isRunning)
                    return;

                _appConfig = (await _configStore.LoadAppConfigAsync(ct)).WithClampedTimings();
                _localConfig = (await _configStore.LoadLocalDeviceConfigAsync(ct)).WithClampedTimings();

                await _fsm.UpdateDeviceTagAsync(_localConfig.Identity.DeviceTag, ct);
                await _fsm.SetPersonaOnlineModeAsync(_appConfig.PersonaOnlineMode, ct);

                CancelTimer(ref _privacyPauseExpiryTimer);
                _privacyPause = PrivacyPauseState.Inactive;
                RestorePersistedPrivacyPauseLocked();

                var credResult = await _credentialStore.ReadSteamCredentialsAsync(ct);
                if (credResult.Status == CredentialReadStatus.Found && credResult.Value is { } creds)
                {
                    _credentials = creds;
                    _signedInAccount = BuildAccountProfile(creds);
                    _isAuthExpired = false;
                }
                else if (credResult.Status == CredentialReadStatus.Corrupted)
                {
                    _credentials = null;
                    _signedInAccount = null;
                    _isAuthExpired = true;
                    _diagnostics.Record(DiagnosticLevel.Error, "Auth", "CREDENTIAL_VAULT_CORRUPTED",
                        $"Secure credential store reported corruption ({credResult.DiagnosticCode ?? "unknown"}).");
                    UrgentAlertRaised?.Invoke("CREDENTIAL_CORRUPTED");
                }
                else
                {
                    _credentials = null;
                    _signedInAccount = null;
                    _isAuthExpired = false;
                }

                _isStandbySleeping = false;
                _awaitingStandbyDisconnect = false;
                _pendingWakeReconnectAfterStandbyDisconnect = false;
                _isInDoze = false;
                _isNetworkLost = false;
                _consecutiveReconnectAttempts = 0;
                _nextReconnectIn = null;

                _monitorsCts?.Dispose();
                _steamLoopCts?.Dispose();
                _monitorsCts = new CancellationTokenSource();
                _steamLoopCts = new CancellationTokenSource();
                CancellationToken monitorsToken = _monitorsCts.Token;
                CancellationToken steamLoopToken = _steamLoopCts.Token;
                _runToken = monitorsToken;

                _isRunning = true;
                _steamLoopTask = RunSteamEventLoopAsync(steamLoopToken);
                _monitorLoopsTask = Task.WhenAll(
                    RunActivityLoopAsync(monitorsToken),
                    RunMediaLoopAsync(monitorsToken),
                    RunIdleLoopAsync(monitorsToken),
                    RunLocalSteamLoopAsync(monitorsToken),
                    RunNetworkLoopAsync(monitorsToken));

                if (_credentials is not null && !_isStandbySleeping && !_isInDoze && !_isNetworkLost)
                {
                    _ = TryConnectSteamAsync(monitorsToken);
                }
            }
            finally
            {
                _coordLock.Release();
            }

            PublishDashboardSnapshot();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>
    /// Gracefully clears presence, disconnects Steam CM, cancels and awaits all 6 monitoring loops,
    /// and resets runtime state so a subsequent <see cref="StartAsync"/> cleanly restarts everything ([P0-8]).
    /// Safe to call idempotently when already stopped.
    /// </summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_disposed)
            return;

        await _lifecycleLock.WaitAsync(ct);
        try
        {
            if (_disposed)
                return;

            await StopCoreLockedAsync(ct);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopCoreLockedAsync(CancellationToken ct)
    {
        CancellationTokenSource? monitorsCts;
        CancellationTokenSource? steamLoopCts;
        Task? monitorLoopsTask;
        Task? steamLoopTask;
        bool wasRunning;

        await _coordLock.WaitAsync(CancellationToken.None);
        try
        {
            wasRunning = _isRunning;
            if (!wasRunning)
                return;

            _isRunning = false;

            CancelTimer(ref _entryDebounceTimer);
            CancelTimer(ref _exitGraceTimer);
            CancelTimer(ref _privacyPauseExpiryTimer);
            CancelTimer(ref _reconnectTimer);
            CancelTimer(ref _jwtRotationTimer);

            _pendingCandidate = null;
            _pendingDebounceRequired = TimeSpan.Zero;
            _committedCandidate = null;
            _latestActivity = null;
            _latestMedia = null;
            _latestIdle = IdleState.CreateActive(_time.GetTimestamp());
            _latestRuleExplanation = MatchExplanation.Initial;
            _ruleEngine.ResetTransientHolds();
            _consecutiveReconnectAttempts = 0;
            _nextReconnectIn = null;
            _isStandbySleeping = false;
            _awaitingStandbyDisconnect = false;
            _pendingWakeReconnectAfterStandbyDisconnect = false;
            _isInDoze = false;
            _isNetworkLost = false;

            monitorsCts = _monitorsCts;
            _monitorsCts = null;
            steamLoopCts = _steamLoopCts;
            _steamLoopCts = null;
            monitorLoopsTask = _monitorLoopsTask;
            _monitorLoopsTask = null;
            steamLoopTask = _steamLoopTask;
            _steamLoopTask = null;
        }
        finally
        {
            _coordLock.Release();
        }

        // 1. Stop all 5 OS monitor loops first (outside _coordLock to prevent any wait deadlock)
        if (monitorsCts is not null)
        {
            try { await monitorsCts.CancelAsync(); } catch { }
        }

        if (monitorLoopsTask is not null)
        {
            try { await monitorLoopsTask; } catch { }
        }

        // 2. Gracefully clear FSM candidate + presence and disconnect Steam CM while Steam event loop can drain disconnect
        try
        {
            using var flushCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            flushCts.CancelAfter(StandbyDisconnectFlushTimeout);
            await _fsm.OnCandidateClearedAsync(isEmergency: true, flushCts.Token);
            await _fsm.PrepareGracefulDisconnectAsync(flushCts.Token);
            await _steamPort.DisconnectAsync(flushCts.Token);
        }
        catch
        {
            // Best-effort graceful disconnect
        }

        // 3. Stop Steam event loop and dispose CTS instances
        if (steamLoopCts is not null)
        {
            try { await steamLoopCts.CancelAsync(); } catch { }
        }

        if (steamLoopTask is not null)
        {
            try { await steamLoopTask; } catch { }
        }

        monitorsCts?.Dispose();
        steamLoopCts?.Dispose();

        // 4. Ensure FSM and connection flags cleanly reflect stopped/disconnected state
        await _coordLock.WaitAsync(CancellationToken.None);
        try
        {
            if (!_isRunning)
            {
                _isSteamConnected = false;
                if (_fsm.State != ArbitrationStateKind.Disconnected)
                    await _fsm.OnSteamDisconnectedAsync(SteamDisconnectReason.GracefulLocal, CancellationToken.None);
            }
        }
        finally
        {
            _coordLock.Release();
        }

        PublishDashboardSnapshot();
    }

    public DashboardSnapshot GetDashboardSnapshot()
    {
        MatchExplanation liveMatch = BuildFullMatchExplanation();
        PresenceVisualState visualState = ComputeVisualState(liveMatch);

        string? activeText = _fsm.State == ArbitrationStateKind.ActiveOwner
            ? (_fsm.LastSentName ?? _committedCandidate?.DisplayText)
            : null;
        PriorityTier activeTier = _fsm.State == ArbitrationStateKind.ActiveOwner
            ? (_committedCandidate?.Tier ?? PriorityTier.Idle)
            : PriorityTier.Idle;

        return new DashboardSnapshot(
            VisualState: visualState,
            SignedInAccount: _signedInAccount,
            ActiveBroadcastText: activeText,
            ActiveBroadcastTier: activeTier,
            PrivacyPause: _privacyPause,
            LiveMatch: liveMatch,
            IsDaemonRunning: _isRunning,
            AppVersion: _appVersion);
    }

    public async IAsyncEnumerable<DashboardSnapshot> SubscribeDashboardAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var channel = Channel.CreateBounded<DashboardSnapshot>(new BoundedChannelOptions(8)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        lock (_subscribersLock)
            _dashboardSubscribers.Add(channel);

        try
        {
            yield return GetDashboardSnapshot();
            await foreach (DashboardSnapshot snap in channel.Reader.ReadAllAsync(ct))
                yield return snap;
        }
        finally
        {
            lock (_subscribersLock)
                _dashboardSubscribers.Remove(channel);
            channel.Writer.TryComplete();
        }
    }

    public async Task ApplyAppConfigAsync(AppConfig updated, CancellationToken ct = default)
    {
        AppConfig clamped = updated.WithClampedTimings();
        await _configStore.SaveAppConfigAsync(clamped, ct);

        bool mediaSourcesChanged;
        await _coordLock.WaitAsync(ct);
        try
        {
            mediaSourcesChanged = !SequenceEqualsOrdinalIgnoreCase(_appConfig.AllowedMediaSources, clamped.AllowedMediaSources);
            _appConfig = clamped;
            await _fsm.SetPersonaOnlineModeAsync(clamped.PersonaOnlineMode, ct);
            await ReevaluateRulesLockedAsync(allowZeroDebounceRehydration: false, ct);
        }
        finally
        {
            _coordLock.Release();
        }

        if (mediaSourcesChanged)
            _mediaMonitor.RefreshBinding();

        PublishDashboardSnapshot();
    }

    public async Task ApplyLocalDeviceConfigAsync(LocalDeviceConfig updated, CancellationToken ct = default)
    {
        LocalDeviceConfig clamped = updated.WithClampedTimings();
        await _configStore.SaveLocalDeviceConfigAsync(clamped, ct);

        bool tagChanged;
        bool mediaBindingChanged;
        await _coordLock.WaitAsync(ct);
        try
        {
            tagChanged = _localConfig.Identity.DeviceTag != clamped.Identity.DeviceTag;
            mediaBindingChanged = _localConfig.MediaSyncEnabled != clamped.MediaSyncEnabled
                || _localConfig.ScreenOffMusicContinuity != clamped.ScreenOffMusicContinuity
                || _localConfig.EnableNetEaseFallback != clamped.EnableNetEaseFallback
                || _localConfig.EnableFoobar2000Fallback != clamped.EnableFoobar2000Fallback
                || _localConfig.EnableLxMusicFallback != clamped.EnableLxMusicFallback;
            _localConfig = clamped;
            if (tagChanged)
                await _fsm.UpdateDeviceTagAsync(clamped.Identity.DeviceTag, ct);

            await ReevaluateRulesLockedAsync(allowZeroDebounceRehydration: false, ct);
        }
        finally
        {
            _coordLock.Release();
        }

        if (mediaBindingChanged)
            _mediaMonitor.RefreshBinding();

        PublishDashboardSnapshot();
    }

    public async Task SetPrivacyPauseAsync(TimeSpan? duration, bool pause, CancellationToken ct = default)
    {
        LocalDeviceConfig? localToPersist = null;

        await _coordLock.WaitAsync(ct);
        try
        {
            CancelTimer(ref _privacyPauseExpiryTimer);

            if (!pause)
            {
                _privacyPause = PrivacyPauseState.Inactive;
                localToPersist = _localConfig with { PrivacyPauseUntilUtc = null };
                _localConfig = localToPersist;
                _diagnostics.Record(DiagnosticLevel.Info, "Rules", "PRIVACY_PAUSE_RESUMED", "Privacy pause cleared by user.");
            }
            else if (duration is null || duration <= TimeSpan.Zero)
            {
                _privacyPause = new PrivacyPauseState(true, IsIndefinite: true, null, null);
                localToPersist = _localConfig with { PrivacyPauseUntilUtc = null };
                _localConfig = localToPersist;
                _diagnostics.Record(DiagnosticLevel.Info, "Rules", "PRIVACY_PAUSE_INDEFINITE", "Privacy pause enabled indefinitely.");
            }
            else
            {
                TimeSpan clampedDuration = duration.Value > MaxPersistedPrivacyPause
                    ? MaxPersistedPrivacyPause
                    : duration.Value;
                long nowTs = _time.GetTimestamp();
                long deadlineTs = nowTs + ToTimestampTicks(clampedDuration);
                DateTimeOffset persistedUntil = _time.GetUtcNow() + clampedDuration;

                _privacyPause = new PrivacyPauseState(
                    IsPaused: true,
                    IsIndefinite: false,
                    MonotonicExpiresAtTicks: deadlineTs,
                    PersistedUntilUtc: persistedUntil);

                localToPersist = _localConfig with { PrivacyPauseUntilUtc = persistedUntil };
                _localConfig = localToPersist;

                _privacyPauseExpiryTimer = _time.CreateTimer(
                    OnPrivacyPauseExpiredCallback, _runToken, clampedDuration, Timeout.InfiniteTimeSpan);
                _diagnostics.Record(DiagnosticLevel.Info, "Rules", "PRIVACY_PAUSE_TIMED",
                    $"Privacy pause enabled for {(int)clampedDuration.TotalMinutes}m.");
            }

            await ReevaluateRulesLockedAsync(allowZeroDebounceRehydration: false, ct);
        }
        finally
        {
            _coordLock.Release();
        }

        if (localToPersist is not null)
            await _configStore.SaveLocalDeviceConfigAsync(localToPersist, ct);

        PublishDashboardSnapshot();
    }

    public async Task ForceClearPresenceAsync(CancellationToken ct = default)
    {
        await _coordLock.WaitAsync(ct);
        try
        {
            CancelTimer(ref _entryDebounceTimer);
            CancelTimer(ref _exitGraceTimer);
            _pendingCandidate = null;
            _committedCandidate = null;
            _ruleEngine.ResetTransientHolds();
            await _fsm.OnCandidateClearedAsync(isEmergency: true, ct);
        }
        finally
        {
            _coordLock.Release();
        }

        PublishDashboardSnapshot();
    }

    public async Task OnSignedInAsync(SteamCredentials credentials, CancellationToken ct = default)
    {
        await _credentialStore.WriteSteamCredentialsAsync(credentials, ct);

        await _coordLock.WaitAsync(ct);
        try
        {
            _credentials = credentials;
            _signedInAccount = BuildAccountProfile(credentials);
            _isAuthExpired = false;
            _consecutiveReconnectAttempts = 0;
            _nextReconnectIn = null;
            CancelTimer(ref _reconnectTimer);

            if (_isRunning && !_isStandbySleeping && !_isInDoze && !_isNetworkLost)
                _ = TryConnectSteamAsync(_runToken);
        }
        finally
        {
            _coordLock.Release();
        }

        PublishDashboardSnapshot();
    }

    public async Task SignOutAsync(CancellationToken ct = default)
    {
        await _coordLock.WaitAsync(ct);
        try
        {
            CancelTimer(ref _reconnectTimer);
            CancelTimer(ref _jwtRotationTimer);
            _credentials = null;
            _signedInAccount = null;
            _isAuthExpired = false;
            _awaitingStandbyDisconnect = false;
            _pendingWakeReconnectAfterStandbyDisconnect = false;
            _consecutiveReconnectAttempts = 0;
            _nextReconnectIn = null;

            await _fsm.PrepareGracefulDisconnectAsync(ct);
            if (_isSteamConnected)
                await _steamPort.DisconnectAsync(ct);

            await _credentialStore.DeleteSteamCredentialsAsync(ct);
            _diagnostics.Record(DiagnosticLevel.Info, "Auth", "SIGNED_OUT", "User signed out and local Steam credentials deleted.");
        }
        finally
        {
            _coordLock.Release();
        }

        PublishDashboardSnapshot();
    }

    private async Task RunSteamEventLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (SteamSessionEvent ev in _steamPort.Events.WithCancellation(ct))
            {
                await HandleSteamEventAsync(ev, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task HandleSteamEventAsync(SteamSessionEvent ev, CancellationToken ct)
    {
        switch (ev)
        {
            case SteamSessionEvent.Connected connected:
                bool disconnectBecauseStandby = false;
                await _coordLock.WaitAsync(ct);
                try
                {
                    _isSteamConnected = true;
                    _consecutiveReconnectAttempts = 0;
                    _nextReconnectIn = null;
                    CancelTimer(ref _reconnectTimer);

                    await _fsm.OnSteamConnectedAsync(ct);

                    if (_isStandbySleeping)
                    {
                        // An in-flight ConnectAsync finished after entering StandbySleeping:
                        // immediately tear it down cleanly while preserving wake-reconnect race tracking.
                        _awaitingStandbyDisconnect = true;
                        disconnectBecauseStandby = true;
                    }
                    else
                    {
                        // Tuesday Maintenance Re-Hydration ([UX P2-6]): re-evaluate immediately with 0s extra debounce if candidate ran long enough
                        await ReevaluateRulesLockedAsync(allowZeroDebounceRehydration: true, ct);
                        ScheduleJwtRotationCheckLocked();
                    }
                }
                finally
                {
                    _coordLock.Release();
                }

                if (disconnectBecauseStandby)
                {
                    await ExecuteStandbyDisconnectAndRecoverRaceAsync(ct);
                }

                PublishDashboardSnapshot();
                break;

            case SteamSessionEvent.Disconnected disconnected:
                await HandleSteamDisconnectedAsync(disconnected, ct);
                break;

            case SteamSessionEvent.PlayingSessionChanged playing:
                await _fsm.OnPlayingSessionChangedAsync(playing.PlayingBlocked, playing.PlayingAppId, ct);
                PublishDashboardSnapshot();
                break;

            case SteamSessionEvent.OwnPersonaObserved persona:
                await _fsm.OnOwnPersonaObservedAsync(persona, ct);
                PublishDashboardSnapshot();
                break;

            case SteamSessionEvent.RefreshTokenRotated rotated:
                await HandleRefreshTokenRotatedAsync(rotated, ct);
                break;
        }
    }

    private async Task HandleSteamDisconnectedAsync(SteamSessionEvent.Disconnected disconnected, CancellationToken ct)
    {
        string? urgentAlert = null;
        bool reconnectAfterStandbyWakeRace = false;

        await _coordLock.WaitAsync(ct);
        try
        {
            _isSteamConnected = false;
            bool wasPendingWakeReconnect = _pendingWakeReconnectAfterStandbyDisconnect;
            _awaitingStandbyDisconnect = false;
            _pendingWakeReconnectAfterStandbyDisconnect = false;

            CancelTimer(ref _jwtRotationTimer);
            await _fsm.OnSteamDisconnectedAsync(disconnected.Reason, ct);

            if (disconnected.Reason == SteamDisconnectReason.AuthRevoked)
            {
                CancelTimer(ref _reconnectTimer);
                _credentials = null;
                _signedInAccount = null;
                _isAuthExpired = true;
                _nextReconnectIn = null;
                await _credentialStore.DeleteSteamCredentialsAsync(ct);
                _diagnostics.Record(DiagnosticLevel.Error, "Auth", "STEAM_AUTH_REVOKED",
                    $"Steam rejected saved refresh token (EResult={disconnected.RawEResult}). Halted reconnects.");
                urgentAlert = "AUTH_EXPIRED";
            }
            else if (disconnected.Reason == SteamDisconnectReason.LogonSessionReplaced)
            {
                long nowTs = _time.GetTimestamp();
                if (_lastSessionReplacedTs is { } prevTs && _time.GetElapsedTime(prevTs) < SessionReplacedLoopWindow)
                {
                    CancelTimer(ref _reconnectTimer);
                    _nextReconnectIn = null;
                    _diagnostics.Record(DiagnosticLevel.Error, "Steam", "LOGON_SESSION_REPLACED_LOOP",
                        "Repeated LogonSessionReplaced within 5 minutes; halting reconnects to prevent loop.");
                    urgentAlert = "SESSION_REPLACED_LOOP";
                }
                else
                {
                    _lastSessionReplacedTs = nowTs;
                    await RotateCoupledDeviceIdentityLockedAsync("LOGON_SESSION_REPLACED", ct);
                    ScheduleReconnectLocked(minDelay: TimeSpan.FromSeconds(5));
                }
            }
            else if (disconnected.Reason == SteamDisconnectReason.GracefulLocal && wasPendingWakeReconnect
                && !_isStandbySleeping && !_isInDoze && !_isNetworkLost && !_isAuthExpired && _credentials is not null)
            {
                // Wake arrived while StandbySleeping's GracefulLocal disconnect event was still in-flight:
                // reconnect immediately instead of dropping into permanent disconnected state.
                CancelTimer(ref _reconnectTimer);
                _consecutiveReconnectAttempts = 0;
                _nextReconnectIn = null;
                reconnectAfterStandbyWakeRace = true;
            }
            else if (disconnected.Reason == SteamDisconnectReason.GracefulLocal || _isStandbySleeping)
            {
                CancelTimer(ref _reconnectTimer);
                _nextReconnectIn = null;
            }
            else if (_credentials is not null && !_isAuthExpired && !_isInDoze && !_isNetworkLost)
            {
                TimeSpan? floor = disconnected.Reason == SteamDisconnectReason.RateLimited
                    ? TimeSpan.FromSeconds(60)
                    : null;
                ScheduleReconnectLocked(minDelay: floor);
            }
        }
        finally
        {
            _coordLock.Release();
        }

        if (urgentAlert is not null)
            UrgentAlertRaised?.Invoke(urgentAlert);

        if (reconnectAfterStandbyWakeRace)
            _ = TryConnectSteamAsync(_runToken);

        PublishDashboardSnapshot();
    }

    private async Task HandleRefreshTokenRotatedAsync(SteamSessionEvent.RefreshTokenRotated rotated, CancellationToken ct)
    {
        SteamCredentials? updated = null;
        await _coordLock.WaitAsync(ct);
        try
        {
            if (_credentials is not null)
            {
                updated = _credentials with
                {
                    RefreshToken = rotated.NewRefreshToken,
                    ExpiresAtUnixSec = rotated.NewExpiresAtUnixSec
                };
                _credentials = updated;
                _signedInAccount = BuildAccountProfile(updated);
            }
        }
        finally
        {
            _coordLock.Release();
        }

        if (updated is not null)
        {
            await _credentialStore.WriteSteamCredentialsAsync(updated, ct);
            _diagnostics.Record(DiagnosticLevel.Info, "Auth", "REFRESH_TOKEN_ROTATED",
                "Proactively rotated Steam refresh token and updated secure store.");
            PublishDashboardSnapshot();
        }
    }

    private async Task RunActivityLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (ActivitySnapshot snap in _activityMonitor.WatchAsync(ct))
            {
                await _coordLock.WaitAsync(ct);
                try
                {
                    _latestActivity = snap;
                    await ReevaluateRulesLockedAsync(allowZeroDebounceRehydration: false, ct);
                }
                finally
                {
                    _coordLock.Release();
                }
                PublishDashboardSnapshot();
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RunMediaLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (MediaSnapshot? snap in _mediaMonitor.WatchAsync(ct))
            {
                await _coordLock.WaitAsync(ct);
                try
                {
                    _latestMedia = snap;
                    await ReevaluateRulesLockedAsync(allowZeroDebounceRehydration: false, ct);
                }
                finally
                {
                    _coordLock.Release();
                }
                PublishDashboardSnapshot();
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RunIdleLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (IdleState idle in _idleMonitor.WatchAsync(ct))
            {
                bool shouldDisconnectForStandby = false;
                bool shouldReconnectAfterWake = false;

                await _coordLock.WaitAsync(ct);
                try
                {
                    _latestIdle = idle;

                    if (idle.Reason == IdleReason.StandbySleeping)
                    {
                        if (!_isStandbySleeping)
                        {
                            _isStandbySleeping = true;
                            _pendingWakeReconnectAfterStandbyDisconnect = false;
                            CancelTimer(ref _reconnectTimer);
                            _nextReconnectIn = null;
                            shouldDisconnectForStandby = _isSteamConnected;
                            if (shouldDisconnectForStandby)
                                _awaitingStandbyDisconnect = true;
                            _diagnostics.Record(DiagnosticLevel.Info, "Steam", "STANDBY_SLEEPING_ENTER",
                                "Android entered StandbySleeping; clearing presence and disconnecting cleanly.");
                        }
                    }
                    else if (idle.Reason == IdleReason.Active)
                    {
                        bool wasStandby = _isStandbySleeping;
                        bool wasInDoze = _isInDoze;
                        _isStandbySleeping = false;
                        _isInDoze = false;

                        if (wasStandby)
                        {
                            _diagnostics.Record(DiagnosticLevel.Info, "Steam", "STANDBY_SLEEPING_EXIT",
                                "Device woke from StandbySleeping; scheduling immediate Steam reconnect.");
                        }

                        if (_awaitingStandbyDisconnect)
                        {
                            // StandbySleeping disconnect event has not been drained yet; arm immediate reconnect on arrival.
                            _pendingWakeReconnectAfterStandbyDisconnect = _credentials is not null && !_isAuthExpired && !_isNetworkLost;
                        }
                        else if (_credentials is not null && !_isAuthExpired && !_isSteamConnected && !_isNetworkLost
                            && (wasStandby || wasInDoze || _reconnectTimer is null))
                        {
                            CancelTimer(ref _reconnectTimer);
                            _consecutiveReconnectAttempts = 0;
                            _nextReconnectIn = null;
                            shouldReconnectAfterWake = true;
                        }
                    }

                    await ReevaluateRulesLockedAsync(allowZeroDebounceRehydration: false, ct);
                }
                finally
                {
                    _coordLock.Release();
                }

                if (shouldDisconnectForStandby)
                {
                    await ExecuteStandbyDisconnectAndRecoverRaceAsync(ct);
                }
                else if (shouldReconnectAfterWake)
                {
                    _ = TryConnectSteamAsync(ct);
                }

                PublishDashboardSnapshot();
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task ExecuteStandbyDisconnectAndRecoverRaceAsync(CancellationToken ct)
    {
        using var flushCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        flushCts.CancelAfter(StandbyDisconnectFlushTimeout);
        try
        {
            await _fsm.PrepareGracefulDisconnectAsync(flushCts.Token);
        }
        catch (OperationCanceledException) { }

        await _steamPort.DisconnectAsync(ct);

        // If the port was already disconnected (emitted no Disconnected event) and a wake arrived during flush,
        // clear the awaiting flag and trigger immediate reconnect right here.
        bool reconnectNow = false;
        await _coordLock.WaitAsync(ct);
        try
        {
            if (_awaitingStandbyDisconnect && !_isSteamConnected)
            {
                _awaitingStandbyDisconnect = false;
                if (_pendingWakeReconnectAfterStandbyDisconnect
                    && !_isStandbySleeping && !_isInDoze && !_isNetworkLost && !_isAuthExpired && _credentials is not null)
                {
                    _pendingWakeReconnectAfterStandbyDisconnect = false;
                    CancelTimer(ref _reconnectTimer);
                    _consecutiveReconnectAttempts = 0;
                    _nextReconnectIn = null;
                    reconnectNow = true;
                }
                else
                {
                    _pendingWakeReconnectAfterStandbyDisconnect = false;
                }
            }
        }
        finally
        {
            _coordLock.Release();
        }

        if (reconnectNow)
            _ = TryConnectSteamAsync(ct);
    }

    private async Task RunLocalSteamLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (bool running in _localSteamDetector.WatchLocalSteamGameRunningAsync(ct))
            {
                await _fsm.OnLocalSteamGameRunningAsync(running, ct);
                PublishDashboardSnapshot();
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RunNetworkLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (NetworkEvent net in _networkMonitor.WatchAsync(ct))
            {
                bool triggerImmediateReconnect = false;
                bool triggerTransportReset = false;

                await _coordLock.WaitAsync(ct);
                try
                {
                    switch (net.Kind)
                    {
                        case NetworkEventKind.Lost:
                            _isNetworkLost = true;
                            CancelTimer(ref _reconnectTimer);
                            _nextReconnectIn = null;
                            break;

                        case NetworkEventKind.Available:
                            _isNetworkLost = false;
                            if (!_isSteamConnected && !_isStandbySleeping && !_isInDoze && _credentials is not null && !_isAuthExpired)
                                triggerImmediateReconnect = true;
                            break;

                        case NetworkEventKind.TransportChanged:
                            _isNetworkLost = false;
                            if (!_isStandbySleeping && !_isInDoze && _credentials is not null && !_isAuthExpired)
                                triggerTransportReset = true;
                            break;

                        case NetworkEventKind.DozeEntered:
                            _isInDoze = true;
                            CancelTimer(ref _reconnectTimer);
                            _nextReconnectIn = null;
                            _diagnostics.Record(DiagnosticLevel.Info, "Steam", "DOZE_ENTERED",
                                "Device entered Doze mode; suspending Steam reconnect loop.");
                            break;

                        case NetworkEventKind.DozeExited:
                            _isInDoze = false;
                            _diagnostics.Record(DiagnosticLevel.Info, "Steam", "DOZE_EXITED",
                                "Device exited Doze mode; resuming Steam connectivity.");
                            if (!_isSteamConnected && !_isStandbySleeping && !_isNetworkLost && _credentials is not null && !_isAuthExpired)
                                triggerImmediateReconnect = true;
                            break;
                    }
                }
                finally
                {
                    _coordLock.Release();
                }

                if (triggerTransportReset)
                {
                    if (_isSteamConnected)
                        await _steamPort.DisconnectAsync(ct);
                    _ = TryConnectSteamAsync(ct);
                }
                else if (triggerImmediateReconnect)
                {
                    _ = TryConnectSteamAsync(ct);
                }

                PublishDashboardSnapshot();
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task ReevaluateRulesLockedAsync(bool allowZeroDebounceRehydration, CancellationToken ct)
    {
        RuleEvaluationResult eval = _ruleEngine.Evaluate(
            _latestActivity,
            _latestMedia,
            _latestIdle,
            _privacyPause,
            _appConfig,
            _localConfig);

        _latestRuleExplanation = eval.Explanation;
        RuleCandidate? next = eval.Candidate;
        long nowTs = _time.GetTimestamp();

        if (next is null)
        {
            CancelTimer(ref _entryDebounceTimer);
            _pendingCandidate = null;
            _pendingDebounceRequired = TimeSpan.Zero;

            bool isHardClear = _privacyPause.IsActiveAt(nowTs)
                               || _latestIdle.Reason is IdleReason.SessionLocked or IdleReason.SystemSuspending or IdleReason.StandbySleeping;

            if (_committedCandidate is not null)
            {
                if (isHardClear)
                {
                    CancelTimer(ref _exitGraceTimer);
                    _committedCandidate = null;
                    await _fsm.OnCandidateClearedAsync(isEmergency: true, ct);
                }
                else if (_exitGraceTimer is null)
                {
                    TimeSpan exitGrace = TimeSpan.FromSeconds(_appConfig.ExitGraceSeconds);
                    _exitGraceTimer = _time.CreateTimer(OnExitGraceExpiredCallback, _runToken, exitGrace, Timeout.InfiniteTimeSpan);
                }
            }
            return;
        }

        // Valid candidate matched -> cancel any exit grace timer!
        CancelTimer(ref _exitGraceTimer);

        if (_committedCandidate is not null
            && _committedCandidate.Tier == next.Tier
            && string.Equals(_committedCandidate.DisplayText, next.DisplayText, StringComparison.Ordinal))
        {
            // Steady state — no new deliberate action; cancel any pending switch back to this candidate
            CancelTimer(ref _entryDebounceTimer);
            _pendingCandidate = null;
            _pendingDebounceRequired = TimeSpan.Zero;

            if (allowZeroDebounceRehydration)
            {
                await _fsm.OnCandidateChangedAsync(
                    new ActiveCandidate(next.Tier, next.DisplayText, IsDeliberateNewAction: false, _committedCandidateInstanceId),
                    ct);
            }
            return;
        }

        // Determine debounce duration (track change inside Media uses MediaTrackDebounceSeconds; otherwise EntryDebounceSeconds)
        TimeSpan requiredDebounce = next.IsMedia && _committedCandidate is { IsMedia: true }
            ? TimeSpan.FromSeconds(_appConfig.MediaTrackDebounceSeconds)
            : TimeSpan.FromSeconds(_appConfig.EntryDebounceSeconds);

        bool samePending = _pendingCandidate is not null
                           && _pendingCandidate.Tier == next.Tier
                           && string.Equals(_pendingCandidate.DisplayText, next.DisplayText, StringComparison.Ordinal);

        if (!samePending)
        {
            _pendingCandidate = next;
            _pendingCandidateSinceTs = nowTs;
            _pendingDebounceRequired = requiredDebounce;
            CancelTimer(ref _entryDebounceTimer);
            _entryDebounceTimer = _time.CreateTimer(OnEntryDebounceExpiredCallback, _runToken, requiredDebounce, Timeout.InfiniteTimeSpan);
        }
        else if (allowZeroDebounceRehydration && _time.GetElapsedTime(_pendingCandidateSinceTs) >= requiredDebounce)
        {
            await CommitPendingCandidateLockedAsync(ct);
        }
    }

    private async Task CommitPendingCandidateLockedAsync(CancellationToken ct)
    {
        if (_pendingCandidate is not { } ready)
            return;

        CancelTimer(ref _entryDebounceTimer);
        bool isDeliberateNewAction = !ready.IsMedia
                                     && ready.Tier >= PriorityTier.WhitelistedApp
                                     && !ready.IsHeldByTransientGrace
                                     && (_committedCandidate is null
                                         || !string.Equals(_committedCandidate.PlatformId, ready.PlatformId, StringComparison.Ordinal)
                                         || _committedCandidate.ProcessKey != ready.ProcessKey);

        _committedCandidate = ready;
        _committedCandidateInstanceId = _nextCandidateInstanceId++;
        _pendingCandidate = null;
        _pendingDebounceRequired = TimeSpan.Zero;

        _diagnostics.Record(
            DiagnosticLevel.Info,
            "Rules",
            "CANDIDATE_COMMITTED",
            $"Committed tier={(int)ready.Tier} rule={ready.RuleOrSourceId} deliberate={isDeliberateNewAction}",
            LogSanitizer.SummarizePrivateText(ready.Tier, ready.DisplayText));

        await _fsm.OnCandidateChangedAsync(
            new ActiveCandidate(ready.Tier, ready.DisplayText, isDeliberateNewAction, _committedCandidateInstanceId),
            ct);
    }

    private void OnEntryDebounceExpiredCallback(object? state) => _ = HandleEntryDebounceExpiredAsync(UnwrapToken(state));
    private void OnExitGraceExpiredCallback(object? state) => _ = HandleExitGraceExpiredAsync(UnwrapToken(state));
    private void OnPrivacyPauseExpiredCallback(object? state) => _ = HandlePrivacyPauseExpiredAsync(UnwrapToken(state));
    private void OnReconnectTimerCallback(object? state) => _ = TryConnectSteamAsync(UnwrapToken(state));
    private void OnJwtRotationTimerCallback(object? state) => _ = CheckJwtRotationAsync(UnwrapToken(state));

    private CancellationToken UnwrapToken(object? state)
        => state is CancellationToken token ? token : _runToken;

    private async Task HandleEntryDebounceExpiredAsync(CancellationToken runToken)
    {
        try
        {
            await _coordLock.WaitAsync(runToken);
            try
            {
                if (!_isRunning || runToken.IsCancellationRequested)
                    return;
                await CommitPendingCandidateLockedAsync(runToken);
            }
            finally
            {
                _coordLock.Release();
            }
            PublishDashboardSnapshot();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task HandleExitGraceExpiredAsync(CancellationToken runToken)
    {
        try
        {
            await _coordLock.WaitAsync(runToken);
            try
            {
                if (!_isRunning || runToken.IsCancellationRequested)
                    return;
                CancelTimer(ref _exitGraceTimer);
                if (_committedCandidate is not null && _pendingCandidate is null)
                {
                    _committedCandidate = null;
                    await _fsm.OnCandidateClearedAsync(isEmergency: false, runToken);
                }
            }
            finally
            {
                _coordLock.Release();
            }
            PublishDashboardSnapshot();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task HandlePrivacyPauseExpiredAsync(CancellationToken runToken)
    {
        LocalDeviceConfig? toPersist = null;
        try
        {
            await _coordLock.WaitAsync(runToken);
            try
            {
                if (!_isRunning || runToken.IsCancellationRequested)
                    return;
                if (!_privacyPause.IsActiveAt(_time.GetTimestamp()))
                {
                    _privacyPause = PrivacyPauseState.Inactive;
                    toPersist = _localConfig with { PrivacyPauseUntilUtc = null };
                    _localConfig = toPersist;
                    await ReevaluateRulesLockedAsync(allowZeroDebounceRehydration: false, runToken);
                }
            }
            finally
            {
                _coordLock.Release();
            }

            if (toPersist is not null)
                await _configStore.SaveLocalDeviceConfigAsync(toPersist, runToken);

            PublishDashboardSnapshot();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task TryConnectSteamAsync(CancellationToken ct)
    {
        SteamConnectOptions? options = null;
        try
        {
            await _coordLock.WaitAsync(ct);
            try
            {
                if (_disposed || !_isRunning || ct.IsCancellationRequested || _isSteamConnected || _isStandbySleeping || _isInDoze || _isNetworkLost || _isAuthExpired)
                    return;

                if (_credentials is not { } creds)
                    return;

                _nextReconnectIn = null;
                options = new SteamConnectOptions(creds, _localConfig.Identity, _platform);
            }
            finally
            {
                _coordLock.Release();
            }

            if (options is not null)
                await _steamPort.ConnectAsync(options, ct);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _diagnostics.Record(DiagnosticLevel.Warning, "Steam", "CONNECT_EXCEPTION",
                $"Steam connect attempt failed: {ex.GetType().Name}.");

            try
            {
                await _coordLock.WaitAsync(CancellationToken.None);
                try
                {
                    if (!_disposed && _isRunning && !ct.IsCancellationRequested && !_isSteamConnected && !_isStandbySleeping && !_isInDoze && !_isNetworkLost && !_isAuthExpired)
                        ScheduleReconnectLocked(minDelay: null);
                }
                finally
                {
                    _coordLock.Release();
                }
                PublishDashboardSnapshot();
            }
            catch (ObjectDisposedException) { }
        }
    }

    private void ScheduleReconnectLocked(TimeSpan? minDelay)
    {
        int idx = Math.Min(_consecutiveReconnectAttempts, ReconnectBackoffSchedule.Length - 1);
        _consecutiveReconnectAttempts++;

        TimeSpan baseDelay = ReconnectBackoffSchedule[idx];
        if (minDelay is { } floor && baseDelay < floor)
            baseDelay = floor;

        double jitterFactor = Math.Clamp(_jitterFactorProvider(), -0.2, 0.2);
        TimeSpan delay = TimeSpan.FromMilliseconds(Math.Max(500, baseDelay.TotalMilliseconds * (1.0 + jitterFactor)));
        _nextReconnectIn = delay;

        CancelTimer(ref _reconnectTimer);
        if (!_disposed && _isRunning)
            _reconnectTimer = _time.CreateTimer(OnReconnectTimerCallback, _runToken, delay, Timeout.InfiniteTimeSpan);
    }

    private void ScheduleJwtRotationCheckLocked()
    {
        CancelTimer(ref _jwtRotationTimer);
        if (_disposed || !_isRunning)
            return;

        TimeSpan delay = _lastJwtRotationCheckTs is { } lastTs
            ? JwtRotationCheckInterval - _time.GetElapsedTime(lastTs)
            : TimeSpan.FromMinutes(1);
        if (delay < TimeSpan.FromSeconds(5))
            delay = TimeSpan.FromSeconds(5);

        _jwtRotationTimer = _time.CreateTimer(OnJwtRotationTimerCallback, _runToken, delay, Timeout.InfiniteTimeSpan);
    }

    private async Task CheckJwtRotationAsync(CancellationToken runToken)
    {
        SteamCredentials? creds = null;
        try
        {
            await _coordLock.WaitAsync(runToken);
            try
            {
                if (!_isRunning || !_isSteamConnected || _credentials is null)
                    return;

                _lastJwtRotationCheckTs = _time.GetTimestamp();
                DateTimeOffset expiresAt = DateTimeOffset.FromUnixTimeSeconds(_credentials.ExpiresAtUnixSec);
                if (expiresAt - _time.GetUtcNow() < JwtRotationLeadTime)
                    creds = _credentials;

                ScheduleJwtRotationCheckLocked();
            }
            finally
            {
                _coordLock.Release();
            }

            if (creds is not null)
                await _steamPort.TryRotateRefreshTokenAsync(creds, runToken);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _diagnostics.Record(DiagnosticLevel.Warning, "Auth", "JWT_ROTATION_CHECK_FAILED",
                $"Proactive token rotation check failed: {ex.GetType().Name}.");
        }
    }

    private void OnFsmDeviceTagCollision()
    {
        _ = HandleDeviceTagCollisionAsync(_runToken);
    }

    private async Task HandleDeviceTagCollisionAsync(CancellationToken runToken)
    {
        try
        {
            await _coordLock.WaitAsync(runToken);
            try
            {
                if (!_isRunning || runToken.IsCancellationRequested)
                    return;
                await RotateCoupledDeviceIdentityLockedAsync("COLD_START_TAG_COLLISION", runToken);
            }
            finally
            {
                _coordLock.Release();
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task RotateCoupledDeviceIdentityLockedAsync(string reason, CancellationToken ct)
    {
        DeviceIdentity rotated = DeviceIdentityFactory.RotateSessionIdentity(_localConfig.Identity);
        _localConfig = _localConfig with { Identity = rotated };
        await _configStore.SaveLocalDeviceConfigAsync(_localConfig, ct);
        await _fsm.UpdateDeviceTagAsync(rotated.DeviceTag, ct);
        _diagnostics.Record(DiagnosticLevel.Warning, "Steam", "IDENTITY_COUPLED_ROTATION",
            $"Rotated (LoginId, MachineId, DeviceTag=0x{rotated.DeviceTag:X3}) due to {reason}.");
    }

    private void RestorePersistedPrivacyPauseLocked()
    {
        if (_localConfig.PrivacyPauseUntilUtc is not { } untilUtc)
            return;

        TimeSpan remaining = untilUtc - _time.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            _privacyPause = PrivacyPauseState.Inactive;
            return;
        }

        if (remaining > MaxPersistedPrivacyPause)
            remaining = MaxPersistedPrivacyPause;

        long deadlineTs = _time.GetTimestamp() + ToTimestampTicks(remaining);
        _privacyPause = new PrivacyPauseState(true, false, deadlineTs, untilUtc);
        _privacyPauseExpiryTimer = _time.CreateTimer(
            OnPrivacyPauseExpiredCallback, _runToken, remaining, Timeout.InfiniteTimeSpan);
    }

    private MatchExplanation BuildFullMatchExplanation()
    {
        bool isDebouncing = _pendingCandidate is not null && _pendingDebounceRequired > TimeSpan.Zero;
        TimeSpan elapsed = isDebouncing ? _time.GetElapsedTime(_pendingCandidateSinceTs) : TimeSpan.Zero;
        if (elapsed > _pendingDebounceRequired)
            elapsed = _pendingDebounceRequired;

        return _latestRuleExplanation with
        {
            IsDebouncing = isDebouncing,
            DebounceElapsed = elapsed,
            DebounceRequired = isDebouncing ? _pendingDebounceRequired : TimeSpan.Zero,
            ArbitrationState = _fsm.State,
            YieldedPeerPlatform = _fsm.YieldedPeerPlatform,
            YieldedToExternalShortcut = _fsm.YieldedPeerKind == PeerGameIdClassification.ExternalShortcut,
            BlockingRealSteamAppId = _fsm.BlockingRealSteamAppId,
            ObservedPersona = _fsm.ObservedPersona,
            ConfiguredPersonaMode = _appConfig.PersonaOnlineMode,
            IsSteamConnected = _isSteamConnected,
            ModIdEchoVerified = _fsm.ModIdEchoVerified,
            IsFallbackMode = _fsm.IsFallbackMode,
            IsStandbySleeping = _isStandbySleeping,
            ConsecutiveReconnectAttempts = _consecutiveReconnectAttempts,
            NextReconnectIn = _nextReconnectIn
        };
    }

    private PresenceVisualState ComputeVisualState(MatchExplanation match)
    {
        if (_isAuthExpired)
            return PresenceVisualState.AuthExpired;

        if (!_isRunning)
            return PresenceVisualState.Disconnected;

        if (_privacyPause.IsActiveAt(_time.GetTimestamp()))
            return PresenceVisualState.PrivacyPaused;

        if (_signedInAccount is null)
            return PresenceVisualState.Disconnected;

        if (match.ArbitrationState == ArbitrationStateKind.YieldedRealGame)
            return PresenceVisualState.YieldedRealGame;

        if (match.ArbitrationState == ArbitrationStateKind.YieldedToPeer)
            return PresenceVisualState.YieldedToPeer;

        if (match.ArbitrationState == ArbitrationStateKind.ActiveOwner)
        {
            return _committedCandidate?.Tier == PriorityTier.Media
                ? PresenceVisualState.Listening
                : PresenceVisualState.Playing;
        }

        if (!_isSteamConnected)
        {
            if (_isStandbySleeping)
                return PresenceVisualState.Disconnected;

            // Calm Tuesday maintenance UX: suppress warning/reconnecting badge for first 3 failed attempts,
            // while never misreporting ConnectedIdle when Steam CM is disconnected ([P0-8]).
            return _consecutiveReconnectAttempts > CalmReconnectAttemptThreshold
                ? PresenceVisualState.Reconnecting
                : PresenceVisualState.Disconnected;
        }

        return PresenceVisualState.ConnectedIdle;
    }

    private static bool SequenceEqualsOrdinalIgnoreCase(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a.Count != b.Count)
            return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private void OnFsmStateChanged() => PublishDashboardSnapshot();

    private void PublishDashboardSnapshot()
    {
        DashboardSnapshot snapshot = GetDashboardSnapshot();
        lock (_subscribersLock)
        {
            for (int i = 0; i < _dashboardSubscribers.Count; i++)
                _dashboardSubscribers[i].Writer.TryWrite(snapshot);
        }
    }

    private static AccountProfile BuildAccountProfile(SteamCredentials creds) =>
        new(
            AccountId: creds.AccountId,
            AccountName: creds.AccountName,
            SteamId64: creds.SteamId64,
            DisplayPersonaName: creds.AccountName,
            RefreshTokenExpiresAtUtc: DateTimeOffset.FromUnixTimeSeconds(creds.ExpiresAtUnixSec));

    private static double DefaultJitterFactor() => (Random.Shared.NextDouble() * 0.4) - 0.2;

    private long ToTimestampTicks(TimeSpan duration)
        => (long)Math.Round(duration.TotalSeconds * _time.TimestampFrequency);

    private static void CancelTimer(ref ITimer? timer)
    {
        if (timer is not null)
        {
            timer.Dispose();
            timer = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        await _lifecycleLock.WaitAsync(CancellationToken.None);
        try
        {
            if (_disposed)
                return;

            _fsm.StateChanged -= OnFsmStateChanged;
            _fsm.DeviceTagCollisionDetected -= OnFsmDeviceTagCollision;

            await StopCoreLockedAsync(CancellationToken.None);
            _disposed = true;
        }
        finally
        {
            _lifecycleLock.Release();
        }

        lock (_subscribersLock)
        {
            foreach (var ch in _dashboardSubscribers)
                ch.Writer.TryComplete();
            _dashboardSubscribers.Clear();
        }

        await _fsm.DisposeAsync();
        await _rateLimiter.DisposeAsync();
        _coordLock.Dispose();
        _lifecycleLock.Dispose();
    }
}
