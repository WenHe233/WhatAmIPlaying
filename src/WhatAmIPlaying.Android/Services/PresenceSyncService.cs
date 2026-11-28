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
/// independently of MainActivity lifecycle ([P0-6], [P1-1], [P2-1]).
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

    private static volatile bool _isRunning;

    private readonly CancellationTokenSource _serviceCts = new();
    private Task? _observerLoopTask;
    private volatile bool _statusNotificationDismissed;
    private string? _lastAlertedEpisodeCode;
    private bool _foregroundStarted;

    public static bool IsRunning => _isRunning;

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnCreate()
    {
        base.OnCreate();
        WaipApplication.InitializeCoreGraph(this);
        EnsureNotificationChannels(this);

        _isRunning = true;
        WaipApplication.Supervisor.UrgentAlertRaised += OnUrgentAlertRaised;

        _ = InitializeServiceRuntimeAsync();
    }

    [return: GeneratedEnum]
    public override StartCommandResult OnStartCommand(Intent? intent, [GeneratedEnum] StartCommandFlags flags, int startId)
    {
        string action = intent?.Action ?? ActionStart;

        if (!_foregroundStarted)
        {
            DashboardSnapshot initial = WaipApplication.Supervisor.GetDashboardSnapshot();
            StartForegroundCompat(LiveNotificationId, BuildLiveStatusNotification(initial));
            _foregroundStarted = true;
        }

        switch (action)
        {
            case ActionStatusNotificationDismissed:
                // [P2-1] Android 14+ swipe-away anti-zombie-repost: suppress routine updates until tile/reopen/restart
                _statusNotificationDismissed = true;
                return StartCommandResult.Sticky;

            case ActionRestoreNotification:
                _statusNotificationDismissed = false;
                RefreshLiveNotificationAndTile(WaipApplication.Supervisor.GetDashboardSnapshot());
                break;

            case ActionTogglePause:
                _statusNotificationDismissed = false;
                _ = TogglePrivacyPauseAsync();
                break;

            case ActionClearStatus:
                _ = ForceClearStatusAsync();
                break;

            case ActionStopService:
                _ = StopServiceGracefullyAsync(startId);
                return StartCommandResult.NotSticky;

            default:
                _statusNotificationDismissed = false;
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
        // Defensive API 35+ FGS timeout handler: clear presence <= 1.5s, disconnect Steam CM cleanly, stop self.
        WaipApplication.Diagnostics.Record(
            DiagnosticLevel.Warning,
            "Service",
            "FGS_TIMEOUT_RECEIVED",
            $"PresenceSyncService.OnTimeout invoked for type={(int)fgsType}; flushing clear and stopping cleanly.");

        _ = StopServiceGracefullyAsync(startId);
    }

    public override void OnDestroy()
    {
        _isRunning = false;
        WaipApplication.Supervisor.UrgentAlertRaised -= OnUrgentAlertRaised;
        _serviceCts.Cancel();
        _serviceCts.Dispose();
        RequestQuickTileRefresh(this);
        base.OnDestroy();
    }

    private async Task InitializeServiceRuntimeAsync()
    {
        try
        {
            await WaipApplication.EnsureSupervisorStartedAsync(_serviceCts.Token).ConfigureAwait(false);
            EnsureObserverLoopStarted();

            // Auto-heal MIUI/HyperOS/ColorOS NotificationListenerService binding if Music Sync is enabled
            LocalDeviceConfig local = WaipApplication.Supervisor.CurrentLocalConfig;
            if (local.MediaSyncEnabled && WaipApplication.HealthService.HasNotificationAccess())
            {
                TryRequestMediaListenerRebind(this);
            }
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
        if (_observerLoopTask is not null)
            return;

        _observerLoopTask = RunDashboardObserverLoopAsync(_serviceCts.Token);
    }

    private async Task RunDashboardObserverLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (DashboardSnapshot snapshot in WaipApplication.Controller.SubscribeDashboardAsync(ct).ConfigureAwait(false))
            {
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
            DashboardSnapshot snap = WaipApplication.Supervisor.GetDashboardSnapshot();
            bool currentlyPaused = snap.PrivacyPause.IsPaused || snap.VisualState == PresenceVisualState.PrivacyPaused;
            await WaipApplication.Controller.SetPrivacyPauseAsync(null, pause: !currentlyPaused, _serviceCts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task ForceClearStatusAsync()
    {
        try
        {
            await WaipApplication.Controller.ForceClearPresenceAsync(_serviceCts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task StopServiceGracefullyAsync(int startId)
    {
        try
        {
            using var flushCts = new CancellationTokenSource(SteamSessionSupervisor.StandbyDisconnectFlushTimeout);
            await WaipApplication.Supervisor.ForceClearPresenceAsync(flushCts.Token).ConfigureAwait(false);
            await WaipApplication.SteamPort.DisconnectAsync(flushCts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            try
            {
                ServiceCompat.StopForeground(this, ServiceCompat.StopForegroundRemove);
            }
            catch
            {
            }

            StopSelf(startId);
        }
    }

    private void OnUrgentAlertRaised(string alertCode)
    {
        if (string.Equals(_lastAlertedEpisodeCode, alertCode, StringComparison.Ordinal))
            return;

        _lastAlertedEpisodeCode = alertCode;
        PostUrgentAuthAlertNotification(alertCode);
        RequestQuickTileRefresh(this);
    }

    private void RefreshLiveNotificationAndTile(DashboardSnapshot snapshot)
    {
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

        string targetRoute = snapshot.VisualState == PresenceVisualState.AuthExpired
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
            _ => (
                zh ? "已连接 • 空闲" : "Connected • Idle",
                snapshot.LiveMatch.IsStandbySleeping
                    ? (zh ? "熄屏休眠省电模式" : "Screen-off standby mode")
                    : (zh ? "等待匹配已配置的应用或游戏" : "Waiting for a matching game or app"))
        };
    }
}
