using Android.App;
using Android.Content;
using Avalonia;
using WhatAmIPlaying.Android.Services;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.UI.Services;
using AndroidUri = Android.Net.Uri;

namespace WhatAmIPlaying.Android.Platform;

/// <summary>
/// Android implementation of shared UI host bridge (IPlatformUiHost) wired into WaipAvaloniaApp.CreateRootView.
/// Bridges cleanly separated POST_NOTIFICATIONS vs Notification Listener settings ([P0-5]), OEM keep-alive
/// deep links ([P1-12]), OnResume refresh callbacks ([P0-6]), CaptionBar extra insets &amp; system bar theme ([P0-4]),
/// clipboard, URL opening, and rolling backups.
/// </summary>
public sealed class AndroidPlatformUiHost : IPlatformUiHost
{
    private readonly Context _appContext;
    private readonly AndroidOemHealthService _healthService;
    private readonly IConfigStore _configStore;

    private readonly Lock _stateLock = new();
    private WeakReference<MainActivity>? _currentActivity;
    private Thickness _extraSystemInsets;
    private bool? _lastIsDarkTheme;

    public AndroidPlatformUiHost(
        Context appContext,
        AndroidOemHealthService healthService,
        IConfigStore configStore,
        Func<IAppController> getController)
    {
        _appContext = appContext ?? throw new ArgumentNullException(nameof(appContext));
        _healthService = healthService ?? throw new ArgumentNullException(nameof(healthService));
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        ArgumentNullException.ThrowIfNull(getController);
    }

    public PlatformKind PlatformKind => PlatformKind.Android;

    public event Action? AppResumed;

    public Thickness ExtraSystemInsets
    {
        get
        {
            lock (_stateLock)
                return _extraSystemInsets;
        }
    }

    public event Action<Thickness>? ExtraSystemInsetsChanged;

    public void AttachActivity(MainActivity activity)
    {
        bool? cachedDarkTheme;
        lock (_stateLock)
        {
            _currentActivity = new WeakReference<MainActivity>(activity);
            cachedDarkTheme = _lastIsDarkTheme;
        }

        if (cachedDarkTheme is { } isDark)
            activity.SyncSystemBarTheme(isDark);
    }

    public void DetachActivity(MainActivity activity)
    {
        lock (_stateLock)
        {
            if (_currentActivity is not null
                && _currentActivity.TryGetTarget(out MainActivity? current)
                && ReferenceEquals(current, activity))
            {
                _currentActivity = null;
            }
        }
    }

    public void NotifyAppResumed()
    {
        try
        {
            AppResumed?.Invoke();
        }
        catch
        {
        }
    }

    public void UpdateExtraSystemInsets(Thickness insets)
    {
        bool changed = false;
        lock (_stateLock)
        {
            if (_extraSystemInsets != insets)
            {
                _extraSystemInsets = insets;
                changed = true;
            }
        }

        if (changed)
        {
            try
            {
                ExtraSystemInsetsChanged?.Invoke(insets);
            }
            catch
            {
            }
        }
    }

    public void SyncSystemBarTheme(bool isDarkTheme)
    {
        MainActivity? active;
        lock (_stateLock)
        {
            _lastIsDarkTheme = isDarkTheme;
            active = GetActiveActivityLocked();
        }

        active?.SyncSystemBarTheme(isDarkTheme);
    }

    private MainActivity? GetActiveActivity()
    {
        lock (_stateLock)
            return GetActiveActivityLocked();
    }

    private MainActivity? GetActiveActivityLocked()
    {
        if (_currentActivity is not null
            && _currentActivity.TryGetTarget(out MainActivity? activity)
            && !activity.IsFinishing
            && !activity.IsDestroyed)
        {
            return activity;
        }

        return null;
    }

    private Context ResolveLaunchContext()
        => (Context?)GetActiveActivity() ?? _appContext;

