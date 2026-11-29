using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Android.App;
using Android.Content;
using Android.OS;
using AndroidX.Core.Content;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;

namespace WhatAmIPlaying.Android.Monitors;

/// <summary>
/// Android screen-off &amp; standby idle state monitor implementing unified [P1-4], [P0-7], and [P1-9] semantics:
/// - ACTION_SCREEN_OFF -> emits IdleReason.ScreenOff (NEVER SessionLocked!) for 0..60s grace &amp; pauses UsageStats at 0 Hz.
/// - Tracks screen-off elapsed duration via SystemClock.ElapsedRealtime() + AlarmManager ElapsedRealtimeWakeup
///   so CPU deep sleep never freezes the 60s grace window or 28s opt-in screen-off music heartbeats.
/// - At 60s -> emits IdleReason.ScreenOffMediaOnly ONLY if ScreenOffMusicContinuity &amp;&amp; IsIgnoringBatteryOptimizations &amp;&amp; mediaPlaying;
///   otherwise emits IdleReason.StandbySleeping (~0% overnight battery drain).
/// - ACTION_USER_PRESENT -> immediately emits IdleReason.Active, cancels alarms, releases pulse wake lock, and wakes UsageStats &amp; Steam CM reconnect.
/// - Provides <see cref="PulseTimedWakeLock"/> (hardware-timed non-refcounted PARTIAL_WAKE_LOCK &lt;= 3000ms) invoked strictly outside _stateLock
///   for opt-in screen-off music heartbeats and continuous track changes.
/// </summary>
public sealed class AndroidIdleStateMonitor : IIdleStateMonitor, IDisposable
{
    public static readonly TimeSpan ScreenOffGraceDuration = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan OptInMusicHeartbeatInterval = TimeSpan.FromSeconds(28);
    public static readonly TimeSpan UnlockWatchPollInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan UnlockWatchMaxDuration = TimeSpan.FromSeconds(60);
    public const int MaxTimedWakeLockMs = 3_000;

    private const string ActionScreenOffGraceAlarm = "io.github.wenhe233.whatamiplaying.internal.SCREEN_OFF_GRACE_ALARM";
    private const string ActionMusicHeartbeatAlarm = "io.github.wenhe233.whatamiplaying.internal.MUSIC_HEARTBEAT_ALARM";
    private const int RequestCodeGraceAlarm = 4101;
    private const int RequestCodeHeartbeatAlarm = 4102;
    private const long HeartbeatDedupMinGapMs = 10_000L;

    private readonly Context _context;
    private readonly TimeProvider _time;
    private readonly AndroidActivityMonitor _activityMonitor;
    private readonly AndroidMediaSessionMonitor _mediaMonitor;
    private readonly Func<LocalDeviceConfig> _getLocalConfig;
    private readonly DiagnosticRingBuffer? _diagnostics;
    private readonly PowerManager? _powerManager;
    private readonly KeyguardManager? _keyguardManager;
    private readonly AlarmManager? _alarmManager;
    private readonly string _packageName;

