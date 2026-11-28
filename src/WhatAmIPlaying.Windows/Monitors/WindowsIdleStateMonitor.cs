namespace WhatAmIPlaying.Windows.Monitors;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Windows.Tray;
using global::Windows.Win32;
using global::Windows.Win32.Devices.HumanInterfaceDevice;
using global::Windows.Win32.Foundation;
using global::Windows.Win32.UI.Input;
using global::Windows.Win32.UI.Input.KeyboardAndMouse;

/// <summary>
/// 4-layer zero-admin Windows AFK, Power &amp; WTS Session monitor implementing <see cref="IIdleStateMonitor"/>.
/// - Layer 1: Rollover-safe GetLastInputInfo (unsigned 32-bit delta + monotonic TimeProvider).
/// - Layer 2: Deadzoned XInputGetState (xinput1_4.dll via System32, polled at 1.5s when KB/M idle &gt; 15s).
/// - Layer 3: Opt-in OFF-by-default 1 Hz throttled RIDEV_INPUTSINK (UsagePage 0x01, Usage 0x04/0x05 ONLY — NEVER KB/mouse!)
///   parsed with HidP_GetUsages + HidP_GetUsageValue (hid.dll System32), immune to DualSense IMU/gyro noise.
/// - Power/Session ([P1-6]): PBT_APMSUSPEND -&gt; SystemSuspending; WTS lock/remote/console disconnect -&gt; SessionLocked;
///   GUID_CONSOLE_DISPLAY_STATE==0 strictly gated on IdleDuration &gt; 30s (Sunshine/Moonlight safe!).
/// - Fullscreen &amp; Audio grace: respects WindowsAfkMinutes (5m), WindowsFullscreenAfkMinutes (15m), and foreground audio exemption.
/// </summary>
internal sealed unsafe class WindowsIdleStateMonitor : IIdleStateMonitor, IDisposable
{
    private const ushort HidUsagePageGenericDesktop = 0x01;
    private const ushort HidUsageJoystick = 0x04;
    private const ushort HidUsageGamepad = 0x05;
    private const ushort HidUsageX = 0x30;
    private const ushort HidUsageY = 0x31;
    private const ushort HidUsageZ = 0x32;
    private const ushort HidUsageRx = 0x33;
    private const ushort HidUsageRy = 0x34;
    private const ushort HidUsageRz = 0x35;

    private const byte TriggerDeadzoneDelta = 15;
    private const int ThumbstickDeadzoneDelta = 4000;
    private const double HidAxisDeltaFraction = 0.12;
    private static readonly TimeSpan DisplayOffIdleGate = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan XInputActivationThreshold = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan XInputPollInterval = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan RawInputThrottleInterval = TimeSpan.FromSeconds(1);

    private readonly HiddenTopLevelMessageWindow _messageWindow;
    private readonly TimeProvider _time;
    private readonly Func<AppConfig> _appConfigProvider;
    private readonly Func<bool> _isForegroundFullscreen;
    private readonly Func<bool> _isForegroundAudioActive;

