using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Provider;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using Google.Common.Util.Concurrent;
using Java.Util.Concurrent;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.UI.Services;
using AndroidUri = Android.Net.Uri;

namespace WhatAmIPlaying.Android.Platform;

/// <summary>
/// Android permission health checker, Android 13-16 Restricted Settings detector,
/// Android 12+ App Hibernation checker (PackageManagerCompat), and crash-proof OEM ROM deep-link helper.
/// </summary>
public sealed class AndroidOemHealthService
{
    private static readonly HashSet<string> TrustedSessionInstallers = new(StringComparer.OrdinalIgnoreCase)
    {
        "dev.imranr.obtainium",
        "dev.imranr.obtainium.fdroid",
        "org.fdroid.fdroid",
        "com.looker.droidify",
        "com.machiav3lli.fdroid",
        "com.android.vending",
        "com.aurora.store"
    };

    private readonly Context _context;
    private readonly DiagnosticRingBuffer? _diagnostics;
    private readonly string _packageName;

    public AndroidOemHealthService(Context context, DiagnosticRingBuffer? diagnostics = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _diagnostics = diagnostics;
        _packageName = context.PackageName ?? string.Empty;
    }

    public bool HasUsageAccess()
    {
        try
        {
            if (_context.GetSystemService(Context.AppOpsService) is not AppOpsManager appOps)
                return false;

            int uid = Process.MyUid();
            AppOpsManagerMode mode = OperatingSystem.IsAndroidVersionAtLeast(29)
                ? UnsafeCheckOpNoThrowCompat(appOps, uid, _packageName)
                : CheckOpNoThrowLegacy(appOps, uid, _packageName);

            return mode == AppOpsManagerMode.Allowed;
        }
        catch
        {
            return false;
        }
    }

    public bool HasNotificationAccess()
    {
        try
        {
            ICollection<string>? enabled = NotificationManagerCompat.GetEnabledListenerPackages(_context);
            return enabled is not null && enabled.Contains(_packageName);
        }
        catch
        {
            return false;
        }
    }

    public bool HasRuntimePostNotificationsPermission()
    {
        try
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(33))
                return true;

