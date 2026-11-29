using System.Globalization;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Runtime;
using Android.Service.QuickSettings;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;

namespace WhatAmIPlaying.Android.Services;

/// <summary>
/// Android Quick Settings Tile mirroring the canonical visual grammar ([P1-2], [P0-8]):
/// - Uses TileState.Inactive on AuthExpired (clickable!) so tapping launches MainActivity -> login route.
/// - Tapping when stopped invokes StartForegroundService (OS-blessed FGS start exemption) &amp; restarts Supervisor.
/// - Tapping when running guards privacy pause toggle behind UnlockAndRun when lock screen is active.
/// - All QsTile mutations execute strictly on Android's main Looper thread.
/// </summary>
[Register("io/github/wenhe233/whatamiplaying/Services/PresenceQuickTileService")]
public sealed class PresenceQuickTileService : TileService
{
    private const int RequestCodeTileLogin = 3001;

    private readonly Lock _handlerLock = new();
    private Handler? _mainHandler;
    private volatile bool _destroyed;

    public override void OnStartListening()
    {
        base.OnStartListening();
        WaipApplication.InitializeCoreGraph(this);
        WaipApplication.IdleMonitor.ReconcileScreenState("QS_TILE_LISTEN");
        WaipApplication.NetworkMonitor.ReconcileState();
        PostUpdateTilePresentation();
    }

    public override void OnDestroy()
    {
        Handler? handlerToDispose;
        lock (_handlerLock)
        {
            _destroyed = true;
            handlerToDispose = _mainHandler;
            _mainHandler = null;
        }

        handlerToDispose?.Dispose();
        base.OnDestroy();
    }

    public override void OnClick()
    {
        base.OnClick();
        WaipApplication.InitializeCoreGraph(this);
        WaipApplication.IdleMonitor.ReconcileScreenState("QS_TILE_CLICK");
        WaipApplication.NetworkMonitor.ReconcileState();

        DashboardSnapshot snapshot = WaipApplication.Supervisor.GetDashboardSnapshot();
        if (snapshot.VisualState == PresenceVisualState.AuthExpired)
        {
            LaunchLoginFromTile();
            return;
        }

        if (!PresenceSyncService.IsRunning)
        {
            if (snapshot.IsDaemonRunning && snapshot.SignedInAccount is null)
            {
                LaunchLoginFromTile();
                return;
            }

            // OS-blessed FGS start exemption directly from Quick Settings shade;
            // restart Supervisor + FGS cleanly and optimistically update tile presentation.
            bool started = WaipApplication.TryStartPresenceService(this, restoreDismissedNotice: true);
            _ = WaipApplication.EnsureSupervisorStartedAsync();
            PostUpdateTilePresentation(optimisticStarting: started);
            return;
        }

        if (snapshot.SignedInAccount is null)
        {
            LaunchLoginFromTile();
            return;
        }

        // Toggle Privacy Pause (protected by UnlockAndRun if device is locked) and restore live status notice.
        bool targetPause = !(snapshot.PrivacyPause.IsPaused || snapshot.VisualState == PresenceVisualState.PrivacyPaused);
        if (IsLocked)
        {
            UnlockAndRun(new Java.Lang.Runnable(() => _ = TogglePauseAndRefreshAsync(targetPause)));
            return;
        }

        _ = TogglePauseAndRefreshAsync(targetPause);
    }

    private async Task TogglePauseAndRefreshAsync(bool pause)
    {
        try
        {
            await WaipApplication.Controller.SetPrivacyPauseAsync(null, pause, CancellationToken.None).ConfigureAwait(false);
            WaipApplication.TryStartPresenceService(this, restoreDismissedNotice: true);
        }
        catch
        {
        }
        finally
        {
            PostUpdateTilePresentation();
        }
    }

    private void PostUpdateTilePresentation(bool optimisticStarting = false)
    {
        if (_destroyed)
            return;

        if (Looper.MyLooper() == Looper.MainLooper)
        {
            UpdateTilePresentation(optimisticStarting);
            return;
        }

        try
        {
            lock (_handlerLock)
            {
                if (_destroyed)
                    return;

                _mainHandler ??= new Handler(Looper.MainLooper!);
                _mainHandler.Post(() =>
                {
                    if (!_destroyed)
                        UpdateTilePresentation(optimisticStarting);
                });
            }
        }
        catch
        {
        }
    }