    private readonly Channel<IdleState> _idleChannel = Channel.CreateBounded<IdleState>(
        new BoundedChannelOptions(8)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private readonly AutoResetEvent _signal = new(false);
    private readonly Lock _hidLock = new();
    private readonly Dictionary<nint, HidDeviceBaseline> _hidBaselines = new();

    private readonly XInputGamepadState[] _lastXInputStates = new XInputGamepadState[4];
    private readonly bool[] _hasLastXInput = new bool[4];

    private nint _xinputLibraryHandle;
    private delegate* unmanaged[Stdcall]<uint, XInputStateNative*, uint> _xinputGetStateFn;

    private volatile bool _isSystemSuspending;
    private volatile bool _isSessionLockedOrDisconnected;
    private volatile bool _isConsoleDisplayOff;
    private volatile bool _rawInputEnabled;

    private long _lastControllerOrHidInputTs;
    private long _lastXInputPollTs;
    private long _lastRawInputProcessedTs;

    private IdleReason _currentReason = IdleReason.Active;
    private long _currentIdleDurationTicks;
    private int _disposed;

    public event Action? IdleStateChanged;

    public WindowsIdleStateMonitor(
        HiddenTopLevelMessageWindow messageWindow,
        TimeProvider time,
        Func<AppConfig> appConfigProvider,
        Func<bool> isForegroundFullscreen,
        Func<bool> isForegroundAudioActive)
    {
        _messageWindow = messageWindow;
        _time = time;
        _appConfigProvider = appConfigProvider;
        _isForegroundFullscreen = isForegroundFullscreen;
        _isForegroundAudioActive = isForegroundAudioActive;
        _lastControllerOrHidInputTs = time.GetTimestamp();

        TryLoadXInput();

        _messageWindow.PowerSuspendStateChanged += OnPowerSuspendChanged;
        _messageWindow.ConsoleDisplayOffChanged += OnConsoleDisplayOffChanged;
        _messageWindow.SessionLockedOrDisconnectedChanged += OnSessionLockedChanged;
        _messageWindow.RawInputReceived += OnRawInputMessage;
    }

    public (IdleReason Reason, TimeSpan IdleDuration) GetCurrentState()
        => (_currentReason, TimeSpan.FromTicks(Volatile.Read(ref _currentIdleDurationTicks)));

    /// <summary>
    /// Dynamically registers or unregisters Layer 3 RIDEV_INPUTSINK (Usage 0x04/0x05 ONLY).
    /// OFF by default ([P1-5]).
    /// </summary>
    public void SetRawInputHidEnabled(bool enabled)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (_rawInputEnabled == enabled)
            return;

        _rawInputEnabled = enabled;
        _messageWindow.PostToPumpThread(() => ApplyRawInputRegistrationOnPumpThread(enabled));
    }

    public async IAsyncEnumerable<IdleState> WatchAsync([EnumeratorCancellation] CancellationToken ct)
    {
        IdleState initial = EvaluateIdleState();
        UpdateCachedState(initial);
        yield return initial;

        Task loopTask = Task.Run(() => RunMonitorLoop(initial, ct), CancellationToken.None);
        try
        {
            await foreach (IdleState state in _idleChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return state;
            }
        }
        finally
        {
            _signal.Set();
            try { await loopTask.ConfigureAwait(false); } catch { }
        }
    }

    private void RunMonitorLoop(IdleState lastEmitted, CancellationToken ct)
    {
        WaitHandle[] waitHandles = [_signal, ct.WaitHandle];
        IdleState previous = lastEmitted;

        while (!ct.IsCancellationRequested)
        {
            int signaled = WaitHandle.WaitAny(waitHandles, 1000);
            if (signaled == 1 || ct.IsCancellationRequested)
                break;

            IdleState current = EvaluateIdleState();
            UpdateCachedState(current);

            bool reasonChanged = current.Reason != previous.Reason || current.IsIdle != previous.IsIdle;
            bool significantDurationDelta = Math.Abs((current.IdleDuration - previous.IdleDuration).TotalSeconds) >= 5.0;

            if (reasonChanged || significantDurationDelta)
            {
                previous = current;
                _idleChannel.Writer.TryWrite(current);
                if (reasonChanged)
                    IdleStateChanged?.Invoke();
            }
        }
    }

    private void UpdateCachedState(IdleState state)
    {
        _currentReason = state.Reason;
        Volatile.Write(ref _currentIdleDurationTicks, state.IdleDuration.Ticks);
    }

