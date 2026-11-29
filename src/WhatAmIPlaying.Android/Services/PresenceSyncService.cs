using System.Globalization;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using Android.Service.Notification;
using Android.Service.QuickSettings;
using AndroidX.Core.App;
using WhatAmIPlaying.Core.Arbitration;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;

namespace WhatAmIPlaying.Android.Services;

/// <summary>
/// Persistent specialUse Foreground Service keeping SteamSessionSupervisor and Android monitors alive
/// independently of MainActivity lifecycle ([P0-6], [P0-8], [P1-1], [P2-1]).
/// </summary>
[Register("io/github/wenhe233/whatamiplaying/Services/PresenceSyncService")]
public sealed class PresenceSyncService : Service
{
    public const string ChannelIdLiveStatus = "waip_live_status";
    public const string ChannelIdAlerts = "waip_alerts";

    public const int LiveNotificationId = 1001;
    public const int AlertNotificationId = 1002;
    public const int BootResumeNotificationId = 1003;

    public const string ActionStart = "io.github.wenhe233.whatamiplaying.action.START";
    public const string ActionTogglePause = "io.github.wenhe233.whatamiplaying.action.TOGGLE_PAUSE";
    public const string ActionClearStatus = "io.github.wenhe233.whatamiplaying.action.CLEAR_STATUS";
    public const string ActionStopService = "io.github.wenhe233.whatamiplaying.action.STOP_SERVICE";
    public const string ActionStatusNotificationDismissed = "io.github.wenhe233.whatamiplaying.action.STATUS_DISMISSED";
    public const string ActionRestoreNotification = "io.github.wenhe233.whatamiplaying.action.RESTORE_NOTIFICATION";

    private const int RequestCodeOpenApp = 2001;
    private const int RequestCodeTogglePause = 2002;
    private const int RequestCodeClearStatus = 2003;
    private const int RequestCodeStopService = 2004;
    private const int RequestCodeStatusDismissed = 2005;
    private const int RequestCodeAlertLogin = 2006;
    private const int RequestCodeBootResume = 2007;

    private static readonly Lock ActiveInstanceLock = new();
    private static PresenceSyncService? _activeInstance;
    private static volatile bool _isRunning;

    private readonly Lock _lifecycleLock = new();
    private CancellationTokenSource _serviceCts = new();
    private Handler? _mainHandler;
    private Task? _initTask;
    private Task? _observerLoopTask;
    private volatile bool _statusNotificationDismissed;
    private volatile bool _isStopping;
    private bool _stopInProgress;
    private bool _pendingRestartAfterStop;
    private bool _isDestroyed;
    private bool _ctsCancelled;
    private string? _lastAlertedEpisodeCode;
    private bool _foregroundStarted;

    public PresenceSyncService()
    {
    }

    public static bool IsRunning => _isRunning;

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnCreate()
    {
        base.OnCreate();
        WaipApplication.InitializeCoreGraph(this);
        EnsureNotificationChannels(this);

        lock (_lifecycleLock)
        {
            _mainHandler = new Handler(Looper.MainLooper!);
        }

        lock (ActiveInstanceLock)
            _activeInstance = this;

        _isRunning = true;
        WaipApplication.Supervisor.UrgentAlertRaised += OnUrgentAlertRaised;

        lock (_lifecycleLock)
        {
            _initTask = InitializeServiceRuntimeAsync();
        }
    }

