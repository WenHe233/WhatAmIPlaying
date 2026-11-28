namespace WhatAmIPlaying.Windows;

using System.Diagnostics;
using WhatAmIPlaying.Core.Arbitration;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.Steam;
using WhatAmIPlaying.Sync;
using WhatAmIPlaying.Windows.Ipc;
using WhatAmIPlaying.Windows.Monitors;
using WhatAmIPlaying.Windows.Storage;
using WhatAmIPlaying.Windows.Tray;

/// <summary>
/// Headless Windows NativeAOT daemon composition root.
/// STRICTLY ZERO Avalonia / SkiaSharp / Direct3D references so RSS remains ~15-25 MB permanently.
/// Wires Core + Steam + Sync + CsWin32 monitors + CsWinRT SMTC + ACL-hardened Named Pipe IPC + Win32 Tray.
/// </summary>
internal sealed class WindowsDaemonHost : IAsyncDisposable
{
    private readonly string _userSid;
    private readonly TimeProvider _time = TimeProvider.System;
    private readonly DiagnosticRingBuffer _diagnostics;
    private readonly LocalConfigStore _innerConfigStore;
    private readonly WindowsConfigStoreHook _configStore;
    private readonly WindowsSecureCredentialStore _credentialStore;
    private readonly ISteamPresencePort _steamPort;
    private readonly ConfigSyncService _syncService;
    private readonly HiddenTopLevelMessageWindow _messageWindow;
    private readonly WindowsWasapiAudioTracker _wasapiTracker;
    private readonly WindowsActivityMonitor _activityMonitor;
    private readonly WindowsIdleStateMonitor _idleMonitor;
    private readonly WindowsMediaSessionMonitor _mediaMonitor;
    private readonly WindowsLocalSteamDetector _localSteamDetector;
    private readonly WindowsNetworkStateMonitor _networkMonitor;
    private readonly SteamSessionSupervisor _supervisor;
    private readonly LocalAppController _controller;
    private readonly NamedPipeIpcServer _ipcServer;
    private readonly Win32TrayHost _trayHost;

    private readonly TaskCompletionSource _shutdownRequestedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _daemonCts = new();
    private Task? _traySubscriptionTask;
    private bool _lastSyncedAutoStart;
    private bool _hasLastSyncedAutoStart;
    private bool _disposed;

