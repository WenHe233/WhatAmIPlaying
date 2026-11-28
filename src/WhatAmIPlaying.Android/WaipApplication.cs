using Android.App;
using Android.Content;
using Android.Runtime;
using WhatAmIPlaying.Android.Monitors;
using WhatAmIPlaying.Android.Platform;
using WhatAmIPlaying.Android.Services;
using WhatAmIPlaying.Android.Storage;
using WhatAmIPlaying.Core.Arbitration;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.Steam;
using WhatAmIPlaying.Sync;

namespace WhatAmIPlaying.Android;

/// <summary>
/// Process-wide Android Application singleton ([P0-6]).
/// STRICTLY Avalonia-free: boot/QS-tile/FGS startups NEVER initialize Avalonia, Skia, or GPU surfaces!
/// </summary>
[Register("io/github/wenhe233/whatamiplaying/WaipApplication")]
public sealed class WaipApplication : Application
{
    public const string AppVersion = "0.1.0";

    private static readonly Lock InitLock = new();
    private static readonly SemaphoreSlim SupervisorStartLock = new(1, 1);

    private static bool _initialized;
    private static bool _supervisorStarted;

    private static DiagnosticRingBuffer? _diagnostics;
    private static LocalConfigStore? _configStore;
    private static AndroidSecureCredentialStore? _credentialStore;
    private static ISteamPresencePort? _steamPort;
    private static AndroidActivityMonitor? _activityMonitor;
    private static AndroidMediaSessionMonitor? _mediaMonitor;
    private static AndroidIdleStateMonitor? _idleMonitor;
    private static AndroidLocalSteamDetector? _localSteamDetector;
    private static AndroidNetworkStateMonitor? _networkMonitor;
    private static SteamSessionSupervisor? _supervisor;
    private static ConfigSyncService? _syncService;
    private static LocalAppController? _controller;
    private static AndroidOemHealthService? _healthService;
    private static AndroidPlatformUiHost? _platformUiHost;

    public WaipApplication(nint handle, JniHandleOwnership transfer)
        : base(handle, transfer)
    {
    }

    public static DiagnosticRingBuffer Diagnostics => EnsureReady(_diagnostics);
    public static LocalConfigStore ConfigStore => EnsureReady(_configStore);
    public static AndroidSecureCredentialStore CredentialStore => EnsureReady(_credentialStore);
    public static ISteamPresencePort SteamPort => EnsureReady(_steamPort);
    public static AndroidActivityMonitor ActivityMonitor => EnsureReady(_activityMonitor);
    public static AndroidMediaSessionMonitor MediaMonitor => EnsureReady(_mediaMonitor);
    public static AndroidIdleStateMonitor IdleMonitor => EnsureReady(_idleMonitor);
    public static AndroidNetworkStateMonitor NetworkMonitor => EnsureReady(_networkMonitor);
    public static SteamSessionSupervisor Supervisor => EnsureReady(_supervisor);
    public static LocalAppController Controller => EnsureReady(_controller);
    public static AndroidOemHealthService HealthService => EnsureReady(_healthService);
    public static AndroidPlatformUiHost PlatformUiHost => EnsureReady(_platformUiHost);

    public override void OnCreate()
    {
        base.OnCreate();
        InitializeCoreGraph(this);
        PresenceSyncService.EnsureNotificationChannels(this);
    }

