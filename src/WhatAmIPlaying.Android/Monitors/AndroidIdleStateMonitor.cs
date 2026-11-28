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
/// Android screen-off &amp; standby idle state monitor implementing unified [P1-4] semantics:
/// - ACTION_SCREEN_OFF -> emits IdleReason.ScreenOff (NEVER SessionLocked!) for 0..60s grace &amp; pauses UsageStats at 0 Hz.
/// - At 60s -> emits IdleReason.ScreenOffMediaOnly ONLY if ScreenOffMusicContinuity &amp;&amp; IsIgnoringBatteryOptimizations &amp;&amp; mediaPlaying;
///   otherwise emits IdleReason.StandbySleeping (~0% overnight battery drain).
/// - ACTION_USER_PRESENT -> immediately emits IdleReason.Active and wakes UsageStats &amp; Steam CM reconnect.
/// - Provides short timed 3_000ms PARTIAL_WAKE_LOCK helper for opt-in screen-off music heartbeats.
/// </summary>
public sealed class AndroidIdleStateMonitor : IIdleStateMonitor, IDisposable
{
    public static readonly TimeSpan ScreenOffGraceDuration = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan OptInMusicHeartbeatInterval = TimeSpan.FromSeconds(28);
    public const int MaxTimedWakeLockMs = 3_000;

    private readonly Context _context;
    private readonly TimeProvider _time;
    private readonly AndroidActivityMonitor _activityMonitor;
    private readonly AndroidMediaSessionMonitor _mediaMonitor;
    private readonly Func<LocalDeviceConfig> _getLocalConfig;
    private readonly DiagnosticRingBuffer? _diagnostics;
    private readonly PowerManager? _powerManager;
    private readonly KeyguardManager? _keyguardManager;
    private readonly string _packageName;

