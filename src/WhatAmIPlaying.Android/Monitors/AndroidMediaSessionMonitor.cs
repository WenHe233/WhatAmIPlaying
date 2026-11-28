using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.Media.Session;
using Android.OS;
using WhatAmIPlaying.Android.Services;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Rules;
using WhatAmIPlaying.Core.Sanitization;
using MediaController = Android.Media.Session.MediaController;

namespace WhatAmIPlaying.Android.Monitors;

/// <summary>
/// 100% event-driven Android MediaSessionManager monitor backed by MediaSessionAuthService component token.
/// Attaches MediaController.Callback ONLY to allowlisted music packages (zero notification text reading).
/// </summary>
public sealed class AndroidMediaSessionMonitor : IMediaSessionMonitor, IDisposable
{
    private readonly Context _context;
    private readonly TimeProvider _time;
    private readonly Func<AppConfig> _getAppConfig;
    private readonly DiagnosticRingBuffer? _diagnostics;
    private readonly MediaSessionManager? _mediaSessionManager;
    private readonly ComponentName _listenerComponent;
    private readonly Handler _mainHandler;

    private readonly Lock _syncLock = new();
    private readonly Dictionary<string, TrackedController> _trackedControllers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _playerLabelCache = new(StringComparer.Ordinal);
    private readonly Channel<MediaSnapshot?> _channel = Channel.CreateBounded<MediaSnapshot?>(new BoundedChannelOptions(16)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = false,
        SingleWriter = false
    });

    private ActiveSessionsListener? _sessionsListener;
    private bool _listenerRegistered;
    private volatile bool _isCurrentlyPlaying;
    private bool _disposed;

    public AndroidMediaSessionMonitor(
        Context context,
        TimeProvider timeProvider,
        Func<AppConfig> getAppConfig,
        DiagnosticRingBuffer? diagnostics = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _time = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _getAppConfig = getAppConfig ?? throw new ArgumentNullException(nameof(getAppConfig));
        _diagnostics = diagnostics;

        _mediaSessionManager = context.GetSystemService(Context.MediaSessionService) as MediaSessionManager;
        _listenerComponent = new ComponentName(context, Java.Lang.Class.FromType(typeof(MediaSessionAuthService)));
        _mainHandler = new Handler(Looper.MainLooper!);
    }

    public bool IsCurrentlyPlaying => _isCurrentlyPlaying;

    public event Action<bool>? PlaybackActiveChanged;

    public async IAsyncEnumerable<MediaSnapshot?> WatchAsync([EnumeratorCancellation] CancellationToken ct)
    {
        RefreshBinding();

        await foreach (MediaSnapshot? snapshot in _channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            yield return snapshot;
        }
    }

    /// <summary>
    /// Attaches (or re-attaches) to MediaSessionManager when Notification Access is granted or
    /// MediaSessionAuthService.OnListenerConnected fires. Gracefully no-ops if permission is not granted.
    /// </summary>
    public void RefreshBinding()
    {
        if (_disposed || _mediaSessionManager is null)
            return;

        IList<MediaController>? activeControllers;
        lock (_syncLock)
        {
            if (_disposed)
                return;

            try
            {
                if (!_listenerRegistered)
                {
                    _sessionsListener ??= new ActiveSessionsListener(this);
                    _mediaSessionManager.AddOnActiveSessionsChangedListener(_sessionsListener, _listenerComponent, _mainHandler);
                    _listenerRegistered = true;
                }

                activeControllers = _mediaSessionManager.GetActiveSessions(_listenerComponent);
            }
            catch (Java.Lang.SecurityException)
            {
                // Notification Access not granted yet — Music Sync is opt-in and OFF by default
                _listenerRegistered = false;
                ClearControllersLocked();
                UpdatePlayingStateAndPublish(null);
                return;
            }
            catch (Exception ex)
            {
                _diagnostics?.Record(DiagnosticLevel.Warning, "Monitor", "MEDIA_SESSION_BIND_FAILED",
                    $"MediaSessionManager binding failed: {ex.GetType().Name}.");
                return;
            }
        }

        OnActiveSessionsChanged(activeControllers);
    }

    public void OnListenerDisconnected()
    {
        lock (_syncLock)
        {
            if (_listenerRegistered && _sessionsListener is not null && _mediaSessionManager is not null)
            {
                try
                {
                    _mediaSessionManager.RemoveOnActiveSessionsChangedListener(_sessionsListener);
                }
                catch
                {
                }
            }

            _listenerRegistered = false;
            ClearControllersLocked();
        }

        UpdatePlayingStateAndPublish(null);
    }

    internal void OnActiveSessionsChanged(IList<MediaController>? controllers)
    {
        if (_disposed)
            return;

        AppConfig appConfig = _getAppConfig();
        IReadOnlyList<string> allowlist = appConfig.AllowedMediaSources;

        lock (_syncLock)
        {
            if (_disposed)
                return;

            var incomingByKey = new Dictionary<string, MediaController>(StringComparer.Ordinal);
            if (controllers is not null)
            {
                foreach (MediaController controller in controllers)
                {
                    string rawPkg = controller.PackageName ?? string.Empty;
                    if (rawPkg.Length == 0)
                        continue;

                    string pkg = rawPkg.ToLowerInvariant();
                    if (!CuratedMediaPlayers.IsAllowed(PlatformKind.Android, pkg, allowlist))
                        continue;

                    string key = BuildControllerKey(pkg, controller);
                    incomingByKey[key] = controller;
                }
            }

            // Unregister controllers no longer active or no longer allowlisted
            var keysToRemove = new List<string>();
            foreach (string existingKey in _trackedControllers.Keys)
            {
                if (!incomingByKey.ContainsKey(existingKey))
                    keysToRemove.Add(existingKey);
            }

            foreach (string key in keysToRemove)
            {
                if (_trackedControllers.Remove(key, out TrackedController? removed))
                    removed.Dispose();
            }

            // Register callbacks for newly added allowlisted controllers
            foreach (var (key, controller) in incomingByKey)
            {
                if (_trackedControllers.ContainsKey(key))
                    continue;

                string pkg = (controller.PackageName ?? string.Empty).ToLowerInvariant();
                var callback = new ControllerStateCallback(this, key);
                try
                {
                    controller.RegisterCallback(callback, _mainHandler);
                    _trackedControllers[key] = new TrackedController(
                        key,
                        pkg,
                        controller,
                        callback,
                        _time.GetTimestamp());
                }
                catch
                {
                    callback.Dispose();
                }
            }
        }

        RecomputeAndPublishCurrentSnapshot();
    }

    internal void OnControllerUpdated(string controllerKey)
    {
        lock (_syncLock)
        {
            if (_trackedControllers.TryGetValue(controllerKey, out TrackedController? tracked))
                tracked.LastUpdatedTs = _time.GetTimestamp();
        }

        RecomputeAndPublishCurrentSnapshot();
    }

    internal void OnControllerDestroyed(string controllerKey)
    {
        lock (_syncLock)
        {
            if (_trackedControllers.Remove(controllerKey, out TrackedController? removed))
                removed.Dispose();
        }

        RecomputeAndPublishCurrentSnapshot();
    }

    private void RecomputeAndPublishCurrentSnapshot()
    {
        MediaSnapshot? best = null;
        long bestRank = long.MinValue;
        bool bestIsPlaying = false;

        long nowMono = _time.GetTimestamp();
        DateTimeOffset nowUtc = _time.GetUtcNow();

        lock (_syncLock)
        {
            foreach (TrackedController tracked in _trackedControllers.Values)
            {
                PlaybackState? playback;
                MediaMetadata? metadata;
                try
                {
                    playback = tracked.Controller.PlaybackState;
                    metadata = tracked.Controller.Metadata;
                }
                catch
                {
                    continue;
                }

                PlaybackStateCode state = playback?.State ?? PlaybackStateCode.None;
                bool isPlaying = state == PlaybackStateCode.Playing;
                bool isTransientGap = state is PlaybackStateCode.Buffering
                    or PlaybackStateCode.Connecting
                    or PlaybackStateCode.SkippingToNext
                    or PlaybackStateCode.SkippingToPrevious
                    or PlaybackStateCode.FastForwarding
                    or PlaybackStateCode.Rewinding;

                string title = metadata?.GetString(MediaMetadata.MetadataKeyTitle)?.Trim() ?? string.Empty;
                string? artist = metadata?.GetString(MediaMetadata.MetadataKeyArtist)?.Trim();
                if (string.IsNullOrEmpty(artist))
                    artist = metadata?.GetString(MediaMetadata.MetadataKeyAlbumArtist)?.Trim();
                string? album = metadata?.GetString(MediaMetadata.MetadataKeyAlbum)?.Trim();

                long rank = (isPlaying ? 1_000_000_000L : isTransientGap ? 500_000_000L : 0L)
                            + (tracked.LastUpdatedTs & 0x0FFF_FFFF);

                if (best is null || rank > bestRank)
                {
                    bestRank = rank;
                    bestIsPlaying = isPlaying;
                    best = new MediaSnapshot(
                        ObservedAtUtc: nowUtc,
                        MonotonicTimestamp: nowMono,
                        SourceAppId: tracked.NormalizedPackage,
                        SourceDisplayName: ResolvePlayerName(tracked.NormalizedPackage),
                        Title: title,
                        Artist: string.IsNullOrEmpty(artist) ? null : artist,
                        Album: string.IsNullOrEmpty(album) ? null : album,
                        IsPlaying: isPlaying,
                        IsTransientGap: isTransientGap);
                }
            }
        }

        UpdatePlayingStateAndPublish(best, bestIsPlaying);
    }

    private void UpdatePlayingStateAndPublish(MediaSnapshot? snapshot, bool isPlaying = false)
    {
        bool previousPlaying = _isCurrentlyPlaying;
        _isCurrentlyPlaying = isPlaying;
        _channel.Writer.TryWrite(snapshot);

        if (previousPlaying != isPlaying)
            PlaybackActiveChanged?.Invoke(isPlaying);
    }

    private string ResolvePlayerName(string normalizedPackage)
    {
        if (_playerLabelCache.TryGetValue(normalizedPackage, out string? cached))
            return cached;

        PackageManager? pm = _context.PackageManager;
        if (pm is null)
            return normalizedPackage;

        try
        {
            ApplicationInfo? info = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? pm.GetApplicationInfo(normalizedPackage, PackageManager.ApplicationInfoFlags.Of(0))
                : GetApplicationInfoLegacy(pm, normalizedPackage);
            string? label = info is not null ? pm.GetApplicationLabel(info)?.Trim() : null;
            string resolved = string.IsNullOrEmpty(label) ? normalizedPackage : label;
            _playerLabelCache[normalizedPackage] = resolved;
            return resolved;
        }
        catch
        {
            _playerLabelCache[normalizedPackage] = normalizedPackage;
            return normalizedPackage;
        }
    }

    private static string BuildControllerKey(string normalizedPkg, MediaController controller)
    {
        string tokenId = controller.SessionToken?.GetHashCode().ToString("X8") ?? "00000000";
        return $"{normalizedPkg}:{tokenId}";
    }

    private void ClearControllersLocked()
    {
        foreach (TrackedController tracked in _trackedControllers.Values)
            tracked.Dispose();
        _trackedControllers.Clear();
    }

