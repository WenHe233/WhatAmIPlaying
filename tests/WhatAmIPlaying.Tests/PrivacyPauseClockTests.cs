namespace WhatAmIPlaying.Tests;

using Microsoft.Extensions.Time.Testing;
using WhatAmIPlaying.Core.Arbitration;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Rules;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.Tests.Arbitration;
using Xunit;

public sealed class PrivacyPauseClockTests
{
    [Fact]
    public void MonotonicTimedPause_IgnoresNtpWallClockForwardAndBackwardJumps_InRuleEngine()
    {
        var startUtc = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new NtpSkewableTimeProvider(startUtc);
        var engine = new RuleEngine(clock);

        var config = AppConfig.CreateDefault(broadcastLanguage: "en-US", nowUtc: startUtc);
        var local = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Windows));

        // 30-minute monotonic timed pause
        long startTs = clock.GetTimestamp();
        long deadlineTs = startTs + (long)(TimeSpan.FromMinutes(30).TotalSeconds * clock.TimestampFrequency);
        var pause = new PrivacyPauseState(
            IsPaused: true,
            IsIndefinite: false,
            MonotonicExpiresAtTicks: deadlineTs,
            PersistedUntilUtc: startUtc.AddMinutes(30));

        var game = new ObservedApp(
            "genshinimpact.exe", "Genshin Impact", "Genshin Impact", null, null,
            IsForeground: true, IsVisibleSplitScreen: false, IsFullscreen: true, IsAudioActive: true, ProcessKey: 1);

        ActivitySnapshot MakeSnap() => new(
            clock.GetUtcNow(), clock.GetTimestamp(), PlatformKind.Windows,
            game, [game], TransientInterruptionKind.None);

        // 1. NTP wall clock jumps +2 hours forward (far past PersistedUntilUtc!) while monotonic clock stays put
        clock.WallClockSkew = TimeSpan.FromHours(2);
        Assert.True(clock.GetUtcNow() > pause.PersistedUntilUtc);
        Assert.True(pause.IsActiveAt(clock.GetTimestamp()));
        var duringForwardJump = engine.Evaluate(
            MakeSnap(), null, IdleState.CreateActive(clock.GetTimestamp()), pause, config, local);
        Assert.Null(duringForwardJump.Candidate);
        Assert.Equal(RuleVerdictKind.PrivacyPaused, duringForwardJump.Explanation.Verdict);

        // 2. Advance monotonic time by 29m59s -> STILL paused!
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(29) + TimeSpan.FromSeconds(59));
        Assert.True(pause.IsActiveAt(clock.GetTimestamp()));
        var justBeforeExpiry = engine.Evaluate(
            MakeSnap(), null, IdleState.CreateActive(clock.GetTimestamp()), pause, config, local);
        Assert.Null(justBeforeExpiry.Candidate);
        Assert.Equal(RuleVerdictKind.PrivacyPaused, justBeforeExpiry.Explanation.Verdict);

        // 3. NTP wall clock jumps -2 hours backward (far before PersistedUntilUtc!) while monotonic crosses 30m
        clock.WallClockSkew = TimeSpan.FromHours(-2);
        clock.AdvanceMonotonic(TimeSpan.FromSeconds(2)); // Monotonic elapsed = 30m01s >= 30m!
        Assert.True(clock.GetUtcNow() < pause.PersistedUntilUtc);
        Assert.False(pause.IsActiveAt(clock.GetTimestamp()));
        var afterMonotonicExpiry = engine.Evaluate(
            MakeSnap(), null, IdleState.CreateActive(clock.GetTimestamp()), pause, config, local);
        Assert.NotNull(afterMonotonicExpiry.Candidate);
        Assert.Equal(RuleVerdictKind.MatchedRule, afterMonotonicExpiry.Explanation.Verdict);
        Assert.Equal("Genshin Impact", afterMonotonicExpiry.Candidate.DisplayText);
    }

    [Fact]
    public async Task Supervisor_TimedPrivacyPause_ResistsNtpPlusMinus2HourJumpsAndExpiresAtMonotonicDeadline()
    {
        var ct = TestContext.Current.CancellationToken;
        var startUtc = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var clock = new NtpSkewableTimeProvider(startUtc);
        var cm = new VirtualSteamCm(clock.Inner);
        var port = cm.CreatePort("win");
        var activity = new TestActivityMonitor();
        var media = new TestMediaMonitor();
        var idle = new TestIdleMonitor();
        var localSteam = new TestLocalSteamDetector();
        var network = new TestNetworkMonitor();
        var creds = new InMemoryCredentialStore();
        await creds.WriteSteamCredentialsAsync(TestHelpers.CreateCredentials(), ct);

        var configStore = new InMemoryConfigStore(PlatformKind.Windows, clock);
        await configStore.SaveAppConfigAsync(
            AppConfig.CreateDefault(broadcastLanguage: "en-US", nowUtc: startUtc) with { EntryDebounceSeconds = 5 }, ct);

        var diag = new DiagnosticRingBuffer(clock);
        await using var supervisor = new SteamSessionSupervisor(
            PlatformKind.Windows, port, activity, media, idle, localSteam, network, creds, configStore, clock, diag,
            jitterFactorProvider: () => 0.0, fsmJitterMsProvider: () => 0);

        await supervisor.StartAsync(ct);
        await TestPump.WaitConnectedAndFinishBootstrapAsync(clock.Inner, ct, supervisor);

        var game = new ObservedApp(
            "genshinimpact.exe", "Genshin Impact", "Genshin Impact", null, null,
            IsForeground: true, IsVisibleSplitScreen: false, IsFullscreen: true, IsAudioActive: true, ProcessKey: 10);
        activity.Push(new ActivitySnapshot(clock.GetUtcNow(), clock.GetTimestamp(), PlatformKind.Windows, game, [game], TransientInterruptionKind.None));
        // Wait for activity loop to arm the 5s entry debounce timer BEFORE advancing clock!
        await TestPump.WaitUntilAsync(() => supervisor.GetDashboardSnapshot().LiveMatch.IsDebouncing, ct);
        await TestPump.AdvanceAndSettleAsync(clock.Inner, TimeSpan.FromSeconds(6), ct);

        await TestPump.WaitUntilAsync(() => supervisor.StateMachine.State == ArbitrationStateKind.ActiveOwner, ct);
        Assert.Equal(PresenceVisualState.Playing, supervisor.GetDashboardSnapshot().VisualState);

        // Enable 30-minute privacy pause -> emergency clear + PrivacyPaused
        await supervisor.SetPrivacyPauseAsync(TimeSpan.FromMinutes(30), pause: true, ct);
        Assert.Equal(PresenceVisualState.PrivacyPaused, supervisor.GetDashboardSnapshot().VisualState);
        Assert.Equal(ArbitrationStateKind.Idle, supervisor.StateMachine.State);
        Assert.Single(port.SentClears);

        // Jump NTP wall clock +2 hours forward -> MUST remain PrivacyPaused!
        clock.WallClockSkew = TimeSpan.FromHours(2);
        await TestPump.AdvanceAndSettleAsync(clock.Inner, TimeSpan.FromMinutes(10), ct);
        Assert.Equal(PresenceVisualState.PrivacyPaused, supervisor.GetDashboardSnapshot().VisualState);
        Assert.Equal(ArbitrationStateKind.Idle, supervisor.StateMachine.State);

        // Jump NTP wall clock -2 hours backward -> advance remaining 20m monotonic -> MUST expire & re-broadcast!
        clock.WallClockSkew = TimeSpan.FromHours(-2);
        await TestPump.AdvanceAndSettleAsync(clock.Inner, TimeSpan.FromMinutes(20) + TimeSpan.FromSeconds(1), ct);
        await TestPump.WaitUntilAsync(() => supervisor.GetDashboardSnapshot().LiveMatch.IsDebouncing, ct);
        await TestPump.AdvanceAndSettleAsync(clock.Inner, TimeSpan.FromSeconds(6), ct);

        await TestPump.WaitUntilAsync(() => supervisor.StateMachine.State == ArbitrationStateKind.ActiveOwner, ct);
        Assert.Equal(PresenceVisualState.Playing, supervisor.GetDashboardSnapshot().VisualState);
    }

    [Fact]
    public async Task Supervisor_RestoresPersistedPrivacyPause_ClampedTo24Hours()
    {
        var ct = TestContext.Current.CancellationToken;
        var startUtc = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var fakeTime = new FakeTimeProvider(startUtc);
        var cm = new VirtualSteamCm(fakeTime);
        var port = cm.CreatePort("win");
        var activity = new TestActivityMonitor();
        var media = new TestMediaMonitor();
        var idle = new TestIdleMonitor();
        var localSteam = new TestLocalSteamDetector();
        var network = new TestNetworkMonitor();
        var creds = new InMemoryCredentialStore();
        var configStore = new InMemoryConfigStore(PlatformKind.Windows, fakeTime);

        var local = await configStore.LoadLocalDeviceConfigAsync(ct);
        // Simulate absurdly far future persisted timestamp (72h) -> must clamp to 24h!
        await configStore.SaveLocalDeviceConfigAsync(local with { PrivacyPauseUntilUtc = startUtc.AddHours(72) }, ct);

        var diag = new DiagnosticRingBuffer(fakeTime);
        await using var supervisor = new SteamSessionSupervisor(
            PlatformKind.Windows, port, activity, media, idle, localSteam, network, creds, configStore, fakeTime, diag);

        await supervisor.StartAsync(ct);
        Assert.Equal(PresenceVisualState.PrivacyPaused, supervisor.GetDashboardSnapshot().VisualState);

        // Still paused at 23h59m
        await TestPump.AdvanceAndSettleAsync(fakeTime, TimeSpan.FromHours(23) + TimeSpan.FromMinutes(59), ct);
        Assert.Equal(PresenceVisualState.PrivacyPaused, supervisor.GetDashboardSnapshot().VisualState);

        // Expires right at 24h clamp!
        await TestPump.AdvanceAndSettleAsync(fakeTime, TimeSpan.FromMinutes(2), ct);
        await TestPump.WaitUntilAsync(() => supervisor.GetDashboardSnapshot().VisualState != PresenceVisualState.PrivacyPaused, ct);
        Assert.False(supervisor.GetDashboardSnapshot().PrivacyPause.IsPaused);
    }
}