    [return: GeneratedEnum]
    public override StartCommandResult OnStartCommand(Intent? intent, [GeneratedEnum] StartCommandFlags flags, int startId)
    {
        string action = intent?.Action ?? ActionStart;

        bool ensureForeground = false;
        bool deferRestart = false;
        bool ignoreWhileStopping = false;

        lock (_lifecycleLock)
        {
            if (_isDestroyed)
                return StartCommandResult.NotSticky;

            if (!_foregroundStarted)
            {
                ensureForeground = true;
                _foregroundStarted = true;
            }

            if (_isStopping)
            {
                if (action == ActionStopService)
                {
                    _pendingRestartAfterStop = false;
                    ignoreWhileStopping = true;
                }
                else if (action == ActionStatusNotificationDismissed)
                {
                    _statusNotificationDismissed = true;
                    ignoreWhileStopping = true;
                }
                else
                {
                    // [P1-1] Restart/restore Intent arrived during graceful stop window:
                    // record pending restart so StopServiceGracefullyAsync rebuilds _serviceCts and restarts cleanly.
                    _pendingRestartAfterStop = true;
                    _statusNotificationDismissed = false;
                    deferRestart = true;
                }
            }
        }

        if (ensureForeground)
        {
            DashboardSnapshot initial = WaipApplication.Supervisor.GetDashboardSnapshot();
            StartForegroundCompat(LiveNotificationId, BuildLiveStatusNotification(initial));
        }

        if (deferRestart)
            return StartCommandResult.Sticky;

        if (ignoreWhileStopping)
            return action == ActionStopService ? StartCommandResult.NotSticky : StartCommandResult.Sticky;

        switch (action)
        {
            case ActionStatusNotificationDismissed:
                // [P2-1] Android 14+ swipe-away anti-zombie-repost: suppress routine updates until tile/reopen/restart
                _statusNotificationDismissed = true;
                return StartCommandResult.Sticky;

            case ActionRestoreNotification:
                _statusNotificationDismissed = false;
                WaipApplication.IdleMonitor.ReconcileScreenState("SERVICE_RESTORE_NOTIFICATION");
                WaipApplication.NetworkMonitor.ReconcileState();
                if (!WaipApplication.Supervisor.IsRunning)
                    _ = EnsureRuntimeActiveAsync();
                RefreshLiveNotificationAndTile(WaipApplication.Supervisor.GetDashboardSnapshot());
                break;

            case ActionTogglePause:
                _statusNotificationDismissed = false;
                WaipApplication.IdleMonitor.ReconcileScreenState("SERVICE_TOGGLE_PAUSE");
                WaipApplication.NetworkMonitor.ReconcileState();
                _ = TogglePrivacyPauseAsync();
                break;

            case ActionClearStatus:
                WaipApplication.IdleMonitor.ReconcileScreenState("SERVICE_CLEAR_STATUS");
                WaipApplication.NetworkMonitor.ReconcileState();
                _ = ForceClearStatusAsync();
                break;

            case ActionStopService:
                _ = StopServiceGracefullyAsync(startId);
                return StartCommandResult.NotSticky;

            default:
                _statusNotificationDismissed = false;
                WaipApplication.IdleMonitor.ReconcileScreenState("SERVICE_START");
                WaipApplication.NetworkMonitor.ReconcileState();
                if (!WaipApplication.Supervisor.IsRunning)
                    _ = EnsureRuntimeActiveAsync();
                RefreshLiveNotificationAndTile(WaipApplication.Supervisor.GetDashboardSnapshot());
                break;
        }

        EnsureObserverLoopStarted();
        return StartCommandResult.Sticky;
    }

    public override void OnTaskRemoved(Intent? rootIntent)
    {
        // [P0-6] Intentionally DO NOT stop the service when user swipes MainActivity away from Recents!
        base.OnTaskRemoved(rootIntent);
    }

    public override void OnTimeout(int startId, [GeneratedEnum] ForegroundService fgsType)
    {
        // Defensive API 35+ FGS timeout handler: stop observer, clear presence, disconnect Steam CM cleanly, stop self.
        WaipApplication.Diagnostics.Record(
            DiagnosticLevel.Warning,
            "Service",
            "FGS_TIMEOUT_RECEIVED",
            $"PresenceSyncService.OnTimeout invoked for type={(int)fgsType}; flushing clear and stopping cleanly.");

        _ = StopServiceGracefullyAsync(startId);
    }

    public override void OnDestroy()
    {
        _isStopping = true;
        _isRunning = false;

        lock (ActiveInstanceLock)
        {
            if (ReferenceEquals(_activeInstance, this))
                _activeInstance = null;
        }

        WaipApplication.Supervisor.UrgentAlertRaised -= OnUrgentAlertRaised;

        CancellationTokenSource ctsToDispose;
        Task? initTask;
        Task? observerTask;
        Handler? mainHandler;
        lock (_lifecycleLock)
        {
            _isDestroyed = true;
            _pendingRestartAfterStop = false;
            CancelServiceCtsLocked();
            ctsToDispose = _serviceCts;
            initTask = _initTask;
            observerTask = _observerLoopTask;
            mainHandler = _mainHandler;
            _mainHandler = null;
        }

        mainHandler?.Dispose();

        // [P0-8] Defer CancellationTokenSource.Dispose() until background tasks unwind so in-flight
        // token registrations never throw ObjectDisposedException during service teardown.
        _ = DisposeServiceCtsAfterTasksAsync(ctsToDispose, initTask, observerTask);

        RequestQuickTileRefresh(this);
        base.OnDestroy();
    }