    public Task<bool> OpenUrlAsync(string url, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed)
            || (parsed.Scheme != Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttp))
        {
            return Task.FromResult(false);
        }

        var intent = new Intent(Intent.ActionView, AndroidUri.Parse(url));
        return Task.FromResult(_healthService.TryStartActivitySafe(ResolveLaunchContext(), intent));
    }

    public Task<bool> CopyTextAsync(string text, CancellationToken ct = default)
    {
        try
        {
            if (_appContext.GetSystemService(Context.ClipboardService) is not ClipboardManager clipboard)
                return Task.FromResult(false);

            using ClipData? clip = ClipData.NewPlainText("WhatAmIPlaying", text);
            if (clip is null)
                return Task.FromResult(false);

            clipboard.PrimaryClip = clip;
            return Task.FromResult(true);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    public Task<bool> RequestAndroidUsageAccessAsync(CancellationToken ct = default)
        => Task.FromResult(_healthService.OpenUsageAccessSettings(ResolveLaunchContext()));

    /// <summary>
    /// Strictly handles Android notification display permission (POST_NOTIFICATIONS on API 33+ and
    /// app notification master switch) — never opens Notification Listener settings ([P0-5]).
    /// </summary>
    public async Task<bool> RequestAndroidPostNotificationsAsync(CancellationToken ct = default)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            if (_healthService.HasRuntimePostNotificationsPermission())
            {
                // [P0-5] Break the dead-loop button when runtime permission is Granted
                // but the user disabled the system app notifications master switch.
                if (!_healthService.AreNotificationsEnabled())
                    return _healthService.OpenAppNotificationSettings(ResolveLaunchContext());

                await RestoreForegroundNotificationIfActiveAsync(ct).ConfigureAwait(false);
                return true;
            }

            if (GetActiveActivity() is { } activity)
            {
                bool granted = await activity.RequestPostNotificationsPermissionAsync(ct).ConfigureAwait(false);
                if (granted)
                {
                    if (!_healthService.AreNotificationsEnabled())
                        return _healthService.OpenAppNotificationSettings(ResolveLaunchContext());

                    await RestoreForegroundNotificationIfActiveAsync(ct).ConfigureAwait(false);
                    return true;
                }
            }

            return _healthService.OpenAppNotificationSettings(ResolveLaunchContext());
        }

        if (_healthService.HasPostNotificationsPermission())
        {
            await RestoreForegroundNotificationIfActiveAsync(ct).ConfigureAwait(false);
            return true;
        }

        return _healthService.OpenAppNotificationSettings(ResolveLaunchContext());
    }

    /// <summary>
    /// Strictly opens Android Notification Listener settings (ACTION_NOTIFICATION_LISTENER_SETTINGS)
    /// for Music Sync MediaSession access — never hijacked by POST_NOTIFICATIONS ([P0-5]).
    /// </summary>
    public Task<bool> RequestAndroidNotificationAccessAsync(CancellationToken ct = default)
        => Task.FromResult(_healthService.OpenNotificationListenerSettings(ResolveLaunchContext()));

    public Task<bool> RequestAndroidBatteryExemptionAsync(CancellationToken ct = default)
        => Task.FromResult(_healthService.OpenBatteryOptimizationRequest(ResolveLaunchContext()));

    public Task<bool> OpenAndroidAppDetailsAsync(CancellationToken ct = default)
        => Task.FromResult(_healthService.OpenAppDetailsSettings(ResolveLaunchContext()));

    public Task<bool> OpenAndroidOemKeepAliveSettingsAsync(CancellationToken ct = default)
        => Task.FromResult(_healthService.TryOpenOemKeepAliveSettings(ResolveLaunchContext()));

    public async Task<AndroidHealthSnapshot?> GetAndroidHealthSnapshotAsync(CancellationToken ct = default)
        => await _healthService.GetSnapshotAsync(ct).ConfigureAwait(false);

    public Task<IReadOnlyList<ConfigBackupEntry>> ListLocalBackupsAsync(CancellationToken ct = default)
        => _configStore.ListAppConfigBackupsAsync(ct);

    public Task<AppConfig?> RestoreLocalBackupAsync(string backupId, CancellationToken ct = default)
        => _configStore.RestoreAppConfigBackupAsync(backupId, ct);

    private async Task RestoreForegroundNotificationIfActiveAsync(CancellationToken ct)
    {
        try
        {
            if (PresenceSyncService.IsRunning)
            {
                WaipApplication.TryStartPresenceService(_appContext, restoreDismissedNotice: true);
            }
            else
            {
                await WaipApplication.TryStartPresenceServiceIfSignedInAsync(
                    _appContext,
                    restoreDismissedNotice: true,
                    ct).ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }
}
