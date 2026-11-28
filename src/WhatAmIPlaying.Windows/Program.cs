namespace WhatAmIPlaying.Windows;

// STRICT [P1-5] ISOLATION: ZERO `using Avalonia;`, `using Semi.Avalonia;`, or `using Ursa;` in Program.cs!
using System.Security.Principal;
using Velopack;
using WhatAmIPlaying.Windows.Ipc;
using WhatAmIPlaying.Windows.Storage;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // [P2-4] Skip Velopack install/uninstall/update hooks in Portable mode (portable.flag)
        if (!WindowsPaths.IsPortableMode)
        {
            VelopackApp.Build()
                .OnAfterInstallFastCallback(_ => WindowsAutoStartHelper.SyncStartupRegistrationIfEnabled())
                .OnAfterUpdateFastCallback(_ => WindowsAutoStartHelper.SyncStartupRegistrationIfEnabled())
                .OnBeforeUninstallFastCallback(_ => WindowsAutoStartHelper.RemoveStartupRegistration())
                .Run();
        }

        bool isUiMode = HasFlag(args, "--ui");
        bool startMinimized = HasFlag(args, "--minimized");
        bool ciSmokeTest = HasFlag(args, "--ci-smoke-test");
        string? route = ParseRouteArg(args);

        string userSid = WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("Unable to resolve current Windows user SID.");

        if (isUiMode)
        {
            // Isolated [MethodImpl(MethodImplOptions.NoInlining)] boundary ([P1-5])
            return AvaloniaUiSubprocessHost.Run(userSid, args);
        }

        // Single-instance per-user Daemon Mutex
        using var daemonMutex = new Mutex(
            initiallyOwned: true,
            name: $"Local\\WhatAmIPlaying_Daemon_{userSid}",
            out bool createdNew);

        if (!createdNew)
        {
            // Daemon already running: if user launched Start Menu / Desktop icon (not --minimized),
            // request focus on existing --ui window or launch a new --ui subprocess ([P2-1]).
            if (!startMinimized && !ciSmokeTest)
            {
                LaunchOrFocusExistingUi(userSid, route);
            }
            return 0;
        }

        // Headless NativeAOT Daemon: NEVER touches Avalonia/Skia/Direct3D types!
        return RunHeadlessDaemon(userSid, openUiOnStartup: !startMinimized, ciSmokeTest: ciSmokeTest, initialRoute: route);
    }

    private static int RunHeadlessDaemon(string userSid, bool openUiOnStartup, bool ciSmokeTest, string? initialRoute)
    {
        WindowsDaemonHost host = new(userSid);
        try
        {
            return host.RunAsync(openUiOnStartup, ciSmokeTest, initialRoute).GetAwaiter().GetResult();
        }
        finally
        {
            host.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void LaunchOrFocusExistingUi(string userSid, string? route)
    {
        try
        {
            using var client = new NamedPipeAppControllerClient(userSid);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            client.ConnectAsync(timeoutMs: 1500, cts.Token).GetAwaiter().GetResult();
            bool focused = client.RequestUiFocusAsync(route, cts.Token).GetAwaiter().GetResult();
            if (focused)
                return;
        }
        catch
        {
        }

        WindowsDaemonHost.SpawnUiSubprocess(route);
    }

    private static bool HasFlag(string[] args, string flag)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string? ParseRouteArg(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--route=", StringComparison.OrdinalIgnoreCase))
            {
                string val = args[i]["--route=".Length..].Trim();
                return val.Length > 0 ? val : null;
            }
        }
        return null;
    }
}