    private IdleState EvaluateIdleState()
    {
        long nowTs = _time.GetTimestamp();

        if (_isSystemSuspending)
            return new IdleState(true, IdleReason.SystemSuspending, TimeSpan.Zero, nowTs);

        if (_isSessionLockedOrDisconnected)
            return new IdleState(true, IdleReason.SessionLocked, TimeSpan.Zero, nowTs);

        // Layer 1: Rollover-safe unsigned 32-bit delta via GetLastInputInfo
        TimeSpan kbMouseIdle = ReadKbMouseIdleDuration();

        // Layer 2: Poll XInput at 1.5s only when KB/M idle > 15s
        if (kbMouseIdle > XInputActivationThreshold && _xinputGetStateFn is not null)
        {
            if (_time.GetElapsedTime(_lastXInputPollTs, nowTs) >= XInputPollInterval)
            {
                _lastXInputPollTs = nowTs;
                if (PollXInputActivity())
                    Volatile.Write(ref _lastControllerOrHidInputTs, nowTs);
            }
        }

        // Combined monotonic idle duration across Layer 1, 2, 3
        long lastCtrlTs = Volatile.Read(ref _lastControllerOrHidInputTs);
        TimeSpan ctrlIdle = _time.GetElapsedTime(lastCtrlTs, nowTs);
        TimeSpan effectiveIdle = ctrlIdle < kbMouseIdle ? ctrlIdle : kbMouseIdle;
        if (effectiveIdle < TimeSpan.Zero)
            effectiveIdle = TimeSpan.Zero;

        // [P1-6] Sunshine/Moonlight Safe Display-Off Gate:
        // Only treat console display OFF as DisplayOffIdle when input has ALSO been idle > 30s!
        if (_isConsoleDisplayOff && effectiveIdle > DisplayOffIdleGate)
        {
            return new IdleState(true, IdleReason.DisplayOffIdle, effectiveIdle, nowTs);
        }

        // Layer 4b & 4a: Fullscreen 15m grace + foreground audio exemption
        AppConfig cfg = _appConfigProvider().WithClampedTimings();
        TimeSpan afkLimit = _isForegroundFullscreen()
            ? TimeSpan.FromMinutes(cfg.WindowsFullscreenAfkMinutes)
            : TimeSpan.FromMinutes(cfg.WindowsAfkMinutes);

        bool audioExempt = !_isConsoleDisplayOff && _isForegroundAudioActive();
        if (!audioExempt && effectiveIdle >= afkLimit)
        {
            return new IdleState(true, IdleReason.UserInputIdle, effectiveIdle, nowTs);
        }

        return new IdleState(false, IdleReason.Active, effectiveIdle, nowTs);
    }

    private static TimeSpan ReadKbMouseIdleDuration()
    {
        var lii = new LASTINPUTINFO { cbSize = (uint)sizeof(LASTINPUTINFO) };
        if (!PInvoke.GetLastInputInfo(&lii))
            return TimeSpan.Zero;

        uint tickNow = PInvoke.GetTickCount();
        uint idleMs = unchecked(tickNow - lii.dwTime);
        return TimeSpan.FromMilliseconds(idleMs);
    }

    // =========================================================================
    // Layer 2: Deadzoned XInput (LOAD_LIBRARY_SEARCH_SYSTEM32)
    // =========================================================================

    private void TryLoadXInput()
    {
        string[] candidates = ["xinput1_4.dll", "xinput9_1_0.dll"];
        foreach (string dll in candidates)
        {
            if (NativeLibrary.TryLoad(dll, typeof(WindowsIdleStateMonitor).Assembly, DllImportSearchPath.System32, out nint handle))
            {
                if (NativeLibrary.TryGetExport(handle, "XInputGetState", out nint proc))
                {
                    _xinputLibraryHandle = handle;
                    _xinputGetStateFn = (delegate* unmanaged[Stdcall]<uint, XInputStateNative*, uint>)proc;
                    return;
                }
                NativeLibrary.Free(handle);
            }
        }
    }

    private bool PollXInputActivity()
    {
        if (_xinputGetStateFn is null)
            return false;

        bool anyActivity = false;
        for (uint idx = 0; idx < 4; idx++)
        {
            XInputStateNative state;
            uint res = _xinputGetStateFn(idx, &state);
            if (res != 0)
            {
                _hasLastXInput[idx] = false;
                continue;
            }

            if (!_hasLastXInput[idx])
            {
                _lastXInputStates[idx] = state.Gamepad;
                _hasLastXInput[idx] = true;
                continue;
            }

            XInputGamepadState prev = _lastXInputStates[idx];
            XInputGamepadState cur = state.Gamepad;

            bool changed = cur.Buttons != prev.Buttons
                || Math.Abs(cur.LeftTrigger - prev.LeftTrigger) > TriggerDeadzoneDelta
                || Math.Abs(cur.RightTrigger - prev.RightTrigger) > TriggerDeadzoneDelta
                || Math.Abs(cur.ThumbLX - prev.ThumbLX) > ThumbstickDeadzoneDelta
                || Math.Abs(cur.ThumbLY - prev.ThumbLY) > ThumbstickDeadzoneDelta
                || Math.Abs(cur.ThumbRX - prev.ThumbRX) > ThumbstickDeadzoneDelta
                || Math.Abs(cur.ThumbRY - prev.ThumbRY) > ThumbstickDeadzoneDelta;

            if (changed)
            {
                _lastXInputStates[idx] = cur;
                anyActivity = true;
            }
        }

        return anyActivity;
    }

