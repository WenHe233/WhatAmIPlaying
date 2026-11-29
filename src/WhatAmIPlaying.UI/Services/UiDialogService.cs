namespace WhatAmIPlaying.UI.Services;

using Avalonia.Controls;
using Ursa.Common;
using Ursa.Controls;
using Ursa.Controls.Options;

/// <summary>
/// 100% reflection-free dialog &amp; drawer coordinator targeting MainShellView's embedded OverlayDialogHost.
/// Always passes explicit Control instances (new ...View()) to OverlayDialog and Drawer for NativeAOT safety.
/// Disables Ursa's overlapping PART_CloseButton/PART_TitleArea and outer ScrollViewer via StyleClass so each
/// drawer/modal owns its own 3-row header/scroll/footer layout with zero overflow or click swallowing.
/// </summary>
public sealed class UiDialogService
{
    public const string HostId = "WaipMainHost";
    public const string DrawerStyleClass = "WaipDrawer";
    public const string DialogStyleClass = "WaipDialog";

    public Task<TResult?> ShowDrawerAsync<TResult>(
        Control view,
        object viewModel,
        string? title = null,
        bool isCompactViewport = false,
        bool canLightDismiss = true)
    {
        var options = new DrawerOptions
        {
            Position = isCompactViewport ? Position.Bottom : Position.Right,
            CanLightDismiss = canLightDismiss,
            IsCloseButtonVisible = false,
            StyleClass = DrawerStyleClass,
            Title = title,
            MaxWidth = isCompactViewport ? null : 520,
            MinWidth = isCompactViewport ? null : 380,
            MaxHeight = isCompactViewport ? 640 : null
        };

        return Drawer.ShowCustomModal<TResult?>(view, viewModel, HostId, options);
    }

    public Task<TResult?> ShowModalAsync<TResult>(
        Control view,
        object viewModel,
        string? title = null,
        bool canLightDismiss = true)
    {
        var options = new OverlayDialogOptions
        {
            Title = title,
            CanLightDismiss = canLightDismiss,
            IsCloseButtonVisible = false,
            StyleClass = DialogStyleClass,
            Buttons = DialogButton.None,
            Mode = DialogMode.None
        };

        return OverlayDialog.ShowCustomModal<TResult?>(view, viewModel, HostId, options);
    }
}
