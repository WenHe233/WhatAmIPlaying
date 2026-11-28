namespace WhatAmIPlaying.UI.Services;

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

    Task<bool> RequestAndroidNotificationAccessAsync(CancellationToken ct = default)
        => Task.FromResult(false);

    Task<bool> RequestAndroidBatteryExemptionAsync(CancellationToken ct = default)
        => Task.FromResult(false);

    Task<bool> OpenAndroidAppDetailsAsync(CancellationToken ct = default)
        => Task.FromResult(false);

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