#pragma warning disable CA1422 // Legacy API < 33 fallback guarded by OperatingSystem.IsAndroidVersionAtLeast(33)
    private static ApplicationInfo? GetApplicationInfoLegacy(PackageManager pm, string pkg)
        => pm.GetApplicationInfo(pkg, (PackageInfoFlags)0);
#pragma warning restore CA1422

    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_disposed)
                return;
            _disposed = true;

            if (_listenerRegistered && _sessionsListener is not null && _mediaSessionManager is not null)
            {
                try
                {
                    _mediaSessionManager.RemoveOnActiveSessionsChangedListener(_sessionsListener);
                }
                catch
                {
                }
            }

            _listenerRegistered = false;
            ClearControllersLocked();
            _sessionsListener?.Dispose();
            _sessionsListener = null;
        }

        _mainHandler.Dispose();
        _channel.Writer.TryComplete();
    }

    private sealed class TrackedController : IDisposable
    {
        public TrackedController(
            string key,
            string normalizedPackage,
            MediaController controller,
            ControllerStateCallback callback,
            long lastUpdatedTs)
        {
            Key = key;
            NormalizedPackage = normalizedPackage;
            Controller = controller;
            Callback = callback;
            LastUpdatedTs = lastUpdatedTs;
        }

        public string Key { get; }
        public string NormalizedPackage { get; }
        public MediaController Controller { get; }
        public ControllerStateCallback Callback { get; }
        public long LastUpdatedTs { get; set; }

        public void Dispose()
        {
            try
            {
                Controller.UnregisterCallback(Callback);
            }
            catch
            {
            }
            Callback.Dispose();
        }
    }

    private sealed class ActiveSessionsListener : Java.Lang.Object, MediaSessionManager.IOnActiveSessionsChangedListener
    {
        private readonly AndroidMediaSessionMonitor _owner;

        public ActiveSessionsListener(AndroidMediaSessionMonitor owner)
        {
            _owner = owner;
        }

        public void OnActiveSessionsChanged(IList<MediaController>? controllers)
            => _owner.OnActiveSessionsChanged(controllers);
    }

    private sealed class ControllerStateCallback : MediaController.Callback
    {
        private readonly AndroidMediaSessionMonitor _owner;
        private readonly string _key;

        public ControllerStateCallback(AndroidMediaSessionMonitor owner, string key)
        {
            _owner = owner;
            _key = key;
        }

        public override void OnPlaybackStateChanged(PlaybackState? state)
            => _owner.OnControllerUpdated(_key);

        public override void OnMetadataChanged(MediaMetadata? metadata)
            => _owner.OnControllerUpdated(_key);

        public override void OnSessionDestroyed()
            => _owner.OnControllerDestroyed(_key);
    }
}
