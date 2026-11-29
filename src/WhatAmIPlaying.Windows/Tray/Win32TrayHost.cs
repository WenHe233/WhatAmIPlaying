namespace WhatAmIPlaying.Windows.Tray;

using System.Runtime.InteropServices;
using Microsoft.Win32;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using global::Windows.Win32;
using global::Windows.Win32.Foundation;
using global::Windows.Win32.UI.Shell;
using global::Windows.Win32.UI.WindowsAndMessaging;

/// <summary>
/// DPI- &amp; theme-aware Win32 Shell_NotifyIconW system tray host running strictly on the hidden top-level STA pump thread.
/// Supports all 8 PresenceVisualState badges, Win11 dark-mode context menus (uxtheme 135/136 guarded),
/// TaskbarCreated recovery, and single-episode NIF_INFO auth expiration alerts ([P1-1], [P2-4]).
/// </summary>
internal sealed unsafe class Win32TrayHost : IDisposable
{
    private const uint TrayIconId = 1;
    private const uint NotifyIconVersion4 = 4;

    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmContextMenu = 0x007B;
    private const uint NinBalloonUserClick = 0x0405;
    private const uint NinSelect = 0x0400;

    private const uint CmdAuthSignIn = 1001;
    private const uint CmdOpenUi = 1002;
    private const uint CmdLiveInspector = 1003;
    private const uint CmdPause15m = 1010;
    private const uint CmdPause1h = 1011;
    private const uint CmdPauseIndefinite = 1012;
    private const uint CmdPauseResume = 1013;
    private const uint CmdForceClear = 1014;
    private const uint CmdExit = 1099;

    private readonly HiddenTopLevelMessageWindow _window;
    private readonly Action<string?> _onOpenUiRequested;
    private readonly Action<TimeSpan?, bool> _onPrivacyPauseRequested;
    private readonly Action _onForceClearRequested;
    private readonly Action _onExitRequested;

    private DashboardSnapshot? _latestSnapshot;
    private PresenceVisualState _currentState = PresenceVisualState.Disconnected;
    private HICON _currentIcon;
    private bool _iconAdded;
    private bool _authBalloonShownForEpisode;
    private int _disposed;

    public Win32TrayHost(
        HiddenTopLevelMessageWindow window,
        Action<string?> onOpenUiRequested,
        Action<TimeSpan?, bool> onPrivacyPauseRequested,
        Action onForceClearRequested,
        Action onExitRequested)
    {
        _window = window;
        _onOpenUiRequested = onOpenUiRequested;
        _onPrivacyPauseRequested = onPrivacyPauseRequested;
        _onForceClearRequested = onForceClearRequested;
        _onExitRequested = onExitRequested;

        _window.TrayCallbackReceived += OnTrayCallback;
        _window.TaskbarCreated += OnTaskbarCreated;
        _window.SystemThemeChanged += OnThemeOrDpiChanged;
        _window.DpiOrDisplayChanged += OnThemeOrDpiChanged;

        _window.InvokeOnPumpThread(() =>
        {
            TryEnableDarkModeMenus();
            AddOrUpdateIconLocked(forceAdd: true);
        });
    }

