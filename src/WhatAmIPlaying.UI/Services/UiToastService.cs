namespace WhatAmIPlaying.UI.Services;

using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using Ursa.Controls;

/// <summary>
/// Detach-safe facade over Ursa WindowToastManager.
/// Bound to TopLevel in MainShellView.OnAttachedToVisualTree and cleared in OnDetachedFromVisualTree
/// so Android MainActivity.OnDestroy() (MainView = null) never leaks a stale VisualLayerManager.
/// Caps simultaneous toasts at MaxItems = 2 with concise 2.5s auto-dismiss.
/// </summary>
public sealed class UiToastService
{
    private static readonly TimeSpan DefaultExpiration = TimeSpan.FromMilliseconds(2500);

    private WindowToastManager? _manager;

    public void Attach(TopLevel? topLevel)
    {
        if (topLevel is null)
        {
            _manager = null;
            return;
        }

        _manager = new WindowToastManager(topLevel)
        {
            MaxItems = 2
        };
    }

    public void Detach()
    {
        _manager = null;
    }

    public void ShowInfo(string message) => Show(message, NotificationType.Information);
    public void ShowSuccess(string message) => Show(message, NotificationType.Success);
    public void ShowWarning(string message) => Show(message, NotificationType.Warning);
    public void ShowError(string message) => Show(message, NotificationType.Error);

    public void Show(string message, NotificationType type = NotificationType.Information, TimeSpan? expiration = null)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        if (Dispatcher.UIThread.CheckAccess())
        {
            ShowCore(message, type, expiration);
        }
        else
        {
            Dispatcher.UIThread.Post(() => ShowCore(message, type, expiration));
        }
    }

    private void ShowCore(string message, NotificationType type, TimeSpan? expiration)
    {
        WindowToastManager? mgr = _manager;
        if (mgr is null)
            return;

        mgr.Show(new Toast(message, type, expiration ?? DefaultExpiration, showClose: true));
    }
}