    /// <summary>
    /// Called by <see cref="WaipApplication"/> before stopping the Supervisor from UI Settings so
    /// the notification observer exits before presence clear emits a snapshot (preventing notification re-pop).
    /// </summary>
    internal static async Task PrepareExternalStopAsync()
    {
        PresenceSyncService? instance;
        lock (ActiveInstanceLock)
            instance = _activeInstance;

        if (instance is null)
            return;

        await instance.CancelObserverAndWaitAsync().ConfigureAwait(false);
    }

    private async Task CancelObserverAndWaitAsync()
    {
        _isStopping = true;
        Task? observerTask;
        lock (_lifecycleLock)
        {
            CancelServiceCtsLocked();
            observerTask = _observerLoopTask;
        }

        if (observerTask is not null)
        {
            try
            {
                await observerTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private void CancelServiceCtsLocked()
    {
        if (_ctsCancelled)
            return;

        _ctsCancelled = true;
        try
        {
            _serviceCts.Cancel();
        }
        catch
        {
        }
    }

    private static async Task DisposeServiceCtsAfterTasksAsync(
        CancellationTokenSource cts,
        Task? initTask,
        Task? observerTask)
    {
        try
        {
            if (initTask is not null)
            {
                try { await initTask.ConfigureAwait(false); } catch { }
            }

            if (observerTask is not null)
            {
                try { await observerTask.ConfigureAwait(false); } catch { }
            }
        }
        finally
        {
            try
            {
                cts.Dispose();
            }
            catch
            {
            }
        }
    }

    private async Task InitializeServiceRuntimeAsync()
    {
        await EnsureRuntimeActiveAsync().ConfigureAwait(false);
    }

    private CancellationToken GetServiceToken()
    {
        lock (_lifecycleLock)
        {
            return _serviceCts.Token;
        }
    }

    private async Task EnsureRuntimeActiveAsync()
    {
        try
        {
            CancellationToken serviceToken = GetServiceToken();
            if (_isStopping || serviceToken.IsCancellationRequested)
                return;

            await WaipApplication.EnsureSupervisorStartedAsync(serviceToken).ConfigureAwait(false);
            if (_isStopping || serviceToken.IsCancellationRequested)
                return;

            WaipApplication.IdleMonitor.ReconcileScreenState("SERVICE_RUNTIME");
            WaipApplication.NetworkMonitor.ReconcileState();

            EnsureObserverLoopStarted();

            // Auto-heal MIUI/HyperOS/ColorOS NotificationListenerService binding if Music Sync is enabled
            LocalDeviceConfig local = WaipApplication.Supervisor.CurrentLocalConfig;
            if (local.MediaSyncEnabled && WaipApplication.HealthService.HasNotificationAccess())
            {
                TryRequestMediaListenerRebind(this);
            }

            RefreshLiveNotificationAndTile(WaipApplication.Supervisor.GetDashboardSnapshot());
        }
        catch (System.OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            WaipApplication.Diagnostics.Record(DiagnosticLevel.Warning, "Service", "FGS_INIT_FAILED",
                $"PresenceSyncService initialization failed: {ex.GetType().Name}.");
        }
    }

    private void EnsureObserverLoopStarted()
    {
        lock (_lifecycleLock)
        {
            if (_isStopping || _isDestroyed || _ctsCancelled || _observerLoopTask is not null)
                return;

            _observerLoopTask = RunDashboardObserverLoopAsync(_serviceCts.Token);
        }
    }

    private async Task RunDashboardObserverLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (DashboardSnapshot snapshot in WaipApplication.Controller.SubscribeDashboardAsync(ct).ConfigureAwait(false))
            {
                if (_isStopping || ct.IsCancellationRequested)
                    break;

                if (snapshot.VisualState != PresenceVisualState.AuthExpired && snapshot.SignedInAccount is not null)
                {
                    _lastAlertedEpisodeCode = null;
                    NotificationManagerCompat.From(this)?.Cancel(AlertNotificationId);
                }

                RefreshLiveNotificationAndTile(snapshot);
            }
        }
        catch (System.OperationCanceledException)
        {
        }
    }

    private async Task TogglePrivacyPauseAsync()
    {
        try
        {
            if (_isStopping)
                return;

            DashboardSnapshot snap = WaipApplication.Supervisor.GetDashboardSnapshot();
            bool currentlyPaused = snap.PrivacyPause.IsPaused || snap.VisualState == PresenceVisualState.PrivacyPaused;
            await WaipApplication.Controller.SetPrivacyPauseAsync(null, pause: !currentlyPaused, GetServiceToken()).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task ForceClearStatusAsync()
    {
        try
        {
            if (_isStopping)
                return;

            await WaipApplication.Controller.ForceClearPresenceAsync(GetServiceToken()).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task StopServiceGracefullyAsync(int startId)
    {
        lock (_lifecycleLock)
        {
            _pendingRestartAfterStop = false;
            if (_stopInProgress || _isDestroyed)
                return;

            _stopInProgress = true;
            _isStopping = true;
        }

        try
        {
            // [P0-8] 1. Cancel observer loop and await its exit FIRST so presence-clear snapshots
            // NEVER re-post the live notification during shutdown.
            await CancelObserverAndWaitAsync().ConfigureAwait(false);

            // [P0-8] 2. Stop all 6 Supervisor loops, clear presence, disconnect Steam CM, and reset
            // WaipApplication._supervisorStarted using an independent flush timeout CTS.
            using var flushCts = new CancellationTokenSource(
                SteamSessionSupervisor.StandbyDisconnectFlushTimeout + TimeSpan.FromSeconds(1));
            await WaipApplication.StopSupervisorAsync(flushCts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            // [P1-1] Serialize final stop/restart decision on the Main Looper with OnStartCommand & OnDestroy.
            RunOnMainLooper(() => CompleteStopOrRestartOnMainThread(startId));
        }
    }

    private void CompleteStopOrRestartOnMainThread(int startId)
    {
        bool shouldRestart;
        CancellationTokenSource? oldCts = null;
        Task? oldInitTask = null;
        Task? oldObserverTask = null;

        lock (_lifecycleLock)
        {
            _stopInProgress = false;
            if (_isDestroyed)
                return;

            shouldRestart = _pendingRestartAfterStop;
            if (shouldRestart)
            {
                PrepareFreshRuntimeLocked(out oldCts, out oldInitTask, out oldObserverTask);
            }
        }

        if (shouldRestart)
        {
            if (oldCts is not null)
                _ = DisposeServiceCtsAfterTasksAsync(oldCts, oldInitTask, oldObserverTask);

            DashboardSnapshot snapshot = WaipApplication.Supervisor.GetDashboardSnapshot();
            StartForegroundCompat(LiveNotificationId, BuildLiveStatusNotification(snapshot));
            lock (_lifecycleLock)
            {
                _foregroundStarted = true;
                _initTask = EnsureRuntimeActiveAsync();
            }

            EnsureObserverLoopStarted();
            RefreshLiveNotificationAndTile(snapshot);
            return;
        }

        try
        {
            ServiceCompat.StopForeground(this, ServiceCompat.StopForegroundRemove);
        }
        catch
        {
        }

        lock (_lifecycleLock)
        {
            _foregroundStarted = false;
        }

        try
        {
            NotificationManagerCompat.From(this)?.Cancel(LiveNotificationId);
        }
        catch
        {
        }

        // If a newer startId was already queued by AMS, StopSelfResult(startId) returns false and the service stays alive.
        // Rebuild _serviceCts & clear _isStopping so the queued OnStartCommand resumes cleanly instead of zombifying.
        if (!StopSelfResult(startId))
        {
            lock (_lifecycleLock)
            {
                if (_isDestroyed)
                    return;

                PrepareFreshRuntimeLocked(out oldCts, out oldInitTask, out oldObserverTask);
            }

            if (oldCts is not null)
                _ = DisposeServiceCtsAfterTasksAsync(oldCts, oldInitTask, oldObserverTask);
        }
    }

    private void PrepareFreshRuntimeLocked(
        out CancellationTokenSource oldCts,
        out Task? oldInitTask,
        out Task? oldObserverTask)
    {
        _pendingRestartAfterStop = false;
        _isStopping = false;
        _statusNotificationDismissed = false;
        _isRunning = true;

        oldCts = _serviceCts;
        oldInitTask = _initTask;
        oldObserverTask = _observerLoopTask;

        _serviceCts = new CancellationTokenSource();
        _ctsCancelled = false;
        _initTask = null;
        _observerLoopTask = null;
    }

    private void RunOnMainLooper(Action action)
    {
        if (Looper.MyLooper() == Looper.MainLooper)
        {
            action();
            return;
        }

        Handler? handler;
        lock (_lifecycleLock)
        {
            if (_isDestroyed)
                return;

            handler = _mainHandler ??= new Handler(Looper.MainLooper!);
        }

        try
        {
            if (!handler.Post(action))
                action();
        }
        catch
        {
            action();
        }
    }

    private void OnUrgentAlertRaised(string alertCode)
    {
        if (_isStopping)
            return;

        if (string.Equals(_lastAlertedEpisodeCode, alertCode, StringComparison.Ordinal))
            return;

        _lastAlertedEpisodeCode = alertCode;
        PostUrgentAuthAlertNotification(alertCode);
        RequestQuickTileRefresh(this);
    }

    private void RefreshLiveNotificationAndTile(DashboardSnapshot snapshot)
    {
        if (_isStopping)
            return;

        if (!_statusNotificationDismissed)
        {
            try
            {
                Notification notification = BuildLiveStatusNotification(snapshot);
                NotificationManagerCompat.From(this)?.Notify(LiveNotificationId, notification);
            }
            catch
            {
            }
        }

        RequestQuickTileRefresh(this);
    }

    private Notification BuildLiveStatusNotification(DashboardSnapshot snapshot)
    {
        bool zh = IsChineseUi();
        (string title, string text) = FormatStatusCopy(snapshot, zh);
        string subText = zh
            ? "滑动仅隐藏通知，点击“停止”或快捷开关暂停"
            : "Swiping hides this notice only — tap Stop or Quick Settings Tile to pause.";

        bool isPaused = snapshot.PrivacyPause.IsPaused || snapshot.VisualState == PresenceVisualState.PrivacyPaused;
        string pauseLabel = isPaused
            ? (zh ? "恢复" : "Resume")
            : (zh ? "暂停" : "Pause");
        string clearLabel = zh ? "清除状态" : "Clear";
        string stopLabel = zh ? "停止" : "Stop";

        string targetRoute = snapshot.VisualState == PresenceVisualState.AuthExpired || snapshot.SignedInAccount is null
            ? MainActivity.RouteLogin
            : MainActivity.RouteDashboard;

        PendingIntentFlags immutableFlags = PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent;

        using Intent openAppIntent = MainActivity.CreateRouteIntent(this, targetRoute);
        PendingIntent? contentPendingIntent = PendingIntent.GetActivity(
            this, RequestCodeOpenApp, openAppIntent, immutableFlags);

        PendingIntent? dismissPendingIntent = BuildServiceActionPendingIntent(
            ActionStatusNotificationDismissed, RequestCodeStatusDismissed, immutableFlags);
        PendingIntent? pausePendingIntent = BuildServiceActionPendingIntent(
            ActionTogglePause, RequestCodeTogglePause, immutableFlags);
        PendingIntent? clearPendingIntent = BuildServiceActionPendingIntent(
            ActionClearStatus, RequestCodeClearStatus, immutableFlags);
        PendingIntent? stopPendingIntent = BuildServiceActionPendingIntent(
            ActionStopService, RequestCodeStopService, immutableFlags);

        var builder = new NotificationCompat.Builder(this, ChannelIdLiveStatus);
        builder.SetSmallIcon(Resource.Drawable.ic_stat_waip);
        builder.SetContentTitle(title);
        builder.SetContentText(text);
        builder.SetSubText(subText);
        builder.SetOngoing(true);
        builder.SetOnlyAlertOnce(true);
        builder.SetSilent(true);
        builder.SetShowWhen(false);
        builder.SetCategory(NotificationCompat.CategoryService);
        builder.SetPriority(NotificationCompat.PriorityLow);
        if (contentPendingIntent is not null)
            builder.SetContentIntent(contentPendingIntent);
        if (dismissPendingIntent is not null)
            builder.SetDeleteIntent(dismissPendingIntent);
        builder.AddAction(0, pauseLabel, pausePendingIntent);
        builder.AddAction(0, clearLabel, clearPendingIntent);
        builder.AddAction(0, stopLabel, stopPendingIntent);

        return builder.Build()!;
    }

    private void PostUrgentAuthAlertNotification(string alertCode)
    {
        bool zh = IsChineseUi();
        string title = zh ? "Steam 登录需要重新验证" : "Steam sign-in required";
        string body = alertCode switch
        {
            "CREDENTIAL_CORRUPTED" => zh
                ? "本地密钥库凭证已重置，点击重新登录 Steam。"
                : "Android Keystore credentials were reset — tap to sign in again.",
            "SESSION_REPLACED_LOOP" => zh
                ? "检测到登录会话重复冲突，已暂停重连，点击查看详情。"
                : "Repeated Steam session conflict detected — tap to review or sign in.",
            _ => zh
                ? "Steam 登录凭证已过期或被撤销，点击重新登录。"
                : "Steam sign-in expired — tap to sign in again."
        };

        PendingIntentFlags immutableFlags = PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent;
        using Intent loginIntent = MainActivity.CreateRouteIntent(this, MainActivity.RouteLogin);
        PendingIntent? loginPendingIntent = PendingIntent.GetActivity(
            this, RequestCodeAlertLogin, loginIntent, immutableFlags);

        var alertBuilder = new NotificationCompat.Builder(this, ChannelIdAlerts);
        alertBuilder.SetSmallIcon(Resource.Drawable.ic_stat_waip);
        alertBuilder.SetContentTitle(title);
        alertBuilder.SetContentText(body);
        alertBuilder.SetAutoCancel(true);
        alertBuilder.SetCategory(NotificationCompat.CategoryError);
        alertBuilder.SetPriority(NotificationCompat.PriorityHigh);
        if (loginPendingIntent is not null)
            alertBuilder.SetContentIntent(loginPendingIntent);

        Notification alert = alertBuilder.Build()!;

        try
        {
            NotificationManagerCompat.From(this)?.Notify(AlertNotificationId, alert);
        }
        catch
        {
        }
    }

    private PendingIntent? BuildServiceActionPendingIntent(string action, int requestCode, PendingIntentFlags flags)
    {
        using var intent = new Intent();
        intent.SetComponent(new ComponentName(this, Java.Lang.Class.FromType(typeof(PresenceSyncService))));
        intent.SetAction(action);
        return PendingIntent.GetService(this, requestCode, intent, flags);
    }

    private void StartForegroundCompat(int notificationId, Notification notification)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(34))
        {
            ServiceCompat.StartForeground(
                this,
                notificationId,
                notification,
                (int)ForegroundService.TypeSpecialUse);
        }
        else
        {
            StartForeground(notificationId, notification);
        }
    }

    public static void EnsureNotificationChannels(Context context)
    {
        if (context.GetSystemService(Context.NotificationService) is not NotificationManager nm)
            return;

        bool zh = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

        using var liveChannel = new NotificationChannel(
            ChannelIdLiveStatus,
            zh ? "实时状态同步" : "Live Presence Status",
            NotificationImportance.Low)
        {
            Description = zh
                ? "后台运行时的静默常驻 Steam 状态通知"
                : "Silent ongoing notification for Steam presence synchronization."
        };
        liveChannel.SetShowBadge(false);
        liveChannel.SetSound(null, null);
        liveChannel.EnableVibration(false);

        using var alertChannel = new NotificationChannel(
            ChannelIdAlerts,
            zh ? "登录与安全提醒" : "Account & Security Alerts",
            NotificationImportance.High)
        {
            Description = zh
                ? "当 Steam 登录失效或密钥库重置时的高优先级提醒"
                : "High-priority alerts when Steam sign-in expires or Keystore resets."
        };

        nm.CreateNotificationChannel(liveChannel);
        nm.CreateNotificationChannel(alertChannel);
    }

    public static void PostBootResumePromptNotification(Context context)
    {
        EnsureNotificationChannels(context);
        bool zh = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

        PendingIntentFlags immutableFlags = PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent;
        using Intent openIntent = MainActivity.CreateRouteIntent(context, MainActivity.RouteDashboard);
        PendingIntent? tapIntent = PendingIntent.GetActivity(
            context, RequestCodeBootResume, openIntent, immutableFlags);

        var promptBuilder = new NotificationCompat.Builder(context, ChannelIdLiveStatus);
        promptBuilder.SetSmallIcon(Resource.Drawable.ic_stat_waip);
        promptBuilder.SetContentTitle(zh ? "WhatAmIPlaying 未能自动启动" : "WhatAmIPlaying ready to resume");
        promptBuilder.SetContentText(zh ? "点击恢复 Steam 状态同步" : "Tap to resume Steam Presence");
        promptBuilder.SetAutoCancel(true);
        promptBuilder.SetPriority(NotificationCompat.PriorityLow);
        if (tapIntent is not null)
            promptBuilder.SetContentIntent(tapIntent);

        Notification prompt = promptBuilder.Build()!;

        try
        {
            NotificationManagerCompat.From(context)?.Notify(BootResumeNotificationId, prompt);
        }
        catch
        {
        }
    }

    public static void TryRequestMediaListenerRebind(Context context)
    {
        try
        {
            var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(MediaSessionAuthService)));
            NotificationListenerService.RequestRebind(component);
        }
        catch
        {
        }
    }

    public static void RequestQuickTileRefresh(Context context)
    {
        try
        {
            var tileComponent = new ComponentName(context, Java.Lang.Class.FromType(typeof(PresenceQuickTileService)));
            TileService.RequestListeningState(context, tileComponent);
        }
        catch
        {
        }
    }

    private static bool IsChineseUi()
    {
        string uiLang = WaipApplication.Supervisor.CurrentLocalConfig.UiLanguage;
        if (uiLang.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            return true;
        if (uiLang.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            return false;
        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
    }

    private static (string Title, string Text) FormatStatusCopy(DashboardSnapshot snapshot, bool zh)
    {
        string active = snapshot.ActiveBroadcastText ?? string.Empty;
        return snapshot.VisualState switch
        {
            PresenceVisualState.Playing => (
                zh ? $"正在玩：{active}" : $"Playing: {active}",
                zh ? "正在同步非 Steam 游戏状态" : "Syncing non-Steam game presence"),
            PresenceVisualState.Listening => (
                zh ? $"正在听：{active}" : $"Listening: {active}",
                zh ? "正在同步音乐播放状态" : "Syncing music presence"),
            PresenceVisualState.YieldedRealGame => (
                zh ? "已退避 — 正在运行正版 Steam 游戏" : "Paused — Real Steam game running",
                zh ? "优先保留 Steam 官方游戏状态" : "Yielding to official Steam game"),
            PresenceVisualState.YieldedToPeer => (
                zh ? "已让权给其他设备" : "Yielded to another device",
                zh ? "另一台设备正在上报 Steam 状态" : "Another device currently owns presence"),
            PresenceVisualState.PrivacyPaused => (
                zh ? "隐私暂停中" : "Privacy Paused",
                zh ? "已暂停所有 Steam 状态上报" : "All Steam presence broadcasts paused"),
            PresenceVisualState.Reconnecting => (
                zh ? "正在重连 Steam..." : "Reconnecting to Steam...",
                zh ? "等待网络或 Steam 服务器恢复" : "Waiting for network or Steam CM"),
            PresenceVisualState.AuthExpired => (
                zh ? "需要操作 — 请重新登录 Steam" : "Action required — Sign in to Steam",
                zh ? "点击进入登录页重新授权" : "Tap to sign in again"),
            PresenceVisualState.Disconnected => FormatDisconnectedCopy(snapshot, zh),
            PresenceVisualState.ConnectedIdle => (
                zh ? "已连接 • 空闲" : "Connected • Idle",
                zh ? "等待匹配已配置的应用或游戏" : "Waiting for a matching game or app"),
            _ => FormatDisconnectedCopy(snapshot, zh)
        };
    }

    private static (string Title, string Text) FormatDisconnectedCopy(DashboardSnapshot snapshot, bool zh)
    {
        if (!snapshot.IsDaemonRunning)
        {
            return (
                zh ? "后台同步已停止" : "Background Sync Stopped",
                zh ? "点击打开应用或快捷磁贴重新启动" : "Tap to open app or Quick Tile to resume");
        }

        if (snapshot.SignedInAccount is null)
        {
            return (
                zh ? "未登录 Steam" : "Not Signed In to Steam",
                zh ? "点击打开应用登录 Steam 账号" : "Tap to open app and sign in to Steam");
        }

        if (snapshot.LiveMatch.IsStandbySleeping)
        {
            return (
                zh ? "熄屏省电待机中" : "Screen-Off Standby",
                zh ? "已断开省电，解锁屏幕后自动恢复" : "Disconnected to save battery — resumes on unlock");
        }

        return (
            zh ? "未连接 • 等待连接 Steam" : "Disconnected • Waiting for Steam",
            zh ? "正在建立 Steam 连接或等待网络恢复" : "Establishing Steam connection or waiting for network");
    }
}
