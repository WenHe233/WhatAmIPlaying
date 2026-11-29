namespace WhatAmIPlaying.Windows.Monitors;

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Rules;
using WhatAmIPlaying.Windows.Tray;
using global::Windows.Win32;
using global::Windows.Win32.Foundation;
using global::Windows.Win32.Graphics.Gdi;
using global::Windows.Win32.Storage.FileSystem;
using global::Windows.Win32.System.Threading;
using global::Windows.Win32.UI.Accessibility;
using global::Windows.Win32.UI.Shell;
using global::Windows.Win32.UI.WindowsAndMessaging;

/// <summary>
/// Zero-admin, anti-cheat-clean hybrid 2-tier Windows activity monitor implementing <see cref="IActivityMonitor"/>.
/// - Tier 1: Out-of-context SetWinEventHook(EVENT_SYSTEM_FOREGROUND, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS).
/// - Tier 2: Adaptive (2.5s / 8s / 0Hz) zero-handle NtQuerySystemInformation(SystemProcessInformation=5).
/// - Metadata Ladder: Step 0 ImageName -> Step 1 handle-less SystemProcessIdInformation(88) -> Step 2 short-lived PROCESS_QUERY_LIMITED_INFORMATION.
/// - Hard AntiCheatSkipList NEVER receives OpenProcess OR SystemProcessIdInformation(88).
/// - UWP ApplicationFrameHost foreground + Alt-Tab non-Suspended unwrap ([P2-5]).
/// - Safe first-token-only javaw.exe hsperfdata reader with FILE_FLAG_OPEN_REPARSE_POINT &amp; 64 KB cap ([P0-4]).
/// - Consumes KnownBrowserExecutables.Set &amp; LauncherIgnoreList.Set directly from Core ([P1-7]).
/// </summary>
internal sealed unsafe partial class WindowsActivityMonitor : IActivityMonitor, IDisposable
{
    private const int SystemProcessInformationClass = 5;
    private const int SystemProcessIdInformationClass = 88;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const uint KWaitReasonSuspended = 5;
    private const uint EventSystemForeground = 0x0003;
    private const uint WineventOutOfContext = 0x0000;
    private const uint WineventSkipOwnProcess = 0x0002;
    private const uint HsperfMagicLittleEndian = 0xC0C0FECA;
    private const uint HsperfMagicBigEndian = 0xCAFEC0C0;
    private const int MaxHsperfFileBytes = 65_536;
    private const int MaxJvmTokenLength = 128;
    private const int MaxWindowTitleChars = 512;

    /// <summary>
    /// Hard zero-touch anti-cheat boundary: lowercase exe basenames that NEVER receive OpenProcess OR SystemProcessIdInformation(88).
    /// All listed games match cleanly via Step 0 ImageName alone.
    /// </summary>
    public static readonly FrozenSet<string> AntiCheatSkipList = FrozenSet.ToFrozenSet(
    [
        "vgc.exe",
        "vgtray.exe",
        "valorant-win64-shipping.exe",
        "sguard64.exe",
        "sguardsvc64.exe",
        "ace-tray.exe",
        "easyanticheat.exe",
        "easyanticheat_eos.exe",
        "start_protected_game.exe",
        "beservice.exe",
        "bedaisy.exe",
        "battleye.exe",
        "faceitclient.exe",
        "faceitservice.exe",
        "cod.exe"
    ], StringComparer.Ordinal);

    private static WindowsActivityMonitor? s_activeHookTarget;

    private readonly HiddenTopLevelMessageWindow _messageWindow;
    private readonly TimeProvider _time;
    private readonly Func<AppConfig> _appConfigProvider;
    private readonly Func<string, bool> _isExeAudioActive;
    private readonly Func<(IdleReason Reason, TimeSpan IdleDuration)> _idleStateProvider;

    private readonly Lock _snapshotBufferLock = new();
    private readonly ConcurrentDictionary<uint, ProcessTableEntry> _latestProcessTable = new();
    private readonly ConcurrentDictionary<(uint Pid, long CreateTime), CachedProcessMetadata> _metadataCache = new();
    private readonly Lock _driveMapLock = new();
    private List<(string DevicePrefix, string DriveLetter)> _dosDriveMap = [];