    private readonly Lock _stateLock = new();
    private readonly Lock _wakeLockSync = new();
    private readonly Channel<IdleState> _channel = Channel.CreateBounded<IdleState>(new BoundedChannelOptions(16)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = false,
        SingleWriter = false
    });

    private ScreenStateBroadcastReceiver? _receiver;
    private IdleAlarmBroadcastReceiver? _alarmReceiver;
    private PowerManager.WakeLock? _pulseWakeLock;
    private ITimer? _screenOffGraceTimer;
    private ITimer? _mediaPauseGraceTimer;
    private ITimer? _optInHeartbeatTimer;
    private ITimer? _unlockWatchTimer;
    private bool _isScreenOff;
    private bool _screenOffGracePending;
    private bool _isInScreenOffMediaOnly;
    private IdleReason _lastEmittedReason = IdleReason.Active;
    private long _screenOffSinceElapsedMs;
    private long _lastHeartbeatElapsedMs;
    private long _unlockWatchStartedElapsedMs;
    private bool _receiverRegistered;
    private bool _disposed;

    public AndroidIdleStateMonitor(
        Context context,
        TimeProvider timeProvider,
        AndroidActivityMonitor activityMonitor,
        AndroidMediaSessionMonitor mediaMonitor,
        Func<LocalDeviceConfig> getLocalConfig,
        DiagnosticRingBuffer? diagnostics = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _time = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _activityMonitor = activityMonitor ?? throw new ArgumentNullException(nameof(activityMonitor));
        _mediaMonitor = mediaMonitor ?? throw new ArgumentNullException(nameof(mediaMonitor));
        _getLocalConfig = getLocalConfig ?? throw new ArgumentNullException(nameof(getLocalConfig));
        _diagnostics = diagnostics;

        _powerManager = context.GetSystemService(Context.PowerService) as PowerManager;
        _keyguardManager = context.GetSystemService(Context.KeyguardService) as KeyguardManager;
        _alarmManager = context.GetSystemService(Context.AlarmService) as AlarmManager;
        _packageName = context.PackageName ?? string.Empty;

        _mediaMonitor.PlaybackActiveChanged += OnMediaPlaybackActiveChanged;
        _mediaMonitor.MediaTrackOrPlaybackChanged += OnMediaTrackOrPlaybackChanged;
    }

    public async IAsyncEnumerable<IdleState> WatchAsync([EnumeratorCancellation] CancellationToken ct)
    {
        EnsureReceiverRegistered();

        // Synchronize initial state with live hardware interactive/keyguard status so StopAsync -> StartAsync
        // restarts never retain stale screen-off flags or dangling alarms from an earlier session.
        bool interactiveUnlocked = IsScreenInteractiveUnlocked();
        if (interactiveUnlocked)
        {
            lock (_stateLock)
            {
                _isScreenOff = false;
                _screenOffGracePending = false;
                _isInScreenOffMediaOnly = false;
                _lastEmittedReason = IdleReason.Active;
                _lastHeartbeatElapsedMs = 0;

                CancelTimerLocked(ref _screenOffGraceTimer);
                CancelTimerLocked(ref _mediaPauseGraceTimer);
                CancelTimerLocked(ref _optInHeartbeatTimer);
                CancelTimerLocked(ref _unlockWatchTimer);
            }

            CancelWakeupAlarm(ActionScreenOffGraceAlarm, RequestCodeGraceAlarm);
            CancelWakeupAlarm(ActionMusicHeartbeatAlarm, RequestCodeHeartbeatAlarm);
            ReleasePulseWakeLock();
            _activityMonitor.SignalScreenStateChanged(true);

            yield return IdleState.CreateActive(_time.GetTimestamp());
        }
        else
        {
            IdleState? initialSnapshot = null;
            bool alreadyOff;
            lock (_stateLock)
            {
                alreadyOff = _isScreenOff;
                if (alreadyOff)
                {
                    IdleReason currentReason = _lastEmittedReason == IdleReason.Active
                        ? IdleReason.ScreenOff
                        : _lastEmittedReason;
                    initialSnapshot = new IdleState(
                        IsIdle: true,
                        Reason: currentReason,
                        IdleDuration: GetCurrentScreenOffElapsedLocked(),
                        MonotonicTimestamp: _time.GetTimestamp());
                }
            }

            if (!alreadyOff)
            {
                OnScreenOffOrLocked("WATCH_START_LOCKED");
            }
            else if (initialSnapshot is not null)
            {
                yield return initialSnapshot;
            }

            if (_powerManager?.IsInteractive ?? false)
                StartUnlockWatchIfNeeded();
        }

        await foreach (IdleState state in _channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            yield return state;
        }
    }

    /// <summary>
    /// Reconciles cached screen-off/standby state against live <see cref="PowerManager.IsInteractive"/>
    /// and <see cref="KeyguardManager.IsKeyguardLocked"/> flags. Invoked from Activity resume, window focus,
    /// Foreground Service commands, and Quick Settings Tile events so missed OEM unlock broadcasts can never
    /// trap the app in StandbySleeping.
    /// </summary>
    public void ReconcileScreenState(string source = "RECONCILE")
    {
        if (_disposed)
            return;

        bool interactive = _powerManager?.IsInteractive ?? true;
        bool keyguardLocked = _keyguardManager?.IsKeyguardLocked ?? false;

        if (interactive && !keyguardLocked)
        {
            OnUserPresentUnlocked(source, forceEmitIfNotActive: true);
        }
        else if (!interactive)
        {
            OnScreenOffOrLocked(source);
        }
        else
        {
            bool shouldWatch;
            lock (_stateLock)
            {
                shouldWatch = !_disposed && _isScreenOff;
            }

            if (shouldWatch)
                StartUnlockWatchIfNeeded();
        }
    }

    private bool IsScreenInteractiveUnlocked()
        => (_powerManager?.IsInteractive ?? true) && !(_keyguardManager?.IsKeyguardLocked ?? false);

    /// <summary>
    /// Acquires a hardware-timed non-reference-counted PARTIAL_WAKE_LOCK (strictly &lt;= 3_000ms)
    /// that stays held across async SteamKit2 socket flushes until Android's hardware timeout expires
    /// (or explicit release on screen unlock / Dispose). Always invoked OUTSIDE _stateLock ([P0-7]).
    /// </summary>
    public void PulseTimedWakeLock(string tag, int timeoutMs = MaxTimedWakeLockMs)
    {
        if (_disposed || _powerManager is null)
            return;

        int boundedTimeoutMs = Math.Clamp(timeoutMs, 500, MaxTimedWakeLockMs);
        lock (_wakeLockSync)
        {
            if (_disposed)
                return;

            try
            {
                if (_pulseWakeLock is null)
                {
                    _pulseWakeLock = _powerManager.NewWakeLock(
                        WakeLockFlags.Partial,
                        $"WhatAmIPlaying:{(string.IsNullOrWhiteSpace(tag) ? "TimedPulse" : tag)}");
                    _pulseWakeLock?.SetReferenceCounted(false);
                }

                _pulseWakeLock?.Acquire(boundedTimeoutMs);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Acquires a short timed PARTIAL_WAKE_LOCK (capped strictly at 3_000ms) around bounded async work,
    /// always releasing in finally.
    /// </summary>
    public async Task RunWithTimedWakeLockAsync(string tag, Func<Task> work, int timeoutMs = MaxTimedWakeLockMs)
    {
        ArgumentNullException.ThrowIfNull(work);
        int boundedTimeoutMs = Math.Clamp(timeoutMs, 500, MaxTimedWakeLockMs);
        PowerManager.WakeLock? wakeLock = null;

        try
        {
            wakeLock = _powerManager?.NewWakeLock(WakeLockFlags.Partial, $"WhatAmIPlaying:{tag}");
            if (wakeLock is not null)
            {
                wakeLock.SetReferenceCounted(false);
                wakeLock.Acquire(boundedTimeoutMs);
            }

            await work().ConfigureAwait(false);
        }
        finally
        {
            ReleaseAndDisposeWakeLock(wakeLock);
        }
    }

    /// <summary>
    /// Synchronous short timed PARTIAL_WAKE_LOCK helper (capped at 3_000ms) for bounded synchronous operations.
    /// </summary>
    public void RunWithTimedWakeLock(string tag, Action work, int timeoutMs = MaxTimedWakeLockMs)
    {
        ArgumentNullException.ThrowIfNull(work);
        int boundedTimeoutMs = Math.Clamp(timeoutMs, 500, MaxTimedWakeLockMs);
        PowerManager.WakeLock? wakeLock = null;

        try
        {
            wakeLock = _powerManager?.NewWakeLock(WakeLockFlags.Partial, $"WhatAmIPlaying:{tag}");
            if (wakeLock is not null)
            {
                wakeLock.SetReferenceCounted(false);
                wakeLock.Acquire(boundedTimeoutMs);
            }

            work();
        }
        finally
        {
            ReleaseAndDisposeWakeLock(wakeLock);
        }
    }

    private void ReleasePulseWakeLock(bool dispose = false)
    {
        lock (_wakeLockSync)
        {
            if (_pulseWakeLock is null)
                return;

            try
            {
                if (_pulseWakeLock.IsHeld)
                    _pulseWakeLock.Release();
            }
            catch
            {
            }

            if (dispose)
            {
                try
                {
                    _pulseWakeLock.Dispose();
                }
                catch
                {
                }
                _pulseWakeLock = null;
            }
        }
    }

    private static void ReleaseAndDisposeWakeLock(PowerManager.WakeLock? wakeLock)
    {
        if (wakeLock is null)
            return;

        try
        {
            if (wakeLock.IsHeld)
                wakeLock.Release();
        }
        catch
        {
        }
        finally
        {
            try
            {
                wakeLock.Dispose();
            }
            catch
            {
            }
        }
    }

    private void EnsureReceiverRegistered()
    {
        lock (_stateLock)
        {
            if (_receiverRegistered || _disposed)
                return;

            _receiver = new ScreenStateBroadcastReceiver(this);
            using var filter = new IntentFilter();
            filter.AddAction(Intent.ActionScreenOff);
            filter.AddAction(Intent.ActionScreenOn);
            filter.AddAction(Intent.ActionUserPresent);
            // Android 14+ (API 34-36): ACTION_USER_PRESENT is broadcast by com.android.systemui (KeyguardViewMediator),
            // NOT system_server (UID 1000). Registering with RECEIVER_NOT_EXPORTED causes BroadcastQueue to drop
            // ACTION_USER_PRESENT silently (Google Issue #322401235). All three actions are OS protected-broadcasts,
            // so ContextCompat.ReceiverExported is required and cannot be spoofed by third-party apps.
            ContextCompat.RegisterReceiver(_context, _receiver, filter, ContextCompat.ReceiverExported);

            _alarmReceiver = new IdleAlarmBroadcastReceiver(this);
            using var alarmFilter = new IntentFilter();
            alarmFilter.AddAction(ActionScreenOffGraceAlarm);
            alarmFilter.AddAction(ActionMusicHeartbeatAlarm);
            ContextCompat.RegisterReceiver(_context, _alarmReceiver, alarmFilter, ContextCompat.ReceiverNotExported);

            _receiverRegistered = true;
        }
    }

    internal void OnScreenOffOrLocked(string source = "SCREEN_OFF_BROADCAST")
    {
        IdleState? toEmit = null;
        long graceTriggerAtElapsedMs = 0;

        lock (_stateLock)
        {
            if (_disposed || _isScreenOff)
                return;

            _isScreenOff = true;
            _screenOffGracePending = true;
            _isInScreenOffMediaOnly = false;
            _lastEmittedReason = IdleReason.ScreenOff;
            _screenOffSinceElapsedMs = SystemClock.ElapsedRealtime();
            _lastHeartbeatElapsedMs = 0;

            CancelTimerLocked(ref _screenOffGraceTimer);
            CancelTimerLocked(ref _mediaPauseGraceTimer);
            CancelTimerLocked(ref _optInHeartbeatTimer);
            CancelTimerLocked(ref _unlockWatchTimer);

            // [P1-4] Emit IdleReason.ScreenOff (NEVER SessionLocked!) for 0..60s grace window
            toEmit = new IdleState(
                IsIdle: true,
                Reason: IdleReason.ScreenOff,
                IdleDuration: TimeSpan.Zero,
                MonotonicTimestamp: _time.GetTimestamp());

            _screenOffGraceTimer = _time.CreateTimer(
                OnScreenOffGraceExpired, null, ScreenOffGraceDuration, Timeout.InfiniteTimeSpan);
            graceTriggerAtElapsedMs = _screenOffSinceElapsedMs + (long)ScreenOffGraceDuration.TotalMilliseconds;
        }

        _diagnostics?.Record(DiagnosticLevel.Info, "Monitor", "SCREEN_OFF_ENTER",
            $"Entered ScreenOff 60s grace window (source={source}).");
        ScheduleWakeupAlarm(ActionScreenOffGraceAlarm, RequestCodeGraceAlarm, graceTriggerAtElapsedMs);
        CancelWakeupAlarm(ActionMusicHeartbeatAlarm, RequestCodeHeartbeatAlarm);
        _activityMonitor.SignalScreenStateChanged(false);

        if (toEmit is not null)
            _channel.Writer.TryWrite(toEmit);
    }

    internal void OnScreenOnCheckUnlocked()
    {
        if (IsScreenInteractiveUnlocked())
        {
            OnUserPresentUnlocked("SCREEN_ON_UNLOCKED", forceEmitIfNotActive: true);
            return;
        }

        // Screen turned on at lockscreen (keyguard still showing): start bounded 1 Hz unlock watcher
        // strictly while screen remains interactive so OEMs/HyperOS/biometric flows that omit or delay
        // ACTION_USER_PRESENT still wake immediately upon unlock, while preserving 0 Hz when screen is off.
        if (_powerManager?.IsInteractive ?? false)
        {
            StartUnlockWatchIfNeeded();
            _activityMonitor.SignalScreenStateChanged(true);
        }
    }

    internal void OnUserPresentUnlocked(string source = "USER_PRESENT_BROADCAST", bool forceEmitIfNotActive = false)
    {
        IdleState? toEmit = null;

        lock (_stateLock)
        {
            if (_disposed)
                return;

            bool wasOff = _isScreenOff;
            bool wasNotActive = _lastEmittedReason != IdleReason.Active;
            _isScreenOff = false;
            _screenOffGracePending = false;
            _isInScreenOffMediaOnly = false;
            _lastHeartbeatElapsedMs = 0;

            CancelTimerLocked(ref _screenOffGraceTimer);
            CancelTimerLocked(ref _mediaPauseGraceTimer);
            CancelTimerLocked(ref _optInHeartbeatTimer);
            CancelTimerLocked(ref _unlockWatchTimer);

            if (wasOff || (forceEmitIfNotActive && wasNotActive))
            {
                _lastEmittedReason = IdleReason.Active;
                toEmit = IdleState.CreateActive(_time.GetTimestamp());
            }
        }

        CancelWakeupAlarm(ActionScreenOffGraceAlarm, RequestCodeGraceAlarm);
        CancelWakeupAlarm(ActionMusicHeartbeatAlarm, RequestCodeHeartbeatAlarm);
        ReleasePulseWakeLock();
        _activityMonitor.SignalScreenStateChanged(true);

        if (toEmit is not null)
        {
            _diagnostics?.Record(DiagnosticLevel.Info, "Monitor", "SCREEN_WAKE_ACTIVE",
                $"Exited screen-off/standby to Active (source={source}).");
            _channel.Writer.TryWrite(toEmit);
        }
    }

    private void StartUnlockWatchIfNeeded()
    {
        lock (_stateLock)
        {
            if (_disposed || !_isScreenOff)
                return;

            _unlockWatchStartedElapsedMs = SystemClock.ElapsedRealtime();
            if (_unlockWatchTimer is not null)
                return;

            _unlockWatchTimer = _time.CreateTimer(
                OnUnlockWatchTick,
                null,
                UnlockWatchPollInterval,
                UnlockWatchPollInterval);
        }
    }

    private void OnUnlockWatchTick(object? _)
    {
        bool interactive = _powerManager?.IsInteractive ?? true;
        bool keyguardLocked = _keyguardManager?.IsKeyguardLocked ?? false;

        if (interactive && !keyguardLocked)
        {
            OnUserPresentUnlocked("UNLOCK_WATCHER", forceEmitIfNotActive: true);
            return;
        }

        long nowElapsedMs = SystemClock.ElapsedRealtime();
        lock (_stateLock)
        {
            if (_disposed
                || !_isScreenOff
                || !interactive
                || nowElapsedMs - _unlockWatchStartedElapsedMs >= (long)UnlockWatchMaxDuration.TotalMilliseconds)
            {
                CancelTimerLocked(ref _unlockWatchTimer);
            }
        }
    }

    internal void HandleAlarmTriggered(string action)
    {
        if (action == ActionScreenOffGraceAlarm)
        {
            OnScreenOffGraceExpired(null);
        }
        else if (action == ActionMusicHeartbeatAlarm)
        {
            OnOptInMusicHeartbeatTick(null);
        }
    }

    private void OnScreenOffGraceExpired(object? _)
    {
        // Live hardware reconciliation guard: if the device is already interactive & unlocked when the 60s
        // grace expires (e.g., unlock broadcast was delayed), recover immediately instead of entering standby.
        if (IsScreenInteractiveUnlocked())
        {
            OnUserPresentUnlocked("GRACE_EXPIRED_ALREADY_UNLOCKED", forceEmitIfNotActive: true);
            return;
        }

        IdleState? toEmit = null;
        long rescheduleGraceAtElapsedMs = 0;
        long nextHeartbeatAtElapsedMs = 0;
        bool cancelGraceAlarm = false;

        lock (_stateLock)
        {
            if (_disposed || !_isScreenOff || !_screenOffGracePending)
                return;

            long nowElapsedMs = SystemClock.ElapsedRealtime();
            long elapsedMs = Math.Max(0, nowElapsedMs - _screenOffSinceElapsedMs);
            long graceRequiredMs = (long)ScreenOffGraceDuration.TotalMilliseconds;

            if (elapsedMs + 1_000L < graceRequiredMs)
            {
                long remainingMs = graceRequiredMs - elapsedMs;
                CancelTimerLocked(ref _screenOffGraceTimer);
                _screenOffGraceTimer = _time.CreateTimer(
                    OnScreenOffGraceExpired,
                    null,
                    TimeSpan.FromMilliseconds(remainingMs),
                    Timeout.InfiniteTimeSpan);
                rescheduleGraceAtElapsedMs = nowElapsedMs + remainingMs;
            }
            else
            {
                _screenOffGracePending = false;
                cancelGraceAlarm = true;
                CancelTimerLocked(ref _screenOffGraceTimer);

                long nowTs = _time.GetTimestamp();
                TimeSpan elapsed = TimeSpan.FromMilliseconds(Math.Max(elapsedMs, graceRequiredMs));

                LocalDeviceConfig local = _getLocalConfig();
                bool batteryExempt = _powerManager?.IsIgnoringBatteryOptimizations(_packageName) ?? false;
                bool mediaPlaying = _mediaMonitor.IsCurrentlyPlaying;
                bool inDoze = _powerManager?.IsDeviceIdleMode ?? false;

                if (local.ScreenOffMusicContinuity && local.MediaSyncEnabled && batteryExempt && mediaPlaying && !inDoze)
                {
                    _isInScreenOffMediaOnly = true;
                    _lastEmittedReason = IdleReason.ScreenOffMediaOnly;
                    _lastHeartbeatElapsedMs = nowElapsedMs;
                    toEmit = new IdleState(
                        IsIdle: true,
                        Reason: IdleReason.ScreenOffMediaOnly,
                        IdleDuration: elapsed,
                        MonotonicTimestamp: nowTs);

                    _optInHeartbeatTimer = _time.CreateTimer(
                        OnOptInMusicHeartbeatTick,
                        null,
                        OptInMusicHeartbeatInterval,
                        Timeout.InfiniteTimeSpan);
                    nextHeartbeatAtElapsedMs = nowElapsedMs + (long)OptInMusicHeartbeatInterval.TotalMilliseconds;

                    _diagnostics?.Record(DiagnosticLevel.Info, "Monitor", "SCREEN_OFF_MEDIA_ONLY",
                        "60s screen-off grace elapsed with opt-in music continuity active; keeping Tier 1 Media only.");
                }
                else
                {
                    _isInScreenOffMediaOnly = false;
                    _lastEmittedReason = IdleReason.StandbySleeping;
                    toEmit = new IdleState(
                        IsIdle: true,
                        Reason: IdleReason.StandbySleeping,
                        IdleDuration: elapsed,
                        MonotonicTimestamp: nowTs);
                }
            }
        }

        if (rescheduleGraceAtElapsedMs > 0)
            ScheduleWakeupAlarm(ActionScreenOffGraceAlarm, RequestCodeGraceAlarm, rescheduleGraceAtElapsedMs);

        if (cancelGraceAlarm)
            CancelWakeupAlarm(ActionScreenOffGraceAlarm, RequestCodeGraceAlarm);

        if (nextHeartbeatAtElapsedMs > 0)
            ScheduleWakeupAlarm(ActionMusicHeartbeatAlarm, RequestCodeHeartbeatAlarm, nextHeartbeatAtElapsedMs);

        if (toEmit is not null)
            _channel.Writer.TryWrite(toEmit);
    }

    private void OnMediaPlaybackActiveChanged(bool isPlaying)
    {
        lock (_stateLock)
        {
            if (_disposed || !_isScreenOff || !_isInScreenOffMediaOnly)
                return;

            if (isPlaying)
            {
                CancelTimerLocked(ref _mediaPauseGraceTimer);
            }
            else if (_mediaPauseGraceTimer is null)
            {
                int graceMs = _getLocalConfig().WithClampedTimings().MediaPauseGraceMs;
                _mediaPauseGraceTimer = _time.CreateTimer(
                    OnScreenOffMediaPauseExpired,
                    null,
                    TimeSpan.FromMilliseconds(graceMs),
                    Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void OnMediaTrackOrPlaybackChanged(MediaSnapshot? snapshot)
    {
        bool shouldPulse = false;
        lock (_stateLock)
        {
            if (_disposed || !_isScreenOff || !_isInScreenOffMediaOnly)
                return;

            if (snapshot is { IsPlaying: true })
            {
                CancelTimerLocked(ref _mediaPauseGraceTimer);
                shouldPulse = true;
            }
        }

        // [P0-7] Pulse hardware-timed WakeLock strictly OUTSIDE _stateLock so continuous track changes
        // (true -> true) flush Steam presence updates smoothly while screen is off.
        if (shouldPulse)
            PulseTimedWakeLock("MediaTrackDispatch", MaxTimedWakeLockMs);
    }

    private void OnScreenOffMediaPauseExpired(object? _)
    {
        if (IsScreenInteractiveUnlocked())
        {
            OnUserPresentUnlocked("MEDIA_PAUSE_ALREADY_UNLOCKED", forceEmitIfNotActive: true);
            return;
        }

        IdleState? toEmit = null;

        lock (_stateLock)
        {
            if (_disposed || !_isScreenOff || !_isInScreenOffMediaOnly)
                return;

            CancelTimerLocked(ref _mediaPauseGraceTimer);
            if (_mediaMonitor.IsCurrentlyPlaying)
                return;

            _isInScreenOffMediaOnly = false;
            _lastEmittedReason = IdleReason.StandbySleeping;
            CancelTimerLocked(ref _optInHeartbeatTimer);

            long nowTs = _time.GetTimestamp();
            TimeSpan elapsed = GetCurrentScreenOffElapsedLocked();
            toEmit = new IdleState(
                IsIdle: true,
                Reason: IdleReason.StandbySleeping,
                IdleDuration: elapsed,
                MonotonicTimestamp: nowTs);
        }

        if (toEmit is not null)
        {
            CancelWakeupAlarm(ActionMusicHeartbeatAlarm, RequestCodeHeartbeatAlarm);
            ReleasePulseWakeLock();
            _channel.Writer.TryWrite(toEmit);
        }
    }

    private void OnOptInMusicHeartbeatTick(object? _)
    {
        if (IsScreenInteractiveUnlocked())
        {
            OnUserPresentUnlocked("HEARTBEAT_ALREADY_UNLOCKED", forceEmitIfNotActive: true);
            return;
        }

        long nowElapsedMs = SystemClock.ElapsedRealtime();
        bool shouldEvaluate;
        lock (_stateLock)
        {
            shouldEvaluate = !_disposed && _isScreenOff && _isInScreenOffMediaOnly;
            if (shouldEvaluate && _lastHeartbeatElapsedMs > 0
                && nowElapsedMs - _lastHeartbeatElapsedMs < HeartbeatDedupMinGapMs)
            {
                // Deduplicate when fallback timer and AlarmManager wakeup fire close together
                return;
            }
        }

        if (!shouldEvaluate)
            return;

        // If OEM forced Deep Doze or user revoked battery exemption, drop cleanly to StandbySleeping
        bool batteryExempt = _powerManager?.IsIgnoringBatteryOptimizations(_packageName) ?? false;
        bool inDoze = _powerManager?.IsDeviceIdleMode ?? false;
        LocalDeviceConfig local = _getLocalConfig();

        if (!local.ScreenOffMusicContinuity || !local.MediaSyncEnabled || !batteryExempt || inDoze)
        {
            IdleState? standby = null;
            lock (_stateLock)
            {
                if (_isScreenOff && _isInScreenOffMediaOnly)
                {
                    _isInScreenOffMediaOnly = false;
                    _lastEmittedReason = IdleReason.StandbySleeping;
                    CancelTimerLocked(ref _optInHeartbeatTimer);
                    CancelTimerLocked(ref _mediaPauseGraceTimer);
                    standby = new IdleState(
                        IsIdle: true,
                        Reason: IdleReason.StandbySleeping,
                        IdleDuration: GetCurrentScreenOffElapsedLocked(),
                        MonotonicTimestamp: _time.GetTimestamp());
                }
            }

            if (standby is not null)
            {
                CancelWakeupAlarm(ActionMusicHeartbeatAlarm, RequestCodeHeartbeatAlarm);
                ReleasePulseWakeLock();
                _channel.Writer.TryWrite(standby);
            }
            return;
        }

        long nextHeartbeatAtElapsedMs = 0;
        lock (_stateLock)
        {
            if (_disposed || !_isScreenOff || !_isInScreenOffMediaOnly)
                return;

            _lastHeartbeatElapsedMs = nowElapsedMs;
            CancelTimerLocked(ref _optInHeartbeatTimer);
            _optInHeartbeatTimer = _time.CreateTimer(
                OnOptInMusicHeartbeatTick,
                null,
                OptInMusicHeartbeatInterval,
                Timeout.InfiniteTimeSpan);
            nextHeartbeatAtElapsedMs = nowElapsedMs + (long)OptInMusicHeartbeatInterval.TotalMilliseconds;
        }

        if (nextHeartbeatAtElapsedMs > 0)
            ScheduleWakeupAlarm(ActionMusicHeartbeatAlarm, RequestCodeHeartbeatAlarm, nextHeartbeatAtElapsedMs);

        // [P0-7] Hardware-timed 3_000ms PARTIAL_WAKE_LOCK so SteamKit2's async heartbeat socket flush isn't frozen
        PulseTimedWakeLock("MusicHeartbeat", MaxTimedWakeLockMs);
    }

    private TimeSpan GetCurrentScreenOffElapsedLocked()
    {
        long elapsedMs = Math.Max(0, SystemClock.ElapsedRealtime() - _screenOffSinceElapsedMs);
        return TimeSpan.FromMilliseconds(elapsedMs);
    }

    private void ScheduleWakeupAlarm(string action, int requestCode, long triggerAtElapsedMs)
    {
        if (_disposed || _alarmManager is null)
            return;

        PendingIntent? pending = BuildAlarmPendingIntent(action, requestCode, createIfMissing: true);
        if (pending is null)
            return;

        try
        {
            _alarmManager.SetAndAllowWhileIdle(AlarmType.ElapsedRealtimeWakeup, triggerAtElapsedMs, pending);
        }
        catch
        {
            try
            {
                _alarmManager.Set(AlarmType.ElapsedRealtimeWakeup, triggerAtElapsedMs, pending);
            }
            catch
            {
            }
        }
    }

    private void CancelWakeupAlarm(string action, int requestCode)
    {
        if (_alarmManager is null)
            return;

        try
        {
            PendingIntent? pending = BuildAlarmPendingIntent(action, requestCode, createIfMissing: false);
            if (pending is not null)
            {
                _alarmManager.Cancel(pending);
                pending.Cancel();
            }
        }
        catch
        {
        }
    }

    private PendingIntent? BuildAlarmPendingIntent(string action, int requestCode, bool createIfMissing)
    {
        try
        {
            using var intent = new Intent(action);
            if (!string.IsNullOrEmpty(_packageName))
                intent.SetPackage(_packageName);

            PendingIntentFlags flags = PendingIntentFlags.Immutable
                | (createIfMissing ? PendingIntentFlags.UpdateCurrent : PendingIntentFlags.NoCreate);
            return PendingIntent.GetBroadcast(_context, requestCode, intent, flags);
        }
        catch
        {
            return null;
        }
    }

    private static void CancelTimerLocked(ref ITimer? timer)
    {
        if (timer is not null)
        {
            timer.Dispose();
            timer = null;
        }
    }

    public void Dispose()
    {
        ScreenStateBroadcastReceiver? receiverToUnregister = null;
        IdleAlarmBroadcastReceiver? alarmReceiverToUnregister = null;
        lock (_stateLock)
        {
            if (_disposed)
                return;
            _disposed = true;

            CancelTimerLocked(ref _screenOffGraceTimer);
            CancelTimerLocked(ref _mediaPauseGraceTimer);
            CancelTimerLocked(ref _optInHeartbeatTimer);
            CancelTimerLocked(ref _unlockWatchTimer);

            if (_receiverRegistered)
            {
                receiverToUnregister = _receiver;
                alarmReceiverToUnregister = _alarmReceiver;
                _receiver = null;
                _alarmReceiver = null;
                _receiverRegistered = false;
            }
        }

        _mediaMonitor.PlaybackActiveChanged -= OnMediaPlaybackActiveChanged;
        _mediaMonitor.MediaTrackOrPlaybackChanged -= OnMediaTrackOrPlaybackChanged;

        CancelWakeupAlarm(ActionScreenOffGraceAlarm, RequestCodeGraceAlarm);
        CancelWakeupAlarm(ActionMusicHeartbeatAlarm, RequestCodeHeartbeatAlarm);
        ReleasePulseWakeLock(dispose: true);

        if (receiverToUnregister is not null)
        {
            try
            {
                _context.UnregisterReceiver(receiverToUnregister);
            }
            catch
            {
            }
            receiverToUnregister.Dispose();
        }

        if (alarmReceiverToUnregister is not null)
        {
            try
            {
                _context.UnregisterReceiver(alarmReceiverToUnregister);
            }
            catch
            {
            }
            alarmReceiverToUnregister.Dispose();
        }

        _channel.Writer.TryComplete();
    }

    private sealed class ScreenStateBroadcastReceiver : BroadcastReceiver
    {
        private readonly AndroidIdleStateMonitor _owner;

        public ScreenStateBroadcastReceiver(AndroidIdleStateMonitor owner)
        {
            _owner = owner;
        }

        public override void OnReceive(Context? context, Intent? intent)
        {
            string? action = intent?.Action;
            if (action == Intent.ActionScreenOff)
                _owner.OnScreenOffOrLocked("SCREEN_OFF_BROADCAST");
            else if (action == Intent.ActionUserPresent)
                _owner.OnUserPresentUnlocked("USER_PRESENT_BROADCAST", forceEmitIfNotActive: true);
            else if (action == Intent.ActionScreenOn)
                _owner.OnScreenOnCheckUnlocked();
        }
    }

    private sealed class IdleAlarmBroadcastReceiver : BroadcastReceiver
    {
        private readonly AndroidIdleStateMonitor _owner;

        public IdleAlarmBroadcastReceiver(AndroidIdleStateMonitor owner)
        {
            _owner = owner;
        }

        public override void OnReceive(Context? context, Intent? intent)
        {
            string? action = intent?.Action;
            if (!string.IsNullOrEmpty(action))
                _owner.HandleAlarmTriggered(action);
        }
    }
}