    // =========================================================================
    // Layer 3: Opt-In OFF-By-Default 1 Hz Throttled RIDEV_INPUTSINK (0x04/0x05 ONLY)
    // =========================================================================

    private void ApplyRawInputRegistrationOnPumpThread(bool enable)
    {
        if (_messageWindow.Hwnd.IsNull)
            return;

        RAWINPUTDEVICE* devices = stackalloc RAWINPUTDEVICE[2];
        RAWINPUTDEVICE_FLAGS flags = enable
            ? RAWINPUTDEVICE_FLAGS.RIDEV_INPUTSINK
            : RAWINPUTDEVICE_FLAGS.RIDEV_REMOVE;
        HWND target = enable ? _messageWindow.Hwnd : HWND.Null;

        // STRICTLY Usage 0x04 (Joystick) & 0x05 (Gamepad) ONLY — NEVER keyboard (0x06) or mouse (0x02)!
        devices[0] = new RAWINPUTDEVICE
        {
            usUsagePage = HidUsagePageGenericDesktop,
            usUsage = HidUsageJoystick,
            dwFlags = flags,
            hwndTarget = target
        };
        devices[1] = new RAWINPUTDEVICE
        {
            usUsagePage = HidUsagePageGenericDesktop,
            usUsage = HidUsageGamepad,
            dwFlags = flags,
            hwndTarget = target
        };

        PInvoke.RegisterRawInputDevices(devices, 2, (uint)sizeof(RAWINPUTDEVICE));

        if (!enable)
        {
            lock (_hidLock)
            {
                _hidBaselines.Clear();
            }
        }
    }

    private void OnRawInputMessage(LPARAM lParam)
    {
        if (!_rawInputEnabled || Volatile.Read(ref _disposed) != 0)
            return;

        // Throttle to 1 Hz to discard 250-1000 Hz DualSense IMU/polling bursts
        long nowTs = _time.GetTimestamp();
        if (_time.GetElapsedTime(_lastRawInputProcessedTs, nowTs) < RawInputThrottleInterval)
            return;
        _lastRawInputProcessedTs = nowTs;

        HRAWINPUT hRaw = new(lParam.Value);
        uint rawSize = 0;
        if (PInvoke.GetRawInputData(hRaw, RAW_INPUT_DATA_COMMAND_FLAGS.RID_INPUT, null, &rawSize, (uint)sizeof(RAWINPUTHEADER)) != 0
            || rawSize == 0 || rawSize > 8192)
        {
            return;
        }

        byte[] rawBytes = new byte[rawSize];
        fixed (byte* pRaw = rawBytes)
        {
            if (PInvoke.GetRawInputData(hRaw, RAW_INPUT_DATA_COMMAND_FLAGS.RID_INPUT, pRaw, &rawSize, (uint)sizeof(RAWINPUTHEADER)) == uint.MaxValue)
                return;

            RAWINPUT* raw = (RAWINPUT*)pRaw;
            if (raw->header.dwType != (uint)RID_DEVICE_INFO_TYPE.RIM_TYPEHID)
                return;

            nint deviceHandle = (nint)raw->header.hDevice.Value;
            uint hidReportSize = raw->data.hid.dwSizeHid;
            uint hidReportCount = raw->data.hid.dwCount;
            if (hidReportSize == 0 || hidReportCount == 0)
                return;

            byte* reportPtr = &raw->data.hid.bRawData.e0;
            if (EvaluateHidGamepadDelta(deviceHandle, reportPtr, hidReportSize))
            {
                Volatile.Write(ref _lastControllerOrHidInputTs, nowTs);
            }
        }
    }