    private readonly Lock _stateLock = new();
    private readonly Channel<IdleState> _channel = Channel.CreateBounded<IdleState>(new BoundedChannelOptions(16)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = false,
        SingleWriter = false
    });

    private ScreenStateBroadcastReceiver? _receiver;
    private ITimer? _screenOffGraceTimer;
    private ITimer? _mediaPauseGraceTimer;
    private ITimer? _optInHeartbeatTimer;
    private bool _isScreenOff;
    private bool _isInScreenOffMediaOnly;
    private long _screenOffSinceTs;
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
        _packageName = context.PackageName ?? string.Empty;

        _mediaMonitor.PlaybackActiveChanged += OnMediaPlaybackActiveChanged;
    }

    public async IAsyncEnumerable<IdleState> WatchAsync([EnumeratorCancellation] CancellationToken ct)
    {
        EnsureReceiverRegistered();

        // Emit initial interactive state immediately
        bool interactiveUnlocked = (_powerManager?.IsInteractive ?? true) && !(_keyguardManager?.IsKeyguardLocked ?? false);
        if (interactiveUnlocked)
        {
            yield return IdleState.CreateActive(_time.GetTimestamp());
        }
        else
        {
            OnScreenOffOrLocked();
        }

        await foreach (IdleState state in _channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            yield return state;
        }
    }

    /// <summary>
    /// Acquires a short timed PARTIAL_WAKE_LOCK (capped strictly at 3_000ms) around opt-in screen-off
    /// music heartbeats or track-change dispatches, always releasing in finally.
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
            if (wakeLock is not null)
            {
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
                    wakeLock.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Synchronous short timed PARTIAL_WAKE_LOCK helper (capped at 3_000ms) for quick non-async wakeful operations.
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
            if (wakeLock is not null)
            {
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
                    wakeLock.Dispose();
                }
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

            ContextCompat.RegisterReceiver(_context, _receiver, filter, ContextCompat.ReceiverNotExported);
            _receiverRegistered = true;
        }
    }

    internal void OnScreenOffOrLocked()
    {
        IdleState? toEmit = null;

        lock (_stateLock)
        {
            if (_disposed || _isScreenOff)
                return;

            _isScreenOff = true;
            _isInScreenOffMediaOnly = false;
            _screenOffSinceTs = _time.GetTimestamp();

            CancelTimerLocked(ref _screenOffGraceTimer);
            CancelTimerLocked(ref _mediaPauseGraceTimer);
            CancelTimerLocked(ref _optInHeartbeatTimer);

            // [P1-4] Emit IdleReason.ScreenOff (NEVER SessionLocked!) for 0..60s grace window
            toEmit = new IdleState(
                IsIdle: true,
                Reason: IdleReason.ScreenOff,
                IdleDuration: TimeSpan.Zero,
                MonotonicTimestamp: _screenOffSinceTs);

            _screenOffGraceTimer = _time.CreateTimer(
                OnScreenOffGraceExpired, null, ScreenOffGraceDuration, Timeout.InfiniteTimeSpan);
        }

        _activityMonitor.SignalScreenStateChanged(false);

        if (toEmit is not null)
            _channel.Writer.TryWrite(toEmit);
    }

    internal void OnScreenOnCheckUnlocked()
    {
        if (!(_keyguardManager?.IsKeyguardLocked ?? false))
            OnUserPresentUnlocked();
    }

    internal void OnUserPresentUnlocked()
    {
        IdleState? toEmit = null;

        lock (_stateLock)
        {
            if (_disposed)
                return;

            bool wasOff = _isScreenOff;
            _isScreenOff = false;
            _isInScreenOffMediaOnly = false;

            CancelTimerLocked(ref _screenOffGraceTimer);
            CancelTimerLocked(ref _mediaPauseGraceTimer);
            CancelTimerLocked(ref _optInHeartbeatTimer);

            if (wasOff)
                toEmit = IdleState.CreateActive(_time.GetTimestamp());
        }

        _activityMonitor.SignalScreenStateChanged(true);

        if (toEmit is not null)
            _channel.Writer.TryWrite(toEmit);
    }

    private void OnScreenOffGraceExpired(object? _)
    {
        IdleState? toEmit = null;

        lock (_stateLock)
        {
            if (_disposed || !_isScreenOff)
                return;

            CancelTimerLocked(ref _screenOffGraceTimer);
            long nowTs = _time.GetTimestamp();
            TimeSpan elapsed = _time.GetElapsedTime(_screenOffSinceTs);
            if (elapsed < ScreenOffGraceDuration)
                elapsed = ScreenOffGraceDuration;

            LocalDeviceConfig local = _getLocalConfig();
            bool batteryExempt = _powerManager?.IsIgnoringBatteryOptimizations(_packageName) ?? false;
            bool mediaPlaying = _mediaMonitor.IsCurrentlyPlaying;
            bool inDoze = _powerManager?.IsDeviceIdleMode ?? false;

            if (local.ScreenOffMusicContinuity && local.MediaSyncEnabled && batteryExempt && mediaPlaying && !inDoze)
            {
                _isInScreenOffMediaOnly = true;
                toEmit = new IdleState(
                    IsIdle: true,
                    Reason: IdleReason.ScreenOffMediaOnly,
                    IdleDuration: elapsed,
                    MonotonicTimestamp: nowTs);

                _optInHeartbeatTimer = _time.CreateTimer(
                    OnOptInMusicHeartbeatTick,
                    null,
                    OptInMusicHeartbeatInterval,
                    OptInMusicHeartbeatInterval);

                _diagnostics?.Record(DiagnosticLevel.Info, "Monitor", "SCREEN_OFF_MEDIA_ONLY",
                    "60s screen-off grace elapsed with opt-in music continuity active; keeping Tier 1 Media only.");
            }
            else
            {
                _isInScreenOffMediaOnly = false;
                toEmit = new IdleState(
                    IsIdle: true,
                    Reason: IdleReason.StandbySleeping,
                    IdleDuration: elapsed,
                    MonotonicTimestamp: nowTs);
            }
        }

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
                // Short timed wake lock to ensure track change dispatch completes smoothly while screen off
                RunWithTimedWakeLock("MediaTrackDispatch", static () => { }, MaxTimedWakeLockMs);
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

    private void OnScreenOffMediaPauseExpired(object? _)
    {
        IdleState? toEmit = null;

        lock (_stateLock)
        {
            if (_disposed || !_isScreenOff || !_isInScreenOffMediaOnly)
                return;

            CancelTimerLocked(ref _mediaPauseGraceTimer);
            if (_mediaMonitor.IsCurrentlyPlaying)
                return;

            _isInScreenOffMediaOnly = false;
            CancelTimerLocked(ref _optInHeartbeatTimer);

            long nowTs = _time.GetTimestamp();
            toEmit = new IdleState(
                IsIdle: true,
                Reason: IdleReason.StandbySleeping,
                IdleDuration: _time.GetElapsedTime(_screenOffSinceTs),
                MonotonicTimestamp: nowTs);
        }

        if (toEmit is not null)
            _channel.Writer.TryWrite(toEmit);
    }

    private void OnOptInMusicHeartbeatTick(object? _)
    {
        bool shouldPulse;
        lock (_stateLock)
        {
            shouldPulse = !_disposed && _isScreenOff && _isInScreenOffMediaOnly;
        }

        if (!shouldPulse)
            return;

        // If OEM forced Deep Doze or user revoked battery exemption, drop cleanly to StandbySleeping
        bool batteryExempt = _powerManager?.IsIgnoringBatteryOptimizations(_packageName) ?? false;
        bool inDoze = _powerManager?.IsDeviceIdleMode ?? false;
        LocalDeviceConfig local = _getLocalConfig();

        if (!local.ScreenOffMusicContinuity || !batteryExempt || inDoze)
        {
            IdleState? standby = null;
            lock (_stateLock)
            {
                if (_isScreenOff && _isInScreenOffMediaOnly)
                {
                    _isInScreenOffMediaOnly = false;
                    CancelTimerLocked(ref _optInHeartbeatTimer);
                    CancelTimerLocked(ref _mediaPauseGraceTimer);
                    standby = new IdleState(
                        IsIdle: true,
                        Reason: IdleReason.StandbySleeping,
                        IdleDuration: _time.GetElapsedTime(_screenOffSinceTs),
                        MonotonicTimestamp: _time.GetTimestamp());
                }
            }

            if (standby is not null)
                _channel.Writer.TryWrite(standby);
            return;
        }

        // Briefly hold a timed 3_000ms PARTIAL_WAKE_LOCK so SteamKit2's async heartbeat socket flush isn't frozen
        RunWithTimedWakeLock("MusicHeartbeat", static () => { }, MaxTimedWakeLockMs);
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
        lock (_stateLock)
        {
            if (_disposed)
                return;
            _disposed = true;

            CancelTimerLocked(ref _screenOffGraceTimer);
            CancelTimerLocked(ref _mediaPauseGraceTimer);
            CancelTimerLocked(ref _optInHeartbeatTimer);

            if (_receiverRegistered && _receiver is not null)
            {
                receiverToUnregister = _receiver;
                _receiverRegistered = false;
            }
        }

        _mediaMonitor.PlaybackActiveChanged -= OnMediaPlaybackActiveChanged;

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
                _owner.OnScreenOffOrLocked();
            else if (action == Intent.ActionUserPresent)
                _owner.OnUserPresentUnlocked();
            else if (action == Intent.ActionScreenOn)
                _owner.OnScreenOnCheckUnlocked();
        }
    }
}
