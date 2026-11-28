namespace WhatAmIPlaying.Windows.Monitors;

using System.Collections.Frozen;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using global::Windows.Win32;
using global::Windows.Win32.System.Com;

/// <summary>
/// Exe-basename-aggregated WASAPI audio activity tracker ([P1-7], [P1-5], [P2-3]).
/// Uses .NET 10 [GeneratedComInterface] + [GeneratedComClass] + StrategyBasedComWrappers
/// (100% NativeAOT &amp; BuiltInComInteropSupport=false compatible!) to inspect active audio sessions
/// and register IMMNotificationClient::OnDefaultDeviceChanged for clean USB/BT unplug rebind.
/// </summary>
internal sealed partial class WindowsWasapiAudioTracker : IDisposable
{
    private const float PeakThreshold = 0.002f;
    private const int AudioSessionStateActive = 1;
    private const int ERender = 0;
    private const int EConsole = 0;
    private const uint ClsCtxAll = 0x17;
    private const int AudclntEDeviceInvalidated = unchecked((int)0x88890004);
    private static readonly TimeSpan RollingAudibleWindow = TimeSpan.FromSeconds(3);

    private static readonly StrategyBasedComWrappers ComWrappers = new();

    private static readonly Guid ClsidMmDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IidIAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly Guid IidIAudioSessionControl2 = new("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D");
    private static readonly Guid IidISimpleAudioVolume = new("87CE5498-68D6-44E5-9215-6DA47EF883D8");
    private static readonly Guid IidIAudioMeterInformation = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");

    private readonly TimeProvider _time;
    private readonly Func<uint, string?> _pidToExeNameLower;
    private readonly Lock _stateLock = new();
    private readonly Dictionary<string, long> _lastAudibleTsByExe = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _pollThread;

    private volatile FrozenSet<string> _activeAudioExeNames = FrozenSet<string>.Empty;
    private volatile bool _isAvailable;
    private int _deviceInvalidated = 1;
    private int _disposed;

    public WindowsWasapiAudioTracker(TimeProvider time, Func<uint, string?> pidToExeNameLower)
    {
        _time = time;
        _pidToExeNameLower = pidToExeNameLower;

        _pollThread = new Thread(RunWasapiLoop)
        {
            Name = "WaipWasapiTracker",
            IsBackground = true
        };
        _pollThread.SetApartmentState(ApartmentState.MTA);
        _pollThread.Start();
    }

    /// <summary>True once WASAPI endpoint initialization succeeded (false if audio service/device unavailable).</summary>
    public bool IsAvailable => _isAvailable;

    /// <summary>Snapshot of lowercase exe basenames audible (!muted &amp;&amp; rolling3sPeak &gt; 0.002f).</summary>
    public IReadOnlySet<string> ActiveAudioExeNames => _activeAudioExeNames;

    public bool IsExeAudioActive(string? exeNameLower)
    {
        if (string.IsNullOrWhiteSpace(exeNameLower))
            return false;
        return _activeAudioExeNames.Contains(exeNameLower.ToLowerInvariant());
    }

    private void MarkDeviceInvalidated()
    {
        Volatile.Write(ref _deviceInvalidated, 1);
    }

    private unsafe void RunWasapiLoop()
    {
        bool comInitialized = PInvoke.CoInitializeEx(null, COINIT.COINIT_MULTITHREADED).Succeeded;
        nint pEnumerator = 0;
        nint pNotifyClient = 0;
        nint pSessionManager = 0;
        AudioEndpointNotificationClient? notifyClientObj = null;

        try
        {
            Guid clsid = ClsidMmDeviceEnumerator;
            Guid iidEnum = IidIMMDeviceEnumerator;
            int hr = CoCreateInstance(in clsid, 0, ClsCtxAll, in iidEnum, out pEnumerator);
            if (hr < 0 || pEnumerator == 0)
                return;

            var enumerator = (IMMDeviceEnumerator)ComWrappers.GetOrCreateObjectForComInstance(pEnumerator, CreateObjectFlags.None);

            notifyClientObj = new AudioEndpointNotificationClient(MarkDeviceInvalidated);
            pNotifyClient = ComWrappers.GetOrCreateComInterfaceForObject(
                notifyClientObj,
                CreateComInterfaceFlags.None);

            _ = enumerator.RegisterEndpointNotificationCallback(pNotifyClient);
            _isAvailable = true;

            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    if (Interlocked.Exchange(ref _deviceInvalidated, 0) != 0 || pSessionManager == 0)
                    {
                        ReleaseComPtr(ref pSessionManager);
                        pSessionManager = TryBindDefaultRenderSessionManager(enumerator);
                    }

                    if (pSessionManager != 0)
                    {
                        int pollHr = PollActiveSessions(pSessionManager);
                        if (pollHr == AudclntEDeviceInvalidated || pollHr < 0)
                        {
                            ReleaseComPtr(ref pSessionManager);
                            MarkDeviceInvalidated();
                        }
                    }
                    else
                    {
                        PruneExpiredEntries(_time.GetTimestamp());
                    }
                }
                catch
                {
                    ReleaseComPtr(ref pSessionManager);
                    MarkDeviceInvalidated();
                }

                _cts.Token.WaitHandle.WaitOne(500);
            }