    private bool EvaluateHidGamepadDelta(nint deviceHandle, byte* reportPtr, uint reportLength)
    {
        // Fetch preparsed HID descriptor once per device handle
        HidDeviceBaseline? baseline;
        lock (_hidLock)
        {
            if (!_hidBaselines.TryGetValue(deviceHandle, out baseline))
            {
                baseline = TryLoadHidBaseline(deviceHandle);
                if (baseline is null)
                    return false;
                _hidBaselines[deviceHandle] = baseline;
            }
        }

        fixed (byte* pPreparsed = baseline.PreparsedData)
        {
            var preparsedHandle = new PHIDP_PREPARSED_DATA((nint)pPreparsed);
            bool changed = false;

            // 1. Check button usages across button caps
            ulong buttonMask = 0;
            if (baseline.ButtonUsagePage != 0)
            {
                uint usageCount = 64;
                Span<ushort> usages = stackalloc ushort[64];
                NTSTATUS st = PInvoke.HidP_GetUsages(
                    HIDP_REPORT_TYPE.HidP_Input,
                    baseline.ButtonUsagePage,
                    0,
                    usages,
                    ref usageCount,
                    preparsedHandle,
                    new PSTR(reportPtr),
                    reportLength);

                if (st.Value >= 0)
                {
                    int len = Math.Min((int)usageCount, usages.Length);
                    for (int i = 0; i < len; i++)
                    {
                        int bit = usages[i] & 63;
                        buttonMask |= 1UL << bit;
                    }
                }
            }

            if (baseline.Initialized && buttonMask != baseline.LastButtonMask)
                changed = true;
            baseline.LastButtonMask = buttonMask;

            // 2. Check standard main axes (X, Y, Z, Rx, Ry, Rz) ignoring vendor IMU/gyro bytes
            for (int i = 0; i < baseline.Axes.Length; i++)
            {
                ref HidAxisSpec axis = ref baseline.Axes[i];
                NTSTATUS st = PInvoke.HidP_GetUsageValue(
                    HIDP_REPORT_TYPE.HidP_Input,
                    HidUsagePageGenericDesktop,
                    0,
                    axis.Usage,
                    out uint val,
                    preparsedHandle,
                    new PSTR(reportPtr),
                    reportLength);

                if (st.Value < 0)
                    continue;

                if (baseline.Initialized)
                {
                    long delta = Math.Abs((long)val - axis.LastValue);
                    if (delta >= axis.MinDelta)
                        changed = true;
                }

                if (!baseline.Initialized || changed)
                    axis.LastValue = val;
            }

            if (!baseline.Initialized)
            {
                baseline.Initialized = true;
                return false; // First sample establishes baseline only
            }

            return changed;
        }
    }