    private void UpdateTilePresentation(bool optimisticStarting = false)
    {
        Tile? tile = QsTile;
        if (tile is null)
            return;

        DashboardSnapshot snapshot = WaipApplication.Supervisor.GetDashboardSnapshot();
        bool zh = IsChineseUi();
        bool effectivelyRunning = PresenceSyncService.IsRunning || optimisticStarting;

        (TileState state, string subtitle) = !effectivelyRunning && snapshot.VisualState != PresenceVisualState.AuthExpired
            ? (TileState.Inactive, zh ? "已停止" : "Stopped")
            : snapshot.VisualState switch
            {
                PresenceVisualState.Playing => (
                    TileState.Active,
                    TruncateSubtitle(string.IsNullOrWhiteSpace(snapshot.ActiveBroadcastText)
                        ? (zh ? "正在玩" : "Playing")
                        : snapshot.ActiveBroadcastText)),
                PresenceVisualState.Listening => (
                    TileState.Active,
                    TruncateSubtitle(string.IsNullOrWhiteSpace(snapshot.ActiveBroadcastText)
                        ? (zh ? "正在听" : "Listening")
                        : $"🎵 {snapshot.ActiveBroadcastText}")),
                PresenceVisualState.ConnectedIdle => (TileState.Active, zh ? "空闲" : "Idle"),
                PresenceVisualState.YieldedRealGame => (TileState.Active, zh ? "Steam 游戏" : "Steam Game"),
                PresenceVisualState.YieldedToPeer => (TileState.Active, zh ? "已让权" : "On PC"),
                PresenceVisualState.PrivacyPaused => (TileState.Inactive, zh ? "已暂停" : "Paused"),
                PresenceVisualState.Reconnecting => (TileState.Active, zh ? "重连中" : "Reconnecting"),
                // [P1-2] MUST use TileState.Inactive (NOT Unavailable) so SystemUI permits tapping to open login!
                PresenceVisualState.AuthExpired => (TileState.Inactive, zh ? "请登录" : "Sign in"),
                PresenceVisualState.Disconnected => FormatDisconnectedTile(snapshot, optimisticStarting, zh),
                _ => FormatDisconnectedTile(snapshot, optimisticStarting, zh)
            };

        tile.Label = zh ? "Steam 状态" : "Steam Presence";
        tile.State = state;
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            tile.Subtitle = subtitle;

        tile.UpdateTile();
    }

    private static (TileState State, string Subtitle) FormatDisconnectedTile(
        DashboardSnapshot snapshot,
        bool optimisticStarting,
        bool zh)
    {
        if (optimisticStarting)
            return (TileState.Active, zh ? "正在启动" : "Starting");

        if (snapshot.SignedInAccount is null)
            return (TileState.Inactive, zh ? "未登录" : "Sign in");

        if (snapshot.LiveMatch.IsStandbySleeping)
            return (TileState.Inactive, zh ? "省电待机" : "Standby");

        return (TileState.Inactive, zh ? "未连接" : "Disconnected");
    }

    private void LaunchLoginFromTile()
    {
        using Intent loginIntent = MainActivity.CreateRouteIntent(this, MainActivity.RouteLogin);
        if (OperatingSystem.IsAndroidVersionAtLeast(34))
        {
            PendingIntent? pending = PendingIntent.GetActivity(
                this,
                RequestCodeTileLogin,
                loginIntent,
                PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
            if (pending is not null)
                StartActivityAndCollapse(pending);
        }
        else
        {
            StartActivityAndCollapseLegacy(loginIntent);
        }
    }

#pragma warning disable CA1422 // Legacy API < 34 fallback guarded by OperatingSystem.IsAndroidVersionAtLeast(34)
    private void StartActivityAndCollapseLegacy(Intent intent)
        => StartActivityAndCollapse(intent);
#pragma warning restore CA1422

    private static string TruncateSubtitle(string value)
        => value.Length <= 24 ? value : string.Concat(value.AsSpan(0, 23), "…");

    private static bool IsChineseUi()
    {
        string uiLang = WaipApplication.Supervisor.CurrentLocalConfig.UiLanguage;
        if (uiLang.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            return true;
        if (uiLang.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            return false;
        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
    }
}
