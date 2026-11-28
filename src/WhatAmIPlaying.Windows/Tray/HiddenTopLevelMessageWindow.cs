namespace WhatAmIPlaying.Windows.Tray;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using global::Windows.Win32;
using global::Windows.Win32.Foundation;
using global::Windows.Win32.System.Power;
using global::Windows.Win32.UI.WindowsAndMessaging;

/// <summary>
/// Dedicated STA hidden TOP-LEVEL Win32 message window (HWND.Null parent — NEVER HWND_MESSAGE!).
/// Receives broadcast system messages: WM_POWERBROADCAST (Modern Standby S0ix + S3/S4 + GUID_CONSOLE_DISPLAY_STATE),
/// WM_WTSSESSION_CHANGE (lock/unlock + RDP/console disconnect/connect), WM_SETTINGCHANGE, WM_DPICHANGED,
/// WM_DISPLAYCHANGE, WM_DEVICECHANGE, TaskbarCreated, WAIP_ShowMainWindow, tray callbacks, and opt-in WM_INPUT.
/// </summary>
internal sealed unsafe class HiddenTopLevelMessageWindow : IDisposable
{
    public const uint WmTrayCallback = PInvoke.WM_APP + 0x20;
    private const uint WmInvokeQueue = PInvoke.WM_APP + 0x21;
    private const uint WmShutdownPump = PInvoke.WM_APP + 0x22;

    private const uint PbtApmSuspend = 0x0004;
    private const uint PbtApmResumeSuspend = 0x0007;
    private const uint PbtApmResumeAutomatic = 0x0012;
    private const uint PbtPowerSettingChange = 0x8013;

    private const uint WtsConsoleConnect = 0x1;
    private const uint WtsConsoleDisconnect = 0x2;
    private const uint WtsRemoteConnect = 0x3;
    private const uint WtsRemoteDisconnect = 0x4;
    private const uint WtsSessionLock = 0x7;
    private const uint WtsSessionUnlock = 0x8;

    private const string WindowClassName = "WhatAmIPlaying_HiddenTopLevelHost_v1";

    private static HiddenTopLevelMessageWindow? s_activeInstance;

    private readonly ConcurrentQueue<Action> _pendingActions = new();
    private readonly ManualResetEventSlim _readyEvent = new(false);
    private readonly Thread _pumpThread;

    private HWND _hwnd;
    private uint _wmTaskbarCreated;
    private uint _wmShowMainWindow;
    private HPOWERNOTIFY _suspendNotifyHandle;
    private HPOWERNOTIFY _displayPowerNotifyHandle;
    private bool _wtsRegistered;
    private Exception? _startupException;
    private int _disposed;

    public HiddenTopLevelMessageWindow()
    {
        _pumpThread = new Thread(RunMessagePump)
        {
            Name = "WaipWin32Pump",
            IsBackground = false
        };
        _pumpThread.SetApartmentState(ApartmentState.STA);
        _pumpThread.Start();

        _readyEvent.Wait();
        if (_startupException is not null)
            throw new InvalidOperationException("Failed to initialize hidden Win32 top-level window.", _startupException);
    }

    public HWND Hwnd => _hwnd;
    public uint WmShowMainWindow => _wmShowMainWindow;

    /// <summary>True on PBT_APMSUSPEND; false on PBT_APMRESUMEAUTOMATIC / PBT_APMRESUMESUSPEND.</summary>
    public event Action<bool>? PowerSuspendStateChanged;

    /// <summary>True when console display turns OFF (data == 0); false when ON/dimmed (data != 0).</summary>
    public event Action<bool>? ConsoleDisplayOffChanged;

    /// <summary>True on WTS_SESSION_LOCK / WTS_REMOTE_DISCONNECT / WTS_CONSOLE_DISCONNECT; false on UNLOCK/CONNECT.</summary>
    public event Action<bool>? SessionLockedOrDisconnectedChanged;

    /// <summary>Fired synchronously on pump thread on WM_INPUT with the raw HRAWINPUT LPARAM.</summary>
    public event Action<LPARAM>? RawInputReceived;

    /// <summary>Fired on TaskbarCreated broadcast after explorer.exe restarts.</summary>
    public event Action? TaskbarCreated;

    /// <summary>Fired on WM_SETTINGCHANGE ("ImmersiveColorSet") when system taskbar light/dark theme changes.</summary>
    public event Action? SystemThemeChanged;

    /// <summary>Fired on WM_DPICHANGED or WM_DISPLAYCHANGE.</summary>
    public event Action? DpiOrDisplayChanged;

    /// <summary>Fired on WM_DEVICECHANGE (drive arrival/removal).</summary>
    public event Action? DeviceChanged;

    /// <summary>Fired on parameterless WAIP_ShowMainWindow registered message.</summary>
    public event Action? ShowMainWindowRequested;

    /// <summary>Fired on tray notification callback message (wParam, lParam).</summary>
    public event Action<WPARAM, LPARAM>? TrayCallbackReceived;

