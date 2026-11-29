namespace WhatAmIPlaying.Tests.UI;

using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Irihi.Avalonia.Shared.Contracts;
using Microsoft.Extensions.Time.Testing;
using WhatAmIPlaying.Core.Arbitration;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.Tests.Arbitration;
using WhatAmIPlaying.UI.Localization;
using WhatAmIPlaying.UI.Services;
using WhatAmIPlaying.UI.Styles;
using WhatAmIPlaying.UI.ViewModels;
using WhatAmIPlaying.UI.Views;
using Xunit;

[Collection("Localization")]
public sealed class AndroidCrossPlatformFixesTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SteamSessionSupervisor_StopAsync_AndRestart_StopsLoopsDisconnectsAndReconnectsCleanly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Delayed };
        await using var port = cm.CreatePort("and", TimeSpan.FromMilliseconds(20));

        var act = new TestActivityMonitor();
        var med = new TrackingMediaMonitor();
        var idle = new TestIdleMonitor();
        var localSteam = new TestLocalSteamDetector();
        var net = new TestNetworkMonitor();
        var creds = new InMemoryCredentialStore();
        await creds.WriteSteamCredentialsAsync(TestHelpers.CreateCredentials(), ct);

        var store = new InMemoryConfigStore(PlatformKind.Android, time, fixedDeviceTag: 0x2B6);
        await store.SaveAppConfigAsync(AppConfig.CreateDefault("en-US", nowUtc: BaseUtc) with { EntryDebounceSeconds = 5 }, ct);

        await using var sup = new SteamSessionSupervisor(
            PlatformKind.Android, port, act, med, idle, localSteam, net, creds, store, time,
            new DiagnosticRingBuffer(time), jitterFactorProvider: () => 0.0, fsmJitterMsProvider: () => 0);

        // Before StartAsync: Disconnected (never falsely ConnectedIdle)
        DashboardSnapshot beforeStart = sup.GetDashboardSnapshot();
        Assert.False(beforeStart.IsDaemonRunning);
        Assert.False(beforeStart.IsSteamConnected);
        Assert.Equal(PresenceVisualState.Disconnected, beforeStart.VisualState);

        // First StartAsync -> connects and reports ConnectedIdle
        await sup.StartAsync(ct);
        await TestPump.WaitConnectedAndFinishBootstrapAsync(time, ct, sup);
        Assert.True(sup.IsRunning);
        Assert.True(sup.IsSteamConnected);
        Assert.Equal(PresenceVisualState.ConnectedIdle, sup.GetDashboardSnapshot().VisualState);
        Assert.Equal(1, port.ConnectCount);

        // Idempotent second StartAsync does not reconnect
        await sup.StartAsync(ct);
        Assert.Equal(1, port.ConnectCount);

        // Play a game -> Playing
        var arknights = new ObservedApp("com.hypergryph.arknights", "Arknights", null, null, null, true, false, true, true, 0);
        act.Push(new ActivitySnapshot(time.GetUtcNow(), time.GetTimestamp(), PlatformKind.Android, arknights, [arknights], TransientInterruptionKind.None));
        await TestPump.WaitUntilAsync(() => sup.GetDashboardSnapshot().LiveMatch.IsDebouncing, ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(6), ct);
        await TestPump.WaitUntilAsync(() => sup.GetDashboardSnapshot().VisualState == PresenceVisualState.Playing, ct);

        // StopAsync -> clears presence, disconnects CM, stops all 6 loops, reports Disconnected
        await sup.StopAsync(ct);
        Assert.False(sup.IsRunning);
        Assert.False(sup.IsSteamConnected);
        Assert.False(port.IsConnected);
        Assert.Single(port.SentClears);
        DashboardSnapshot stopped = sup.GetDashboardSnapshot();
        Assert.False(stopped.IsDaemonRunning);
        Assert.False(stopped.IsSteamConnected);
        Assert.Equal(PresenceVisualState.Disconnected, stopped.VisualState);

        // Idempotent second StopAsync is safe
        await sup.StopAsync(ct);
        Assert.False(sup.IsRunning);

        // Restart via StartAsync -> full 6-loop recovery & Steam reconnect!
        await sup.StartAsync(ct);
        await TestPump.WaitConnectedAndFinishBootstrapAsync(time, ct, sup);
        Assert.True(sup.IsRunning);
        Assert.True(sup.IsSteamConnected);
        Assert.Equal(2, port.ConnectCount);
        Assert.Equal(PresenceVisualState.ConnectedIdle, sup.GetDashboardSnapshot().VisualState);

        // Activity monitoring works again after restart
        act.Push(new ActivitySnapshot(time.GetUtcNow(), time.GetTimestamp(), PlatformKind.Android, arknights, [arknights], TransientInterruptionKind.None));
        await TestPump.WaitUntilAsync(() => sup.GetDashboardSnapshot().LiveMatch.IsDebouncing, ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(6), ct);
        await TestPump.WaitUntilAsync(() => sup.GetDashboardSnapshot().VisualState == PresenceVisualState.Playing, ct);
    }

    [Fact]
    public async Task SteamSessionSupervisor_SignedOutAndConfigChanges_AccurateVisualStateAndMediaRefreshBinding()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time);
        await using var port = cm.CreatePort("and");

        var act = new TestActivityMonitor();
        var med = new TrackingMediaMonitor();
        var idle = new TestIdleMonitor();
        var localSteam = new TestLocalSteamDetector();
        var net = new TestNetworkMonitor();
        var creds = new InMemoryCredentialStore(); // Intentionally signed out!
        var store = new InMemoryConfigStore(PlatformKind.Android, time, fixedDeviceTag: 0x2B7);

        await using var sup = new SteamSessionSupervisor(
            PlatformKind.Android, port, act, med, idle, localSteam, net, creds, store, time,
            new DiagnosticRingBuffer(time), jitterFactorProvider: () => 0.0, fsmJitterMsProvider: () => 0);

        await sup.StartAsync(ct);
        DashboardSnapshot signedOutSnap = sup.GetDashboardSnapshot();
        Assert.True(signedOutSnap.IsDaemonRunning);
        Assert.Null(signedOutSnap.SignedInAccount);
        Assert.False(signedOutSnap.IsSteamConnected);
        Assert.Equal(PresenceVisualState.Disconnected, signedOutSnap.VisualState);

        // Unrelated AppConfig change does not trigger RefreshBinding
        AppConfig cfg = sup.CurrentAppConfig;
        await sup.ApplyAppConfigAsync(cfg with { EntryDebounceSeconds = 10 }, ct);
        Assert.Equal(0, med.RefreshBindingCount);

        // AllowedMediaSources change MUST invoke IMediaSessionMonitor.RefreshBinding()
        await sup.ApplyAppConfigAsync(sup.CurrentAppConfig with { AllowedMediaSources = ["com.spotify.music"] }, ct);
        Assert.Equal(1, med.RefreshBindingCount);

        // MediaSyncEnabled change MUST invoke IMediaSessionMonitor.RefreshBinding()
        await sup.ApplyLocalDeviceConfigAsync(sup.CurrentLocalConfig with { MediaSyncEnabled = true }, ct);
        Assert.Equal(2, med.RefreshBindingCount);
    }

    [Fact]
    public async Task SteamSessionSupervisor_StandbySleeping_RapidWakeDuringInFlightGracefulDisconnect_ReconnectsImmediately()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var delayedPort = new DelayedDisconnectSteamPort();

        var act = new TestActivityMonitor();
        var med = new TrackingMediaMonitor();
        var idle = new TestIdleMonitor();
        var localSteam = new TestLocalSteamDetector();
        var net = new TestNetworkMonitor();
        var creds = new InMemoryCredentialStore();
        await creds.WriteSteamCredentialsAsync(TestHelpers.CreateCredentials(), ct);
        var store = new InMemoryConfigStore(PlatformKind.Android, time, fixedDeviceTag: 0x2B8);

        await using var sup = new SteamSessionSupervisor(
            PlatformKind.Android, delayedPort, act, med, idle, localSteam, net, creds, store, time,
            new DiagnosticRingBuffer(time), jitterFactorProvider: () => 0.0, fsmJitterMsProvider: () => 0);

        await sup.StartAsync(ct);
        await TestPump.WaitUntilAsync(() => sup.IsSteamConnected && delayedPort.ConnectCount == 1, ct);

        // Hold Disconnected(GracefulLocal) emission until AFTER IdleReason.Active is processed!
        delayedPort.HoldNextGracefulDisconnectEvent = true;
        idle.Push(new IdleState(true, IdleReason.StandbySleeping, TimeSpan.FromSeconds(60), time.GetTimestamp()));
        await TestPump.WaitUntilAsync(() => delayedPort.DisconnectCount == 1 && sup.GetDashboardSnapshot().LiveMatch.IsStandbySleeping, ct);

        // Wake arrives BEFORE SteamEventLoop drains Disconnected(GracefulLocal) (so _isSteamConnected is still true!)
        idle.Push(IdleState.CreateActive(time.GetTimestamp()));
        await TestPump.WaitUntilAsync(() => !sup.GetDashboardSnapshot().LiveMatch.IsStandbySleeping, ct);

        // Now deliver the delayed GracefulLocal disconnect -> Supervisor MUST immediately reconnect instead of staying dead!
        delayedPort.ReleaseHeldGracefulDisconnectEvent();
        await TestPump.WaitUntilAsync(() => sup.IsSteamConnected && delayedPort.ConnectCount == 2, ct);

        DashboardSnapshot recovered = sup.GetDashboardSnapshot();
        Assert.True(recovered.IsSteamConnected);
        Assert.False(recovered.LiveMatch.IsStandbySleeping);
        Assert.Equal(PresenceVisualState.ConnectedIdle, recovered.VisualState);
    }

    [Fact]
    public async Task SteamSessionSupervisor_ActiveWake_ClearsStaleDozeAndHandlesInFlightConnectDuringStandby()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var port = new DelayedDisconnectSteamPort();

        var act = new TestActivityMonitor();
        var med = new TrackingMediaMonitor();
        var idle = new TestIdleMonitor();
        var localSteam = new TestLocalSteamDetector();
        var net = new TestNetworkMonitor();
        var creds = new InMemoryCredentialStore();
        await creds.WriteSteamCredentialsAsync(TestHelpers.CreateCredentials(), ct);
        var store = new InMemoryConfigStore(PlatformKind.Android, time, fixedDeviceTag: 0x2B9);

        await using var sup = new SteamSessionSupervisor(
            PlatformKind.Android, port, act, med, idle, localSteam, net, creds, store, time,
            new DiagnosticRingBuffer(time), jitterFactorProvider: () => 0.0, fsmJitterMsProvider: () => 0);

        await sup.StartAsync(ct);
        await TestPump.WaitUntilAsync(() => sup.IsSteamConnected && port.ConnectCount == 1, ct);

        // Part A: Enter Deep Doze and lose Steam connection; then Active wake arrives even if OEM dropped DozeExited!
        net.Push(new NetworkEvent(NetworkEventKind.DozeEntered, false, time.GetTimestamp()));
        await TestPump.SettleAsync(ct);
        port.EmitServerDisconnect(SteamDisconnectReason.NetworkLost);
        await TestPump.WaitUntilAsync(() => !sup.IsSteamConnected, ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMinutes(10), ct);
        Assert.Equal(1, port.ConnectCount);

        // IdleReason.Active clears stale _isInDoze and reconnects immediately!
        idle.Push(IdleState.CreateActive(time.GetTimestamp()));
        await TestPump.WaitUntilAsync(() => sup.IsSteamConnected && port.ConnectCount == 2, ct);

        // Part B: In-flight connect completes AFTER StandbySleeping was already entered -> disconnects cleanly, then wakes!
        port.HoldNextConnectedEvent = true;
        port.EmitServerDisconnect(SteamDisconnectReason.NetworkLost);
        await TestPump.WaitUntilAsync(() =>
            !sup.IsSteamConnected && sup.GetDashboardSnapshot().LiveMatch.NextReconnectIn is not null, ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(3), ct);
        await TestPump.WaitUntilAsync(() => port.ConnectCount == 3, ct);

        // Enter StandbySleeping while Connect #3 is still in-flight
        idle.Push(new IdleState(true, IdleReason.StandbySleeping, TimeSpan.FromSeconds(60), time.GetTimestamp()));
        await TestPump.WaitUntilAsync(() => sup.GetDashboardSnapshot().LiveMatch.IsStandbySleeping, ct);

        // Connect #3 finishes during standby -> must immediately tear down cleanly!
        port.ReleaseHeldConnectedEvent();
        await TestPump.WaitUntilAsync(() => port.DisconnectCount >= 1 && !sup.IsSteamConnected, ct);
        Assert.True(sup.GetDashboardSnapshot().LiveMatch.IsStandbySleeping);

        // Unlock -> reconnects cleanly to Connect #4!
        idle.Push(IdleState.CreateActive(time.GetTimestamp()));
        await TestPump.WaitUntilAsync(() => sup.IsSteamConnected && port.ConnectCount == 4, ct);
        Assert.False(sup.GetDashboardSnapshot().LiveMatch.IsStandbySleeping);
    }

    [Fact]
    public void MainShellView_ComputeEffectiveSafeArea_MergesCaptionBarAndAndroidImeCleanly()
    {
        // Tablet CaptionBar (36dp) overrides smaller StatusBar (24dp)
        Thickness mergedNoIme = MainShellView.ComputeEffectiveSafeArea(
            baseInsets: new Thickness(0, 24, 0, 20),
            extraInsets: new Thickness(0, 36, 0, 0),
            imeOccludedRect: default,
            isImeOpen: false,
            clientHeight: 800);
        Assert.Equal(new Thickness(0, 36, 0, 20), mergedNoIme);

        // Android AndroidInsetsManager reports OccludedRect.Y = clientHeight - navBar - imeExtra = 800 - 20 - 280 = 500
        // Effective bottom margin must be 300dp (exact keyboard top, no navBar overlap and no double-counting)
        Thickness mergedWithAndroidIme = MainShellView.ComputeEffectiveSafeArea(
            baseInsets: new Thickness(0, 24, 0, 20),
            extraInsets: new Thickness(0, 36, 0, 0),
            imeOccludedRect: new Rect(0, 500, 1280, 280),
            isImeOpen: true,
            clientHeight: 800);
        Assert.Equal(new Thickness(0, 36, 0, 300), mergedWithAndroidIme);

        // Fallback when clientHeight is unavailable uses max(baseBottom, occludedRect.Height)
        Thickness fallbackIme = MainShellView.ComputeEffectiveSafeArea(
            baseInsets: new Thickness(0, 24, 0, 20),
            extraInsets: default,
            imeOccludedRect: new Rect(0, 0, 400, 260),
            isImeOpen: true,
            clientHeight: 0);
        Assert.Equal(new Thickness(0, 24, 0, 260), fallbackIme);
    }

    [Fact]
    public async Task OnboardingViewModel_AndroidGuardCode_SplitPostNotifications_AutoStart_AndSteamErrors()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string originalLang = LocalizationService.Current.CurrentLanguage;
        try
        {
            var host = new StubAndroidHost
            {
                HealthSnapshot = new AndroidHealthSnapshot(
                    OemBrand: "Xiaomi",
                    OemModel: "Pad 6",
                    AndroidApiLevel: 35,
                    HasUsageAccess: false,
                    HasNotificationAccess: false,
                    HasPostNotificationsPermission: false,
                    IsIgnoringBatteryOptimizations: false,
                    IsAppHibernationExempt: true,
                    IsRestrictedSettingsLikelyActive: true)
            };

            TaskCompletionSource<string?> firstSubmitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<string?> secondSubmitted = new(TaskCreationOptions.RunContinuationsAsynchronously);

            var controller = new AndroidTestAppController(
                credStream: async (responder, emitProgress, token) =>
                {
                    // Simulate Steam asking for TOTP code, rejecting first attempt (emitting BOTH stream WaitingForChallenge
                    // AND responder RequestCodeAsync, matching SteamKit2Adapter), then accepting second.
                    emitProgress(new UiAuthProgress.WaitingForChallenge("chg-1", AuthChallengeKind.DeviceTotpCode, null, false));
                    string? code1 = await responder.RequestCodeAsync(AuthChallengeKind.DeviceTotpCode, null, false, token);
                    firstSubmitted.TrySetResult(code1);
                    emitProgress(new UiAuthProgress.WaitingForChallenge("chg-2", AuthChallengeKind.DeviceTotpCode, null, true));
                    string? code2 = await responder.RequestCodeAsync(AuthChallengeKind.DeviceTotpCode, null, true, token);
                    secondSubmitted.TrySetResult(code2);
                });

            var uiDispatchLock = new Lock();
            var vm = new OnboardingViewModel(
                controller,
                host,
                new UiToastService(),
                () => Task.CompletedTask,
                dispatchToUi: action =>
                {
                    lock (uiDispatchLock)
                        action();
                    return Task.CompletedTask;
                });

            await vm.InitializeAsync(startAtStep: 1, ct);
            Assert.True(vm.IsAndroid);
            Assert.False(vm.UseQrAuth);
            Assert.True(vm.AndroidRestrictedSettingsLikely);

            int clearPinCodeCount = 0;
            vm.ClearPinCodeRequested += () => clearPinCodeCount++;

            // Start credential login and verify Android Guard code preserves IME typing without synchronous rewrite,
            // normalizes uppercase on submission, and fires ClearPinCodeRequested exactly once on retry!
            vm.UsernameInput = "player";
            vm.PasswordInput = "secret123";
            Task loginTask = vm.StartCredentialLoginCommand.ExecuteAsync(null);
            await TestPump.WaitUntilAsync(() => vm.IsWaitingForCode, ct);

            // Partial lowercase input MUST NOT be synchronously rewritten (prevents Android IME composition corruption)
            vm.AndroidGuardCodeInput = "a1b";
            Assert.Equal("a1b", vm.AndroidGuardCodeInput);
            Assert.False(vm.CanSubmitAndroidGuardCode);

            // Full 5-char input auto-submits normalized uppercase code
            vm.AndroidGuardCodeInput = " a1 b2c ";
            Assert.Equal("A1B2C", await firstSubmitted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));

            // Second challenge arrives with prevIncorrect = true (both WaitingForChallenge + RequestCodeAsync)
            // -> clears AndroidGuardCodeInput and raises ClearPinCodeRequested EXACTLY ONCE!
            await TestPump.WaitUntilAsync(() => vm.PreviousCodeIncorrect && vm.AndroidGuardCodeInput.Length == 0, ct);
            Assert.Equal(1, clearPinCodeCount);
            vm.ApplyPastedGuardCode("k9-x3q");
            Assert.Equal("K9X3Q", vm.AndroidGuardCodeInput);
            Assert.Equal("K9X3Q", await secondSubmitted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));
            await loginTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

            // Step 3: Notification button MUST call RequestAndroidPostNotificationsAsync (NOT NotificationListener access!)
            await vm.RequestAndroidNotificationsCommand.ExecuteAsync(null);
            Assert.Equal(1, host.PostNotificationsRequestCount);
            Assert.Equal(0, host.NotificationListenerRequestCount);

            // Restricted settings expander updates dynamically when no longer restricted
            host.HealthSnapshot = host.HealthSnapshot with { IsRestrictedSettingsLikelyActive = false, HasPostNotificationsPermission = true };
            await vm.RefreshAndroidPermissionsAsync(ct);
            Assert.False(vm.AndroidRestrictedSettingsLikely);
            Assert.True(vm.AndroidHasNotificationPermission);

            // Step 3 Auto-Start persists to LocalDeviceConfig.AutoStartEnabled
            vm.AndroidAutoStartEnabled = true;
            await vm.FinishOnboardingCommand.ExecuteAsync(null);
            Assert.NotNull(controller.LastSavedLocalConfig);
            Assert.True(controller.LastSavedLocalConfig!.AutoStartEnabled);
            Assert.True(controller.LastSavedLocalConfig.OnboardingCompleted);

            // Fine-grained Steam error messages exist in both zh-CN and en-US without leaking raw error codes
            string[] errorCodes = ["STEAM_CONNECT_TIMEOUT", "STEAM_TLS_FAILED", "STEAM_PROXY_FAILED", "STEAM_DNS_FAILED"];
            foreach (string lang in new[] { "zh-CN", "en-US" })
            {
                LocalizationService.Current.SetLanguage(lang);
                foreach (string code in errorCodes)
                {
                    controller.EnqueueQrFailure(code);
                    vm.UseQrAuth = true;
                    await vm.StartQrLoginCommand.ExecuteAsync(null);
                    Assert.False(string.IsNullOrWhiteSpace(vm.AuthErrorMessage));
                    Assert.DoesNotContain(code, vm.AuthErrorMessage!, StringComparison.Ordinal);
                }
            }
        }
        finally
        {
            LocalizationService.Current.SetLanguage(originalLang);
        }
    }

    [Fact]
    public async Task MainShellViewModel_BackNavigation_AppResumedRefresh_AndColdStartConvergence()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var host = new StubAndroidHost
        {
            HealthSnapshot = new AndroidHealthSnapshot(
                "Xiaomi", "Pad 6", 35,
                HasUsageAccess: false,
                HasNotificationAccess: false,
                HasPostNotificationsPermission: false,
                IsIgnoringBatteryOptimizations: false,
                IsAppHibernationExempt: true,
                IsRestrictedSettingsLikelyActive: true)
        };

        var controller = new AndroidTestAppController
        {
            LocalConfig = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Android)) with
            {
                OnboardingCompleted = true
            },
            InitialSnapshot = new DashboardSnapshot(
                PresenceVisualState.Disconnected,
                SignedInAccount: null,
                ActiveBroadcastText: null,
                ActiveBroadcastTier: PriorityTier.Idle,
                PrivacyPause: PrivacyPauseState.Inactive,
                LiveMatch: MatchExplanation.Initial,
                IsDaemonRunning: false, // Supervisor still loading Keystore on cold start!
                AppVersion: "1.0.0")
        };

        var dialogService = new UiDialogService();
        using var shell = new MainShellViewModel(
            controller,
            host,
            new UiToastService(),
            dialogService,
            dispatchToUi: static action => { action(); return Task.CompletedTask; });

        shell.Start();
        await TestPump.WaitUntilAsync(() => shell.Dashboard.IsLoadingSnapshot == false, ct);

        // [P1-5] Must NOT flash Onboarding while daemon is still cold-starting with OnboardingCompleted == true!
        Assert.False(shell.ShowOnboarding);

        // Credentials finish loading -> still smoothly on Dashboard
        var acc = new AccountProfile("steam:1", "player", 76561198000000001UL, "Player", BaseUtc.AddDays(90));
        controller.PushSnapshot(controller.InitialSnapshot with
        {
            IsDaemonRunning = true,
            SignedInAccount = acc,
            VisualState = PresenceVisualState.ConnectedIdle,
            LiveMatch = MatchExplanation.Initial with { IsSteamConnected = true }
        });
        await TestPump.WaitUntilAsync(() => shell.SignedInAccountName == "Player", ct);
        Assert.False(shell.ShowOnboarding);

        // [P1-3] Back navigation priority: active dialog -> onboarding step -> Dashboard -> false
        var fakeDialog = new FakeDialogContext();
        dialogService.RegisterActiveDialog(fakeDialog);
        Assert.True(shell.TryHandleBackNavigation());
        Assert.True(fakeDialog.Closed);
        dialogService.UnregisterActiveDialog(fakeDialog);

        shell.ShowOnboarding = true;
        shell.Onboarding.CurrentStep = 3;
        Assert.True(shell.TryHandleBackNavigation());
        Assert.Equal(2, shell.Onboarding.CurrentStep);
        Assert.True(shell.TryHandleBackNavigation());
        Assert.Equal(1, shell.Onboarding.CurrentStep);
        Assert.False(shell.TryHandleBackNavigation());

        shell.NavigateTo(NavPageId.SettingsDiagnostics);
        Assert.Equal(NavPageId.SettingsDiagnostics, shell.ActivePage);
        Assert.True(shell.TryHandleBackNavigation());
        Assert.Equal(NavPageId.Dashboard, shell.ActivePage);
        Assert.False(shell.TryHandleBackNavigation());

        // [P0-6] AppResumed automatically refreshes Dashboard, MusicSync (without clobbering dirty state), and SettingsDiagnostics
        await shell.MusicSync.LoadAsync(ct);
        shell.MusicSync.MusicTemplate = "Custom Dirty Template";
        Assert.True(shell.MusicSync.IsDirty);

        host.HealthSnapshot = host.HealthSnapshot with
        {
            HasUsageAccess = true,
            HasNotificationAccess = true,
            HasPostNotificationsPermission = true,
            IsIgnoringBatteryOptimizations = true
        };
        host.RaiseAppResumed();

        await TestPump.WaitUntilAsync(() =>
            !shell.Dashboard.ShowAndroidOemHealthBanner
            && shell.MusicSync.AndroidHasNotificationAccess
            && shell.MusicSync.AndroidBatteryExempt, ct);
        Assert.Equal("Custom Dirty Template", shell.MusicSync.MusicTemplate);
        Assert.True(shell.MusicSync.IsDirty);
    }

    [Fact]
    public async Task SettingsDiagnostics_AndroidCapabilities_AndAndroidTouchOverrides_AndRuleEditorAndroidBrowserLock()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var host = new StubAndroidHost
        {
            HealthSnapshot = new AndroidHealthSnapshot(
                "Xiaomi", "Pad 6", 35,
                HasUsageAccess: true,
                HasNotificationAccess: false,
                HasPostNotificationsPermission: false,
                IsIgnoringBatteryOptimizations: true,
                IsAppHibernationExempt: true,
                IsRestrictedSettingsLikelyActive: false)
        };
        var controller = new AndroidTestAppController();
        var settingsVm = new SettingsDiagnosticsViewModel(controller, host, new UiToastService(), () => { });

        await settingsVm.LoadAsync(ct);
        Assert.True(settingsVm.IsAndroid);
        Assert.Equal(settingsVm.Loc["Onboarding.Step3.Pending"], settingsVm.AndroidPostNotificationsStatus);
        Assert.Equal(settingsVm.Loc["Settings.AndroidShutdownService"], settingsVm.ShutdownButtonText);
        Assert.Equal(settingsVm.Loc["Settings.TimingsSectionAndroid"], settingsVm.TimingsSectionTitle);

        await settingsVm.RequestAndroidUsageAccessCommand.ExecuteAsync(null);
        await settingsVm.RequestAndroidPostNotificationsCommand.ExecuteAsync(null);
        await settingsVm.OpenAndroidOemKeepAliveSettingsCommand.ExecuteAsync(null);
        Assert.Equal(1, host.UsageAccessRequestCount);
        Assert.Equal(1, host.PostNotificationsRequestCount);
        Assert.Equal(1, host.OemKeepAliveOpenCount);

        await settingsVm.ShutdownDaemonCommand.ExecuteAsync(null);
        Assert.Equal(1, controller.ShutdownCallCount);

        // Android browser lock in RuleEditorViewModel ([P2-2])
        var editor = new RuleEditorViewModel(existing: null, defaultPlatform: PlatformKind.Android);
        editor.TrackingMode = TrackingMode.ProcessLifetime;
        editor.AllowRawWindowTitle = true;
        editor.TargetPlatformId = "com.android.chrome";
        Assert.True(editor.IsKnownBrowser);
        Assert.Equal(TrackingMode.ForegroundOnly, editor.TrackingMode);
        Assert.False(editor.AllowRawWindowTitle);

        // AndroidTouchOverrides constructs cleanly and targets Ursa.Controls.NumericUpDown (matching StyleKeyOverride) ([P1-5], [P1-10])
        var touchStyles = AndroidTouchOverrides.Create();
        Assert.NotEmpty(touchStyles);
        string selectorDump = string.Join('\n', touchStyles.OfType<Style>().Select(s => s.Selector?.ToString() ?? string.Empty));
        Assert.Contains("NumericUpDown", selectorDump, StringComparison.Ordinal);
        Assert.DoesNotContain("NumericIntUpDown", selectorDump, StringComparison.Ordinal);
    }

    [Fact]
    public void MainShellView_BindApplicationThemeToTopLevel_SupportsLightDarkLightDefaultTransitionsWithoutDeadlock()
    {
        // Simulates Application -> TopLevel RequestedThemeVariant propagation ([#138 P1]).
        var appThemeSource = new ThemeVariantScope { RequestedThemeVariant = ThemeVariant.Light };
        var topLevelTarget = new ThemeVariantScope();
        int syncCalls = 0;

        using (IDisposable sub = MainShellView.BindApplicationThemeToTopLevel(
            appThemeSource,
            topLevelTarget,
            () => syncCalls++))
        {
            // Initial Light
            Assert.Equal(ThemeVariant.Light, topLevelTarget.RequestedThemeVariant);
            Assert.Equal(ThemeVariant.Light, topLevelTarget.ActualThemeVariant);
            Assert.Equal(1, syncCalls);

            // Light -> Dark
            appThemeSource.RequestedThemeVariant = ThemeVariant.Dark;
            Assert.Equal(ThemeVariant.Dark, topLevelTarget.RequestedThemeVariant);
            Assert.Equal(ThemeVariant.Dark, topLevelTarget.ActualThemeVariant);
            Assert.Equal(2, syncCalls);

            // Dark -> Light (previously deadlocked in Dark when TopLevel was pinned inside ActualThemeVariantChanged!)
            appThemeSource.RequestedThemeVariant = ThemeVariant.Light;
            Assert.Equal(ThemeVariant.Light, topLevelTarget.RequestedThemeVariant);
            Assert.Equal(ThemeVariant.Light, topLevelTarget.ActualThemeVariant);
            Assert.Equal(3, syncCalls);

            // Light -> Default (follows system theme without remaining pinned to Light/Dark)
            appThemeSource.RequestedThemeVariant = ThemeVariant.Default;
            Assert.Equal(ThemeVariant.Default, topLevelTarget.RequestedThemeVariant);
            Assert.Equal(4, syncCalls);

            // Default -> Dark -> Default roundtrip
            appThemeSource.RequestedThemeVariant = ThemeVariant.Dark;
            Assert.Equal(ThemeVariant.Dark, topLevelTarget.RequestedThemeVariant);
            Assert.Equal(ThemeVariant.Dark, topLevelTarget.ActualThemeVariant);
            appThemeSource.RequestedThemeVariant = ThemeVariant.Default;
            Assert.Equal(ThemeVariant.Default, topLevelTarget.RequestedThemeVariant);
            Assert.Equal(6, syncCalls);
        }

        // After detach (Dispose), changes to Application no longer invoke callback or mutate detached TopLevel
        appThemeSource.RequestedThemeVariant = ThemeVariant.Dark;
        Assert.Equal(ThemeVariant.Default, topLevelTarget.RequestedThemeVariant);
        Assert.Equal(6, syncCalls);
    }

    [Fact]
    public void MainShellViewModel_StopAndDispose_UnsubscribesLocalizationServiceAllowingGcCollection()
    {
        string originalLang = LocalizationService.Current.CurrentLanguage;
        try
        {
            static (WeakReference ShellRef, WeakReference DashboardRef, WeakReference SettingsRef) CreateAndStopShell()
            {
                var host = new StubAndroidHost();
                var controller = new AndroidTestAppController();
                var shell = new MainShellViewModel(
                    controller,
                    host,
                    new UiToastService(),
                    new UiDialogService(),
                    dispatchToUi: static action => { action(); return Task.CompletedTask; });

                var refs = (
                    new WeakReference(shell),
                    new WeakReference(shell.Dashboard),
                    new WeakReference(shell.SettingsDiagnostics));

                shell.Stop();
                shell.Dispose();
                return refs;
            }

            var (shellRef, dashboardRef, settingsRef) = CreateAndStopShell();

            // Triggering LocalizationService changes after Stop/Dispose must not keep ViewModels alive or throw.
            LocalizationService.Current.SetLanguage("en-US");
            LocalizationService.Current.SetLanguage("zh-CN");

            for (int i = 0; i < 4 && (shellRef.IsAlive || dashboardRef.IsAlive || settingsRef.IsAlive); i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            Assert.False(shellRef.IsAlive, "MainShellViewModel should not be retained by LocalizationService after Stop/Dispose.");
            Assert.False(dashboardRef.IsAlive, "DashboardViewModel should not be retained by LocalizationService after Stop/Dispose.");
            Assert.False(settingsRef.IsAlive, "SettingsDiagnosticsViewModel should not be retained by LocalizationService after Stop/Dispose.");
        }
        finally
        {
            LocalizationService.Current.SetLanguage(originalLang);
        }
    }

    private sealed class DelayedDisconnectSteamPort : ISteamPresencePort
    {
        private readonly Channel<SteamSessionEvent> _events = Channel.CreateUnbounded<SteamSessionEvent>();
        private int _connectCount;
        private int _disconnectCount;
        private bool _hasHeldDisconnect;
        private bool _hasHeldConnect;

        public bool HoldNextGracefulDisconnectEvent { get; set; }
        public bool HoldNextConnectedEvent { get; set; }
        public int ConnectCount => Volatile.Read(ref _connectCount);
        public int DisconnectCount => Volatile.Read(ref _disconnectCount);

        public IAsyncEnumerable<SteamSessionEvent> Events => _events.Reader.ReadAllAsync();

        public IAsyncEnumerable<AuthProgress> BeginQrAuthAsync(string deviceFriendlyName, CancellationToken ct)
            => EmptyAuthAsync(ct);

        public IAsyncEnumerable<AuthProgress> BeginCredentialAuthAsync(
            string username, char[] passwordBuffer, string deviceFriendlyName, IAuthChallengeResponder responder, CancellationToken ct)
            => EmptyAuthAsync(ct);

        public Task ConnectAsync(SteamConnectOptions options, CancellationToken ct)
        {
            Interlocked.Increment(ref _connectCount);
            if (HoldNextConnectedEvent)
            {
                HoldNextConnectedEvent = false;
                _hasHeldConnect = true;
            }
            else
            {
                _events.Writer.TryWrite(new SteamSessionEvent.Connected(options.Credentials.SteamId64, 30));
            }

            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _disconnectCount);
            if (HoldNextGracefulDisconnectEvent)
            {
                HoldNextGracefulDisconnectEvent = false;
                _hasHeldDisconnect = true;
            }
            else
            {
                _events.Writer.TryWrite(new SteamSessionEvent.Disconnected(SteamDisconnectReason.GracefulLocal, null));
            }

            return Task.CompletedTask;
        }

        public void ReleaseHeldGracefulDisconnectEvent()
        {
            if (_hasHeldDisconnect)
            {
                _hasHeldDisconnect = false;
                _events.Writer.TryWrite(new SteamSessionEvent.Disconnected(SteamDisconnectReason.GracefulLocal, null));
            }
        }

        public void ReleaseHeldConnectedEvent()
        {
            if (_hasHeldConnect)
            {
                _hasHeldConnect = false;
                _events.Writer.TryWrite(new SteamSessionEvent.Connected(76561198000000001UL, 30));
            }
        }

        public void EmitServerDisconnect(SteamDisconnectReason reason)
            => _events.Writer.TryWrite(new SteamSessionEvent.Disconnected(reason, null));

        public Task SetGamesPlayedAsync(ulong shortcutGameId, string sanitizedExtraInfo, CancellationToken ct) => Task.CompletedTask;
        public Task ClearGamesPlayedAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SetPersonaStateAsync(bool online, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> TryRotateRefreshTokenAsync(SteamCredentials current, CancellationToken ct) => Task.FromResult(false);

        public ValueTask DisposeAsync()
        {
            _events.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        private static async IAsyncEnumerable<AuthProgress> EmptyAuthAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class TrackingMediaMonitor : IMediaSessionMonitor
    {
        private readonly Channel<MediaSnapshot?> _channel = Channel.CreateUnbounded<MediaSnapshot?>();
        private int _refreshCount;

        public int RefreshBindingCount => Volatile.Read(ref _refreshCount);
        public IAsyncEnumerable<MediaSnapshot?> WatchAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);
        public void RefreshBinding() => Interlocked.Increment(ref _refreshCount);
    }

    private sealed class FakeDialogContext : IDialogContext
    {
        public bool Closed { get; private set; }
        public event EventHandler<object?>? RequestClose;
        public void Close()
        {
            Closed = true;
            RequestClose?.Invoke(this, null);
        }
    }

    private sealed class StubAndroidHost : IPlatformUiHost
    {
        public PlatformKind PlatformKind => PlatformKind.Android;
        public AndroidHealthSnapshot? HealthSnapshot { get; set; }
        public int UsageAccessRequestCount { get; private set; }
        public int NotificationListenerRequestCount { get; private set; }
        public int PostNotificationsRequestCount { get; private set; }
        public int OemKeepAliveOpenCount { get; private set; }

        public event Action? AppResumed;
        public void RaiseAppResumed() => AppResumed?.Invoke();

        public Task<bool> RequestAndroidUsageAccessAsync(CancellationToken ct = default)
        {
            UsageAccessRequestCount++;
            return Task.FromResult(true);
        }

        public Task<bool> RequestAndroidNotificationAccessAsync(CancellationToken ct = default)
        {
            NotificationListenerRequestCount++;
            return Task.FromResult(true);
        }

        public Task<bool> RequestAndroidPostNotificationsAsync(CancellationToken ct = default)
        {
            PostNotificationsRequestCount++;
            return Task.FromResult(true);
        }

        public Task<bool> OpenAndroidOemKeepAliveSettingsAsync(CancellationToken ct = default)
        {
            OemKeepAliveOpenCount++;
            return Task.FromResult(true);
        }

        public Task<AndroidHealthSnapshot?> GetAndroidHealthSnapshotAsync(CancellationToken ct = default)
            => Task.FromResult(HealthSnapshot);
    }

    private sealed class AndroidTestAppController : IAppController
    {
        private readonly Func<IAuthChallengeResponder, Action<UiAuthProgress>, CancellationToken, Task>? _credStream;
        private readonly Channel<DashboardSnapshot> _snapshots = Channel.CreateUnbounded<DashboardSnapshot>();
        private readonly Queue<string> _qrFailureCodes = new();

        public AndroidTestAppController(Func<IAuthChallengeResponder, Action<UiAuthProgress>, CancellationToken, Task>? credStream = null)
        {
            _credStream = credStream;
            AppConfig = AppConfig.CreateDefault();
            LocalConfig = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Android));
            InitialSnapshot = new DashboardSnapshot(
                PresenceVisualState.Disconnected,
                SignedInAccount: null,
                ActiveBroadcastText: null,
                ActiveBroadcastTier: PriorityTier.Idle,
                PrivacyPause: PrivacyPauseState.Inactive,
                LiveMatch: MatchExplanation.Initial,
                IsDaemonRunning: true,
                AppVersion: "1.0.0");
        }

        public AppConfig AppConfig { get; set; }
        public LocalDeviceConfig LocalConfig { get; set; }
        public LocalDeviceConfig? LastSavedLocalConfig { get; private set; }
        public DashboardSnapshot InitialSnapshot { get; set; }
        public int ShutdownCallCount { get; private set; }

        public void PushSnapshot(DashboardSnapshot snapshot) => _snapshots.Writer.TryWrite(snapshot);
        public void EnqueueQrFailure(string errorCode) => _qrFailureCodes.Enqueue(errorCode);

        public Task<DashboardSnapshot> GetDashboardSnapshotAsync(CancellationToken ct) => Task.FromResult(InitialSnapshot);
        public IAsyncEnumerable<DashboardSnapshot> SubscribeDashboardAsync(CancellationToken ct) => _snapshots.Reader.ReadAllAsync(ct);
        public Task<AppConfig> GetAppConfigAsync(CancellationToken ct) => Task.FromResult(AppConfig);
        public Task SaveAppConfigAsync(AppConfig config, CancellationToken ct) { AppConfig = config; return Task.CompletedTask; }
        public Task<LocalDeviceConfig> GetLocalDeviceConfigAsync(CancellationToken ct) => Task.FromResult(LocalConfig);
        public Task SaveLocalDeviceConfigAsync(LocalDeviceConfig config, CancellationToken ct)
        {
            LocalConfig = config;
            LastSavedLocalConfig = config;
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<SelectableApp>> ListSelectableAppsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SelectableApp>>([]);
        public Task<IReadOnlyList<PresetRule>> ListBuiltInPresetsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<PresetRule>>([]);
        public Task<Rule> QuickAddRuleAsync(string platformId, string displayName, PriorityTier tier, CancellationToken ct) => throw new NotImplementedException();
        public Task SetPrivacyPauseAsync(TimeSpan? duration, bool pause, CancellationToken ct) => Task.CompletedTask;
        public Task ForceClearPresenceAsync(CancellationToken ct) => Task.CompletedTask;

        public async IAsyncEnumerable<UiAuthProgress> StartQrLoginAsync([EnumeratorCancellation] CancellationToken ct)
        {
            yield return new UiAuthProgress.Connecting();
            if (_qrFailureCodes.Count > 0)
                yield return new UiAuthProgress.Failed(_qrFailureCodes.Dequeue(), IsExpiredOrCancelled: false);
            await Task.CompletedTask;
        }

        public async IAsyncEnumerable<UiAuthProgress> StartCredentialLoginAsync(
            string username,
            char[] passwordBuffer,
            IAuthChallengeResponder responder,
            [EnumeratorCancellation] CancellationToken ct)
        {
            yield return new UiAuthProgress.Connecting();
            if (_credStream is null)
                yield break;

            var progressChannel = Channel.CreateUnbounded<UiAuthProgress>();
            Task runner = Task.Run(async () =>
            {
                try
                {
                    await _credStream(responder, p => progressChannel.Writer.TryWrite(p), ct).ConfigureAwait(false);
                }
                finally
                {
                    progressChannel.Writer.TryComplete();
                }
            }, ct);

            await foreach (UiAuthProgress p in progressChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                yield return p;

            await runner.ConfigureAwait(false);
        }

        public Task SignOutAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SaveSyncSecretAsync(SyncSecret secret, CancellationToken ct) => Task.CompletedTask;
        public Task<SyncOperationResult> TriggerSyncAsync(CancellationToken ct) => Task.FromResult(new SyncOperationResult(true, "OK", 0, 0, 0));
        public Task<SyncOperationResult> TestSyncTargetAsync(SyncTargetConfig target, SyncSecret? authSecret, CancellationToken ct) => Task.FromResult(new SyncOperationResult(true, "OK", 0, 0, 0));
        public Task<string> ExportConfigJsonAsync(CancellationToken ct) => Task.FromResult("{}");
        public Task<SyncOperationResult> ImportConfigJsonAsync(string json, CancellationToken ct) => Task.FromResult(new SyncOperationResult(true, "OK", 0, 0, 0));
        public Task<IReadOnlyList<DiagnosticEvent>> GetRecentDiagnosticsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DiagnosticEvent>>([]);
        public Task<string> BuildSanitizedDiagnosticReportAsync(CancellationToken ct) => Task.FromResult(string.Empty);
        public Task RequestDaemonShutdownAsync(CancellationToken ct) { ShutdownCallCount++; return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