    public void UpdateSnapshot(DashboardSnapshot snapshot)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        _window.PostToPumpThread(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            _latestSnapshot = snapshot;
            bool stateChanged = _currentState != snapshot.VisualState;
            _currentState = snapshot.VisualState;

            if (snapshot.VisualState != PresenceVisualState.AuthExpired && snapshot.SignedInAccount is not null)
                _authBalloonShownForEpisode = false;

            AddOrUpdateIconLocked(forceAdd: !_iconAdded, recreateIcon: stateChanged);

            if (snapshot.VisualState == PresenceVisualState.AuthExpired)
                ShowAuthAlertBalloonOnceLocked("Steam sign-in expired — click to sign in again.");
        });
    }

    public void NotifyUrgentAlert(string alertCode)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        _window.PostToPumpThread(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            string message = alertCode switch
            {
                "CREDENTIAL_CORRUPTED" => "Saved Steam credentials could not be read — click to sign in again.",
                "SESSION_REPLACED_LOOP" => "Steam session was replaced repeatedly — click to inspect or re-sign in.",
                _ => "Steam sign-in expired — click to sign in again."
            };
            ShowAuthAlertBalloonOnceLocked(message);
        });
    }

    private void OnTaskbarCreated()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        _iconAdded = false;
        AddOrUpdateIconLocked(forceAdd: true, recreateIcon: true);
    }

    private void OnThemeOrDpiChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        TryEnableDarkModeMenus();
        AddOrUpdateIconLocked(forceAdd: !_iconAdded, recreateIcon: true);
    }

    private void OnTrayCallback(WPARAM wParam, LPARAM lParam)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        uint evt = unchecked((uint)(lParam.Value & 0xFFFF));
        switch (evt)
        {
            case WmLButtonDblClk:
            case NinSelect:
                _onOpenUiRequested(null);
                break;

            case WmRButtonUp:
            case WmContextMenu:
                ShowContextMenuOnPumpThread();
                break;

            case NinBalloonUserClick:
                _onOpenUiRequested("login");
                break;
        }
    }

    private void AddOrUpdateIconLocked(bool forceAdd, bool recreateIcon = false)
    {
        if (_window.Hwnd.IsNull)
            return;

        if (_currentIcon.IsNull || recreateIcon)
        {
            uint dpi = PInvoke.GetDpiForWindow(_window.Hwnd);
            if (dpi == 0)
                dpi = 96;

            int iconSize = PInvoke.GetSystemMetricsForDpi(SYSTEM_METRICS_INDEX.SM_CXSMICON, dpi);
            if (iconSize <= 0)
                iconSize = 16;

            bool isLightTaskbar = ReadSystemUsesLightTheme();
            HICON nextIcon = TrayIconGenerator.CreateStateIcon(_currentState, iconSize, isLightTaskbar);
            if (!nextIcon.IsNull)
            {
                HICON old = _currentIcon;
                _currentIcon = nextIcon;
                if (!old.IsNull)
                    PInvoke.DestroyIcon(old);
            }
        }

        NOTIFYICONDATAW nid = default;
        nid.cbSize = (uint)sizeof(NOTIFYICONDATAW);
        nid.hWnd = _window.Hwnd;
        nid.uID = TrayIconId;
        nid.uCallbackMessage = HiddenTopLevelMessageWindow.WmTrayCallback;
        nid.hIcon = _currentIcon;
        nid.uFlags = NOTIFY_ICON_DATA_FLAGS.NIF_MESSAGE
                     | NOTIFY_ICON_DATA_FLAGS.NIF_ICON
                     | NOTIFY_ICON_DATA_FLAGS.NIF_TIP
                     | NOTIFY_ICON_DATA_FLAGS.NIF_SHOWTIP;

        WriteFixedString(nid.szTip.AsSpan(), BuildTooltipText(_latestSnapshot, _currentState));

        if (forceAdd || !_iconAdded)
        {
            if (PInvoke.Shell_NotifyIconW(NOTIFY_ICON_MESSAGE.NIM_ADD, &nid))
            {
                _iconAdded = true;
                nid.Anonymous.uVersion = NotifyIconVersion4;
                PInvoke.Shell_NotifyIconW(NOTIFY_ICON_MESSAGE.NIM_SETVERSION, &nid);
            }
        }
        else
        {
            PInvoke.Shell_NotifyIconW(NOTIFY_ICON_MESSAGE.NIM_MODIFY, &nid);
        }
    }

    private void ShowAuthAlertBalloonOnceLocked(string message)
    {
        if (_authBalloonShownForEpisode || !_iconAdded || _window.Hwnd.IsNull)
            return;

        _authBalloonShownForEpisode = true;

        NOTIFYICONDATAW nid = default;
        nid.cbSize = (uint)sizeof(NOTIFYICONDATAW);
        nid.hWnd = _window.Hwnd;
        nid.uID = TrayIconId;
        nid.uFlags = NOTIFY_ICON_DATA_FLAGS.NIF_INFO;
        nid.dwInfoFlags = NOTIFY_ICON_INFOTIP_FLAGS.NIIF_WARNING | NOTIFY_ICON_INFOTIP_FLAGS.NIIF_RESPECT_QUIET_TIME;

        WriteFixedString(nid.szInfoTitle.AsSpan(), "WhatAmIPlaying");
        WriteFixedString(nid.szInfo.AsSpan(), message);

        PInvoke.Shell_NotifyIconW(NOTIFY_ICON_MESSAGE.NIM_MODIFY, &nid);
    }

    private void ShowContextMenuOnPumpThread()
    {
        HMENU hMenu = PInvoke.CreatePopupMenu();
        HMENU hPauseSubMenu = PInvoke.CreatePopupMenu();
        if (hMenu.IsNull || hPauseSubMenu.IsNull)
        {
            if (!hMenu.IsNull) PInvoke.DestroyMenu(hMenu);
            if (!hPauseSubMenu.IsNull) PInvoke.DestroyMenu(hPauseSubMenu);
            return;
        }

        try
        {
            bool isPaused = _latestSnapshot?.PrivacyPause.IsPaused == true;
            if (_currentState == PresenceVisualState.AuthExpired)
            {
                AppendTextItem(hMenu, CmdAuthSignIn, "⚠ Steam sign-in expired — Sign in...", MENU_ITEM_FLAGS.MF_STRING);
                PInvoke.AppendMenuW(hMenu, MENU_ITEM_FLAGS.MF_SEPARATOR, 0, default);
            }

            AppendTextItem(hMenu, 0, BuildStatusHeaderText(_latestSnapshot, _currentState), MENU_ITEM_FLAGS.MF_STRING | MENU_ITEM_FLAGS.MF_GRAYED);
            PInvoke.AppendMenuW(hMenu, MENU_ITEM_FLAGS.MF_SEPARATOR, 0, default);

            AppendDefaultTextItem(hMenu, CmdOpenUi, "Open WhatAmIPlaying...");
            AppendTextItem(hMenu, CmdLiveInspector, "Why isn't my game showing? (Live Inspector)", MENU_ITEM_FLAGS.MF_STRING);

            AppendTextItem(hPauseSubMenu, CmdPause15m, "15 minutes", MENU_ITEM_FLAGS.MF_STRING);
            AppendTextItem(hPauseSubMenu, CmdPause1h, "1 hour", MENU_ITEM_FLAGS.MF_STRING);
            AppendTextItem(hPauseSubMenu, CmdPauseIndefinite, "Until resumed", MENU_ITEM_FLAGS.MF_STRING);
            if (isPaused)
            {
                PInvoke.AppendMenuW(hPauseSubMenu, MENU_ITEM_FLAGS.MF_SEPARATOR, 0, default);
                AppendTextItem(hPauseSubMenu, CmdPauseResume, "Resume presence reporting", MENU_ITEM_FLAGS.MF_STRING);
            }
            PInvoke.AppendMenuW(hPauseSubMenu, MENU_ITEM_FLAGS.MF_SEPARATOR, 0, default);
            AppendTextItem(hPauseSubMenu, CmdForceClear, "Clear status now", MENU_ITEM_FLAGS.MF_STRING);

            fixed (char* pPauseLabel = "Privacy Pause")
            {
                PInvoke.AppendMenuW(hMenu, MENU_ITEM_FLAGS.MF_POPUP, (nuint)hPauseSubMenu.Value, new PCWSTR(pPauseLabel));
            }

            PInvoke.AppendMenuW(hMenu, MENU_ITEM_FLAGS.MF_SEPARATOR, 0, default);
            AppendTextItem(hMenu, CmdExit, "Exit WhatAmIPlaying", MENU_ITEM_FLAGS.MF_STRING);

            System.Drawing.Point cursorPos;
            PInvoke.GetCursorPos(&cursorPos);
            PInvoke.SetForegroundWindow(_window.Hwnd);

            BOOL selected = PInvoke.TrackPopupMenuEx(
                hMenu,
                (uint)(TRACK_POPUP_MENU_FLAGS.TPM_RIGHTBUTTON | TRACK_POPUP_MENU_FLAGS.TPM_RETURNCMD | TRACK_POPUP_MENU_FLAGS.TPM_NONOTIFY),
                cursorPos.X,
                cursorPos.Y,
                _window.Hwnd,
                null);

            // Standard Win32 pattern so clicking outside dismisses cleanly on subsequent opens
            PInvoke.PostMessageW(_window.Hwnd, PInvoke.WM_NULL, default, default);

            uint cmd = unchecked((uint)selected.Value);
            DispatchMenuCommand(cmd);
        }
        finally
        {
            PInvoke.DestroyMenu(hPauseSubMenu);
            PInvoke.DestroyMenu(hMenu);
        }
    }

    private void DispatchMenuCommand(uint cmd)
    {
        switch (cmd)
        {
            case CmdAuthSignIn:
                _onOpenUiRequested("login");
                break;
            case CmdOpenUi:
                _onOpenUiRequested(null);
                break;
            case CmdLiveInspector:
                _onOpenUiRequested("inspector");
                break;
            case CmdPause15m:
                _onPrivacyPauseRequested(TimeSpan.FromMinutes(15), true);
                break;
            case CmdPause1h:
                _onPrivacyPauseRequested(TimeSpan.FromHours(1), true);
                break;
            case CmdPauseIndefinite:
                _onPrivacyPauseRequested(null, true);
                break;
            case CmdPauseResume:
                _onPrivacyPauseRequested(null, false);
                break;
            case CmdForceClear:
                _onForceClearRequested();
                break;
            case CmdExit:
                _onExitRequested();
                break;
        }
    }

    private static void AppendTextItem(HMENU menu, uint id, string text, MENU_ITEM_FLAGS flags)
    {
        fixed (char* pText = text)
        {
            PInvoke.AppendMenuW(menu, flags, id, new PCWSTR(pText));
        }
    }

    private static void AppendDefaultTextItem(HMENU menu, uint id, string text)
    {
        fixed (char* pText = text)
        {
            var mii = new MENUITEMINFOW
            {
                cbSize = (uint)sizeof(MENUITEMINFOW),
                fMask = MENU_ITEM_MASK.MIIM_ID | MENU_ITEM_MASK.MIIM_STRING | MENU_ITEM_MASK.MIIM_STATE,
                fState = MENU_ITEM_STATE.MFS_DEFAULT,
                wID = id,
                dwTypeData = new PWSTR(pText)
            };
            PInvoke.InsertMenuItemW(menu, uint.MaxValue, true, &mii);
        }
    }

    private static string BuildStatusHeaderText(DashboardSnapshot? snap, PresenceVisualState state)
    {
        if (snap is null)
            return "WhatAmIPlaying — Starting...";

        return state switch
        {
            PresenceVisualState.Playing => $"Playing: {Truncate(snap.ActiveBroadcastText ?? "Game", 48)}",
            PresenceVisualState.Listening => $"Listening: {Truncate(snap.ActiveBroadcastText ?? "Music", 48)}",
            PresenceVisualState.YieldedRealGame => "Yielded to Real Steam Game",
            PresenceVisualState.YieldedToPeer => snap.LiveMatch.YieldedPeerPlatform is { } p
                ? $"Yielded to {p}"
                : "Yielded to another device",
            PresenceVisualState.PrivacyPaused => "Privacy Pause active",
            PresenceVisualState.Reconnecting => "Reconnecting to Steam...",
            PresenceVisualState.AuthExpired => "Steam sign-in expired",
            PresenceVisualState.Disconnected => !snap.IsDaemonRunning
                ? "Stopped"
                : snap.SignedInAccount is null
                    ? "Not signed in"
                    : snap.LiveMatch.IsStandbySleeping
                        ? "Standby sleeping"
                        : "Connecting to Steam...",
            _ => snap.SignedInAccount is not null && snap.IsSteamConnected ? "Connected (Idle)" : "Not signed in"
        };
    }

    private static string BuildTooltipText(DashboardSnapshot? snap, PresenceVisualState state)
    {
        string header = BuildStatusHeaderText(snap, state);
        return Truncate($"WhatAmIPlaying\n{header}", 126);
    }

    private static string Truncate(string value, int maxLen)
        => value.Length <= maxLen ? value : string.Concat(value.AsSpan(0, maxLen - 1), "…");

    private static void WriteFixedString(Span<char> dest, string value)
    {
        dest.Clear();
        int copyLen = Math.Min(value.Length, dest.Length - 1);
        value.AsSpan(0, copyLen).CopyTo(dest);
    }

    private static bool ReadSystemUsesLightTheme()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                writable: false);
            if (key?.GetValue("SystemUsesLightTheme") is int val)
                return val != 0;
        }
        catch
        {
        }
        return false;
    }

    /// <summary>
    /// Guarded Win11 dark-mode context menu initialization via uxtheme.dll ordinals 135 &amp; 136
    /// loaded strictly from System32 (DLL side-loading safe, gracefully ignored on unsupported builds).
    /// </summary>
    private static void TryEnableDarkModeMenus()
    {
        try
        {
            if (!NativeLibrary.TryLoad("uxtheme.dll", typeof(Win32TrayHost).Assembly, DllImportSearchPath.System32, out nint uxtheme))
                return;

            try
            {
                // Ordinal 135: PreferredAppMode SetPreferredAppMode(PreferredAppMode appMode); 1 = AllowDark
                if (NativeLibrary.TryGetExport(uxtheme, "#135", out nint pSetPreferredAppMode))
                {
                    var setMode = (delegate* unmanaged[Stdcall]<int, int>)pSetPreferredAppMode;
                    _ = setMode(1);
                }

                // Ordinal 136: void FlushMenuThemes()
                if (NativeLibrary.TryGetExport(uxtheme, "#136", out nint pFlushMenuThemes))
                {
                    var flush = (delegate* unmanaged[Stdcall]<void>)pFlushMenuThemes;
                    flush();
                }
            }
            finally
            {
                NativeLibrary.Free(uxtheme);
            }
        }
        catch
        {
            // Gracefully ignore undocumented uxtheme ordinal failures on older/custom Windows builds.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _window.TrayCallbackReceived -= OnTrayCallback;
        _window.TaskbarCreated -= OnTaskbarCreated;
        _window.SystemThemeChanged -= OnThemeOrDpiChanged;
        _window.DpiOrDisplayChanged -= OnThemeOrDpiChanged;

        try
        {
            _window.InvokeOnPumpThread(() =>
            {
                if (_iconAdded && !_window.Hwnd.IsNull)
                {
                    NOTIFYICONDATAW nid = default;
                    nid.cbSize = (uint)sizeof(NOTIFYICONDATAW);
                    nid.hWnd = _window.Hwnd;
                    nid.uID = TrayIconId;
                    PInvoke.Shell_NotifyIconW(NOTIFY_ICON_MESSAGE.NIM_DELETE, &nid);
                    _iconAdded = false;
                }

                if (!_currentIcon.IsNull)
                {
                    PInvoke.DestroyIcon(_currentIcon);
                    _currentIcon = HICON.Null;
                }
            });
        }
        catch
        {
        }
    }
}
