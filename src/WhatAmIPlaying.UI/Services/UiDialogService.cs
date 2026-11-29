namespace WhatAmIPlaying.UI.Services;

using Avalonia.Controls;
using Irihi.Avalonia.Shared.Contracts;
using Ursa.Common;
using Ursa.Controls;
using Ursa.Controls.Options;

/// <summary>
/// 100% reflection-free dialog &amp; drawer coordinator targeting MainShellView's embedded OverlayDialogHost.
/// Always passes explicit Control instances (new ...View()) to OverlayDialog and Drawer for NativeAOT safety.
/// Disables Ursa's overlapping PART_CloseButton/PART_TitleArea and outer ScrollViewer via StyleClass so each
/// drawer/modal owns its own 3-row header/scroll/footer layout with zero overflow or click swallowing.
/// Tracks active IDialogContext overlays so Android back navigation cleanly dismisses the topmost modal/drawer ([P1-3]).
/// </summary>
public sealed class UiDialogService
{
    public const string HostId = "WaipMainHost";
    public const string DrawerStyleClass = "WaipDrawer";
    public const string DialogStyleClass = "WaipDialog";

    private readonly Lock _activeDialogsLock = new();
    private readonly List<IDialogContext> _activeDialogs = [];

    public bool HasActiveDialog
    {
        get
        {
            lock (_activeDialogsLock)
                return _activeDialogs.Count > 0;
        }
    }

    public bool TryCloseTopMost()
    {
        IDialogContext? top = null;
        lock (_activeDialogsLock)
        {
            if (_activeDialogs.Count > 0)
                top = _activeDialogs[^1];
        }

        if (top is null)
            return false;

        top.Close();
        return true;
    }

    internal void RegisterActiveDialog(IDialogContext context)
    {
        lock (_activeDialogsLock)
            _activeDialogs.Add(context);
    }

    internal void UnregisterActiveDialog(IDialogContext context)
    {
        lock (_activeDialogsLock)
            _activeDialogs.Remove(context);
    }

    public async Task<TResult?> ShowDrawerAsync<TResult>(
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

        IDialogContext? ctx = viewModel as IDialogContext;
        if (ctx is not null)
            RegisterActiveDialog(ctx);

        try
        {
            return await Drawer.ShowCustomModal<TResult?>(view, viewModel, HostId, options);
        }
        finally
        {
            if (ctx is not null)
                UnregisterActiveDialog(ctx);
        }
    }

    public async Task<TResult?> ShowModalAsync<TResult>(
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

        IDialogContext? ctx = viewModel as IDialogContext;
        if (ctx is not null)
            RegisterActiveDialog(ctx);

        try
        {
            return await OverlayDialog.ShowCustomModal<TResult?>(view, viewModel, HostId, options);
        }
        finally
        {
            if (ctx is not null)
                UnregisterActiveDialog(ctx);
        }
    }
}