            Permission granted = ContextCompat.CheckSelfPermission(_context, Manifest.Permission.PostNotifications);
            return granted == Permission.Granted;
        }
        catch
        {
            return false;
        }
    }

    public bool AreNotificationsEnabled()
    {
        try
        {
            return NotificationManagerCompat.From(_context)?.AreNotificationsEnabled() ?? true;
        }
        catch
        {
            return false;
        }
    }

    public bool HasPostNotificationsPermission()
        => HasRuntimePostNotificationsPermission() && AreNotificationsEnabled();

    public bool IsIgnoringBatteryOptimizations()
    {
        try
        {
            if (_context.GetSystemService(Context.PowerService) is PowerManager pm)
                return pm.IsIgnoringBatteryOptimizations(_packageName);
            return false;
        }
        catch
        {
            return false;
        }
    }

    public bool IsRawSideloadInstall()
    {
        try
        {
            PackageManager? pm = _context.PackageManager;
            if (pm is null)
                return false;

            string? installer = OperatingSystem.IsAndroidVersionAtLeast(30)
                ? pm.GetInstallSourceInfo(_packageName).InstallingPackageName
                : GetInstallerPackageNameLegacy(pm, _packageName);

            if (string.IsNullOrWhiteSpace(installer))
                return true;

            return !TrustedSessionInstallers.Contains(installer);
        }
        catch
        {
            return false;
        }
    }

    public Task<bool> IsAppHibernationExemptAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            try
            {
                IListenableFuture? future = PackageManagerCompat.GetUnusedAppRestrictionsStatus(_context);
                if (future is null)
                    return true;

                Java.Lang.Object? raw = future.Get(1500, TimeUnit.Milliseconds!);
                if (raw is Java.Lang.Integer intVal)
                {
                    int status = intVal.IntValue();
                    return status is UnusedAppRestrictionsConstants.Disabled
                        or UnusedAppRestrictionsConstants.FeatureNotAvailable;
                }

                return true;
            }
            catch
            {
                return true;
            }
        }, ct);
    }

    public bool DetectHarmonyOsNextUnsupported()
    {
        // HarmonyOS NEXT dropped Android APK execution entirely; HarmonyOS 4.x/EMUI still runs ART APKs.
        // Defensively inspect system property metadata without ever throwing.
        try
        {
            string display = Build.Display ?? string.Empty;
            string fingerprint = Build.Fingerprint ?? string.Empty;
            return display.Contains("HarmonyOS NEXT", StringComparison.OrdinalIgnoreCase)
                   || fingerprint.Contains("ohos_next", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public async Task<AndroidHealthSnapshot> GetSnapshotAsync(CancellationToken ct = default)
    {
        bool hasUsage = HasUsageAccess();
        bool hasNotifAccess = HasNotificationAccess();
        bool hasPostNotif = HasPostNotificationsPermission();
        bool batteryExempt = IsIgnoringBatteryOptimizations();
        bool hibernationExempt = await IsAppHibernationExemptAsync(ct).ConfigureAwait(false);
        int apiLevel = (int)Build.VERSION.SdkInt;

        // [P1-3] Restricted Settings triggers on raw sideload for API >= 35 Usage Access OR API >= 33 Notification Access
        bool isRawSideload = IsRawSideloadInstall();
        bool restrictedLikely = isRawSideload
                                && ((apiLevel >= 35 && !hasUsage)
                                    || (apiLevel >= 33 && !hasNotifAccess));

        return new AndroidHealthSnapshot(
            OemBrand: Build.Manufacturer ?? "Android",
            OemModel: Build.Model ?? "Device",
            AndroidApiLevel: apiLevel,
            HasUsageAccess: hasUsage,
            HasNotificationAccess: hasNotifAccess,
            HasPostNotificationsPermission: hasPostNotif,
            IsIgnoringBatteryOptimizations: batteryExempt,
            IsAppHibernationExempt: hibernationExempt,
            IsRestrictedSettingsLikelyActive: restrictedLikely,
            IsHarmonyOsNextUnsupported: DetectHarmonyOsNextUnsupported());
    }

    /// <summary>
    /// Safely opens OEM-specific autostart/battery management screens (HyperOS/ColorOS/OriginOS/HarmonyOS 4.x/One UI)
    /// wrapped strictly in try/catch (Exception) to survive unexported Activity SecurityException / ActivityNotFoundException,
    /// always falling back cleanly to ActionApplicationDetailsSettings.
    /// </summary>
    public bool TryOpenOemKeepAliveSettings(Context launchContext)
    {
        string manufacturer = (Build.Manufacturer ?? string.Empty).ToLowerInvariant();
        (string Package, string Activity)[] candidates = manufacturer switch
        {
            "xiaomi" or "redmi" or "poco" =>
            [
                ("com.miui.securitycenter", "com.miui.permcenter.autostart.AutoStartManagementActivity"),
                ("com.miui.securitycenter", "com.miui.powerkeeper.ui.HiddenAppsConfigActivity")
            ],
            "oppo" or "oneplus" or "realme" =>
            [
                ("com.coloros.safecenter", "com.coloros.safecenter.permission.startup.StartupAppListActivity"),
                ("com.oplus.battery", "com.oplus.powermanager.fuelgaue.PowerUsageModelActivity")
            ],
            "vivo" or "iqoo" =>
            [
                ("com.vivo.permissionmanager", "com.vivo.permissionmanager.activity.BgStartUpManagerActivity"),
                ("com.iqoo.secure", "com.iqoo.secure.ui.phoneoptimize.BgStartUpManager")
            ],
            "huawei" or "honor" =>
            [
                ("com.huawei.systemmanager", "com.huawei.systemmanager.startupmgr.ui.StartupNormalAppListActivity"),
                ("com.huawei.systemmanager", "com.huawei.systemmanager.optimize.process.ProtectActivity")
            ],
            "samsung" =>
            [
                ("com.samsung.android.lool", "com.samsung.android.sm.battery.ui.BatteryActivity")
            ],
            _ => []
        };

        foreach (var (pkg, cls) in candidates)
        {
            if (TryStartActivitySafe(launchContext, new Intent().SetComponent(new ComponentName(pkg, cls))))
                return true;
        }

        return OpenAppDetailsSettings(launchContext);
    }

    public bool OpenAppDetailsSettings(Context launchContext)
    {
        var intent = new Intent(Settings.ActionApplicationDetailsSettings)
            .SetData(AndroidUri.FromParts("package", _packageName, null));
        return TryStartActivitySafe(launchContext, intent);
    }

    public bool OpenUsageAccessSettings(Context launchContext)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            var direct = new Intent(Settings.ActionUsageAccessSettings)
                .SetData(AndroidUri.FromParts("package", _packageName, null));
            if (TryStartActivitySafe(launchContext, direct))
                return true;
        }

        return TryStartActivitySafe(launchContext, new Intent(Settings.ActionUsageAccessSettings));
    }

    public bool OpenNotificationListenerSettings(Context launchContext)
    {
        return TryStartActivitySafe(launchContext, new Intent(Settings.ActionNotificationListenerSettings));
    }

    public bool OpenAppNotificationSettings(Context launchContext)
    {
        var intent = new Intent(Settings.ActionAppNotificationSettings)
            .PutExtra(Settings.ExtraAppPackage, _packageName);
        if (TryStartActivitySafe(launchContext, intent))
            return true;

        return OpenAppDetailsSettings(launchContext);
    }

    public bool OpenBatteryOptimizationRequest(Context launchContext)
    {
        var direct = new Intent(Settings.ActionRequestIgnoreBatteryOptimizations)
            .SetData(AndroidUri.FromParts("package", _packageName, null));
        if (TryStartActivitySafe(launchContext, direct))
            return true;

        if (TryStartActivitySafe(launchContext, new Intent(Settings.ActionIgnoreBatteryOptimizationSettings)))
            return true;

        return TryOpenOemKeepAliveSettings(launchContext);
    }

    public bool TryStartActivitySafe(Context launchContext, Intent intent)
    {
        try
        {
            if (launchContext is not Activity)
                intent.AddFlags(ActivityFlags.NewTask);
            launchContext.StartActivity(intent);
            return true;
        }
        catch (Exception ex)
        {
            _diagnostics?.Record(DiagnosticLevel.Info, "Monitor", "OEM_INTENT_FALLBACK",
                $"Settings intent fallback ({ex.GetType().Name}).");
            return false;
        }
    }

#pragma warning disable CA1416, CA1422 // API-level guarded compat wrappers (API 26-28 CheckOpNoThrow; API 29-36 UnsafeCheckOpNoThrow)
    private static AppOpsManagerMode UnsafeCheckOpNoThrowCompat(AppOpsManager appOps, int uid, string packageName)
        => appOps.UnsafeCheckOpNoThrow(AppOpsManager.OpstrGetUsageStats, uid, packageName);

    private static AppOpsManagerMode CheckOpNoThrowLegacy(AppOpsManager appOps, int uid, string packageName)
        => appOps.CheckOpNoThrow(AppOpsManager.OpstrGetUsageStats, uid, packageName);

    private static string? GetInstallerPackageNameLegacy(PackageManager pm, string packageName)
        => pm.GetInstallerPackageName(packageName);
#pragma warning restore CA1416, CA1422
}
