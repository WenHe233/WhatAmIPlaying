using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Android.App;
using Android.App.Usage;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views.InputMethods;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Rules;
using WhatAmIPlaying.Core.Sanitization;

namespace WhatAmIPlaying.Android.Monitors;

/// <summary>
/// Event-driven UsageStatsManager activity monitor for Android 8.0-16:
/// - Queries at 2.5s ONLY while IsInteractive &amp;&amp; !IsKeyguardLocked (strictly 0 Hz while screen off/locked).
/// - Uses API 35+ UsageEventsQuery server-side event filtering when available.
/// - Deduplicates [lastProcessedTs - 5s, now] overlap window and retains currentForegroundPackage during long idle-event sessions.
/// - Lowercases PlatformId on ingest ([P1-7]).
/// - Decouples split-screen multi-resume via activeVisibleStack (removes ONLY on ActivityStopped) ([P2-2]).
/// - Detects dialer/InCallUI surfaces for 45s CallOrDialer hold without READ_PHONE_STATE ([P1-4]).
/// - Discovers launchable apps strictly via &lt;queries&gt; ACTION_MAIN/CATEGORY_LAUNCHER (zero QUERY_ALL_PACKAGES).
/// </summary>
public sealed class AndroidActivityMonitor : IActivityMonitor, IDisposable
{
    private static readonly TimeSpan ActivePollInterval = TimeSpan.FromMilliseconds(2500);
    private const long InitialLookbackMs = 60_000;
    private const long OverlapWindowMs = 5_000;
    private const int MaxDedupEntries = 512;
    private const int MaxSplitScreenStackDepth = 3;

    // Wire-stable UsageEvents.Event constants across API 26-36 (avoids CA1416 on API 28/29 enum aliases)
    private const int EventActivityResumed = 1;       // MOVE_TO_FOREGROUND / ACTIVITY_RESUMED
    private const int EventActivityPaused = 2;        // MOVE_TO_BACKGROUND / ACTIVITY_PAUSED
    private const int EventScreenNonInteractive = 16; // SCREEN_NON_INTERACTIVE (API 28+)
    private const int EventKeyguardShown = 17;        // KEYGUARD_SHOWN (API 28+)
    private const int EventActivityStopped = 23;      // ACTIVITY_STOPPED (API 29+)

    private readonly Context _context;
    private readonly TimeProvider _time;
    private readonly DiagnosticRingBuffer? _diagnostics;
    private readonly string _ownPackageName;
    private readonly UsageStatsManager? _usageStatsManager;
    private readonly PowerManager? _powerManager;
    private readonly KeyguardManager? _keyguardManager;

    private readonly Lock _stateLock = new();
    private readonly LinkedList<VisiblePackageEntry> _activeVisibleStack = new();
    private readonly HashSet<EventDedupKey> _dedupSet = [];
    private readonly Queue<EventDedupKey> _dedupQueue = new();
    private readonly ConcurrentDictionary<string, string> _labelCache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _screenWakeSignal = new(0, 1);

    private HashSet<string> _homeLauncherPackages = new(StringComparer.Ordinal);
    private HashSet<string> _imePackages = new(StringComparer.Ordinal);
    private long _lastSystemPackagesRefreshTs;

    private long _lastProcessedEventTsMs;
    private string? _currentForegroundPackage;
    private string? _activeCallOrDialerPackage;
    private bool _disposed;

    public AndroidActivityMonitor(
        Context context,
        TimeProvider timeProvider,
        DiagnosticRingBuffer? diagnostics = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _time = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _diagnostics = diagnostics;
        _ownPackageName = (context.PackageName ?? string.Empty).ToLowerInvariant();

        _usageStatsManager = context.GetSystemService(Context.UsageStatsService) as UsageStatsManager;
        _powerManager = context.GetSystemService(Context.PowerService) as PowerManager;
        _keyguardManager = context.GetSystemService(Context.KeyguardService) as KeyguardManager;

        RefreshTransientSystemPackages();
    }

    public bool IsScreenInteractiveUnlocked()
    {
        bool interactive = _powerManager?.IsInteractive ?? true;
        bool locked = _keyguardManager?.IsKeyguardLocked ?? false;
        return interactive && !locked;
    }

