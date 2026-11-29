namespace WhatAmIPlaying.Windows;

using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Threading;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.UI;
using WhatAmIPlaying.UI.ViewModels;
using WhatAmIPlaying.Windows.Ipc;
using global::Windows.Win32;
using global::Windows.Win32.Foundation;
using global::Windows.Win32.Graphics.Gdi;

/// <summary>
/// Isolated --ui subprocess bootstrapper ([P1-5]).
/// Marked [MethodImpl(MethodImplOptions.NoInlining)] in its own class so Program.Main in headless daemon mode
/// NEVER triggers Avalonia/SkiaSharp/Direct3D type initialization or native DLL loading!
/// </summary>
internal static class AvaloniaUiSubprocessHost
{
    private const int DefaultWindowWidth = 1040;
    private const int DefaultWindowHeight = 700;
    private const int MinWindowWidth = 760;
    private const int MinWindowHeight = 560;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Run(string userSid, string[] args)
    {
        string? route = ParseRouteArg(args);
        bool ciSmokeTest = args.Any(static a => string.Equals(a, "--ci-smoke-test", StringComparison.OrdinalIgnoreCase));

        // Single-instance UI mutex; second --ui invocation requests focus via Named Pipe ("ui.requestFocus") ([P2-1])
        using var uiMutex = new Mutex(initiallyOwned: true, $"Local\\WhatAmIPlaying_UI_{userSid}", out bool createdNew);
        if (!createdNew)
        {
            TryRequestExistingUiFocus(userSid, route);
            return 0;
        }

        using var pipeClient = new NamedPipeAppControllerClient(userSid);
        try
        {
            pipeClient.ConnectAsync(timeoutMs: 4000, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch
        {
            return 1;
        }

        LocalDeviceConfig? initialLocalConfig = null;
        try
        {
            initialLocalConfig = pipeClient.GetLocalDeviceConfigAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch
        {
        }

        var lifetime = new ClassicDesktopStyleApplicationLifetime
        {
            ShutdownMode = ShutdownMode.OnMainWindowClose
        };

        AppBuilder builder = AppBuilder
            .Configure<WaipAvaloniaApp>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

        builder.SetupWithLifetime(lifetime);

        // Apply persisted UI language and theme before constructing root shell views (prevents frame-0 flash
        // and guarantees LocalizationService active table is initialized prior to ViewModel creation).
        WaipAvaloniaApp.ApplyLanguage(initialLocalConfig?.UiLanguage);
        WaipAvaloniaApp.ApplyTheme(initialLocalConfig?.UiTheme);

        Window? mainWindow = null;
        var platformHost = new WindowsPlatformUiHost(() => mainWindow);
        Control rootView = WaipAvaloniaApp.CreateRootView(pipeClient, platformHost);

        WindowBounds? clampedBounds = initialLocalConfig?.LastWindowBounds is { } saved
            ? ClampBoundsToNearestMonitorWorkArea(saved)
            : null;

        mainWindow = new Window
        {
            Title = "WhatAmIPlaying",
            Icon = LoadAppWindowIcon(),
            Width = clampedBounds?.Width ?? DefaultWindowWidth,
            Height = clampedBounds?.Height ?? DefaultWindowHeight,
            MinWidth = MinWindowWidth,
            MinHeight = MinWindowHeight,
            Content = rootView,
            WindowStartupLocation = clampedBounds is null
                ? WindowStartupLocation.CenterScreen
                : WindowStartupLocation.Manual
        };

        if (clampedBounds is not null)
        {
            mainWindow.Position = new PixelPoint(clampedBounds.X, clampedBounds.Y);
        }

        ApplyInitialRoute(rootView, route);

        pipeClient.FocusRequested += requestedRoute =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (mainWindow is null)
                    return;

                if (mainWindow.WindowState == WindowState.Minimized)
                    mainWindow.WindowState = WindowState.Normal;

                mainWindow.Activate();
                ApplyInitialRoute(rootView, requestedRoute);
            });
        };

        pipeClient.Disconnected += () =>
        {
            Dispatcher.UIThread.Post(() => lifetime.Shutdown(0));
        };

        mainWindow.Closing += (_, _) =>
        {
            PersistWindowBoundsBestEffort(pipeClient, mainWindow);
        };

        lifetime.MainWindow = mainWindow;

        if (ciSmokeTest)
        {
            DispatcherTimer.RunOnce(() => lifetime.Shutdown(0), TimeSpan.FromMilliseconds(1500));
        }

        int exitCode = lifetime.Start(args);
        try { pipeClient.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        return exitCode;
    }

    /// <summary>
    /// Clamps persisted window bounds into the nearest display's work area using MonitorFromRect(MONITOR_DEFAULTTONEAREST) ([P2-4]).
    /// Prevents off-screen windows when a secondary monitor is unplugged.
    /// </summary>
    internal static unsafe WindowBounds ClampBoundsToNearestMonitorWorkArea(WindowBounds saved)
    {
        int width = Math.Max(MinWindowWidth, saved.Width);
        int height = Math.Max(MinWindowHeight, saved.Height);

        var rect = new RECT
        {
            left = saved.X,
            top = saved.Y,
            right = saved.X + width,
            bottom = saved.Y + height
        };

        HMONITOR hMon = PInvoke.MonitorFromRect(&rect, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        if (hMon.IsNull)
            return new WindowBounds(saved.X, saved.Y, width, height);

        var mi = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        if (!PInvoke.GetMonitorInfoW(hMon, &mi))
            return new WindowBounds(saved.X, saved.Y, width, height);

        int workW = Math.Max(MinWindowWidth, mi.rcWork.right - mi.rcWork.left);
        int workH = Math.Max(MinWindowHeight, mi.rcWork.bottom - mi.rcWork.top);

        int clampedW = Math.Min(width, workW);
        int clampedH = Math.Min(height, workH);

        int maxX = Math.Max(mi.rcWork.left, mi.rcWork.right - clampedW);
        int maxY = Math.Max(mi.rcWork.top, mi.rcWork.bottom - clampedH);

        int clampedX = Math.Clamp(saved.X, mi.rcWork.left, maxX);
        int clampedY = Math.Clamp(saved.Y, mi.rcWork.top, maxY);

        return new WindowBounds(clampedX, clampedY, clampedW, clampedH);
    }

    private static void PersistWindowBoundsBestEffort(NamedPipeAppControllerClient pipeClient, Window window)
    {
        try
        {
            if (window.WindowState != WindowState.Normal)
                return;

            int w = (int)Math.Round(window.Bounds.Width > 0 ? window.Bounds.Width : window.Width);
            int h = (int)Math.Round(window.Bounds.Height > 0 ? window.Bounds.Height : window.Height);
            if (w < MinWindowWidth || h < MinWindowHeight)
                return;

            var bounds = new WindowBounds(window.Position.X, window.Position.Y, w, h);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
            LocalDeviceConfig current = pipeClient.GetLocalDeviceConfigAsync(cts.Token).GetAwaiter().GetResult();
            if (current.LastWindowBounds == bounds)
                return;

            pipeClient.SaveLocalDeviceConfigAsync(current with { LastWindowBounds = bounds }, cts.Token)
                .GetAwaiter()
                .GetResult();
        }
        catch
        {
        }
    }

    private static void ApplyInitialRoute(Control rootView, string? route)
    {
        if (string.IsNullOrWhiteSpace(route) || rootView.DataContext is not MainShellViewModel shellVm)
            return;

        switch (route.Trim().ToLowerInvariant())
        {
            case "login":
            case "onboarding":
                shellVm.ShowOnboarding = true;
                _ = shellVm.Onboarding.InitializeAsync(startAtStep: 1);
                break;
            case "inspector":
            case "live-inspector":
                shellVm.NavigateTo(NavPageId.LiveInspector);
                break;
            case "rules":
                shellVm.NavigateTo(NavPageId.Rules);
                break;
            case "presets":
                shellVm.NavigateTo(NavPageId.Presets);
                break;
            case "music":
                shellVm.NavigateTo(NavPageId.MusicSync);
                break;
            case "sync":
                shellVm.NavigateTo(NavPageId.SyncBackup);
                break;
            case "settings":
                shellVm.NavigateTo(NavPageId.SettingsDiagnostics);
                break;
            case "dashboard":
                shellVm.NavigateTo(NavPageId.Dashboard);
                break;
        }
    }

    private static void TryRequestExistingUiFocus(string userSid, string? route)
    {
        try
        {
            using var client = new NamedPipeAppControllerClient(userSid);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            client.ConnectAsync(timeoutMs: 1500, cts.Token).GetAwaiter().GetResult();
            _ = client.RequestUiFocusAsync(route, cts.Token).GetAwaiter().GetResult();
        }
        catch
        {
        }
    }

    private static WindowIcon? LoadAppWindowIcon()
    {
        try
        {
            using Stream stream = AssetLoader.Open(new Uri("avares://WhatAmIPlaying.UI/Assets/app-icon.png"));
            return new WindowIcon(stream);
        }
        catch
        {
            return null;
        }
    }

    private static string? ParseRouteArg(string[] args)
    {
        foreach (string arg in args)
        {
            if (arg.StartsWith("--route=", StringComparison.OrdinalIgnoreCase))
            {
                string val = arg["--route=".Length..].Trim();
                return val.Length > 0 ? val : null;
            }
        }
        return null;
    }
}
