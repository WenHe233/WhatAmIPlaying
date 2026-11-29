using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using Android.Views;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using AndroidX.Core.View;
using Avalonia;
using Avalonia.Android;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Threading;
using WhatAmIPlaying.Android.Platform;
using WhatAmIPlaying.Android.Services;
using WhatAmIPlaying.UI;
using WhatAmIPlaying.UI.ViewModels;
using WhatAmIPlaying.UI.Views;
using AndroidGraphicsColor = Android.Graphics.Color;
using AndroidView = Android.Views.View;

namespace WhatAmIPlaying.Android;

/// <summary>
/// Single-task Avalonia UI host Activity ([P0-6], [P0-3], [P0-4], [P1-3], [P1-4], [P1-5]).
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
    WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation
        | ConfigChanges.ScreenSize
        | ConfigChanges.ScreenLayout
        | ConfigChanges.SmallestScreenSize
        | ConfigChanges.UiMode
        | ConfigChanges.Keyboard
        | ConfigChanges.KeyboardHidden
        | ConfigChanges.Navigation
        | ConfigChanges.Density
        | ConfigChanges.FontScale
        | ConfigChanges.Locale
        | ConfigChanges.LayoutDirection)]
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
    private ContentWindowInsetsListener? _insetsListener;
    private AndroidView? _insetsTargetView;
    private bool? _lastDarkTheme;

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        return base.CustomizeAppBuilder(builder)
            .WithInterFont()
            .ConfigureFonts(fm => fm.AddFontCollection(new AndroidAssetCjkFontCollection()))
            .With(new FontManagerOptions
            {
                FontFallbacks =
                [
                    new FontFallback
                    {
                        FontFamily = AndroidAssetCjkFontCollection.FallbackFontFamily
                    }
                ]
            });
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        WaipApplication.InitializeCoreGraph(this);
        base.OnCreate(savedInstanceState);

        WaipApplication.PlatformUiHost.AttachActivity(this);
        BackRequested += OnBackRequested;
        AttachWindowInsetsObserver();

        // Non-blocking startup: start Supervisor asynchronously and only start/restore Foreground Service
        // if already running or signed-in credentials exist (never blindly start FGS before sign-in) ([P0-8], [P1-5]).
        _ = EnsureSupervisorAndServiceOnLaunchAsync();

        // [P0-6], [P1-5] Never block the Android UI thread with .GetAwaiter().GetResult() on disk I/O.
        // If Supervisor is already warm in-memory (swipe-away re-entry), apply cached theme/language instantly;
        // on cold start MainShellViewModel.InitializeAndStreamAsync applies persisted language & theme asynchronously.
        if (Avalonia.Application.Current?.ApplicationLifetime is ISingleViewApplicationLifetime singleView
            && singleView.MainView is null)
        {
            if (WaipApplication.Supervisor.IsRunning)
            {
                Core.Domain.LocalDeviceConfig warmConfig = WaipApplication.Supervisor.CurrentLocalConfig;
                WaipAvaloniaApp.ApplyLanguage(warmConfig.UiLanguage);
                WaipAvaloniaApp.ApplyTheme(warmConfig.UiTheme);
            }

            singleView.MainView = WaipAvaloniaApp.CreateRootView(
                WaipApplication.Controller,
                WaipApplication.PlatformUiHost);
        }

        HandleDeepLinkIntent(Intent);
    }

    protected override void OnResume()
    {
        base.OnResume();

        WaipApplication.PlatformUiHost.AttachActivity(this);
        PushCurrentWindowInsets();
        if (_lastDarkTheme is { } isDark)
            ApplySystemBarThemeOnUiThread(isDark);

        // Reconcile screen-off/standby & Doze/network state immediately whenever the app resumes into foreground
        WaipApplication.IdleMonitor.ReconcileScreenState("ACTIVITY_RESUME");
        WaipApplication.NetworkMonitor.ReconcileState();

        // [P0-6] Notify UI ViewModels returning from Android system settings so permission badges & health refresh live
        WaipApplication.PlatformUiHost.NotifyAppResumed();

        if (WaipApplication.HealthService.HasNotificationAccess())
        {
            WaipApplication.MediaMonitor.RefreshBinding();
            if (WaipApplication.Supervisor.CurrentLocalConfig.MediaSyncEnabled)
            {
                PresenceSyncService.TryRequestMediaListenerRebind(this);
            }
        }

        if (PresenceSyncService.IsRunning && WaipApplication.HealthService.HasPostNotificationsPermission())
        {
            WaipApplication.TryStartPresenceService(this, restoreDismissedNotice: true);
        }
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus)
        {
            WaipApplication.IdleMonitor.ReconcileScreenState("WINDOW_FOCUS");
            WaipApplication.NetworkMonitor.ReconcileState();
            PushCurrentWindowInsets();
            if (_lastDarkTheme is { } isDark)
                ApplySystemBarThemeOnUiThread(isDark);
        }
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Intent = intent;
        _ = EnsureSupervisorAndServiceOnLaunchAsync();
        HandleDeepLinkIntent(intent);
    }

    protected override void OnDestroy()
    {
        BackRequested -= OnBackRequested;
        DetachWindowInsetsObserver();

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

    /// <summary>
    /// Synchronizes Android status/navigation bar icon contrast and underlying window background
    /// with the active Avalonia Light/Dark theme ([P0-4]).
    /// </summary>
    public void SyncSystemBarTheme(bool isDarkTheme)
    {
        _lastDarkTheme = isDarkTheme;
        RunOnUiThread(() => ApplySystemBarThemeOnUiThread(isDarkTheme));
    }

    private void ApplySystemBarThemeOnUiThread(bool isDarkTheme)
    {
        try
        {
            if (IsFinishing || IsDestroyed || Window?.DecorView is not { } decorView)
                return;

            WindowInsetsControllerCompat? controller = WindowCompat.GetInsetsController(Window, decorView);
            if (controller is not null)
            {
                controller.AppearanceLightStatusBars = !isDarkTheme;
                controller.AppearanceLightNavigationBars = !isDarkTheme;
            }

            decorView.SetBackgroundColor(isDarkTheme
                ? AndroidGraphicsColor.Rgb(0x0F, 0x17, 0x2A)
                : AndroidGraphicsColor.Rgb(0xF8, 0xFA, 0xFC));
        }
        catch
        {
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

    private async Task EnsureSupervisorAndServiceOnLaunchAsync()
    {
        try
        {
            await WaipApplication.EnsureSupervisorStartedAsync().ConfigureAwait(false);
            await WaipApplication.TryStartPresenceServiceIfSignedInAsync(
                this,
                restoreDismissedNotice: true).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private void OnBackRequested(object? sender, AndroidBackRequestedEventArgs e)
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is ISingleViewApplicationLifetime singleView
            && singleView.MainView is MainShellView shellView
            && shellView.TryHandleBackNavigation())
        {
            e.Handled = true;
        }
    }

    private void AttachWindowInsetsObserver()
    {
        try
        {
            // Attach to android.R.id.content instead of Window.DecorView so we NEVER overwrite
            // Avalonia's own AndroidInsetsManager listener on DecorView (preserving IInputPane / IME events!).
            AndroidView? contentView = Window?.DecorView?.FindViewById(global::Android.Resource.Id.Content);
            if (contentView is null)
                return;

            _insetsTargetView = contentView;
            _insetsListener = new ContentWindowInsetsListener(this);
            ViewCompat.SetOnApplyWindowInsetsListener(contentView, _insetsListener);
            ViewCompat.RequestApplyInsets(contentView);
            PushCurrentWindowInsets();
        }
        catch
        {
        }
    }

    private void DetachWindowInsetsObserver()
    {
        try
        {
            if (_insetsTargetView is not null)
            {
                ViewCompat.SetOnApplyWindowInsetsListener(_insetsTargetView, null);
                _insetsTargetView = null;
            }

            _insetsListener?.Dispose();
            _insetsListener = null;
        }
        catch
        {
        }
    }

    private void PushCurrentWindowInsets()
    {
        try
        {
            AndroidView? target = _insetsTargetView ?? Window?.DecorView;
            if (target is null)
                return;

            WindowInsetsCompat? rootInsets = ViewCompat.GetRootWindowInsets(target);
            if (rootInsets is not null)
                PublishExtraSystemInsets(rootInsets, isRootSnapshot: true);
        }
        catch
        {
        }
    }

    private void PublishExtraSystemInsets(WindowInsetsCompat insets, bool isRootSnapshot)
    {
        // On API 35+, edge-to-edge is system-forced, so full StatusBars|NavigationBars|DisplayCutout|CaptionBar
        // must be represented in safe area padding (Avalonia 11.3 omits CaptionBar).
        // On API < 35 (DecorFitsSystemWindows=true), DecorView already pads StatusBars/NavigationBars,
        // so from a root snapshot only forward CaptionBar to prevent double padding; from content-view
        // dispatched insets, already-consumed bars are 0 so querying the full mask captures any unconsumed cutout/caption.
        int mask = OperatingSystem.IsAndroidVersionAtLeast(35) || !isRootSnapshot
            ? (WindowInsetsCompat.Type.StatusBars()
                | WindowInsetsCompat.Type.NavigationBars()
                | WindowInsetsCompat.Type.DisplayCutout()
                | WindowInsetsCompat.Type.CaptionBar())
            : WindowInsetsCompat.Type.CaptionBar();

        AndroidX.Core.Graphics.Insets? systemInsets = insets.GetInsets(mask);
        if (systemInsets is null)
            return;

        double density = Math.Max(0.5, Resources?.DisplayMetrics?.Density ?? 1f);
        var dpInsets = new Avalonia.Thickness(
            systemInsets.Left / density,
            systemInsets.Top / density,
            systemInsets.Right / density,
            systemInsets.Bottom / density);

        WaipApplication.PlatformUiHost.UpdateExtraSystemInsets(dpInsets);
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

        intent?.RemoveExtra(ExtraRoute);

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

    private sealed class ContentWindowInsetsListener : Java.Lang.Object, IOnApplyWindowInsetsListener
    {
        private readonly WeakReference<MainActivity> _activityRef;

        public ContentWindowInsetsListener(MainActivity activity)
        {
            _activityRef = new WeakReference<MainActivity>(activity);
        }

        public WindowInsetsCompat? OnApplyWindowInsets(AndroidView? v, WindowInsetsCompat? insets)
        {
            if (v is not null && insets is not null && _activityRef.TryGetTarget(out MainActivity? activity))
            {
                WindowInsetsCompat source = OperatingSystem.IsAndroidVersionAtLeast(35)
                    ? (ViewCompat.GetRootWindowInsets(v) ?? insets)
                    : insets;
                activity.PublishExtraSystemInsets(source, isRootSnapshot: OperatingSystem.IsAndroidVersionAtLeast(35));
                return ViewCompat.OnApplyWindowInsets(v, insets);
            }

            return insets;
        }
    }
}
