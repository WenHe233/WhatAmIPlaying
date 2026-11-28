using System.Globalization;
using Android.App;
using Android.Content;
using Android.Runtime;
using Android.Service.QuickSettings;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;

namespace WhatAmIPlaying.Android.Services;

/// <summary>
/// Android Quick Settings Tile mirroring the canonical 8-state visual grammar:
/// - TileState.Unavailable on AuthExpired (tapping launches MainActivity -> login route).
/// - Tapping when stopped invokes StartForegroundService with an OS-blessed FGS start exemption without opening UI!
/// - Tapping when running toggles Privacy Pause and restores dismissed live notification.
/// </summary>
[Register("io/github/wenhe233/whatamiplaying/Services/PresenceQuickTileService")]
public sealed class PresenceQuickTileService : TileService
{
    private const int RequestCodeTileLogin = 3001;

    public override void OnStartListening()
    {
        base.OnStartListening();
        WaipApplication.InitializeCoreGraph(this);
        UpdateTilePresentation();
    }

    public override void OnClick()
    {
        base.OnClick();
        WaipApplication.InitializeCoreGraph(this);

        DashboardSnapshot snapshot = WaipApplication.Supervisor.GetDashboardSnapshot();
        if (snapshot.VisualState == PresenceVisualState.AuthExpired)
        {
            LaunchLoginFromTile();
            return;
        }

        if (!PresenceSyncService.IsRunning)
        {
            // OS-blessed FGS start exemption directly from Quick Settings shade
            WaipApplication.TryStartPresenceService(this, restoreDismissedNotice: true);
            UpdateTilePresentation();
            return;
        }

        // Toggle Privacy Pause and restore live status notice if user previously swiped it away
        bool currentlyPaused = snapshot.PrivacyPause.IsPaused || snapshot.VisualState == PresenceVisualState.PrivacyPaused;
        _ = TogglePauseAndRefreshAsync(!currentlyPaused);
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
            UpdateTilePresentation();
        }
    }

    private void UpdateTilePresentation()
    {
        Tile? tile = QsTile;
        if (tile is null)
            return;

        DashboardSnapshot snapshot = WaipApplication.Supervisor.GetDashboardSnapshot();
        bool zh = IsChineseUi();

        (TileState state, string subtitle) = !PresenceSyncService.IsRunning && snapshot.VisualState != PresenceVisualState.AuthExpired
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
                PresenceVisualState.AuthExpired => (TileState.Unavailable, zh ? "请登录" : "Sign in"),
                _ => (TileState.Inactive, zh ? "空闲" : "Idle")
            };

        tile.Label = zh ? "Steam 状态" : "Steam Presence";
        tile.State = state;
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            tile.Subtitle = subtitle;

        tile.UpdateTile();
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