    private static HidDeviceBaseline? TryLoadHidBaseline(nint deviceHandle)
    {
        uint preparsedSize = 0;
        if (PInvoke.GetRawInputDeviceInfoW(new HANDLE((void*)deviceHandle), RAW_INPUT_DEVICE_INFO_COMMAND.RIDI_PREPARSEDDATA, null, &preparsedSize) != 0
            || preparsedSize == 0 || preparsedSize > 32768)
        {
            return null;
        }

        byte[] preparsed = new byte[preparsedSize];
        fixed (byte* pPreparsed = preparsed)
        {
            if (PInvoke.GetRawInputDeviceInfoW(new HANDLE((void*)deviceHandle), RAW_INPUT_DEVICE_INFO_COMMAND.RIDI_PREPARSEDDATA, pPreparsed, &preparsedSize) == uint.MaxValue)
                return null;

            var preparsedHandle = new PHIDP_PREPARSED_DATA((nint)pPreparsed);
            if (PInvoke.HidP_GetCaps(preparsedHandle, out HIDP_CAPS caps).Value < 0)
                return null;

            ushort buttonPage = 0;
            if (caps.NumberInputButtonCaps > 0)
            {
                ushort btnCount = caps.NumberInputButtonCaps;
                var btnCaps = new HIDP_BUTTON_CAPS[btnCount];
                if (PInvoke.HidP_GetButtonCaps(HIDP_REPORT_TYPE.HidP_Input, btnCaps.AsSpan(), ref btnCount, preparsedHandle).Value >= 0
                    && btnCount > 0)
                {
                    buttonPage = btnCaps[0].UsagePage;
                }
            }

            var axes = new List<HidAxisSpec>(6);
            if (caps.NumberInputValueCaps > 0)
            {
                ushort valCount = caps.NumberInputValueCaps;
                var valCaps = new HIDP_VALUE_CAPS[valCount];
                if (PInvoke.HidP_GetValueCaps(HIDP_REPORT_TYPE.HidP_Input, valCaps.AsSpan(), ref valCount, preparsedHandle).Value >= 0)
                {
                    for (int i = 0; i < valCount; i++)
                    {
                        HIDP_VALUE_CAPS vc = valCaps[i];
                        if (vc.UsagePage != HidUsagePageGenericDesktop)
                            continue;

                        ushort usage = vc.IsRange != 0 ? vc.Anonymous.Range.UsageMin : vc.Anonymous.NotRange.Usage;
                        if (usage is not (HidUsageX or HidUsageY or HidUsageZ or HidUsageRx or HidUsageRy or HidUsageRz))
                            continue;

                        long range = (long)vc.LogicalMax - vc.LogicalMin;
                        if (range <= 0)
                            range = vc.BitSize > 0 && vc.BitSize <= 16 ? (1L << vc.BitSize) - 1L : 255L;

                        long minDelta = Math.Max(1, (long)Math.Ceiling(range * HidAxisDeltaFraction));
                        axes.Add(new HidAxisSpec { Usage = usage, MinDelta = minDelta, LastValue = 0 });
                    }
                }
            }

            return new HidDeviceBaseline(preparsed, buttonPage, [.. axes]);
        }
    }

    private void OnPowerSuspendChanged(bool suspending)
    {
        _isSystemSuspending = suspending;
        _signal.Set();
    }

    private void OnConsoleDisplayOffChanged(bool displayOff)
    {
        _isConsoleDisplayOff = displayOff;
        _signal.Set();
    }

    private void OnSessionLockedChanged(bool lockedOrDisconnected)
    {
        _isSessionLockedOrDisconnected = lockedOrDisconnected;
        _signal.Set();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _messageWindow.PowerSuspendStateChanged -= OnPowerSuspendChanged;
        _messageWindow.ConsoleDisplayOffChanged -= OnConsoleDisplayOffChanged;
        _messageWindow.SessionLockedOrDisconnectedChanged -= OnSessionLockedChanged;
        _messageWindow.RawInputReceived -= OnRawInputMessage;

        if (_rawInputEnabled)
        {
            _rawInputEnabled = false;
            try { _messageWindow.InvokeOnPumpThread(() => ApplyRawInputRegistrationOnPumpThread(false)); } catch { }
        }

        _idleChannel.Writer.TryComplete();
        _signal.Set();
        _signal.Dispose();

        if (_xinputLibraryHandle != 0)
        {
            NativeLibrary.Free(_xinputLibraryHandle);
            _xinputLibraryHandle = 0;
            _xinputGetStateFn = null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepadState
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX;
        public short ThumbLY;
        public short ThumbRX;
        public short ThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputStateNative
    {
        public uint PacketNumber;
        public XInputGamepadState Gamepad;
    }

    private struct HidAxisSpec
    {
        public ushort Usage;
        public long MinDelta;
        public uint LastValue;
    }

    private sealed class HidDeviceBaseline
    {
        public HidDeviceBaseline(byte[] preparsedData, ushort buttonUsagePage, HidAxisSpec[] axes)
        {
            PreparsedData = preparsedData;
            ButtonUsagePage = buttonUsagePage;
            Axes = axes;
        }

        public byte[] PreparsedData { get; }
        public ushort ButtonUsagePage { get; }
        public HidAxisSpec[] Axes { get; }
        public ulong LastButtonMask;
        public bool Initialized;
    }
}