    /// <summary>
    /// Invoked by AndroidIdleStateMonitor on ACTION_SCREEN_OFF / ACTION_USER_PRESENT
    /// to pause UsageStats polling to 0 Hz immediately on screen-off and wake cleanly on unlock.
    /// </summary>
    public void SignalScreenStateChanged(bool interactiveUnlocked)
    {
        if (!interactiveUnlocked)
        {
            lock (_stateLock)
            {
                _activeVisibleStack.Clear();
                _activeCallOrDialerPackage = null;
            }
        }

        try
        {
            if (_screenWakeSignal.CurrentCount == 0)
                _screenWakeSignal.Release();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SemaphoreFullException)
        {
        }
    }

    public async IAsyncEnumerable<ActivitySnapshot> WatchAsync([EnumeratorCancellation] CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (!IsScreenInteractiveUnlocked())
            {
                // Strictly 0 Hz UsageStats polling while screen is off or locked
                await WaitForScreenWakeOrDelayAsync(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                continue;
            }

            ActivitySnapshot? snapshot = PollUsageEventsOnce();
            if (snapshot is not null)
                yield return snapshot;

            await WaitForScreenWakeOrDelayAsync(ActivePollInterval, ct).ConfigureAwait(false);
        }
    }

    public Task<IReadOnlyList<SelectableApp>> ListSelectableAppsAsync(CancellationToken ct)
    {
        return Task.Run<IReadOnlyList<SelectableApp>>(() =>
        {
            PackageManager? pm = _context.PackageManager;
            if (pm is null)
                return [];

            using var launcherIntent = new Intent(Intent.ActionMain);
            launcherIntent.AddCategory(Intent.CategoryLauncher);

            IList<ResolveInfo>? resolved;
            try
            {
                resolved = OperatingSystem.IsAndroidVersionAtLeast(33)
                    ? pm.QueryIntentActivities(launcherIntent, PackageManager.ResolveInfoFlags.Of(0))
                    : QueryIntentActivitiesLegacy(pm, launcherIntent);
            }
            catch (Exception ex)
            {
                _diagnostics?.Record(DiagnosticLevel.Warning, "Monitor", "QUERY_LAUNCHER_APPS_FAILED",
                    $"QueryIntentActivities failed: {ex.GetType().Name}.");
                return [];
            }

            if (resolved is null || resolved.Count == 0)
                return [];

            HashSet<string> runningNow;
            lock (_stateLock)
            {
                runningNow = new HashSet<string>(StringComparer.Ordinal);
                if (_currentForegroundPackage is not null)
                    runningNow.Add(_currentForegroundPackage);
                foreach (VisiblePackageEntry entry in _activeVisibleStack)
                    runningNow.Add(entry.Package);
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var apps = new List<SelectableApp>(resolved.Count);

            foreach (ResolveInfo info in resolved)
            {
                ct.ThrowIfCancellationRequested();

                string? rawPkg = info.ActivityInfo?.PackageName;
                if (string.IsNullOrWhiteSpace(rawPkg))
                    continue;

                // Strictly lowercase PlatformId on ingest ([P1-7])
                string pkg = rawPkg.ToLowerInvariant();
                if (pkg == _ownPackageName || LauncherIgnoreList.Contains(pkg) || !seen.Add(pkg))
                    continue;

                string displayName;
                try
                {
                    displayName = info.LoadLabel(pm)?.Trim() ?? pkg;
                }
                catch
                {
                    displayName = pkg;
                }

                if (displayName.Length == 0)
                    displayName = pkg;

                _labelCache[pkg] = displayName;

                bool isBlocked = HardSensitiveDenylist.IsBlockedApp(PlatformKind.Android, pkg);
                string? matchedPresetId = PresetCatalog.FindByPlatformId(PlatformKind.Android, pkg)?.PresetId;

                apps.Add(new SelectableApp(
                    PlatformId: pkg,
                    DisplayName: displayName,
                    Platform: PlatformKind.Android,
                    IsCurrentlyRunning: runningNow.Contains(pkg),
                    IsBlockedByHardDenylist: isBlocked,
                    MatchedPresetId: matchedPresetId));
            }

            apps.Sort(static (a, b) =>
            {
                int blockCmp = a.IsBlockedByHardDenylist.CompareTo(b.IsBlockedByHardDenylist);
                if (blockCmp != 0)
                    return blockCmp;

                int presetCmp = (a.MatchedPresetId is null).CompareTo(b.MatchedPresetId is null);
                if (presetCmp != 0)
                    return presetCmp;

                return StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName, b.DisplayName);
            });

            return apps;
        }, ct);
    }

