using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using Avalonia;
using Avalonia.Android;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using WhatAmIPlaying.UI;
using WhatAmIPlaying.UI.ViewModels;

namespace WhatAmIPlaying.Android;

/// <summary>
/// Single-task Avalonia UI host Activity ([P0-6]).
/// Detaches ISingleViewApplicationLifetime.MainView BEFORE base.OnDestroy() so swipe-away while PresenceSyncService
/// keeps the process alive NEVER crashes with "already has a visual parent" and cleanly unregisters Ursa OverlayDialogHost!
/// </summary>
[Activity(
    Name = "io.github.wenhe233.whatamiplaying.MainActivity",
    Label = "@string/app_name",
    Icon = "@mipmap/ic_launcher",
    RoundIcon = "@mipmap/ic_launcher_round",
    Theme = "@style/WaipTheme.NoActionBar",
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.UiMode)]
public sealed class MainActivity : AvaloniaMainActivity<WaipAvaloniaApp>
{
    public const string ExtraRoute = "waip.extra.route";
    public const string RouteLogin = "login";
    public const string RouteInspector = "inspector";
    public const string RouteDashboard = "dashboard";
    public const string RouteRules = "rules";
    public const string RoutePresets = "presets";
    public const string RouteMusic = "music";
    public const string RouteSync = "sync";
    public const string RouteSettings = "settings";

    private const int RequestCodePostNotifications = 1001;

    private readonly Lock _permLock = new();
    private TaskCompletionSource<bool>? _postNotificationsTcs;

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        return base.CustomizeAppBuilder(builder)
            .WithInterFont();
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        WaipApplication.InitializeCoreGraph(this);
        base.OnCreate(savedInstanceState);

        WaipApplication.PlatformUiHost.AttachActivity(this);
        _ = WaipApplication.EnsureSupervisorStartedAsync();
        WaipApplication.TryStartPresenceService(this, restoreDismissedNotice: true);

        // [P0-6] On both first launch and swipe-away re-entry (process stayed alive via PresenceSyncService),
        // restore persisted language & theme before creating a fresh detach-safe MainShellView.
        if (Avalonia.Application.Current?.ApplicationLifetime is ISingleViewApplicationLifetime singleView
            && singleView.MainView is null)
        {
            try
            {
                Core.Domain.LocalDeviceConfig initialLocalConfig = WaipApplication.ConfigStore
                    .LoadLocalDeviceConfigAsync(CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
                WaipAvaloniaApp.ApplyLanguage(initialLocalConfig.UiLanguage);
                WaipAvaloniaApp.ApplyTheme(initialLocalConfig.UiTheme);
            }
            catch
            {
            }

            singleView.MainView = WaipAvaloniaApp.CreateRootView(
                WaipApplication.Controller,
                WaipApplication.PlatformUiHost);
        }

        HandleDeepLinkIntent(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Intent = intent;
        WaipApplication.TryStartPresenceService(this, restoreDismissedNotice: true);
        HandleDeepLinkIntent(intent);
    }

    protected override void OnDestroy()
    {
        // [P0-6] Detach visual tree BEFORE base.OnDestroy() so Ursa OverlayDialogHost.OnDetachedFromVisualTree()
        // runs cleanly and subsequent Activity launches never hit "The control already has a visual parent".
        if (Avalonia.Application.Current?.ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            singleView.MainView = null;
        }

        CancelPendingPermissionRequest();
        WaipApplication.PlatformUiHost.DetachActivity(this);
        base.OnDestroy();
    }

    public override void OnTrimMemory([GeneratedEnum] TrimMemory level)
    {
        base.OnTrimMemory(level);
        if (level >= TrimMemory.UiHidden)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
        }
    }

    public Task<bool> RequestPostNotificationsPermissionAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33))
            return Task.FromResult(true);

        if (ContextCompat.CheckSelfPermission(this, Manifest.Permission.PostNotifications) == Permission.Granted)
            return Task.FromResult(true);

        TaskCompletionSource<bool> tcs;
        lock (_permLock)
        {
            _postNotificationsTcs?.TrySetResult(false);
            tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _postNotificationsTcs = tcs;
        }

        CancellationTokenRegistration reg = ct.Register(() => tcs.TrySetCanceled(ct));
        tcs.Task.ContinueWith(_ => reg.Dispose(), TaskScheduler.Default);

        string postNotificationsPermission = Manifest.Permission.PostNotifications;
        RunOnUiThread(() =>
        {
            try
            {
                ActivityCompat.RequestPermissions(
                    this,
                    [postNotificationsPermission],
                    RequestCodePostNotifications);
            }
            catch
            {
                tcs.TrySetResult(false);
            }
        });

        return tcs.Task;
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, [GeneratedEnum] Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);

        if (requestCode == RequestCodePostNotifications)
        {
            bool granted = grantResults.Length > 0 && grantResults[0] == Permission.Granted;
            TaskCompletionSource<bool>? pending;
            lock (_permLock)
            {
                pending = _postNotificationsTcs;
                _postNotificationsTcs = null;
            }

            pending?.TrySetResult(granted);
        }
    }

    private void CancelPendingPermissionRequest()
    {
        TaskCompletionSource<bool>? pending;
        lock (_permLock)
        {
            pending = _postNotificationsTcs;
            _postNotificationsTcs = null;
        }

        pending?.TrySetResult(false);
    }

    private static void HandleDeepLinkIntent(Intent? intent)
    {
        string? route = intent?.GetStringExtra(ExtraRoute);
        if (string.IsNullOrWhiteSpace(route))
            return;

        string normalized = route.Trim().ToLowerInvariant();
        Dispatcher.UIThread.Post(() =>
        {
            if (Avalonia.Application.Current?.ApplicationLifetime is not ISingleViewApplicationLifetime singleView)
                return;

            if (singleView.MainView?.DataContext is not MainShellViewModel vm)
                return;

            switch (normalized)
            {
                case RouteLogin:
                    vm.ShowOnboarding = true;
                    _ = vm.Onboarding.InitializeAsync(startAtStep: 1);
                    break;
                case RouteInspector:
                    vm.NavigateTo(NavPageId.LiveInspector);
                    break;
                case RouteRules:
                    vm.NavigateTo(NavPageId.Rules);
                    break;
                case RoutePresets:
                    vm.NavigateTo(NavPageId.Presets);
                    break;
                case RouteMusic:
                    vm.NavigateTo(NavPageId.MusicSync);
                    break;
                case RouteSync:
                    vm.NavigateTo(NavPageId.SyncBackup);
                    break;
                case RouteSettings:
                    vm.NavigateTo(NavPageId.SettingsDiagnostics);
                    break;
                case RouteDashboard:
                    vm.NavigateTo(NavPageId.Dashboard);
                    break;
            }
        });
    }

    public static Intent CreateRouteIntent(Context context, string route)
    {
        var intent = new Intent();
        intent.SetComponent(new ComponentName(context, Java.Lang.Class.FromType(typeof(MainActivity))));
        intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.SingleTop);
        intent.PutExtra(ExtraRoute, route);
        return intent;
    }
}