    public WindowsDaemonHost(string userSid)
    {
        _userSid = userSid;
        _diagnostics = new DiagnosticRingBuffer(_time);

        _innerConfigStore = new LocalConfigStore(
            WindowsPaths.DataDirectory,
            PlatformKind.Windows,
            _time,
            WindowsPaths.GetMachineBindingHash);

        _configStore = new WindowsConfigStoreHook(_innerConfigStore, OnLocalDeviceConfigSaved);
        _credentialStore = new WindowsSecureCredentialStore();
        _steamPort = SteamPresencePortFactory.Create(_time, _diagnostics);
        _syncService = new ConfigSyncService(_configStore, _credentialStore, _time, _diagnostics);

        _messageWindow = new HiddenTopLevelMessageWindow();
        _messageWindow.ShowMainWindowRequested += () => _ = LaunchOrFocusUiAsync(null);

        // Late-bound delegates break construction ordering cleanly across activity <-> WASAPI <-> idle <-> supervisor
        WindowsActivityMonitor? activityRef = null;
        WindowsIdleStateMonitor? idleRef = null;
        SteamSessionSupervisor? supervisorRef = null;

        _wasapiTracker = new WindowsWasapiAudioTracker(
            _time,
            pid => activityRef?.TryGetExeNameByPid(pid));

        _activityMonitor = new WindowsActivityMonitor(
            _messageWindow,
            _time,
            () => supervisorRef?.CurrentAppConfig ?? AppConfig.CreateDefault(nowUtc: _time.GetUtcNow()),
            exe => _wasapiTracker.IsExeAudioActive(exe),
            () => idleRef?.GetCurrentState() ?? (IdleReason.Active, TimeSpan.Zero));
        activityRef = _activityMonitor;

        _idleMonitor = new WindowsIdleStateMonitor(
            _messageWindow,
            _time,
            () => supervisorRef?.CurrentAppConfig ?? AppConfig.CreateDefault(nowUtc: _time.GetUtcNow()),
            () => _activityMonitor.IsForegroundFullscreen,
            () => _activityMonitor.IsForegroundAudioActive);
        idleRef = _idleMonitor;
        _idleMonitor.IdleStateChanged += _activityMonitor.NotifyCadenceChanged;

        _mediaMonitor = new WindowsMediaSessionMonitor(
            _time,
            _wasapiTracker,
            pid => _activityMonitor.TryGetExeNameByPid(pid),
            () => supervisorRef?.CurrentAppConfig ?? AppConfig.CreateDefault(nowUtc: _time.GetUtcNow()),
            () => supervisorRef?.CurrentLocalConfig ?? LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Windows)));

        _localSteamDetector = new WindowsLocalSteamDetector();
        _networkMonitor = new WindowsNetworkStateMonitor(_time);

        _supervisor = new SteamSessionSupervisor(
            PlatformKind.Windows,
            _steamPort,
            _activityMonitor,
            _mediaMonitor,
            _idleMonitor,
            _localSteamDetector,
            _networkMonitor,
            _credentialStore,
            _configStore,
            _time,
            _diagnostics,
            appVersion: WindowsPaths.AppVersion);
        supervisorRef = _supervisor;

        _controller = new LocalAppController(
            PlatformKind.Windows,
            _supervisor,
            _steamPort,
            _activityMonitor,
            _credentialStore,
            _configStore,
            _syncService,
            _diagnostics,
            _time,
            appVersion: WindowsPaths.AppVersion,
            onShutdownRequested: _ =>
            {
                RequestShutdown();
                return Task.CompletedTask;
            });

        _ipcServer = new NamedPipeIpcServer(_userSid, _controller, _diagnostics);
        _trayHost = new Win32TrayHost(
            _messageWindow,
            onOpenUiRequested: route => _ = LaunchOrFocusUiAsync(route),
            onPrivacyPauseRequested: (duration, pause) => _ = _controller.SetPrivacyPauseAsync(duration, pause, CancellationToken.None),
            onForceClearRequested: () => _ = _controller.ForceClearPresenceAsync(CancellationToken.None),
            onExitRequested: RequestShutdown);

        _supervisor.UrgentAlertRaised += OnUrgentAlertRaised;
    }

    public async Task<int> RunAsync(bool openUiOnStartup, bool ciSmokeTest, string? initialRoute)
    {
        // [P1-1] & [P3-1] Portable clone guard before booting SteamSessionSupervisor
        bool clonedPortable = await WindowsPaths.HandlePortableCloneIfDetectedAsync(
            _innerConfigStore,
            _credentialStore,
            _diagnostics,
            _daemonCts.Token).ConfigureAwait(false);

        LocalDeviceConfig initialLocal = await _innerConfigStore.LoadLocalDeviceConfigAsync(_daemonCts.Token).ConfigureAwait(false);
        _idleMonitor.SetRawInputHidEnabled(initialLocal.EnableRawInputHid);
        _lastSyncedAutoStart = initialLocal.AutoStartEnabled;
        _hasLastSyncedAutoStart = true;

        _ipcServer.Start();
        await _supervisor.StartAsync(_daemonCts.Token).ConfigureAwait(false);

        _traySubscriptionTask = Task.Run(() => ForwardDashboardToTrayAsync(_daemonCts.Token), CancellationToken.None);

        _diagnostics.Record(
            DiagnosticLevel.Info,
            "Daemon",
            "DAEMON_STARTED",
            $"Windows headless daemon started (portable={WindowsPaths.IsPortableMode}, smoke={ciSmokeTest}).");

        if (ciSmokeTest)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(3500), _daemonCts.Token).ConfigureAwait(false);
            RequestShutdown();
            return 0;
        }

        if (openUiOnStartup || clonedPortable)
        {
            await LaunchOrFocusUiAsync(clonedPortable ? "login" : initialRoute).ConfigureAwait(false);
        }

        await _shutdownRequestedTcs.Task.ConfigureAwait(false);
        return 0;
    }

    public void RequestShutdown()
    {
        _shutdownRequestedTcs.TrySetResult();
    }

    private void OnLocalDeviceConfigSaved(LocalDeviceConfig updated)
    {
        _idleMonitor.SetRawInputHidEnabled(updated.EnableRawInputHid);

        if (!_hasLastSyncedAutoStart || _lastSyncedAutoStart != updated.AutoStartEnabled)
        {
            _lastSyncedAutoStart = updated.AutoStartEnabled;
            _hasLastSyncedAutoStart = true;
            WindowsAutoStartHelper.SetEnabled(updated.AutoStartEnabled);
        }
    }

    private void OnUrgentAlertRaised(string alertCode)
    {
        _trayHost.NotifyUrgentAlert(alertCode);
    }

    private async Task ForwardDashboardToTrayAsync(CancellationToken ct)
    {
        try
        {
            await foreach (DashboardSnapshot snap in _supervisor.SubscribeDashboardAsync(ct).ConfigureAwait(false))
            {
                _trayHost.UpdateSnapshot(snap);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch
        {
        }
    }

    private async Task LaunchOrFocusUiAsync(string? route)
    {
        try
        {
            using var focusCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            if (await _ipcServer.TryNotifyUiFocusAsync(route, focusCts.Token).ConfigureAwait(false))
                return;
        }
        catch
        {
        }

        SpawnUiSubprocess(route);
    }

    public static void SpawnUiSubprocess(string? route, bool ciSmokeTest = false)
    {
        string? exePath = WindowsPaths.GetCurrentExecutablePath();
        if (string.IsNullOrWhiteSpace(exePath))
            return;

        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory
        };
        psi.ArgumentList.Add("--ui");
        if (!string.IsNullOrWhiteSpace(route))
            psi.ArgumentList.Add($"--route={route}");
        if (ciSmokeTest)
            psi.ArgumentList.Add("--ci-smoke-test");

        try
        {
            Process.Start(psi);
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;

        _supervisor.UrgentAlertRaised -= OnUrgentAlertRaised;
        _idleMonitor.IdleStateChanged -= _activityMonitor.NotifyCadenceChanged;

        await _daemonCts.CancelAsync().ConfigureAwait(false);

        if (_traySubscriptionTask is not null)
        {
            try { await _traySubscriptionTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
        }

        await _ipcServer.DisposeAsync().ConfigureAwait(false);
        await _controller.DisposeAsync().ConfigureAwait(false);
        await _steamPort.DisposeAsync().ConfigureAwait(false);

        _trayHost.Dispose();
        _mediaMonitor.Dispose();
        _idleMonitor.Dispose();
        _activityMonitor.Dispose();
        _wasapiTracker.Dispose();
        _messageWindow.Dispose();
        _daemonCts.Dispose();
    }

    private sealed class WindowsConfigStoreHook : IConfigStore
    {
        private readonly IConfigStore _inner;
        private readonly Action<LocalDeviceConfig> _onLocalSaved;

        public WindowsConfigStoreHook(IConfigStore inner, Action<LocalDeviceConfig> onLocalSaved)
        {
            _inner = inner;
            _onLocalSaved = onLocalSaved;
        }

        public Task<AppConfig> LoadAppConfigAsync(CancellationToken ct) => _inner.LoadAppConfigAsync(ct);
        public Task SaveAppConfigAsync(AppConfig config, CancellationToken ct) => _inner.SaveAppConfigAsync(config, ct);
        public Task<LocalDeviceConfig> LoadLocalDeviceConfigAsync(CancellationToken ct) => _inner.LoadLocalDeviceConfigAsync(ct);

        public async Task SaveLocalDeviceConfigAsync(LocalDeviceConfig config, CancellationToken ct)
        {
            await _inner.SaveLocalDeviceConfigAsync(config, ct).ConfigureAwait(false);
            _onLocalSaved(config);
        }

        public Task<AppConfig?> LoadSyncBaseConfigAsync(CancellationToken ct) => _inner.LoadSyncBaseConfigAsync(ct);
        public Task SaveSyncBaseConfigAsync(AppConfig config, CancellationToken ct) => _inner.SaveSyncBaseConfigAsync(config, ct);
        public Task<IReadOnlyList<ConfigBackupEntry>> ListAppConfigBackupsAsync(CancellationToken ct) => _inner.ListAppConfigBackupsAsync(ct);
        public Task<AppConfig?> RestoreAppConfigBackupAsync(string backupId, CancellationToken ct) => _inner.RestoreAppConfigBackupAsync(backupId, ct);
    }
}