    private ActivitySnapshot? PollUsageEventsOnce()
    {
        if (_usageStatsManager is null)
            return null;

        long nowMono = _time.GetTimestamp();
        if (_time.GetElapsedTime(_lastSystemPackagesRefreshTs) > TimeSpan.FromMinutes(10))
            RefreshTransientSystemPackages();

        long nowMs = Java.Lang.JavaSystem.CurrentTimeMillis();
        long startMs;
        lock (_stateLock)
        {
            startMs = _lastProcessedEventTsMs > 0
                ? Math.Max(0, _lastProcessedEventTsMs - OverlapWindowMs)
                : Math.Max(0, nowMs - InitialLookbackMs);
        }

        if (startMs >= nowMs)
            startMs = Math.Max(0, nowMs - OverlapWindowMs);

        UsageEvents? events = null;
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(35))
            {
                using UsageEventsQuery query = new UsageEventsQuery.Builder(startMs, nowMs)
                    .SetEventTypes(
                        (int)UsageEventType.ActivityResumed,
                        (int)UsageEventType.ActivityPaused,
                        (int)UsageEventType.ActivityStopped,
                        (int)UsageEventType.ScreenNonInteractive,
                        (int)UsageEventType.KeyguardShown)
                    .Build();
                events = _usageStatsManager.QueryEvents(query);
            }
            else
            {
                events = _usageStatsManager.QueryEvents(startMs, nowMs);
            }
        }
        catch (Java.Lang.SecurityException)
        {
            // Usage Access permission not granted yet
            return null;
        }
        catch (Exception ex)
        {
            _diagnostics?.Record(DiagnosticLevel.Warning, "Monitor", "USAGE_QUERY_FAILED",
                $"UsageStatsManager.QueryEvents failed: {ex.GetType().Name}.");
            return null;
        }

        if (events is not null)
        {
            using var ev = new UsageEvents.Event();
            long maxSeenTs = _lastProcessedEventTsMs;

            lock (_stateLock)
            {
                while (events.HasNextEvent)
                {
                    if (!events.GetNextEvent(ev))
                        break;

                    long ts = ev.TimeStamp;
                    if (ts > maxSeenTs)
                        maxSeenTs = ts;

                    string rawPkg = ev.PackageName ?? string.Empty;
                    string pkg = rawPkg.ToLowerInvariant();
                    UsageEventType type = ev.EventType;

                    var dedupKey = new EventDedupKey(ts, pkg, (int)type);
                    if (!TryRememberEventLocked(dedupKey))
                        continue;

                    ProcessUsageEventLocked(pkg, type, ts);
                }

                if (maxSeenTs > _lastProcessedEventTsMs)
                    _lastProcessedEventTsMs = maxSeenTs;
            }
        }

        return BuildCurrentSnapshot(nowMono);
    }

    private void ProcessUsageEventLocked(string normalizedPackage, UsageEventType eventType, long eventTsMs)
    {
        switch ((int)eventType)
        {
            case EventScreenNonInteractive:
            case EventKeyguardShown:
                _activeVisibleStack.Clear();
                _activeCallOrDialerPackage = null;
                break;

            case EventActivityResumed:
                if (string.IsNullOrEmpty(normalizedPackage))
                    return;

                if (HardSensitiveDenylist.IsCallOrDialerPackage(normalizedPackage))
                {
                    _activeCallOrDialerPackage = normalizedPackage;
                    _currentForegroundPackage = normalizedPackage;
                    return;
                }

                // Returning from call/dialer
                _activeCallOrDialerPackage = null;

                if (IsOverlayTransientSurfaceLocked(normalizedPackage))
                    return;

                if (_homeLauncherPackages.Contains(normalizedPackage))
                {
                    _activeVisibleStack.Clear();
                    _currentForegroundPackage = null;
                    return;
                }

                PromoteVisiblePackageLocked(normalizedPackage, eventTsMs);
                _currentForegroundPackage = normalizedPackage;
                break;

            case EventActivityPaused:
                // Intentionally keep in _activeVisibleStack so multi-resume split-screen games stay alive!
                break;

            case EventActivityStopped:
                if (string.IsNullOrEmpty(normalizedPackage))
                    return;

                if (_activeCallOrDialerPackage == normalizedPackage)
                    _activeCallOrDialerPackage = null;

                RemoveVisiblePackageLocked(normalizedPackage);

                if (_currentForegroundPackage == normalizedPackage)
                {
                    _currentForegroundPackage = _activeVisibleStack.First?.Value.Package;
                }
                break;
        }
    }

    private void PromoteVisiblePackageLocked(string pkg, long resumedTsMs)
    {
        RemoveVisiblePackageLocked(pkg);
        _activeVisibleStack.AddFirst(new VisiblePackageEntry(pkg, resumedTsMs));

        // Prune stale entries after 2+ unrelated full-screen resumptions (keeps 2-3 split-screen panes intact)
        while (_activeVisibleStack.Count > MaxSplitScreenStackDepth)
            _activeVisibleStack.RemoveLast();
    }

    private void RemoveVisiblePackageLocked(string pkg)
    {
        LinkedListNode<VisiblePackageEntry>? node = _activeVisibleStack.First;
        while (node is not null)
        {
            LinkedListNode<VisiblePackageEntry>? next = node.Next;
            if (string.Equals(node.Value.Package, pkg, StringComparison.Ordinal))
                _activeVisibleStack.Remove(node);
            node = next;
        }
    }

    private bool TryRememberEventLocked(EventDedupKey key)
    {
        if (!_dedupSet.Add(key))
            return false;

        _dedupQueue.Enqueue(key);
        while (_dedupQueue.Count > MaxDedupEntries)
        {
            EventDedupKey oldest = _dedupQueue.Dequeue();
            _dedupSet.Remove(oldest);
        }

        return true;
    }

    private bool IsOverlayTransientSurfaceLocked(string pkg)
    {
        return pkg == _ownPackageName
               || pkg == "com.android.systemui"
               || pkg == "com.android.permissioncontroller"
               || pkg == "com.google.android.permissioncontroller"
               || pkg == "com.android.packageinstaller"
               || pkg == "com.google.android.packageinstaller"
               || pkg == "android"
               || _imePackages.Contains(pkg);
    }

    private ActivitySnapshot BuildCurrentSnapshot(long monotonicTs)
    {
        string? fgPkg;
        string? callPkg;
        List<VisiblePackageEntry> visibleCopy;

        lock (_stateLock)
        {
            fgPkg = _currentForegroundPackage;
            callPkg = _activeCallOrDialerPackage;
            visibleCopy = new List<VisiblePackageEntry>(_activeVisibleStack.Count);
            foreach (VisiblePackageEntry entry in _activeVisibleStack)
                visibleCopy.Add(entry);
        }

        bool inSplitScreen = visibleCopy.Count > 1;
        ObservedApp? foregroundApp = null;
        if (fgPkg is not null)
        {
            long fgKey = 0;
            for (int i = 0; i < visibleCopy.Count; i++)
            {
                if (visibleCopy[i].Package == fgPkg)
                {
                    fgKey = visibleCopy[i].ResumedTsMs;
                    break;
                }
            }

            foregroundApp = new ObservedApp(
                PlatformId: fgPkg,
                DisplayLabel: ResolveAppLabel(fgPkg),
                WindowTitle: null,
                PathHintNormalized: null,
                JvmMainTarget: null,
                IsForeground: true,
                IsVisibleSplitScreen: inSplitScreen,
                IsFullscreen: !inSplitScreen,
                IsAudioActive: false,
                ProcessKey: fgKey);
        }

        var runningApps = new List<ObservedApp>(visibleCopy.Count);
        for (int i = 0; i < visibleCopy.Count; i++)
        {
            VisiblePackageEntry entry = visibleCopy[i];
            bool isFg = string.Equals(entry.Package, fgPkg, StringComparison.Ordinal);
            runningApps.Add(new ObservedApp(
                PlatformId: entry.Package,
                DisplayLabel: ResolveAppLabel(entry.Package),
                WindowTitle: null,
                PathHintNormalized: null,
                JvmMainTarget: null,
                IsForeground: isFg,
                IsVisibleSplitScreen: inSplitScreen || isFg,
                IsFullscreen: isFg && !inSplitScreen,
                IsAudioActive: false,
                ProcessKey: entry.ResumedTsMs));
        }

        TransientInterruptionKind interruption = callPkg is not null
            ? TransientInterruptionKind.CallOrDialer
            : TransientInterruptionKind.None;

        return new ActivitySnapshot(
            ObservedAtUtc: _time.GetUtcNow(),
            MonotonicTimestamp: monotonicTs,
            Platform: PlatformKind.Android,
            ForegroundApp: foregroundApp,
            RunningApps: runningApps,
            Interruption: interruption);
    }

    private string ResolveAppLabel(string normalizedPackage)
    {
        if (_labelCache.TryGetValue(normalizedPackage, out string? cached))
            return cached;

        PackageManager? pm = _context.PackageManager;
        if (pm is null)
            return normalizedPackage;

        try
        {
            ApplicationInfo? appInfo = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? pm.GetApplicationInfo(normalizedPackage, PackageManager.ApplicationInfoFlags.Of(0))
                : GetApplicationInfoLegacy(pm, normalizedPackage);

            string? label = appInfo is not null ? pm.GetApplicationLabel(appInfo)?.Trim() : null;
            string resolved = string.IsNullOrEmpty(label) ? normalizedPackage : label;
            _labelCache[normalizedPackage] = resolved;
            return resolved;
        }
        catch
        {
            _labelCache[normalizedPackage] = normalizedPackage;
            return normalizedPackage;
        }
    }

    private void RefreshTransientSystemPackages()
    {
        _lastSystemPackagesRefreshTs = _time.GetTimestamp();
        var homes = new HashSet<string>(StringComparer.Ordinal);
        var imes = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            PackageManager? pm = _context.PackageManager;
            if (pm is not null)
            {
                using var homeIntent = new Intent(Intent.ActionMain);
                homeIntent.AddCategory(Intent.CategoryHome);

                IList<ResolveInfo>? homeApps = OperatingSystem.IsAndroidVersionAtLeast(33)
                    ? pm.QueryIntentActivities(homeIntent, PackageManager.ResolveInfoFlags.Of(0))
                    : QueryIntentActivitiesLegacy(pm, homeIntent);

                if (homeApps is not null)
                {
                    foreach (ResolveInfo info in homeApps)
                    {
                        string? pkg = info.ActivityInfo?.PackageName;
                        if (!string.IsNullOrWhiteSpace(pkg))
                            homes.Add(pkg.ToLowerInvariant());
                    }
                }
            }
        }
        catch
        {
        }

        try
        {
            if (_context.GetSystemService(Context.InputMethodService) is InputMethodManager imm)
            {
                IList<InputMethodInfo>? enabled = imm.EnabledInputMethodList;
                if (enabled is not null)
                {
                    foreach (InputMethodInfo info in enabled)
                    {
                        if (!string.IsNullOrWhiteSpace(info.PackageName))
                            imes.Add(info.PackageName.ToLowerInvariant());
                    }
                }
            }
        }
        catch
        {
        }

        lock (_stateLock)
        {
            _homeLauncherPackages = homes;
            _imePackages = imes;
        }
    }

    private async Task WaitForScreenWakeOrDelayAsync(TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            if (timeout == Timeout.InfiniteTimeSpan)
                await _screenWakeSignal.WaitAsync(ct).ConfigureAwait(false);
            else
                await _screenWakeSignal.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (System.OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
        }
    }

#pragma warning disable CA1422 // Legacy API < 33 fallback guarded by OperatingSystem.IsAndroidVersionAtLeast(33)
    private static IList<ResolveInfo>? QueryIntentActivitiesLegacy(PackageManager pm, Intent intent)
        => pm.QueryIntentActivities(intent, (PackageInfoFlags)0);

    private static ApplicationInfo? GetApplicationInfoLegacy(PackageManager pm, string packageName)
        => pm.GetApplicationInfo(packageName, (PackageInfoFlags)0);
#pragma warning restore CA1422

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _screenWakeSignal.Dispose();
    }

    private readonly record struct VisiblePackageEntry(string Package, long ResumedTsMs);
    private readonly record struct EventDedupKey(long TimeStamp, string PackageName, int EventType);
}
