using Android.Runtime;
using Android.Service.Notification;

namespace WhatAmIPlaying.Android.Services;

/// <summary>
/// Minimal NotificationListenerService used EXCLUSIVELY as the ComponentName authorization token
/// for MediaSessionManager.GetActiveSessions / AddOnActiveSessionsChangedListener.
/// Privacy Guarantee: OnNotificationPosted and OnNotificationRemoved are strictly empty no-ops —
/// notification text, chat messages, and OTP codes are NEVER read or inspected!
/// </summary>
[Register("io/github/wenhe233/whatamiplaying/Services/MediaSessionAuthService")]
public sealed class MediaSessionAuthService : NotificationListenerService
{
    public override void OnListenerConnected()
    {
        base.OnListenerConnected();
        WaipApplication.InitializeCoreGraph(this);
        WaipApplication.MediaMonitor.RefreshBinding();
    }

    public override void OnListenerDisconnected()
    {
        WaipApplication.MediaMonitor.OnListenerDisconnected();
        base.OnListenerDisconnected();
    }

    public override void OnNotificationPosted(StatusBarNotification? sbn)
    {
        // Intentionally empty: NEVER read StatusBarNotification or Notification.Extras!
    }

    public override void OnNotificationRemoved(StatusBarNotification? sbn)
    {
        // Intentionally empty!
    }
}
