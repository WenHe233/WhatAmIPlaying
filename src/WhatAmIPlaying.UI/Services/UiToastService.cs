namespace WhatAmIPlaying.UI.Services;

using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using Ursa.Controls;

/// <summary>
/// Detach-safe facade over Ursa WindowToastManager.
/// Bound to TopLevel in MainShellView.OnAttachedToVisualTree and cleared in OnDetachedFromVisualTree
/// so Android MainActivity.OnDestroy() (MainView = null) never leaks a stale VisualLayerManager.
/// </summary>
public sealed class UiToastService
{
    private WindowToastManager? _manager;

    public void Attach(TopLevel? topLevel)
    {
        _manager = topLevel is not null ? new WindowToastManager(topLevel) : null;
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

        mgr.Show(new Toast(message, type, expiration ?? TimeSpan.FromSeconds(3), showClose: true));
    }
}