            if (pNotifyClient != 0)
                _ = enumerator.UnregisterEndpointNotificationCallback(pNotifyClient);
        }
        catch
        {
            // Audio service disabled or no endpoint present; degrade cleanly.
        }
        finally
        {
            ReleaseComPtr(ref pSessionManager);
            ReleaseComPtr(ref pNotifyClient);
            ReleaseComPtr(ref pEnumerator);
            GC.KeepAlive(notifyClientObj);
            if (comInitialized)
                PInvoke.CoUninitialize();
        }
    }

    private static nint TryBindDefaultRenderSessionManager(IMMDeviceEnumerator enumerator)
    {
        nint pDevice = 0;
        try
        {
            int hr = enumerator.GetDefaultAudioEndpoint(ERender, EConsole, out pDevice);
            if (hr < 0 || pDevice == 0)
                return 0;

            var device = (IMMDevice)ComWrappers.GetOrCreateObjectForComInstance(pDevice, CreateObjectFlags.None);

            Guid iidMgr2 = IidIAudioSessionManager2;
            hr = device.Activate(in iidMgr2, ClsCtxAll, 0, out nint pMgr);
            return hr >= 0 ? pMgr : 0;
        }
        finally
        {
            ReleaseComPtr(ref pDevice);
        }
    }

    private int PollActiveSessions(nint pSessionManager)
    {
        var manager = (IAudioSessionManager2)ComWrappers
            .GetOrCreateObjectForComInstance(pSessionManager, CreateObjectFlags.None);

        nint pSessionEnum = 0;
        try
        {
            int hr = manager.GetSessionEnumerator(out pSessionEnum);
            if (hr < 0 || pSessionEnum == 0)
                return hr;

            var sessionEnum = (IAudioSessionEnumerator)ComWrappers.GetOrCreateObjectForComInstance(pSessionEnum, CreateObjectFlags.None);

            hr = sessionEnum.GetCount(out int count);
            if (hr < 0)
                return hr;

            long nowTs = _time.GetTimestamp();
            var audibleThisTick = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < count; i++)
            {
                nint pCtrl = 0;
                nint pCtrl2 = 0;
                nint pVol = 0;
                nint pMeter = 0;

                try
                {
                    if (sessionEnum.GetSession(i, out pCtrl) < 0 || pCtrl == 0)
                        continue;

                    var ctrl = (IAudioSessionControl)ComWrappers
                        .GetOrCreateObjectForComInstance(pCtrl, CreateObjectFlags.None);

                    if (ctrl.GetState(out int state) < 0 || state != AudioSessionStateActive)
                        continue;

                    Guid iidCtrl2 = IidIAudioSessionControl2;
                    if (Marshal.QueryInterface(pCtrl, in iidCtrl2, out pCtrl2) < 0 || pCtrl2 == 0)
                        continue;

                    var ctrl2 = (IAudioSessionControl2)ComWrappers
                        .GetOrCreateObjectForComInstance(pCtrl2, CreateObjectFlags.None);

                    if (ctrl2.GetProcessId(out uint pid) < 0 || pid == 0)
                        continue;

                    // Check muted status via ISimpleAudioVolume
                    bool muted = false;
                    Guid iidVol = IidISimpleAudioVolume;
                    if (Marshal.QueryInterface(pCtrl, in iidVol, out pVol) >= 0 && pVol != 0)
                    {
                        var vol = (ISimpleAudioVolume)ComWrappers
                            .GetOrCreateObjectForComInstance(pVol, CreateObjectFlags.None);
                        if (vol.GetMute(out int isMuted) >= 0)
                            muted = isMuted != 0;
                    }

                    if (muted)
                        continue;

                    // Check live peak meter via IAudioMeterInformation
                    float peak = 0f;
                    Guid iidMeter = IidIAudioMeterInformation;
                    if (Marshal.QueryInterface(pCtrl, in iidMeter, out pMeter) >= 0 && pMeter != 0)
                    {
                        var meter = (IAudioMeterInformation)ComWrappers
                            .GetOrCreateObjectForComInstance(pMeter, CreateObjectFlags.None);
                        _ = meter.GetPeakValue(out peak);
                    }

                    if (peak <= PeakThreshold)
                        continue;

                    // [P1-7] Aggregate by lowercase exe basename from Step 0 SystemProcessInformation map
                    string? exeName = _pidToExeNameLower(pid);
                    if (!string.IsNullOrWhiteSpace(exeName))
                        audibleThisTick.Add(exeName);
                }
                finally
                {
                    ReleaseComPtr(ref pMeter);
                    ReleaseComPtr(ref pVol);
                    ReleaseComPtr(ref pCtrl2);
                    ReleaseComPtr(ref pCtrl);
                }
            }

            UpdateRollingAudibleSet(audibleThisTick, nowTs);
            return 0;
        }
        finally
        {
            ReleaseComPtr(ref pSessionEnum);
        }
    }

    private void UpdateRollingAudibleSet(HashSet<string> audibleThisTick, long nowTs)
    {
        lock (_stateLock)
        {
            foreach (string exe in audibleThisTick)
                _lastAudibleTsByExe[exe] = nowTs;

            PruneAndPublishLocked(nowTs);
        }
    }

    private void PruneExpiredEntries(long nowTs)
    {
        lock (_stateLock)
        {
            PruneAndPublishLocked(nowTs);
        }
    }

    private void PruneAndPublishLocked(long nowTs)
    {
        if (_lastAudibleTsByExe.Count == 0)
        {
            if (_activeAudioExeNames.Count != 0)
                _activeAudioExeNames = FrozenSet<string>.Empty;
            return;
        }

        List<string>? expired = null;
        foreach (var kv in _lastAudibleTsByExe)
        {
            if (_time.GetElapsedTime(kv.Value, nowTs) > RollingAudibleWindow)
            {
                expired ??= [];
                expired.Add(kv.Key);
            }
        }

        if (expired is not null)
        {
            foreach (string key in expired)
                _lastAudibleTsByExe.Remove(key);
        }

        _activeAudioExeNames = _lastAudibleTsByExe.Count == 0
            ? FrozenSet<string>.Empty
            : _lastAudibleTsByExe.Keys.ToFrozenSet(StringComparer.Ordinal);
    }

    private static void ReleaseComPtr(ref nint ptr)
    {
        if (ptr != 0)
        {
            Marshal.Release(ptr);
            ptr = 0;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _cts.Cancel();
        if (_pollThread.IsAlive)
            _pollThread.Join(TimeSpan.FromSeconds(2));
        _cts.Dispose();
    }

    [LibraryImport("ole32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out nint ppv);

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropertyKey
    {
        public Guid FmtId;
        public uint Pid;
    }

    [GeneratedComInterface]
    [Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
    internal partial interface IMMNotificationClient
    {
        [PreserveSig] int OnDeviceStateChanged(nint pwstrDeviceId, uint dwNewState);
        [PreserveSig] int OnDeviceAdded(nint pwstrDeviceId);
        [PreserveSig] int OnDeviceRemoved(nint pwstrDeviceId);
        [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, nint pwstrDefaultDeviceId);
        [PreserveSig] int OnPropertyValueChanged(nint pwstrDeviceId, PropertyKey key);
    }

    [GeneratedComClass]
    private sealed partial class AudioEndpointNotificationClient : IMMNotificationClient
    {
        private readonly Action _onDefaultRenderChanged;

        public AudioEndpointNotificationClient(Action onDefaultRenderChanged)
        {
            _onDefaultRenderChanged = onDefaultRenderChanged;
        }

        public int OnDeviceStateChanged(nint pwstrDeviceId, uint dwNewState)
        {
            _onDefaultRenderChanged();
            return 0;
        }

        public int OnDeviceAdded(nint pwstrDeviceId) => 0;

        public int OnDeviceRemoved(nint pwstrDeviceId)
        {
            _onDefaultRenderChanged();
            return 0;
        }

        public int OnDefaultDeviceChanged(int flow, int role, nint pwstrDefaultDeviceId)
        {
            if (flow == ERender)
                _onDefaultRenderChanged();
            return 0;
        }

        public int OnPropertyValueChanged(nint pwstrDeviceId, PropertyKey key) => 0;
    }

    [GeneratedComInterface]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    internal partial interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out nint ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out nint ppEndpoint);
        [PreserveSig] int GetDevice(nint pwstrId, out nint ppDevice);
        [PreserveSig] int RegisterEndpointNotificationCallback(nint pClient);
        [PreserveSig] int UnregisterEndpointNotificationCallback(nint pClient);
    }

    [GeneratedComInterface]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    internal partial interface IMMDevice
    {
        [PreserveSig] int Activate(in Guid iid, uint dwClsCtx, nint pActivationParams, out nint ppInterface);
        [PreserveSig] int OpenPropertyStore(uint stgmAccess, out nint ppProperties);
        [PreserveSig] int GetId(out nint ppstrId);
        [PreserveSig] int GetState(out uint pdwState);
    }

    [GeneratedComInterface]
    [Guid("BFA971F1-4D5E-40BB-935E-967039BFBEE4")]
    internal partial interface IAudioSessionManager
    {
        [PreserveSig] int GetAudioSessionControl(nint audioSessionGuid, uint streamFlags, out nint sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(nint audioSessionGuid, uint streamFlags, out nint audioVolume);
    }

    [GeneratedComInterface]
    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    internal partial interface IAudioSessionManager2 : IAudioSessionManager
    {
        [PreserveSig] int GetSessionEnumerator(out nint sessionEnum);
        [PreserveSig] int RegisterSessionNotification(nint sessionNotification);
        [PreserveSig] int UnregisterSessionNotification(nint sessionNotification);
        [PreserveSig] int RegisterDuckNotification(nint sessionId, nint duckNotification);
        [PreserveSig] int UnregisterDuckNotification(nint duckNotification);
    }

    [GeneratedComInterface]
    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    internal partial interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int sessionCount);
        [PreserveSig] int GetSession(int sessionIndex, out nint session);
    }

    [GeneratedComInterface]
    [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
    internal partial interface IAudioSessionControl
    {
        [PreserveSig] int GetState(out int pRetVal);
        [PreserveSig] int GetDisplayName(out nint pRetVal);
        [PreserveSig] int SetDisplayName(nint value, nint eventContext);
        [PreserveSig] int GetIconPath(out nint pRetVal);
        [PreserveSig] int SetIconPath(nint value, nint eventContext);
        [PreserveSig] int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] int SetGroupingParam(in Guid overrideVal, nint eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(nint newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(nint newNotifications);
    }

    [GeneratedComInterface]
    [Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
    internal partial interface IAudioSessionControl2 : IAudioSessionControl
    {
        [PreserveSig] int GetSessionIdentifier(out nint pRetVal);
        [PreserveSig] int GetSessionInstanceIdentifier(out nint pRetVal);
        [PreserveSig] int GetProcessId(out uint pRetVal);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference(int optOut);
    }

    [GeneratedComInterface]
    [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
    internal partial interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float fLevel, nint eventContext);
        [PreserveSig] int GetMasterVolume(out float pfLevel);
        [PreserveSig] int SetMute(int bMute, nint eventContext);
        [PreserveSig] int GetMute(out int pbMute);
    }

    [GeneratedComInterface]
    [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064")]
    internal partial interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float pfPeak);
        [PreserveSig] int GetMeteringChannelCount(out uint pnChannelCount);
        [PreserveSig] int GetChannelsPeakValues(uint u32ChannelCount, nint afPeakValues);
        [PreserveSig] int QueryHardwareSupport(out uint pdwHardwareSupportMask);
    }
}
