using Android.App;
using Android.Content;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.UI.Services;
using AndroidUri = Android.Net.Uri;

namespace WhatAmIPlaying.Android.Platform;

/// <summary>
/// Android implementation of shared UI host bridge (IPlatformUiHost) wired into WaipAvaloniaApp.CreateRootView.
/// Bridges permission intents, runtime POST_NOTIFICATIONS requests, OEM health checks, clipboard, URL opening, and rolling backups.
/// </summary>
public sealed class AndroidPlatformUiHost : IPlatformUiHost
{
    private readonly Context _appContext;
    private readonly AndroidOemHealthService _healthService;
    private readonly IConfigStore _configStore;
    private readonly Func<IAppController> _getController;

    private readonly Lock _activityLock = new();
    private WeakReference<MainActivity>? _currentActivity;

    public AndroidPlatformUiHost(
        Context appContext,
        AndroidOemHealthService healthService,
        IConfigStore configStore,
        Func<IAppController> getController)
    {
        _appContext = appContext ?? throw new ArgumentNullException(nameof(appContext));
        _healthService = healthService ?? throw new ArgumentNullException(nameof(healthService));
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _getController = getController ?? throw new ArgumentNullException(nameof(getController));
    }

    public PlatformKind PlatformKind => PlatformKind.Android;

    public void AttachActivity(MainActivity activity)
    {
        lock (_activityLock)
            _currentActivity = new WeakReference<MainActivity>(activity);
    }

    public void DetachActivity(MainActivity activity)
    {
        lock (_activityLock)
        {
            if (_currentActivity is not null
                && _currentActivity.TryGetTarget(out MainActivity? current)
                && ReferenceEquals(current, activity))
            {
                _currentActivity = null;
            }
        }
    }

    private MainActivity? GetActiveActivity()
    {
        lock (_activityLock)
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

    public async Task<bool> RequestAndroidNotificationAccessAsync(CancellationToken ct = default)
    {
        // Step 3 Onboarding checks POST_NOTIFICATIONS first; once granted, Music Sync calls this for Notification Listener access.
        if (!_healthService.HasPostNotificationsPermission())
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33) && GetActiveActivity() is { } activity)
            {
                bool granted = await activity.RequestPostNotificationsPermissionAsync(ct).ConfigureAwait(false);
                if (granted)
                    return true;
            }

            return _healthService.OpenAppNotificationSettings(ResolveLaunchContext());
        }

        return _healthService.OpenNotificationListenerSettings(ResolveLaunchContext());
    }

    public Task<bool> RequestAndroidBatteryExemptionAsync(CancellationToken ct = default)
        => Task.FromResult(_healthService.OpenBatteryOptimizationRequest(ResolveLaunchContext()));

    public Task<bool> OpenAndroidAppDetailsAsync(CancellationToken ct = default)
        => Task.FromResult(_healthService.OpenAppDetailsSettings(ResolveLaunchContext()));

    public async Task<AndroidHealthSnapshot?> GetAndroidHealthSnapshotAsync(CancellationToken ct = default)
        => await _healthService.GetSnapshotAsync(ct).ConfigureAwait(false);

    public Task<IReadOnlyList<ConfigBackupEntry>> ListLocalBackupsAsync(CancellationToken ct = default)
        => _configStore.ListAppConfigBackupsAsync(ct);

    public async Task<AppConfig?> RestoreLocalBackupAsync(string backupId, CancellationToken ct = default)
    {
        AppConfig? restored = await _configStore.RestoreAppConfigBackupAsync(backupId, ct).ConfigureAwait(false);
        if (restored is not null)
            await _getController().SaveAppConfigAsync(restored, ct).ConfigureAwait(false);
        return restored;
    }
}