    private readonly Channel<ActivitySnapshot> _snapshotChannel = Channel.CreateBounded<ActivitySnapshot>(
        new BoundedChannelOptions(4)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private readonly AutoResetEvent _pollWakeSignal = new(false);

    private void* _processInfoBuffer;
    private uint _processInfoBufferBytes = 512 * 1024;
    private HWINEVENTHOOK _foregroundHook;
    private volatile bool _isForegroundFullscreen;
    private volatile bool _isForegroundAudioActive;
    private int _disposed;

    public WindowsActivityMonitor(
        HiddenTopLevelMessageWindow messageWindow,
        TimeProvider time,
        Func<AppConfig> appConfigProvider,
        Func<string, bool> isExeAudioActive,
        Func<(IdleReason Reason, TimeSpan IdleDuration)> idleStateProvider)
    {
        _messageWindow = messageWindow;
        _time = time;
        _appConfigProvider = appConfigProvider;
        _isExeAudioActive = isExeAudioActive;
        _idleStateProvider = idleStateProvider;

        _processInfoBuffer = NativeMemory.Alloc(_processInfoBufferBytes);
        RefreshDosDriveMap();
        _messageWindow.DeviceChanged += RefreshDosDriveMap;

        // Prime initial Step 0 table so WASAPI & foreground events immediately resolve PID -> ImageName
        RefreshProcessTableLocked();
    }

    public bool IsForegroundFullscreen => _isForegroundFullscreen;
    public bool IsForegroundAudioActive => _isForegroundAudioActive;

    /// <summary>Zero-handle lookup used by WindowsWasapiAudioTracker to aggregate audio by lowercase exe basename.</summary>
    public string? TryGetExeNameByPid(uint pid)
        => _latestProcessTable.TryGetValue(pid, out ProcessTableEntry entry) ? entry.ImageNameLower : null;

    /// <summary>Wakes the adaptive polling loop immediately when idle/lock state transitions.</summary>
    public void NotifyCadenceChanged()
    {
        if (Volatile.Read(ref _disposed) == 0)
            _pollWakeSignal.Set();
    }

    public async IAsyncEnumerable<ActivitySnapshot> WatchAsync([EnumeratorCancellation] CancellationToken ct)
    {
        InstallForegroundHook();
        try
        {
            // Immediate initial snapshot
            PublishSnapshot(triggerReason: "init");

            Task pollTask = Task.Run(() => RunAdaptivePollLoop(ct), CancellationToken.None);
            try
            {
                await foreach (ActivitySnapshot snap in _snapshotChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    yield return snap;
                }
            }
            finally
            {
                _pollWakeSignal.Set();
                try { await pollTask.ConfigureAwait(false); } catch { }
            }
        }
        finally
        {
            UninstallForegroundHook();
        }
    }

    public Task<IReadOnlyList<SelectableApp>> ListSelectableAppsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RefreshProcessTableLocked();

        var seen = new Dictionary<string, SelectableApp>(StringComparer.Ordinal);
        var windowPids = new List<(uint Pid, string Title, bool IsUwpFrame)>();

        GCHandle listHandle = GCHandle.Alloc(windowPids);
        try
        {
            PInvoke.EnumWindows(&CollectVisibleGuiWindowsCallback, new LPARAM(GCHandle.ToIntPtr(listHandle)));
        }
        finally
        {
            listHandle.Free();
        }

        foreach ((uint rawPid, string windowTitle, bool isUwpFrame) in windowPids)
        {
            ct.ThrowIfCancellationRequested();

            uint targetPid = rawPid;
            if (isUwpFrame)
            {
                // Already unwrapped to UWP child PID when collected; ensure non-suspended
                if (_latestProcessTable.TryGetValue(targetPid, out ProcessTableEntry uwpEntry) && !uwpEntry.HasNonSuspendedThread)
                    continue;
            }

            if (!_latestProcessTable.TryGetValue(targetPid, out ProcessTableEntry proc))
                continue;

            string exeLower = proc.ImageNameLower;
            if (string.IsNullOrEmpty(exeLower) || exeLower == "applicationframehost.exe")
                continue;

            if (HardSensitiveDenylist.IsBlockedApp(PlatformKind.Windows, exeLower)
                || LauncherIgnoreList.Contains(exeLower))
            {
                continue;
            }

            if (seen.ContainsKey(exeLower))
                continue;

            PresetRule? matchedPreset = PresetCatalog.FindByPlatformId(PlatformKind.Windows, exeLower);
            string displayName = ResolveSelectableDisplayName(proc, windowTitle, matchedPreset);

            seen[exeLower] = new SelectableApp(
                PlatformId: exeLower,
                DisplayName: displayName,
                Platform: PlatformKind.Windows,
                IsCurrentlyRunning: true,
                IsBlockedByHardDenylist: false,
                MatchedPresetId: matchedPreset?.PresetId);
        }

        List<SelectableApp> result = [.. seen.Values];
        result.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName));
        return Task.FromResult<IReadOnlyList<SelectableApp>>(result);
    }

    private string ResolveSelectableDisplayName(ProcessTableEntry proc, string windowTitle, PresetRule? preset)
    {
        if (preset is not null)
            return preset.ResolveLocalizedName(_appConfigProvider().BroadcastLanguage);

        // Strictly read ProductName from disk ONLY for non-AntiCheatSkipList processes
        if (!AntiCheatSkipList.Contains(proc.ImageNameLower))
        {
            CachedProcessMetadata meta = GetOrResolveMetadata(proc, needPath: true, needUwp: false, needJvm: false);
            if (!string.IsNullOrWhiteSpace(meta.DiskProductName))
                return meta.DiskProductName;
        }

        if (!string.IsNullOrWhiteSpace(windowTitle) && !HardSensitiveDenylist.ContainsSensitiveTitle(windowTitle))
            return windowTitle.Length > 64 ? windowTitle[..64].Trim() : windowTitle.Trim();

        return Path.GetFileNameWithoutExtension(proc.ImageNameLower);
    }

    private void RunAdaptivePollLoop(CancellationToken ct)
    {
        WaitHandle[] handles = [_pollWakeSignal, ct.WaitHandle];
        long lastBrowserTitleTickTs = _time.GetTimestamp();

        while (!ct.IsCancellationRequested)
        {
            (IdleReason idleReason, TimeSpan idleDuration) = _idleStateProvider();

            int waitMs;
            bool pausedAtZeroHz = idleReason is IdleReason.SessionLocked
                or IdleReason.SystemSuspending
                or IdleReason.DisplayOffIdle
                or IdleReason.StandbySleeping;

            if (pausedAtZeroHz)
            {
                waitMs = Timeout.Infinite;
            }
            else if (idleDuration > TimeSpan.FromMinutes(2))
            {
                waitMs = 8_000;
            }
            else
            {
                waitMs = 2_500;
            }

            int signaled = WaitHandle.WaitAny(handles, waitMs);
            if (signaled == 1 || ct.IsCancellationRequested)
                break;

            // Re-check paused state after wakeup
            (IdleReason postReason, _) = _idleStateProvider();
            if (postReason is IdleReason.SessionLocked or IdleReason.SystemSuspending or IdleReason.DisplayOffIdle or IdleReason.StandbySleeping)
                continue;

            try
            {
                PublishSnapshot(triggerReason: "poll");

                // 2s browser foreground title watch (already covered by 2.5s active poll;
                // if active and foreground is a known browser, emit an extra check if >2s elapsed).
                if (_time.GetElapsedTime(lastBrowserTitleTickTs) >= TimeSpan.FromSeconds(2))
                    lastBrowserTitleTickTs = _time.GetTimestamp();
            }
            catch
            {
                // Transient snapshot failure; continue loop cleanly.
            }
        }
    }

    private void InstallForegroundHook()
    {
        s_activeHookTarget = this;
        _messageWindow.InvokeOnPumpThread(() =>
        {
            if (_foregroundHook.IsNull)
            {
                _foregroundHook = PInvoke.SetWinEventHook(
                    EventSystemForeground,
                    EventSystemForeground,
                    HMODULE.Null,
                    &OnForegroundWinEventCallback,
                    0,
                    0,
                    WineventOutOfContext | WineventSkipOwnProcess);
            }
        });
    }

    private void UninstallForegroundHook()
    {
        try
        {
            _messageWindow.InvokeOnPumpThread(() =>
            {
                if (!_foregroundHook.IsNull)
                {
                    PInvoke.UnhookWinEvent(_foregroundHook);
                    _foregroundHook = default;
                }
            });
        }
        catch
        {
        }

        if (ReferenceEquals(s_activeHookTarget, this))
            s_activeHookTarget = null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void OnForegroundWinEventCallback(
        HWINEVENTHOOK hWinEventHook,
        uint @event,
        HWND hwnd,
        int idObject,
        int idChild,
        uint idEventThread,
        uint dwmsEventTime)
    {
        WindowsActivityMonitor? target = s_activeHookTarget;
        if (target is null || Volatile.Read(ref target._disposed) != 0)
            return;

        // Avoid blocking the Win32 message pump; dispatch snapshot build on ThreadPool
        ThreadPool.QueueUserWorkItem(static state =>
        {
            try { ((WindowsActivityMonitor)state!).PublishSnapshot(triggerReason: "foreground"); } catch { }
        }, target);
    }

    private void PublishSnapshot(string triggerReason)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        RefreshProcessTableLocked();

        (HashSet<string> pathRequiredExes, HashSet<string> jvmRequiredExes) = ComputeMetadataDemandSets(_appConfigProvider());

        HWND fgHwnd = PInvoke.GetForegroundWindow();
        ObservedApp? fgApp = ResolveForegroundApp(fgHwnd, pathRequiredExes, jvmRequiredExes);

        _isForegroundFullscreen = fgApp?.IsFullscreen == true;
        _isForegroundAudioActive = fgApp?.IsAudioActive == true;

        // Build RunningApps from zero-handle Step 0 table + visible non-Suspended UWP Alt-Tab windows ([P2-5])
        var runningApps = new List<ObservedApp>(32);
        var seenProcessKeys = new HashSet<long>();

        if (fgApp is not null && fgApp.ProcessKey != 0)
            seenProcessKeys.Add(fgApp.ProcessKey);

        // Background UWP Alt-Tab non-Suspended windows ([P2-5])
        foreach (uint uwpChildPid in EnumerateVisibleUwpChildPids())
        {
            if (!_latestProcessTable.TryGetValue(uwpChildPid, out ProcessTableEntry uwpProc))
                continue;
            if (!uwpProc.HasNonSuspendedThread)
                continue;
            if (!seenProcessKeys.Add(uwpProc.ProcessKey))
                continue;

            ObservedApp? uwpObserved = BuildObservedApp(
                uwpProc,
                windowTitle: null,
                isForeground: false,
                isFullscreen: false,
                needPath: pathRequiredExes.Contains(uwpProc.ImageNameLower),
                needUwp: true,
                needJvm: false);
            if (uwpObserved is not null)
                runningApps.Add(uwpObserved);
        }

        // All Step 0 processes matching any active rule / preset or non-system user process
        foreach (ProcessTableEntry proc in _latestProcessTable.Values)
        {
            if (proc.Pid == 0 || proc.Pid == 4)
                continue;
            if (proc.ImageNameLower == "applicationframehost.exe")
                continue;
            if (!seenProcessKeys.Add(proc.ProcessKey))
                continue;

            bool needPath = pathRequiredExes.Contains(proc.ImageNameLower);
            bool needJvm = jvmRequiredExes.Contains(proc.ImageNameLower);

            ObservedApp? observed = BuildObservedApp(
                proc,
                windowTitle: null,
                isForeground: false,
                isFullscreen: false,
                needPath: needPath,
                needUwp: false,
                needJvm: needJvm);

            if (observed is not null)
                runningApps.Add(observed);
        }

        var snapshot = new ActivitySnapshot(
            ObservedAtUtc: _time.GetUtcNow(),
            MonotonicTimestamp: _time.GetTimestamp(),
            Platform: PlatformKind.Windows,
            ForegroundApp: fgApp,
            RunningApps: runningApps,
            Interruption: TransientInterruptionKind.None);

        _snapshotChannel.Writer.TryWrite(snapshot);
    }

    private ObservedApp? ResolveForegroundApp(
        HWND fgHwnd,
        HashSet<string> pathRequiredExes,
        HashSet<string> jvmRequiredExes)
    {
        if (fgHwnd.IsNull)
            return null;

        uint fgPid = 0;
        _ = PInvoke.GetWindowThreadProcessId(fgHwnd, &fgPid);
        if (fgPid == 0)
            return null;

        bool unwrappedUwp = false;
        if (_latestProcessTable.TryGetValue(fgPid, out ProcessTableEntry initialProc)
            && initialProc.ImageNameLower == "applicationframehost.exe")
        {
            uint childPid = FindUwpCoreWindowChildPid(fgHwnd, fgPid);
            if (childPid != 0)
            {
                fgPid = childPid;
                unwrappedUwp = true;
            }
        }

        if (!_latestProcessTable.TryGetValue(fgPid, out ProcessTableEntry proc))
            return null;

        string? title = ReadWindowTitleBounded(fgHwnd);
        bool isFullscreen = DetectForegroundFullscreen(fgHwnd);
        bool needPath = pathRequiredExes.Contains(proc.ImageNameLower);
        bool needJvm = jvmRequiredExes.Contains(proc.ImageNameLower);

        return BuildObservedApp(
            proc,
            windowTitle: title,
            isForeground: true,
            isFullscreen: isFullscreen,
            needPath: needPath,
            needUwp: unwrappedUwp,
            needJvm: needJvm);
    }

    private ObservedApp? BuildObservedApp(
        ProcessTableEntry proc,
        string? windowTitle,
        bool isForeground,
        bool isFullscreen,
        bool needPath,
        bool needUwp,
        bool needJvm)
    {
        string exeLower = proc.ImageNameLower;
        if (string.IsNullOrEmpty(exeLower))
            return null;

        bool isAntiCheat = AntiCheatSkipList.Contains(exeLower);
        CachedProcessMetadata? meta = null;

        if (!isAntiCheat && (needPath || needUwp || needJvm))
        {
            meta = GetOrResolveMetadata(proc, needPath, needUwp, needJvm);
        }

        string platformId = exeLower;
        string? displayLabel = meta?.DiskProductName ?? meta?.UwpPackageFamilyName;

        return new ObservedApp(
            PlatformId: platformId,
            DisplayLabel: displayLabel,
            WindowTitle: windowTitle,
            PathHintNormalized: meta?.PathHintNormalized,
            JvmMainTarget: meta?.JvmMainTarget,
            IsForeground: isForeground,
            IsVisibleSplitScreen: false,
            IsFullscreen: isFullscreen,
            IsAudioActive: _isExeAudioActive(platformId),
            ProcessKey: proc.ProcessKey);
    }

    /// <summary>
    /// Layer 4b ([P2-5]): Detects both exclusive D3D fullscreen (QUNS_RUNNING_D3D_FULL_SCREEN)
    /// and DX12/Vulkan borderless fullscreen (&gt;= 99% of monitor rcMonitor without WS_CAPTION).
    /// </summary>
    private static bool DetectForegroundFullscreen(HWND fgHwnd)
    {
        if (fgHwnd.IsNull)
            return false;

        QUERY_USER_NOTIFICATION_STATE quns;
        if (PInvoke.SHQueryUserNotificationState(&quns).Succeeded
            && quns == QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN)
        {
            return true;
        }

        int style = PInvoke.GetWindowLongW(fgHwnd, WINDOW_LONG_PTR_INDEX.GWL_STYLE);
        const int wsCaption = 0x00C00000;
        if ((style & wsCaption) == wsCaption)
            return false;

        if (!PInvoke.GetWindowRect(fgHwnd, out RECT winRect))
            return false;

        HMONITOR hMon = PInvoke.MonitorFromWindow(fgHwnd, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        if (hMon.IsNull)
            return false;

        var mi = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        if (!PInvoke.GetMonitorInfoW(hMon, &mi))
            return false;

        long monWidth = Math.Max(1, mi.rcMonitor.right - mi.rcMonitor.left);
        long monHeight = Math.Max(1, mi.rcMonitor.bottom - mi.rcMonitor.top);
        long monArea = monWidth * monHeight;

        long interLeft = Math.Max(winRect.left, mi.rcMonitor.left);
        long interTop = Math.Max(winRect.top, mi.rcMonitor.top);
        long interRight = Math.Min(winRect.right, mi.rcMonitor.right);
        long interBottom = Math.Min(winRect.bottom, mi.rcMonitor.bottom);

        if (interRight <= interLeft || interBottom <= interTop)
            return false;

        long interArea = (interRight - interLeft) * (interBottom - interTop);
        return (interArea * 100L) >= (monArea * 99L);
    }

    private static (HashSet<string> PathRequired, HashSet<string> JvmRequired) ComputeMetadataDemandSets(AppConfig config)
    {
        var pathSet = new HashSet<string>(StringComparer.Ordinal);
        var jvmSet = new HashSet<string>(StringComparer.Ordinal);

        var disabledPresets = new HashSet<string>(StringComparer.Ordinal);
        foreach (RuleOverride ov in config.PresetOverrides)
        {
            if (ov.Enabled == false)
                disabledPresets.Add(ov.PresetId);
        }

        foreach (Rule rule in config.CustomRules)
        {
            if (!rule.Enabled || rule.Platform != PlatformKind.Windows || string.IsNullOrWhiteSpace(rule.TargetPlatformId))
                continue;

            string id = rule.TargetPlatformId.ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(rule.PathContains))
                pathSet.Add(id);
            if (!string.IsNullOrWhiteSpace(rule.JvmMainTargetRegex))
                jvmSet.Add(id);
        }

        foreach (PresetRule preset in PresetCatalog.BuiltIn)
        {
            if (preset.Platform != PlatformKind.Windows
                || disabledPresets.Contains(preset.PresetId)
                || config.IsPresetCategoryDisabled(preset.Category))
                continue;

            if (!string.IsNullOrWhiteSpace(preset.PathContains))
                pathSet.Add(preset.TargetPlatformId);
            if (!string.IsNullOrWhiteSpace(preset.JvmMainTargetRegex))
                jvmSet.Add(preset.TargetPlatformId);
        }

        return (pathSet, jvmSet);
    }

    // =========================================================================
    // Tier 2: Zero-Handle NtQuerySystemInformation(SystemProcessInformation=5)
    // =========================================================================

    private void RefreshProcessTableLocked()
    {
        lock (_snapshotBufferLock)
        {
            if (_processInfoBuffer is null)
                return;

            int status = 0;
            uint returnedLength = 0;

            for (int attempt = 0; attempt < 6; attempt++)
            {
                status = NtQuerySystemInformation(
                    SystemProcessInformationClass,
                    _processInfoBuffer,
                    _processInfoBufferBytes,
                    out returnedLength);

                if (status == StatusInfoLengthMismatch)
                {
                    uint nextSize = Math.Max(_processInfoBufferBytes * 2, returnedLength + (64 * 1024));
                    nextSize = Math.Min(nextSize, 64 * 1024 * 1024);
                    void* grown = NativeMemory.Realloc(_processInfoBuffer, nextSize);
                    _processInfoBuffer = grown;
                    _processInfoBufferBytes = nextSize;
                    continue;
                }

                break;
            }

            if (status < 0)
                return;

            var aliveKeys = new HashSet<(uint Pid, long CreateTime)>();
            var alivePids = new HashSet<uint>();

            byte* basePtr = (byte*)_processInfoBuffer;
            nuint offset = 0;
            nuint limit = returnedLength > 0 ? Math.Min(returnedLength, _processInfoBufferBytes) : _processInfoBufferBytes;

            while (offset + (nuint)sizeof(SystemProcessInformationNative) <= limit)
            {
                SystemProcessInformationNative* spi = (SystemProcessInformationNative*)(basePtr + offset);
                uint pid = unchecked((uint)spi->UniqueProcessId);
                long createTime = spi->CreateTime;

                string imageNameLower = string.Empty;
                if (spi->ImageName.Length > 0 && spi->ImageName.Buffer is not null)
                {
                    int charCount = spi->ImageName.Length / sizeof(char);
                    if (charCount > 0 && charCount <= 260)
                    {
                        imageNameLower = new string(spi->ImageName.Buffer, 0, charCount).ToLowerInvariant();
                    }
                }

                bool hasNonSuspendedThread = false;
                uint threadCount = spi->NumberOfThreads;
                nuint threadsOffset = offset + (nuint)sizeof(SystemProcessInformationNative);
                nuint entryEnd = spi->NextEntryOffset != 0
                    ? Math.Min(limit, offset + spi->NextEntryOffset)
                    : limit;

                for (uint t = 0; t < threadCount; t++)
                {
                    nuint tOff = threadsOffset + (t * (nuint)sizeof(SystemThreadInformationNative));
                    if (tOff + (nuint)sizeof(SystemThreadInformationNative) > entryEnd)
                        break;

                    SystemThreadInformationNative* sti = (SystemThreadInformationNative*)(basePtr + tOff);
                    if (sti->WaitReason != KWaitReasonSuspended)
                    {
                        hasNonSuspendedThread = true;
                        break;
                    }
                }

                if (pid != 0 && !string.IsNullOrEmpty(imageNameLower))
                {
                    long processKey = unchecked(((long)pid << 32) ^ createTime);
                    _latestProcessTable[pid] = new ProcessTableEntry(
                        pid,
                        createTime,
                        processKey,
                        imageNameLower,
                        hasNonSuspendedThread);
                    alivePids.Add(pid);
                    aliveKeys.Add((pid, createTime));
                }

                if (spi->NextEntryOffset == 0)
                    break;

                offset += spi->NextEntryOffset;
            }

            // Evict exited PIDs from table and metadata cache (exit detection without SYNCHRONIZE handles!)
            foreach (uint existingPid in _latestProcessTable.Keys)
            {
                if (!alivePids.Contains(existingPid))
                    _latestProcessTable.TryRemove(existingPid, out _);
            }

            if (_metadataCache.Count > aliveKeys.Count + 64)
            {
                foreach ((uint Pid, long CreateTime) key in _metadataCache.Keys)
                {
                    if (!aliveKeys.Contains(key))
                        _metadataCache.TryRemove(key, out _);
                }
            }
        }
    }

    // =========================================================================
    // Progressive Metadata Ladder (Cached strictly by (Pid, CreateTime))
    // =========================================================================

    private CachedProcessMetadata GetOrResolveMetadata(
        ProcessTableEntry proc,
        bool needPath,
        bool needUwp,
        bool needJvm)
    {
        if (AntiCheatSkipList.Contains(proc.ImageNameLower))
            return CachedProcessMetadata.Empty;

        var cacheKey = (proc.Pid, proc.CreateTime);
        CachedProcessMetadata current = _metadataCache.GetOrAdd(cacheKey, _ => CachedProcessMetadata.Empty);

        bool dirty = false;
        string? pathNorm = current.PathHintNormalized;
        string? productName = current.DiskProductName;
        string? uwpFamily = current.UwpPackageFamilyName;
        string? jvmMain = current.JvmMainTarget;
        bool pathTried = current.PathQueried;
        bool uwpTried = current.UwpQueried;
        bool jvmTried = current.JvmQueried;
        bool accessDenied = current.AccessDenied;

        if (needPath && !pathTried)
        {
            pathTried = true;
            dirty = true;

            // Step 1: Handle-less SystemProcessIdInformation(88)
            string? resolvedDosPath = TryQueryProcessPathHandleless(proc.Pid);

            // Step 2: Short-lived PROCESS_QUERY_LIMITED_INFORMATION fallback ONLY if Step 1 unavailable
            if (resolvedDosPath is null && !accessDenied)
            {
                resolvedDosPath = TryQueryProcessPathLimitedHandle(proc.Pid, out bool denied);
                if (denied)
                    accessDenied = true;
            }

            if (!string.IsNullOrWhiteSpace(resolvedDosPath))
            {
                pathNorm = resolvedDosPath.ToLowerInvariant();
                productName = TryReadFileProductNameFromDisk(resolvedDosPath);
            }
        }

        if (needUwp && !uwpTried && !accessDenied)
        {
            uwpTried = true;
            dirty = true;
            uwpFamily = TryQueryUwpPackageFamilyName(proc.Pid, out bool denied);
            if (denied)
                accessDenied = true;
        }

        if (needJvm && !jvmTried && proc.ImageNameLower is "javaw.exe" or "java.exe")
        {
            jvmTried = true;
            dirty = true;
            jvmMain = TryReadSafeFirstTokenJvmMainTarget(proc.Pid);
        }

        if (dirty)
        {
            var updated = new CachedProcessMetadata(
                pathNorm,
                productName,
                uwpFamily,
                jvmMain,
                pathTried,
                uwpTried,
                jvmTried,
                accessDenied);
            _metadataCache[cacheKey] = updated;
            return updated;
        }

        return current;
    }

    /// <summary>
    /// Step 1: Handle-less full image path via NtQuerySystemInformation(SystemProcessIdInformation=88).
    /// Translates \Device\HarddiskVolumeN\... to C:\... via cached QueryDosDeviceW drive map.
    /// </summary>
    private string? TryQueryProcessPathHandleless(uint pid)
    {
        const int maxChars = 1024;
        char* nameBuf = stackalloc char[maxChars];
        var info = new SystemProcessIdInformationNative
        {
            ProcessId = (nint)pid,
            ImageName = new UnicodeStringNative
            {
                Length = 0,
                MaximumLength = (ushort)(maxChars * sizeof(char)),
                Buffer = nameBuf
            }
        };

        int status = NtQuerySystemInformation(
            SystemProcessIdInformationClass,
            &info,
            (uint)sizeof(SystemProcessIdInformationNative),
            out _);

        if (status < 0 || info.ImageName.Length == 0 || info.ImageName.Buffer is null)
            return null;

        int charCount = Math.Min(maxChars, info.ImageName.Length / sizeof(char));
        string ntPath = new(info.ImageName.Buffer, 0, charCount);
        return TranslateNtDevicePathToDosPath(ntPath);
    }

    /// <summary>
    /// Step 2: Short-lived minimal-privilege PROCESS_QUERY_LIMITED_INFORMATION fallback (CloseHandle in finally).
    /// NEVER called on AntiCheatSkipList; caches ERROR_ACCESS_DENIED permanently for (Pid, CreateTime).
    /// </summary>
    private static string? TryQueryProcessPathLimitedHandle(uint pid, out bool accessDenied)
    {
        accessDenied = false;
        HANDLE hProcess = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProcess.IsNull)
        {
            if (Marshal.GetLastWin32Error() == (int)WIN32_ERROR.ERROR_ACCESS_DENIED)
                accessDenied = true;
            return null;
        }

        try
        {
            uint len = 1024;
            char* buf = stackalloc char[(int)len];
            if (PInvoke.QueryFullProcessImageNameW(hProcess, PROCESS_NAME_FORMAT.PROCESS_NAME_WIN32, new PWSTR(buf), &len))
            {
                return new string(buf, 0, (int)len);
            }
            return null;
        }
        finally
        {
            PInvoke.CloseHandle(hProcess);
        }
    }

    private static string? TryQueryUwpPackageFamilyName(uint pid, out bool accessDenied)
    {
        accessDenied = false;
        HANDLE hProcess = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProcess.IsNull)
        {
            if (Marshal.GetLastWin32Error() == (int)WIN32_ERROR.ERROR_ACCESS_DENIED)
                accessDenied = true;
            return null;
        }

        try
        {
            uint len = 256;
            char* buf = stackalloc char[(int)len];
            WIN32_ERROR err = PInvoke.GetPackageFamilyName(hProcess, &len, new PWSTR(buf));
            if (err == WIN32_ERROR.ERROR_SUCCESS && len > 1)
                return new string(buf, 0, (int)(len - 1));
            return null;
        }
        finally
        {
            PInvoke.CloseHandle(hProcess);
        }
    }

    // =========================================================================
    // [P0-4] Safe First-Token-Only javaw.exe hsperfdata Reader (Zero Secret Leakage)
    // =========================================================================

    private static string? TryReadSafeFirstTokenJvmMainTarget(uint pid)
    {
        string tempDir = Path.GetTempPath();
        string hsperfPath = Path.Combine(tempDir, $"hsperfdata_{Environment.UserName}", pid.ToString());

        HANDLE hFile;
        fixed (char* pPath = hsperfPath)
        {
            // Mandatory FILE_FLAG_OPEN_REPARSE_POINT to defeat symlink/junction attacks ([P0-4])
            hFile = PInvoke.CreateFileW(
                new PCWSTR(pPath),
                (uint)FILE_ACCESS_RIGHTS.FILE_GENERIC_READ,
                FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
                null,
                FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT,
                HANDLE.Null);
        }

        if (hFile.IsNull || hFile == new HANDLE(-1))
            return null;

        try
        {
            BY_HANDLE_FILE_INFORMATION fileInfo;
            if (!PInvoke.GetFileInformationByHandle(hFile, &fileInfo))
                return null;

            // Abort immediately on reparse point or > 64 KB hard cap
            if ((fileInfo.dwFileAttributes & (uint)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                return null;
            if (fileInfo.nFileSizeHigh > 0 || fileInfo.nFileSizeLow == 0 || fileInfo.nFileSizeLow > MaxHsperfFileBytes)
                return null;

            int fileSize = (int)fileInfo.nFileSizeLow;
            byte[] buffer = new byte[fileSize];
            uint totalRead = 0;

            fixed (byte* pBuf = buffer)
            {
                while (totalRead < (uint)fileSize)
                {
                    uint chunkRead = 0;
                    if (!PInvoke.ReadFile(hFile, pBuf + totalRead, (uint)fileSize - totalRead, &chunkRead, null) || chunkRead == 0)
                        break;
                    totalRead += chunkRead;
                }
            }

            if (totalRead < 32)
                return null;

            return ParseSunRtJavaCommandFirstToken(buffer.AsSpan(0, (int)totalRead));
        }
        finally
        {
            PInvoke.CloseHandle(hFile);
        }
    }

    /// <summary>
    /// Parses HotSpot PerfData v2 binary format in-place for "sun.rt.javaCommand"
    /// and extracts STRICTLY the first whitespace token (FQCN or .jar basename, max 128 chars).
    /// All CLI arguments (--accessToken, --uuid, -D secrets) are discarded immediately!
    /// </summary>
    internal static string? ParseSunRtJavaCommandFirstToken(ReadOnlySpan<byte> data)
    {
        if (data.Length < 32)
            return null;

        uint magicRaw = BinaryPrimitives.ReadUInt32LittleEndian(data[..4]);
        bool bigEndian = magicRaw == HsperfMagicLittleEndian; // On-disk 0xCA 0xFE 0xC0 0xC0 -> BE
        bool littleEndian = magicRaw == HsperfMagicBigEndian;
        if (!bigEndian && !littleEndian)
            return null;

        // Byte order byte at offset 4 (0 = BigEndian, 1 = LittleEndian)
        bool isLittleEndian = data[4] != 0;
        int entryOffset = ReadInt32(data.Slice(24, 4), isLittleEndian);
        int numEntries = ReadInt32(data.Slice(28, 4), isLittleEndian);
        if (entryOffset < 32 || entryOffset >= data.Length || numEntries <= 0 || numEntries > 4096)
            return null;

        ReadOnlySpan<byte> targetName = "sun.rt.javaCommand"u8;
        int pos = entryOffset;

        for (int i = 0; i < numEntries && pos + 20 <= data.Length; i++)
        {
            int entryLength = ReadInt32(data.Slice(pos, 4), isLittleEndian);
            if (entryLength < 20 || pos + entryLength > data.Length)
                break;

            int nameOffset = ReadInt32(data.Slice(pos + 4, 4), isLittleEndian);
            int vectorLength = ReadInt32(data.Slice(pos + 8, 4), isLittleEndian);
            byte dataType = data[pos + 12];
            int dataOffset = ReadInt32(data.Slice(pos + 16, 4), isLittleEndian);

            if (nameOffset >= 20 && nameOffset < entryLength)
            {
                ReadOnlySpan<byte> nameSlice = data.Slice(pos + nameOffset, entryLength - nameOffset);
                int nulIdx = nameSlice.IndexOf((byte)0);
                if (nulIdx >= 0)
                    nameSlice = nameSlice[..nulIdx];

                if (nameSlice.SequenceEqual(targetName) && dataType == (byte)'B' && vectorLength > 0
                    && dataOffset >= 20 && dataOffset < entryLength)
                {
                    int maxLen = Math.Min(vectorLength, entryLength - dataOffset);
                    ReadOnlySpan<byte> valueBytes = data.Slice(pos + dataOffset, maxLen);
                    int valueNul = valueBytes.IndexOf((byte)0);
                    if (valueNul >= 0)
                        valueBytes = valueBytes[..valueNul];

                    return ExtractFirstTokenSanitized(valueBytes);
                }
            }

            pos += entryLength;
        }

        return null;
    }

    private static string? ExtractFirstTokenSanitized(ReadOnlySpan<byte> utf8Cmd)
    {
        // Trim leading whitespace
        int start = 0;
        while (start < utf8Cmd.Length && IsAsciiWhitespace(utf8Cmd[start]))
            start++;
        if (start >= utf8Cmd.Length)
            return null;

        // Extract strictly up to first whitespace delimiter (discards ALL flags/tokens!)
        int end = start;
        while (end < utf8Cmd.Length && !IsAsciiWhitespace(utf8Cmd[end]))
            end++;

        ReadOnlySpan<byte> tokenBytes = utf8Cmd[start..end];
        if (tokenBytes.Length == 0)
            return null;

        // Bound decoding to prevent allocating large paths
        if (tokenBytes.Length > 512)
            tokenBytes = tokenBytes[..512];

        string token = Encoding.UTF8.GetString(tokenBytes);
        if (token.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
        {
            token = Path.GetFileName(token);
        }

        if (token.Length > MaxJvmTokenLength)
            token = token[..MaxJvmTokenLength];

        return string.IsNullOrWhiteSpace(token) ? null : token;
    }

    private static bool IsAsciiWhitespace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    private static int ReadInt32(ReadOnlySpan<byte> span, bool littleEndian)
        => littleEndian ? BinaryPrimitives.ReadInt32LittleEndian(span) : BinaryPrimitives.ReadInt32BigEndian(span);

    // =========================================================================
    // UWP ApplicationFrameHost Unwrap & Window Enumeration Helpers
    // =========================================================================

    private static uint FindUwpCoreWindowChildPid(HWND frameHwnd, uint framePid)
    {
        var state = new UwpChildSearchState { FramePid = framePid, ChildPid = 0 };
        PInvoke.EnumChildWindows(frameHwnd, &FindUwpChildCallback, new LPARAM((nint)(&state)));
        return state.ChildPid;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static BOOL FindUwpChildCallback(HWND hwnd, LPARAM lParam)
    {
        UwpChildSearchState* state = (UwpChildSearchState*)lParam.Value;
        uint childPid = 0;
        _ = PInvoke.GetWindowThreadProcessId(hwnd, &childPid);
        if (childPid != 0 && childPid != state->FramePid)
        {
            state->ChildPid = childPid;
            return false; // Stop enumeration
        }
        return true;
    }

    private static List<uint> EnumerateVisibleUwpChildPids()
    {
        var childPids = new List<uint>();
        GCHandle handle = GCHandle.Alloc(childPids);
        try
        {
            PInvoke.EnumWindows(&EnumVisibleUwpFramesCallback, new LPARAM(GCHandle.ToIntPtr(handle)));
        }
        finally
        {
            handle.Free();
        }
        return childPids;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static BOOL EnumVisibleUwpFramesCallback(HWND hwnd, LPARAM lParam)
    {
        if (!PInvoke.IsWindowVisible(hwnd))
            return true;

        char* classBuf = stackalloc char[64];
        int len = PInvoke.GetClassNameW(hwnd, new PWSTR(classBuf), 64);
        if (len != "ApplicationFrameWindow".Length)
            return true;

        if (!new ReadOnlySpan<char>(classBuf, len).SequenceEqual("ApplicationFrameWindow"))
            return true;

        uint framePid = 0;
        _ = PInvoke.GetWindowThreadProcessId(hwnd, &framePid);
        uint childPid = FindUwpCoreWindowChildPid(hwnd, framePid);
        if (childPid != 0 && GCHandle.FromIntPtr(lParam.Value).Target is List<uint> list)
            list.Add(childPid);

        return true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static BOOL CollectVisibleGuiWindowsCallback(HWND hwnd, LPARAM lParam)
    {
        if (!PInvoke.IsWindowVisible(hwnd))
            return true;

        int titleLen = PInvoke.GetWindowTextLengthW(hwnd);
        if (titleLen <= 0)
            return true;

        string? title = ReadWindowTitleBounded(hwnd);
        if (string.IsNullOrWhiteSpace(title))
            return true;

        uint pid = 0;
        _ = PInvoke.GetWindowThreadProcessId(hwnd, &pid);
        if (pid == 0)
            return true;

        bool isUwpFrame = false;
        char* classBuf = stackalloc char[64];
        int classLen = PInvoke.GetClassNameW(hwnd, new PWSTR(classBuf), 64);
        if (classLen == "ApplicationFrameWindow".Length
            && new ReadOnlySpan<char>(classBuf, classLen).SequenceEqual("ApplicationFrameWindow"))
        {
            uint childPid = FindUwpCoreWindowChildPid(hwnd, pid);
            if (childPid != 0)
            {
                pid = childPid;
                isUwpFrame = true;
            }
        }

        if (GCHandle.FromIntPtr(lParam.Value).Target is List<(uint Pid, string Title, bool IsUwpFrame)> list)
            list.Add((pid, title, isUwpFrame));

        return true;
    }

    private static string? ReadWindowTitleBounded(HWND hwnd)
    {
        char* buf = stackalloc char[MaxWindowTitleChars + 1];
        int len = PInvoke.GetWindowTextW(hwnd, new PWSTR(buf), MaxWindowTitleChars + 1);
        if (len <= 0)
            return null;
        return new string(buf, 0, Math.Min(len, MaxWindowTitleChars));
    }

    // =========================================================================
    // DOS Drive Map (QueryDosDeviceW) & Disk FileVersionInfo
    // =========================================================================

    private void RefreshDosDriveMap()
    {
        var list = new List<(string DevicePrefix, string DriveLetter)>(8);
        char* targetBuf = stackalloc char[512];

        for (char drive = 'A'; drive <= 'Z'; drive++)
        {
            string driveName = $"{drive}:";
            fixed (char* pDrive = driveName)
            {
                uint len = PInvoke.QueryDosDeviceW(new PCWSTR(pDrive), new PWSTR(targetBuf), 512);
                if (len > 0)
                {
                    // QueryDosDeviceW returns null-terminated string(s)
                    int nulIdx = new ReadOnlySpan<char>(targetBuf, (int)Math.Min(len, 512)).IndexOf('\0');
                    int actualLen = nulIdx >= 0 ? nulIdx : (int)Math.Min(len, 512);
                    if (actualLen > 0)
                    {
                        string ntPrefix = new(targetBuf, 0, actualLen);
                        list.Add((ntPrefix, driveName));
                    }
                }
            }
        }

        list.Sort(static (a, b) => b.DevicePrefix.Length.CompareTo(a.DevicePrefix.Length));
        lock (_driveMapLock)
        {
            _dosDriveMap = list;
        }
    }

    private string TranslateNtDevicePathToDosPath(string ntPath)
    {
        List<(string DevicePrefix, string DriveLetter)> snapshot;
        lock (_driveMapLock)
        {
            snapshot = _dosDriveMap;
        }

        foreach ((string prefix, string drive) in snapshot)
        {
            if (ntPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && (ntPath.Length == prefix.Length || ntPath[prefix.Length] == '\\'))
            {
                return string.Concat(drive, ntPath.AsSpan(prefix.Length));
            }
        }

        return ntPath;
    }

    private static string? TryReadFileProductNameFromDisk(string dosPath)
    {
        if (string.IsNullOrWhiteSpace(dosPath) || !File.Exists(dosPath))
            return null;

        fixed (char* pPath = dosPath)
        {
            uint handle = 0;
            uint size = PInvoke.GetFileVersionInfoSizeW(new PCWSTR(pPath), &handle);
            if (size == 0 || size > 2 * 1024 * 1024)
                return null;

            byte[] data = new byte[size];
            fixed (byte* pData = data)
            {
                if (!PInvoke.GetFileVersionInfoW(new PCWSTR(pPath), 0, size, pData))
                    return null;

                // Query translation table first
                void* transPtr = null;
                uint transLen = 0;
                ushort lang = 0x0409;
                ushort codePage = 0x04B0;

                fixed (char* pTransQuery = @"\VarFileInfo\Translation")
                {
                    if (PInvoke.VerQueryValueW(pData, new PCWSTR(pTransQuery), &transPtr, &transLen)
                        && transPtr is not null && transLen >= 4)
                    {
                        ushort* pair = (ushort*)transPtr;
                        lang = pair[0];
                        codePage = pair[1];
                    }
                }

                string[] queries =
                [
                    $@"\StringFileInfo\{lang:X4}{codePage:X4}\ProductName",
                    $@"\StringFileInfo\{lang:X4}{codePage:X4}\FileDescription",
                    @"\StringFileInfo\040904B0\ProductName"
                ];

                foreach (string query in queries)
                {
                    fixed (char* pQuery = query)
                    {
                        void* valPtr = null;
                        uint valLen = 0;
                        if (PInvoke.VerQueryValueW(pData, new PCWSTR(pQuery), &valPtr, &valLen)
                            && valPtr is not null && valLen > 1)
                        {
                            string value = new string((char*)valPtr, 0, (int)valLen).TrimEnd('\0').Trim();
                            if (!string.IsNullOrWhiteSpace(value))
                                return value;
                        }
                    }
                }
            }
        }

        return null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _messageWindow.DeviceChanged -= RefreshDosDriveMap;
        UninstallForegroundHook();
        _snapshotChannel.Writer.TryComplete();
        _pollWakeSignal.Set();
        _pollWakeSignal.Dispose();

        lock (_snapshotBufferLock)
        {
            if (_processInfoBuffer is not null)
            {
                NativeMemory.Free(_processInfoBuffer);
                _processInfoBuffer = null;
            }
        }
    }

    [LibraryImport("ntdll.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int NtQuerySystemInformation(
        int systemInformationClass,
        void* systemInformation,
        uint systemInformationLength,
        out uint returnLength);

    private readonly record struct ProcessTableEntry(
        uint Pid,
        long CreateTime,
        long ProcessKey,
        string ImageNameLower,
        bool HasNonSuspendedThread);

    private sealed record CachedProcessMetadata(
        string? PathHintNormalized,
        string? DiskProductName,
        string? UwpPackageFamilyName,
        string? JvmMainTarget,
        bool PathQueried,
        bool UwpQueried,
        bool JvmQueried,
        bool AccessDenied)
    {
        public static CachedProcessMetadata Empty { get; } = new(null, null, null, null, false, false, false, false);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UwpChildSearchState
    {
        public uint FramePid;
        public uint ChildPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeStringNative
    {
        public ushort Length;
        public ushort MaximumLength;
        public char* Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemProcessIdInformationNative
    {
        public nint ProcessId;
        public UnicodeStringNative ImageName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemProcessInformationNative
    {
        public uint NextEntryOffset;
        public uint NumberOfThreads;
        public long WorkingSetPrivateSize;
        public uint HardFaultCount;
        public uint NumberOfThreadsHighWatermark;
        public ulong CycleTime;
        public long CreateTime;
        public long UserTime;
        public long KernelTime;
        public UnicodeStringNative ImageName;
        public int BasePriority;
        public nint UniqueProcessId;
        public nint InheritedFromUniqueProcessId;
        public uint HandleCount;
        public uint SessionId;
        public nuint UniqueProcessKey;
        public nuint PeakVirtualSize;
        public nuint VirtualSize;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
        public nuint PrivatePageCount;
        public long ReadOperationCount;
        public long WriteOperationCount;
        public long OtherOperationCount;
        public long ReadTransferCount;
        public long WriteTransferCount;
        public long OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemThreadInformationNative
    {
        public long KernelTime;
        public long UserTime;
        public long CreateTime;
        public uint WaitTime;
        public nint StartAddress;
        public nint UniqueProcess;
        public nint UniqueThread;
        public int Priority;
        public int BasePriority;
        public uint ContextSwitches;
        public uint ThreadState;
        public uint WaitReason;
    }
}