    public override void OnTrimMemory([GeneratedEnum] TrimMemory level)
    {
        base.OnTrimMemory(level);

        // When UI is hidden/swiped away while FGS stays alive, nudge GC to reclaim detached UI buffers
        if (level >= TrimMemory.UiHidden)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
        }
    }

    internal static void InitializeCoreGraph(Context context)
    {
        lock (InitLock)
        {
            if (_initialized)
                return;

            Context appCtx = context.ApplicationContext ?? context;
            TimeProvider time = TimeProvider.System;

            string baseStorageDir = appCtx.NoBackupFilesDir?.AbsolutePath
                ?? appCtx.FilesDir?.AbsolutePath
                ?? throw new InvalidOperationException("Unable to resolve Android private app storage directory.");
            string configDir = Path.Combine(baseStorageDir, "config");

            _diagnostics = new DiagnosticRingBuffer(time);
            _configStore = new LocalConfigStore(configDir, PlatformKind.Android, time);
            _credentialStore = new AndroidSecureCredentialStore(appCtx, _diagnostics);
            _steamPort = SteamPresencePortFactory.Create(time, _diagnostics);

            _activityMonitor = new AndroidActivityMonitor(appCtx, time, _diagnostics);
            _mediaMonitor = new AndroidMediaSessionMonitor(
                appCtx,
                time,
                getAppConfig: static () => _supervisor?.CurrentAppConfig ?? AppConfig.CreateDefault(),
                diagnostics: _diagnostics);
            _idleMonitor = new AndroidIdleStateMonitor(
                appCtx,
                time,
                _activityMonitor,
                _mediaMonitor,
                getLocalConfig: static () => _supervisor?.CurrentLocalConfig ?? LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Android)),
                diagnostics: _diagnostics);
            _localSteamDetector = new AndroidLocalSteamDetector();
            _networkMonitor = new AndroidNetworkStateMonitor(appCtx, time, _diagnostics);

            _supervisor = new SteamSessionSupervisor(
                PlatformKind.Android,
                _steamPort,
                _activityMonitor,
                _mediaMonitor,
                _idleMonitor,
                _localSteamDetector,
                _networkMonitor,
                _credentialStore,
                _configStore,
                time,
                _diagnostics,
                appVersion: AppVersion);

            _syncService = new ConfigSyncService(_configStore, _credentialStore, time, _diagnostics);

            _controller = new LocalAppController(
                PlatformKind.Android,
                _supervisor,
                _steamPort,
                _activityMonitor,
                _credentialStore,
                _configStore,
                _syncService,
                _diagnostics,
                time,
                appVersion: AppVersion,
                onShutdownRequested: ct => RequestServiceStopAsync(appCtx, ct));

            _healthService = new AndroidOemHealthService(appCtx, _diagnostics);
            _platformUiHost = new AndroidPlatformUiHost(
                appCtx,
                _healthService,
                _configStore,
                getController: static () => Controller);

            _initialized = true;
        }
    }

    public static async Task EnsureSupervisorStartedAsync(CancellationToken ct = default)
    {
        if (_supervisorStarted)
            return;

        await SupervisorStartLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_supervisorStarted)
                return;

            await Supervisor.StartAsync(ct).ConfigureAwait(false);
            _supervisorStarted = true;
        }
        finally
        {
            SupervisorStartLock.Release();
        }
    }

    public static bool TryStartPresenceService(Context context, bool restoreDismissedNotice = false)
    {
        Context appCtx = context.ApplicationContext ?? context;
        using var intent = new Intent();
        intent.SetComponent(new ComponentName(appCtx, Java.Lang.Class.FromType(typeof(PresenceSyncService))));
        intent.SetAction(restoreDismissedNotice
            ? PresenceSyncService.ActionRestoreNotification
            : PresenceSyncService.ActionStart);

        try
        {
            appCtx.StartForegroundService(intent);
            return true;
        }
        catch (Exception ex)
        {
            Diagnostics.Record(DiagnosticLevel.Warning, "Service", "FGS_START_BLOCKED",
                $"StartForegroundService rejected: {ex.GetType().Name}.");
            return false;
        }
    }

    private static async Task RequestServiceStopAsync(Context appCtx, CancellationToken ct)
    {
        try
        {
            using var flushCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            flushCts.CancelAfter(SteamSessionSupervisor.StandbyDisconnectFlushTimeout);
            await Supervisor.ForceClearPresenceAsync(flushCts.Token).ConfigureAwait(false);
            await SteamPort.DisconnectAsync(flushCts.Token).ConfigureAwait(false);
        }
        catch
        {
        }

        using var stopIntent = new Intent();
        stopIntent.SetComponent(new ComponentName(appCtx, Java.Lang.Class.FromType(typeof(PresenceSyncService))));
        appCtx.StopService(stopIntent);
    }

    private static T EnsureReady<T>(T? value) where T : class
        => value ?? throw new InvalidOperationException("WaipApplication has not completed OnCreate initialization.");
}