    /// <summary>Posts an action to execute asynchronously on the STA Win32 pump thread.</summary>
    public void PostToPumpThread(Action action)
    {
        if (Volatile.Read(ref _disposed) != 0 || _hwnd.IsNull)
            return;

        _pendingActions.Enqueue(action);
        PInvoke.PostMessageW(_hwnd, WmInvokeQueue, default, default);
    }

    /// <summary>Executes an action synchronously on the STA Win32 pump thread.</summary>
    public void InvokeOnPumpThread(Action action)
    {
        if (Volatile.Read(ref _disposed) != 0 || _hwnd.IsNull)
            return;

        if (Environment.CurrentManagedThreadId == _pumpThread.ManagedThreadId)
        {
            action();
            return;
        }

        using var done = new ManualResetEventSlim(false);
        Exception? captured = null;

        _pendingActions.Enqueue(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                done.Set();
            }
        });

        if (!PInvoke.PostMessageW(_hwnd, WmInvokeQueue, default, default))
            return;

        done.Wait();
        if (captured is not null)
            throw new InvalidOperationException("Action on Win32 pump thread failed.", captured);
    }

    private void RunMessagePump()
    {
        s_activeInstance = this;
        HINSTANCE hInstance = (HINSTANCE)PInvoke.GetModuleHandleW((PCWSTR)null).Value;
        bool classRegistered = false;

        try
        {
            fixed (char* pTaskbar = "TaskbarCreated")
                _wmTaskbarCreated = PInvoke.RegisterWindowMessageW(new PCWSTR(pTaskbar));

            fixed (char* pShow = "WAIP_ShowMainWindow")
                _wmShowMainWindow = PInvoke.RegisterWindowMessageW(new PCWSTR(pShow));

            fixed (char* pClassName = WindowClassName)
            fixed (char* pTitle = "WhatAmIPlaying Hidden Host")
            {
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    lpfnWndProc = &StaticWndProc,
                    hInstance = hInstance,
                    lpszClassName = new PCWSTR(pClassName)
                };

                ushort atom = PInvoke.RegisterClassExW(&wc);
                if (atom == 0)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != (int)WIN32_ERROR.ERROR_CLASS_ALREADY_EXISTS)
                        throw new InvalidOperationException($"RegisterClassExW failed with Win32 error {err}.");
                }
                else
                {
                    classRegistered = true;
                }

                // CRITICAL: Hidden TOP-LEVEL window (HWND.Null parent, NO WS_VISIBLE, NEVER HWND_MESSAGE!)
                // so broadcast messages (WM_POWERBROADCAST, WM_WTSSESSION_CHANGE, TaskbarCreated) are delivered reliably.
                _hwnd = PInvoke.CreateWindowExW(
                    WINDOW_EX_STYLE.WS_EX_NOACTIVATE | WINDOW_EX_STYLE.WS_EX_TOOLWINDOW,
                    new PCWSTR(pClassName),
                    new PCWSTR(pTitle),
                    WINDOW_STYLE.WS_OVERLAPPED,
                    0, 0, 0, 0,
                    HWND.Null,
                    HMENU.Null,
                    hInstance,
                    null);

                if (_hwnd.IsNull)
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new InvalidOperationException($"CreateWindowExW failed with Win32 error {err}.");
                }
            }

            _suspendNotifyHandle = PInvoke.RegisterSuspendResumeNotification(
                new HANDLE(_hwnd.Value),
                REGISTER_NOTIFICATION_FLAGS.DEVICE_NOTIFY_WINDOW_HANDLE);

            Guid consoleDisplayGuid = PInvoke.GUID_CONSOLE_DISPLAY_STATE;
            _displayPowerNotifyHandle = PInvoke.RegisterPowerSettingNotification(
                new HANDLE(_hwnd.Value),
                &consoleDisplayGuid,
                REGISTER_NOTIFICATION_FLAGS.DEVICE_NOTIFY_WINDOW_HANDLE);

            _wtsRegistered = PInvoke.WTSRegisterSessionNotification(_hwnd, PInvoke.NOTIFY_FOR_THIS_SESSION);

            _readyEvent.Set();

            MSG msg;
            while (PInvoke.GetMessageW(&msg, HWND.Null, 0, 0) > 0)
            {
                PInvoke.TranslateMessage(&msg);
                PInvoke.DispatchMessageW(&msg);
            }
        }
        catch (Exception ex)
        {
            _startupException = ex;
            _readyEvent.Set();
        }
        finally
        {
            CleanupHandlesOnPumpThread(hInstance, classRegistered);
            if (ReferenceEquals(s_activeInstance, this))
                s_activeInstance = null;
        }
    }

    private void CleanupHandlesOnPumpThread(HINSTANCE hInstance, bool classRegistered)
    {
        if (_wtsRegistered && !_hwnd.IsNull)
        {
            PInvoke.WTSUnRegisterSessionNotification(_hwnd);
            _wtsRegistered = false;
        }

        if (_displayPowerNotifyHandle.Value != 0)
        {
            PInvoke.UnregisterPowerSettingNotification(_displayPowerNotifyHandle);
            _displayPowerNotifyHandle = default;
        }

        if (_suspendNotifyHandle.Value != 0)
        {
            PInvoke.UnregisterSuspendResumeNotification(_suspendNotifyHandle);
            _suspendNotifyHandle = default;
        }

        if (!_hwnd.IsNull)
        {
            PInvoke.DestroyWindow(_hwnd);
            _hwnd = HWND.Null;
        }

        if (classRegistered)
        {
            fixed (char* pClassName = WindowClassName)
            {
                PInvoke.UnregisterClassW(new PCWSTR(pClassName), hInstance);
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static LRESULT StaticWndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        HiddenTopLevelMessageWindow? instance = s_activeInstance;
        if (instance is not null)
        {
            try
            {
                return instance.HandleMessage(hwnd, msg, wParam, lParam);
            }
            catch
            {
                // Never allow managed exceptions to unwind across native Win32 WndProc boundaries.
            }
        }

        return PInvoke.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private LRESULT HandleMessage(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        if (msg == WmInvokeQueue)
        {
            while (_pendingActions.TryDequeue(out Action? action))
            {
                try { action(); } catch { }
            }
            return default;
        }

        if (msg == WmShutdownPump)
        {
            PInvoke.PostQuitMessage(0);
            return default;
        }

        if (msg == WmTrayCallback)
        {
            TrayCallbackReceived?.Invoke(wParam, lParam);
            return default;
        }

        if (_wmTaskbarCreated != 0 && msg == _wmTaskbarCreated)
        {
            TaskbarCreated?.Invoke();
            return default;
        }

        if (_wmShowMainWindow != 0 && msg == _wmShowMainWindow)
        {
            ShowMainWindowRequested?.Invoke();
            return default;
        }

        switch (msg)
        {
            case PInvoke.WM_POWERBROADCAST:
                HandlePowerBroadcast(wParam, lParam);
                return new LRESULT(1);

            case PInvoke.WM_WTSSESSION_CHANGE:
                HandleWtsSessionChange(wParam);
                return default;

            case PInvoke.WM_INPUT:
                RawInputReceived?.Invoke(lParam);
                return default;

            case PInvoke.WM_SETTINGCHANGE:
                if (lParam.Value != 0)
                {
                    string? section = Marshal.PtrToStringUni(lParam.Value);
                    if (string.Equals(section, "ImmersiveColorSet", StringComparison.OrdinalIgnoreCase))
                        SystemThemeChanged?.Invoke();
                }
                else
                {
                    SystemThemeChanged?.Invoke();
                }
                return default;

            case PInvoke.WM_DPICHANGED:
            case PInvoke.WM_DISPLAYCHANGE:
                DpiOrDisplayChanged?.Invoke();
                return default;

            case PInvoke.WM_DEVICECHANGE:
                DeviceChanged?.Invoke();
                return new LRESULT(1);

            case PInvoke.WM_DESTROY:
                PInvoke.PostQuitMessage(0);
                return default;

            default:
                return PInvoke.DefWindowProcW(hwnd, msg, wParam, lParam);
        }
    }

    private void HandlePowerBroadcast(WPARAM wParam, LPARAM lParam)
    {
        uint evt = (uint)wParam.Value;
        switch (evt)
        {
            case PbtApmSuspend:
                PowerSuspendStateChanged?.Invoke(true);
                break;

            case PbtApmResumeAutomatic:
            case PbtApmResumeSuspend:
                PowerSuspendStateChanged?.Invoke(false);
                break;

            case PbtPowerSettingChange:
                if (lParam.Value != 0)
                {
                    POWERBROADCAST_SETTING* setting = (POWERBROADCAST_SETTING*)lParam.Value;
                    if (setting->PowerSetting == PInvoke.GUID_CONSOLE_DISPLAY_STATE && setting->DataLength >= sizeof(uint))
                    {
                        uint displayState = *(uint*)&setting->Data;
                        // 0 = Off, 1 = On, 2 = Dimmed
                        ConsoleDisplayOffChanged?.Invoke(displayState == 0);
                    }
                }
                break;
        }
    }

    private void HandleWtsSessionChange(WPARAM wParam)
    {
        uint evt = (uint)wParam.Value;
        switch (evt)
        {
            case WtsSessionLock:
            case WtsRemoteDisconnect:
            case WtsConsoleDisconnect:
                SessionLockedOrDisconnectedChanged?.Invoke(true);
                break;

            case WtsSessionUnlock:
            case WtsRemoteConnect:
            case WtsConsoleConnect:
                SessionLockedOrDisconnectedChanged?.Invoke(false);
                break;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (!_hwnd.IsNull)
        {
            PInvoke.PostMessageW(_hwnd, WmShutdownPump, default, default);
        }

        if (_pumpThread.IsAlive && Environment.CurrentManagedThreadId != _pumpThread.ManagedThreadId)
        {
            _pumpThread.Join(TimeSpan.FromSeconds(3));
        }

        _readyEvent.Dispose();
    }
}
