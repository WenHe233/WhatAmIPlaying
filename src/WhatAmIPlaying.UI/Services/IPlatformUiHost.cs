namespace WhatAmIPlaying.UI.Services;

using Avalonia;
using WhatAmIPlaying.Core.Domain;

/// <summary>
/// Live Android OEM &amp; permission health snapshot supplied by WhatAmIPlaying.Android.
/// </summary>
public sealed record AndroidHealthSnapshot(
    string OemBrand,
    string OemModel,
    int AndroidApiLevel,
    bool HasUsageAccess,
    bool HasNotificationAccess,
    bool HasPostNotificationsPermission,
    bool IsIgnoringBatteryOptimizations,
    bool IsAppHibernationExempt,
    bool IsRestrictedSettingsLikelyActive,
    bool IsHarmonyOsNextUnsupported = false
)
{
    public bool NeedsAttention =>
        !HasUsageAccess || !HasPostNotificationsPermission || !IsIgnoringBatteryOptimizations;
}

/// <summary>
/// Result returned by Windows Velopack update check.
/// </summary>
public sealed record WindowsUpdateCheckResult(
    bool UpdateAvailable,
    string? LatestVersion,
    string Message,
    bool IsPortableBuild = false
);

/// <summary>
/// Optional platform bridge injected by WhatAmIPlaying.Windows or WhatAmIPlaying.Android into WaipAvaloniaApp.CreateRootView.
/// All non-core members provide safe defaults so platform hosts only override capabilities they support.
/// </summary>
public interface IPlatformUiHost
{
    PlatformKind PlatformKind { get; }

    Task<bool> OpenUrlAsync(string url, CancellationToken ct = default)
        => Task.FromResult(false);

    Task<bool> CopyTextAsync(string text, CancellationToken ct = default)
        => Task.FromResult(false);

    Task<bool> RequestAndroidUsageAccessAsync(CancellationToken ct = default)
        => Task.FromResult(false);

    /// <summary>
    /// Opens Android Notification Listener access (ACTION_NOTIFICATION_LISTENER_SETTINGS) for Music Sync media sessions ([P0-5]).
    /// </summary>
    Task<bool> RequestAndroidNotificationAccessAsync(CancellationToken ct = default)
        => Task.FromResult(false);

    /// <summary>
    /// Requests Android runtime POST_NOTIFICATIONS permission (API 33+) or opens app notification settings ([P0-5]).
    /// Used by Onboarding Step 3 and Settings OEM Health Card.
    /// </summary>
    Task<bool> RequestAndroidPostNotificationsAsync(CancellationToken ct = default)
        => Task.FromResult(false);

    Task<bool> RequestAndroidBatteryExemptionAsync(CancellationToken ct = default)
        => Task.FromResult(false);

    Task<bool> OpenAndroidAppDetailsAsync(CancellationToken ct = default)
        => Task.FromResult(false);

    /// <summary>
    /// Opens OEM-specific autostart / background keep-alive settings (HyperOS, ColorOS, OriginOS, HarmonyOS, One UI) ([P1-12]).
    /// </summary>
    Task<bool> OpenAndroidOemKeepAliveSettingsAsync(CancellationToken ct = default)
        => Task.FromResult(false);

    /// <summary>
    /// Raised when the host app returns to foreground (e.g. Android MainActivity.OnResume)
    /// so UI refreshes Android permissions and OEM health snapshots automatically ([P0-6]).
    /// </summary>
    event Action? AppResumed
    {
        add { }
        remove { }
    }

    /// <summary>
    /// Extra platform insets not covered by Avalonia's IInsetsManager.SafeAreaPadding
    /// (e.g. Android 15/16 tablet/freeform CaptionBar inset) ([P0-4]).
    /// </summary>
    Thickness ExtraSystemInsets => default;

    /// <summary>
    /// Raised whenever <see cref="ExtraSystemInsets"/> changes ([P0-4]).
    /// </summary>
    event Action<Thickness>? ExtraSystemInsetsChanged
    {
        add { }
        remove { }
    }

    /// <summary>
    /// Notifies the host platform whenever the effective UI theme resolves to Light or Dark
    /// so Android MainActivity can synchronize system bar icon contrast and window background ([P0-4]).
    /// </summary>
    void SyncSystemBarTheme(bool isDarkTheme) { }

    Task<AndroidHealthSnapshot?> GetAndroidHealthSnapshotAsync(CancellationToken ct = default)
        => Task.FromResult<AndroidHealthSnapshot?>(null);

    Task<WindowsUpdateCheckResult?> CheckForWindowsUpdatesAsync(CancellationToken ct = default)
        => Task.FromResult<WindowsUpdateCheckResult?>(null);

    /// <summary>
    /// Non-null when Windows detects StartupApproved\Run was disabled in Task Manager,
    /// explaining why Auto-Start must be re-enabled from Task Manager -> Startup Apps.
    /// </summary>
    string? OpenAutoStartTaskManagerNote => null;

    /// <summary>
    /// Optional local 5-rolling-backup enumeration when host exposes IConfigStore directly.
    /// </summary>
    Task<IReadOnlyList<ConfigBackupEntry>> ListLocalBackupsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ConfigBackupEntry>>([]);

    /// <summary>
    /// Optional local rolling backup restore when host exposes IConfigStore directly.
    /// </summary>
    Task<AppConfig?> RestoreLocalBackupAsync(string backupId, CancellationToken ct = default)
        => Task.FromResult<AppConfig?>(null);
}

public sealed class NullPlatformUiHost : IPlatformUiHost
{
    public static NullPlatformUiHost Instance { get; } = new();

    private NullPlatformUiHost() { }

    public PlatformKind PlatformKind => PlatformKind.Unknown;
}
