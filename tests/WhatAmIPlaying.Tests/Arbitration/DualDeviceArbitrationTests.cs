namespace WhatAmIPlaying.Tests.Arbitration;

using Microsoft.Extensions.Time.Testing;
using WhatAmIPlaying.Core.Arbitration;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;
using Xunit;

public sealed class DualDeviceArbitrationTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    private static SteamSessionEvent.OwnPersonaObserved MakePersona(
        ulong gameId,
        string gameName,
        uint gamePlayedAppId = 0,
        ObservedPersonaKind kind = ObservedPersonaKind.Online,
        uint instances = 1) =>
        new(
            PersonaKind: kind,
            RawPersonaState: kind switch
            {
                ObservedPersonaKind.Offline => 0,
                ObservedPersonaKind.Online => 1,
                ObservedPersonaKind.Invisible => 7,
                _ => 0
            },
            OnlineSessionInstances: instances,
            GamePlayedAppId: gamePlayedAppId,
            GameId: gameId,
            GameName: gameName);

    private static async Task<(ArbitrationStateMachine Fsm, PresenceRateLimiter Limiter)> CreateConnectedReadyFsmAsync(
        VirtualSteamPort port,
        FakeTimeProvider time,
        PlatformKind platform,
        ushort deviceTag,
        CancellationToken ct,
        PersonaOnlineMode personaMode = PersonaOnlineMode.PassiveOnly,
        DiagnosticRingBuffer? diag = null,
        bool deliverInitialOnlinePersona = true,
        ObservedPersonaKind initialPersona = ObservedPersonaKind.Online,
        uint initialInstances = 1)
    {
        var limiter = new PresenceRateLimiter(port, time);
        var fsm = new ArbitrationStateMachine(
            port, limiter, time, platform, deviceTag, personaMode, diag, jitterMsProvider: () => 0);

        await fsm.OnSteamConnectedAsync(ct);
        if (deliverInitialOnlinePersona)
        {
            await fsm.OnOwnPersonaObservedAsync(
                MakePersona(0, string.Empty, 0, initialPersona, initialInstances), ct);
        }

        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(2), ct);
        return (fsm, limiter);
    }

    // =========================================================================
    // S01: Simultaneous Race Inside 2.5s Grace (P0-1)
    // =========================================================================

    [Fact]
    public async Task S01a_SimultaneousRaceInsideGrace_OrderedStreamFastPath_ZeroSplitBrain()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Manual };
        await using var winPort = cm.CreatePort("win");
        await using var andPort = cm.CreatePort("and");

        var (winFsm, winLim) = await CreateConnectedReadyFsmAsync(winPort, time, PlatformKind.Windows, 0x1A5, ct);
        var (andFsm, andLim) = await CreateConnectedReadyFsmAsync(andPort, time, PlatformKind.Android, 0x2B6, ct);
        await using var _1 = winFsm;
        await using var _2 = winLim;
        await using var _3 = andFsm;
        await using var _4 = andLim;

        // t=0ms: Win sends "Genshin Impact"
        await winFsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Genshin Impact", true, 1), ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, winFsm.State);
        Assert.Single(winPort.SentReports);

        // t=20ms: Android sends "Arknights" (Android wins LWW on Steam CM)
        time.Advance(TimeSpan.FromMilliseconds(20));
        await andFsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Arknights", true, 1), ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, andFsm.State);
        Assert.Single(andPort.SentReports);

        // t=150ms: CM fans out Win's echo first to both
        time.Advance(TimeSpan.FromMilliseconds(130));
        var winEcho = MakePersona(winFsm.ConstantGameId, "Genshin Impact");
        await winFsm.OnOwnPersonaObservedAsync(winEcho, ct);
        await andFsm.OnOwnPersonaObservedAsync(winEcho, ct); // Latched in Android's PendingGraceEcho!

        Assert.Equal(ArbitrationStateKind.ActiveOwner, winFsm.State);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, andFsm.State);

        // t=320ms: CM fans out LWW winner Android's echo to both
        time.Advance(TimeSpan.FromMilliseconds(170));
        var andEcho = MakePersona(andFsm.ConstantGameId, "Arknights");
        await winFsm.OnOwnPersonaObservedAsync(andEcho, ct); // Ordered-stream fast-path yield!
        await andFsm.OnOwnPersonaObservedAsync(andEcho, ct); // Own echo clears PendingGraceEcho!

        Assert.Equal(ArbitrationStateKind.YieldedToPeer, winFsm.State);
        Assert.Equal(PlatformKind.Android, winFsm.YieldedPeerPlatform);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, andFsm.State);

        // Advance past 2.5s grace -> Android remains sole ActiveOwner, 0 extra packets sent!
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(3), ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, andFsm.State);
        Assert.Equal(ArbitrationStateKind.YieldedToPeer, winFsm.State);
        Assert.Equal(1, winPort.TotalPresencePacketsSent);
        Assert.Equal(1, andPort.TotalPresencePacketsSent);
    }

    [Fact]
    public async Task S01b_SimultaneousRaceInsideGrace_CoalescedEcho_DeferredYieldAt2500ms()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Manual };
        await using var winPort = cm.CreatePort("win");
        await using var andPort = cm.CreatePort("and");

        var (winFsm, winLim) = await CreateConnectedReadyFsmAsync(winPort, time, PlatformKind.Windows, 0x1A5, ct);
        var (andFsm, andLim) = await CreateConnectedReadyFsmAsync(andPort, time, PlatformKind.Android, 0x2B6, ct);
        await using var _1 = winFsm;
        await using var _2 = winLim;
        await using var _3 = andFsm;
        await using var _4 = andLim;

        // t=0ms: Win sends "Genshin Impact"; t=20ms: Android sends "Arknights" (LWW winner)
        await winFsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Genshin Impact", true, 1), ct);
        time.Advance(TimeSpan.FromMilliseconds(20));
        await andFsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Arknights", true, 1), ct);

        // t=320ms: CM coalesced Win's echo away — delivers ONLY Android's echo!
        time.Advance(TimeSpan.FromMilliseconds(300));
        var andEcho = MakePersona(andFsm.ConstantGameId, "Arknights");
        await winFsm.OnOwnPersonaObservedAsync(andEcho, ct); // Latched in PendingGraceEcho!
        await andFsm.OnOwnPersonaObservedAsync(andEcho, ct);

        // Inside grace (t=2400ms): Win has NOT dropped the echo, still waiting for grace expiry
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(2080), ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, winFsm.State);

        // Cross t=2500ms: GraceExpiryTimer evaluates PendingGraceEcho -> Win yields passively (0 packets!)
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(200), ct);
        await TestPump.WaitUntilAsync(() => winFsm.State == ArbitrationStateKind.YieldedToPeer, ct);

        Assert.Equal(ArbitrationStateKind.YieldedToPeer, winFsm.State);
        Assert.Equal(PlatformKind.Android, winFsm.YieldedPeerPlatform);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, andFsm.State);
        Assert.Equal(1, winPort.TotalPresencePacketsSent); // 0 fight-back / clear packets!
        Assert.Equal(1, andPort.TotalPresencePacketsSent);
    }

    [Fact]
    public async Task S01c_SimultaneousRaceSameGameName_ModIdModeBeforeFirstVerification_RecognizesSiblingPeer()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Manual };
        await using var winPort = cm.CreatePort("win");
        await using var andPort = cm.CreatePort("and");

        var (winFsm, winLim) = await CreateConnectedReadyFsmAsync(winPort, time, PlatformKind.Windows, 0x1A5, ct);
        var (andFsm, andLim) = await CreateConnectedReadyFsmAsync(andPort, time, PlatformKind.Android, 0x2B6, ct);
        await using var _1 = winFsm;
        await using var _2 = winLim;
        await using var _3 = andFsm;
        await using var _4 = andLim;

        // Both devices report identical game name "Genshin Impact" before ModIdEchoVerified is set
        await winFsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Genshin Impact", true, 1), ct);
        time.Advance(TimeSpan.FromMilliseconds(20));
        await andFsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Genshin Impact", true, 1), ct);

        // CM coalesces Win's echo and delivers Android's valid WA-magic echo (Platform=Android, Tag=0x2B6)
        time.Advance(TimeSpan.FromMilliseconds(300));
        var andEcho = MakePersona(andFsm.ConstantGameId, "Genshin Impact");
        await winFsm.OnOwnPersonaObservedAsync(andEcho, ct);
        await andFsm.OnOwnPersonaObservedAsync(andEcho, ct);

        // Advance past 2.5s grace -> Win MUST yield to SiblingPeer and MUST NOT falsely enter FallbackMode!
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(2400), ct);
        Assert.False(winFsm.IsFallbackMode);
        Assert.Equal(ArbitrationStateKind.YieldedToPeer, winFsm.State);
        Assert.Equal(PlatformKind.Android, winFsm.YieldedPeerPlatform);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, andFsm.State);
    }

    // =========================================================================
    // S02: Real Steam Game Arrives Inside 2.5s Grace (P0-1, P1-3)
    // =========================================================================

    [Fact]
    public async Task S02_RealSteamGameInsideGrace_OwnPersonaBeforePlayingSession_ImmediateBypassAndEmergencyClear()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Manual };
        await using var winPort = cm.CreatePort("win");

        var (fsm, limiter) = await CreateConnectedReadyFsmAsync(winPort, time, PlatformKind.Windows, 0x1A5, ct);
        await using var _1 = fsm;
        await using var _2 = limiter;

        // Exhaust both tokens and park a 3rd report in the coalescing slot
        await fsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Game 1", true, 1), ct);
        await fsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Game 2", true, 2), ct);
        await fsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Game 3 Coalesced", true, 3), ct);
        Assert.True(limiter.HasPendingCoalescedReport);
        Assert.Equal(2, winPort.SentReports.Count);

        // At t=400ms (inside 2.5s grace!), OwnPersonaObserved(GamePlayedAppId=1245620) arrives BEFORE PlayingSessionChanged!
        time.Advance(TimeSpan.FromMilliseconds(400));
        await fsm.OnOwnPersonaObservedAsync(MakePersona(1245620UL, "ELDEN RING", gamePlayedAppId: 1245620u), ct);

        Assert.Equal(ArbitrationStateKind.YieldedRealGame, fsm.State);
        Assert.Equal(1245620u, fsm.BlockingRealSteamAppId);
        Assert.Single(winPort.SentClears);
        Assert.False(limiter.HasPendingCoalescedReport);

        // Advance +30s -> coalesced "Game 3 Coalesced" must NEVER leak out!
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(30), ct);
        Assert.Equal(2, winPort.SentReports.Count);
    }

    // =========================================================================
    // S03: Manual External Shortcut Inside 2.5s Grace (UX P2-5)
    // =========================================================================

    [Fact]
    public async Task S03_ExternalShortcutInsideGrace_BypassesGraceAndBlocksRuleC1UntilCleared()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Manual };
        await using var winPort = cm.CreatePort("win");

        var (fsm, limiter) = await CreateConnectedReadyFsmAsync(winPort, time, PlatformKind.Windows, 0x1A5, ct);
        await using var _1 = fsm;
        await using var _2 = limiter;

        // First send + own echo establishes ModIdEchoVerified = true
        await fsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Genshin Impact", true, 1), ct);
        await fsm.OnOwnPersonaObservedAsync(MakePersona(fsm.ConstantGameId, "Genshin Impact"), ct);
        Assert.True(fsm.ModIdEchoVerified);

        // Update candidate -> arms fresh 2.5s grace
        await fsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Honkai: Star Rail", true, 2), ct);
        int packetsBeforeExternal = winPort.TotalPresencePacketsSent;

        // At t=500ms inside 2.5s grace -> verified ExternalShortcut (magic != 0x5741) arrives!
        time.Advance(TimeSpan.FromMilliseconds(500));
        const ulong playniteGameId = 0x9ABC_1234_0200_0000UL;
        await fsm.OnOwnPersonaObservedAsync(MakePersona(playniteGameId, "Playnite Game"), ct);

        // Immediately bypasses grace -> YieldedToPeer(ExternalShortcut) with 0 packets!
        Assert.Equal(ArbitrationStateKind.YieldedToPeer, fsm.State);
        Assert.Equal(PeerGameIdClassification.ExternalShortcut, fsm.YieldedPeerKind);
        Assert.Equal(packetsBeforeExternal, winPort.TotalPresencePacketsSent);

        // Even after 25s (> 20s anti-flap), deliberate Tier 3 launch MUST NOT preempt ExternalShortcut!
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(25), ct);
        await fsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Valorant", true, 3), ct);
        Assert.Equal(ArbitrationStateKind.YieldedToPeer, fsm.State);
        Assert.Equal(packetsBeforeExternal, winPort.TotalPresencePacketsSent);

        // External shortcut clears -> after 4s ClearGraceTimer, Rule C.3 reclaims "Valorant"!
        await fsm.OnOwnPersonaObservedAsync(MakePersona(0, string.Empty), ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(4.1), ct);
        await TestPump.WaitUntilAsync(() => fsm.State == ArbitrationStateKind.ActiveOwner, ct);
        Assert.Equal("Valorant", winPort.SentReports[^1].ExtraInfo);
    }

    // =========================================================================
    // S04: Emergency Clear Purges Coalesced Report (P1-2)
    // =========================================================================

    [Fact]
    public async Task S04_EmergencyClearPurgesCoalescedReport_NeverTransmitsStaleReportAfter30s()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Manual };
        await using var port = cm.CreatePort("win");
        await using var limiter = new PresenceRateLimiter(port, time);

        ulong gameId = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Windows, 0x1A5);

        await limiter.EnqueueReportAsync(gameId, "Game A", ct);
        await limiter.EnqueueReportAsync(gameId, "Game B", ct);
        Assert.Equal(0, limiter.AvailableTokens);
        Assert.Equal(2, port.SentReports.Count);

        // Park "Game C" in Size-1 coalescing slot
        await limiter.EnqueueReportAsync(gameId, "Game C", ct);
        Assert.True(limiter.HasPendingCoalescedReport);
        Assert.Equal(2, port.SentReports.Count);

        // 1s later: Emergency Clear (Privacy Pause / Real Steam Game)
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(1), ct);
        await limiter.ClearAsync(isEmergency: true, ct);

        Assert.Single(port.SentClears);
        Assert.False(limiter.HasPendingCoalescedReport);

        // Advance +30s (3 full refill cycles) -> "Game C" MUST NEVER be sent!
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(10), ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(10), ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(10), ct);

        Assert.Equal(2, port.SentReports.Count);
        Assert.DoesNotContain(port.SentReports, r => r.ExtraInfo == "Game C");
    }

    // =========================================================================
    // S05: Wire-Dispatch lastDispatchedAt Sync (P1-2)
    // =========================================================================

    [Fact]
    public async Task S05_WireDispatchLastDispatchedAtSync_GraceWindowStartsAtWireDispatchNotQueueTime()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Manual };
        await using var port = cm.CreatePort("win");

        var (fsm, limiter) = await CreateConnectedReadyFsmAsync(port, time, PlatformKind.Windows, 0x1A5, ct);
        await using var _1 = fsm;
        await using var _2 = limiter;

        // t=0s: exhaust 2 tokens with Game A and Game B
        await fsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Game A", true, 1), ct);
        await fsm.OnOwnPersonaObservedAsync(MakePersona(fsm.ConstantGameId, "Game A"), ct);
        await fsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Game B", true, 2), ct);
        await fsm.OnOwnPersonaObservedAsync(MakePersona(fsm.ConstantGameId, "Game B"), ct);
        Assert.Equal(2, port.SentReports.Count);

        // t=1s: enqueue "Game C" (delayed 9s in token bucket!)
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(1), ct);
        await fsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Game C", true, 3), ct);
        Assert.Equal(2, port.SentReports.Count);
        Assert.True(limiter.HasPendingCoalescedReport);

        // t=9.5s: still queued
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(8500), ct);
        Assert.Equal(2, port.SentReports.Count);

        // t=10.05s: token refills -> "Game C" dispatches on wire NOW!
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(550), ct);
        await TestPump.WaitUntilAsync(() => port.SentReports.Count == 3 && fsm.LastSentName == "Game C", ct);
        Assert.Equal("Game C", port.SentReports[2].ExtraInfo);

        // t=10.55s (0.5s after wire dispatch, 9.55s after queue time):
        // Foreign sibling echo arrives -> MUST be treated as INSIDE 2.5s grace (latched, NOT immediate yield!)
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(500), ct);
        ulong androidId = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Android, 0x2B6);
        await fsm.OnOwnPersonaObservedAsync(MakePersona(androidId, "Arknights"), ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, fsm.State);

        // t=12.6s (2.55s after wire dispatch): grace expires -> yields passively now!
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(2100), ct);
        await TestPump.WaitUntilAsync(() => fsm.State == ArbitrationStateKind.YieldedToPeer, ct);
        Assert.Equal(3, port.TotalPresencePacketsSent);
    }

    // =========================================================================
    // S06: External Clear(0,"") While ActiveOwner (P0-2)
    // =========================================================================

    [Fact]
    public async Task S06_ExternalClearWhileActiveOwner_TransitionsToIdleSingleShotRetryAfter15sNeverLoops()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        var diag = new DiagnosticRingBuffer(time);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Manual };
        await using var port = cm.CreatePort("win");

        var (fsm, limiter) = await CreateConnectedReadyFsmAsync(port, time, PlatformKind.Windows, 0x1A5, ct, diag: diag);
        await using var _1 = fsm;
        await using var _2 = limiter;

        await fsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Genshin Impact", true, 42), ct);
        await fsm.OnOwnPersonaObservedAsync(MakePersona(fsm.ConstantGameId, "Genshin Impact"), ct);
        Assert.Single(port.SentReports);

        // External Clear(0, "") outside grace (after own echo seen) -> Idle, 0 immediate fight-back!
        await fsm.OnOwnPersonaObservedAsync(MakePersona(0, string.Empty), ct);
        Assert.Equal(ArbitrationStateKind.Idle, fsm.State);
        Assert.Single(port.SentReports);
        Assert.Empty(port.SentClears);
        Assert.Contains(diag.Snapshot(), e => e.SanitizedMessage.Contains("STEAM_EXTERNAL_CLEAR", StringComparison.Ordinal));

        // At +14s: still inside 15s cooldown -> 0 retries
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(14), ct);
        Assert.Equal(ArbitrationStateKind.Idle, fsm.State);
        Assert.Single(port.SentReports);

        // At +15.1s: single-shot retry fires once!
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(1100), ct);
        await TestPump.WaitUntilAsync(() => fsm.State == ArbitrationStateKind.ActiveOwner && port.SentReports.Count == 2, ct);

        // Receive own echo, then inject a SECOND external clear for the same CandidateInstanceId=42
        await fsm.OnOwnPersonaObservedAsync(MakePersona(fsm.ConstantGameId, "Genshin Impact"), ct);
        await fsm.OnOwnPersonaObservedAsync(MakePersona(0, string.Empty), ct);
        Assert.Equal(ArbitrationStateKind.Idle, fsm.State);

        // Advance +60s -> MUST NOT retry a second time for same candidate (zero loop!)
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(60), ct);
        Assert.Equal(ArbitrationStateKind.Idle, fsm.State);
        Assert.Equal(2, port.SentReports.Count);
    }

    // =========================================================================
    // S07: Unclean Disconnect + Quick Reconnect Ghost Recovery (P0-2, P1-2)
    // =========================================================================

    [Fact]
    public async Task S07a_UncleanDisconnect_ModIdMode_GameClosed_PurgesGhostEvenWithDesktopSteamOpen_P1_2()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        var diag = new DiagnosticRingBuffer(time);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Manual };
        await using var port = cm.CreatePort("win");

        var (fsm, limiter) = await CreateConnectedReadyFsmAsync(port, time, PlatformKind.Windows, 0x1A5, ct, diag: diag);
        await using var _1 = fsm;
        await using var _2 = limiter;

        await fsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Genshin Impact", true, 1), ct);
        await fsm.OnOwnPersonaObservedAsync(MakePersona(fsm.ConstantGameId, "Genshin Impact"), ct);

        // Unclean Wi-Fi drop while ActiveOwner
        await fsm.OnSteamDisconnectedAsync(SteamDisconnectReason.NetworkLost, ct);
        Assert.Equal(ArbitrationStateKind.Disconnected, fsm.State);

        // Game closes during the 30s outage
        await fsm.OnCandidateClearedAsync(isEmergency: false, ct);
        time.Advance(TimeSpan.FromSeconds(30));

        // Reconnect; Official Desktop Steam is ALSO open (OnlineSessionInstances = 2!) and echoes own ghost
        await fsm.OnSteamConnectedAsync(ct);
        await fsm.OnOwnPersonaObservedAsync(
            MakePersona(fsm.ConstantGameId, "Genshin Impact", instances: 2), ct);

        // [P1-2] Must purge own ghost regardless of OnlineSessionInstances == 2 and remain Idle!
        Assert.Equal(ArbitrationStateKind.Idle, fsm.State);
        Assert.Single(port.SentClears);
        Assert.Contains(diag.Snapshot(), e => e.EventCode == "FSM_UNCLEAN_GHOST_PURGE");
    }

    [Fact]
    public async Task S07b_UncleanDisconnect_FallbackMode_SameGameStillRunning_DoesNotSelfDeadlock()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Manual, StripModId = true };
        await using var port = cm.CreatePort("win");

        var (fsm, limiter) = await CreateConnectedReadyFsmAsync(port, time, PlatformKind.Windows, 0x1A5, ct);
        await using var _1 = fsm;
        await using var _2 = limiter;

        await fsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Genshin Impact", true, 1), ct);
        // Steam CM stripped ModID -> enters Fallback Mode
        await fsm.OnOwnPersonaObservedAsync(MakePersona(VirtualSteamCm.FallbackNormalizedShortcutGameId, "Genshin Impact"), ct);
        Assert.True(fsm.IsFallbackMode);

        // Unclean disconnect for 40s while game keeps running locally
        await fsm.OnSteamDisconnectedAsync(SteamDisconnectReason.NetworkLost, ct);
        time.Advance(TimeSpan.FromSeconds(40));

        // Reconnect -> CM echoes stale Fallback shortcut with same GameName
        await fsm.OnSteamConnectedAsync(ct);
        await fsm.OnOwnPersonaObservedAsync(MakePersona(VirtualSteamCm.FallbackNormalizedShortcutGameId, "Genshin Impact"), ct);

        // MUST NOT self-deadlock into YieldedToPeer!
        Assert.Equal(ArbitrationStateKind.Idle, fsm.State);

        // After 1.5s Tier 3 bootstrap -> re-establishes ActiveOwner cleanly!
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(2), ct);
        await TestPump.WaitUntilAsync(() => fsm.State == ArbitrationStateKind.ActiveOwner, ct);
        Assert.Equal(2, port.SentReports.Count);
    }

    // =========================================================================
    // S08: Tuesday Maintenance Simultaneous Reconnect (P1-3, UX P2-6)
    // =========================================================================

    [Fact]
    public async Task S08_TuesdayMaintenanceSimultaneousReconnect_Tier3WinsBootstrap_Tier1YieldsWithZeroPackets()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Delayed };

        // Windows Supervisor (Tier 3 Game)
        await using var winPort = cm.CreatePort("win", TimeSpan.FromMilliseconds(50));
        var winAct = new TestActivityMonitor();
        var winMed = new TestMediaMonitor();
        var winIdle = new TestIdleMonitor();
        var winLocalSteam = new TestLocalSteamDetector();
        var winNet = new TestNetworkMonitor();
        var winCreds = new InMemoryCredentialStore();
        await winCreds.WriteSteamCredentialsAsync(TestHelpers.CreateCredentials(), ct);
        var winStore = new InMemoryConfigStore(PlatformKind.Windows, time, fixedDeviceTag: 0x1A5);
        await winStore.SaveAppConfigAsync(AppConfig.CreateDefault("en-US", nowUtc: BaseUtc) with { EntryDebounceSeconds = 5 }, ct);
        await using var winSup = new SteamSessionSupervisor(
            PlatformKind.Windows, winPort, winAct, winMed, winIdle, winLocalSteam, winNet, winCreds, winStore, time,
            new DiagnosticRingBuffer(time), jitterFactorProvider: () => 0.0, fsmJitterMsProvider: () => 0);

        // Android Supervisor (Tier 1 Media)
        await using var andPort = cm.CreatePort("and", TimeSpan.FromMilliseconds(50));
        var andAct = new TestActivityMonitor();
        var andMed = new TestMediaMonitor();
        var andIdle = new TestIdleMonitor();
        var andLocalSteam = new TestLocalSteamDetector();
        var andNet = new TestNetworkMonitor();
        var andCreds = new InMemoryCredentialStore();
        await andCreds.WriteSteamCredentialsAsync(TestHelpers.CreateCredentials(), ct);
        var andStore = new InMemoryConfigStore(PlatformKind.Android, time, fixedDeviceTag: 0x2B6);
        await andStore.SaveAppConfigAsync(AppConfig.CreateDefault("en-US", nowUtc: BaseUtc) with { EntryDebounceSeconds = 5 }, ct);
        var andLocal = await andStore.LoadLocalDeviceConfigAsync(ct);
        await andStore.SaveLocalDeviceConfigAsync(andLocal with { MediaSyncEnabled = true }, ct);
        await using var andSup = new SteamSessionSupervisor(
            PlatformKind.Android, andPort, andAct, andMed, andIdle, andLocalSteam, andNet, andCreds, andStore, time,
            new DiagnosticRingBuffer(time), jitterFactorProvider: () => 0.0, fsmJitterMsProvider: () => 0);

        await winSup.StartAsync(ct);
        await andSup.StartAsync(ct);
        await TestPump.WaitConnectedAndFinishBootstrapAsync(time, ct, winSup, andSup);

        // Start Win Tier 3 game & Android Tier 1 media so both have committed candidates before maintenance
        var genshin = new ObservedApp("genshinimpact.exe", "Genshin Impact", "Genshin Impact", null, null, true, false, true, true, 100);
        winAct.Push(new ActivitySnapshot(time.GetUtcNow(), time.GetTimestamp(), PlatformKind.Windows, genshin, [genshin], TransientInterruptionKind.None));
        andMed.Push(new MediaSnapshot(time.GetUtcNow(), time.GetTimestamp(), "com.spotify.music", "Spotify", "Nightcall", "Kavinsky", null, true, false));
        await TestPump.WaitUntilAsync(() =>
            winSup.GetDashboardSnapshot().LiveMatch.IsDebouncing
            && andSup.GetDashboardSnapshot().LiveMatch.IsDebouncing, ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(6), ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(100), ct);
        await TestPump.WaitUntilAsync(() =>
            winSup.StateMachine.CurrentCandidate?.Tier == PriorityTier.NonSteamGame
            && andSup.StateMachine.CurrentCandidate?.Tier == PriorityTier.Media, ct);

        // Tuesday maintenance outage: network lost + CM disconnect for 15 minutes
        winNet.Push(new NetworkEvent(NetworkEventKind.Lost, false, time.GetTimestamp()));
        andNet.Push(new NetworkEvent(NetworkEventKind.Lost, false, time.GetTimestamp()));
        await TestPump.SettleAsync(ct);
        cm.InjectDisconnect(winPort, SteamDisconnectReason.ServerUnavailable);
        cm.InjectDisconnect(andPort, SteamDisconnectReason.ServerUnavailable);
        cm.SetHubPresenceWithoutEcho(0, 0, string.Empty);
        await TestPump.WaitUntilAsync(() =>
            winSup.StateMachine.State == ArbitrationStateKind.Disconnected
            && andSup.StateMachine.State == ArbitrationStateKind.Disconnected, ct);

        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMinutes(15), ct);
        winPort.ClearRecordedMetrics();
        andPort.ClearRecordedMetrics();

        // Both reconnect within 50ms of each other!
        andNet.Push(new NetworkEvent(NetworkEventKind.Available, false, time.GetTimestamp()));
        await TestPump.WaitUntilAsync(() => andSup.GetDashboardSnapshot().LiveMatch.IsSteamConnected, ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(50), ct);
        winNet.Push(new NetworkEvent(NetworkEventKind.Available, false, time.GetTimestamp()));
        await TestPump.WaitUntilAsync(() => winSup.GetDashboardSnapshot().LiveMatch.IsSteamConnected, ct);

        // Deliver initial empty personas (50ms RTT)
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(100), ct);
        await TestPump.WaitUntilAsync(() =>
            winSup.StateMachine.ObservedPersona != ObservedPersonaKind.Unknown
            && andSup.StateMachine.ObservedPersona != ObservedPersonaKind.Unknown, ct);

        // Advance to t=2.0s: Win completes 1.5s Tier-3 bootstrap with 0s extra debounce & broadcasts; Android gets echo inside its 6.0s bootstrap!
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(1500), ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(100), ct);
        await TestPump.WaitUntilAsync(() =>
            winSup.StateMachine.State == ArbitrationStateKind.ActiveOwner
            && andSup.StateMachine.State == ArbitrationStateKind.YieldedToPeer, ct);

        // Advance past Android's 6.0s bootstrap window -> Android MUST have sent 0 packets!
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(6), ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, winSup.StateMachine.State);
        Assert.Equal("Genshin Impact", winPort.SentReports[^1].ExtraInfo);
        Assert.Equal(ArbitrationStateKind.YieldedToPeer, andSup.StateMachine.State);
        Assert.Equal(0, andPort.TotalPresencePacketsSent);
    }

    // =========================================================================
    // S09: YieldedToPeer Non-Empty Echo Cancels ClearGraceTimer (P0-2)
    // =========================================================================

    [Fact]
    public async Task S09_YieldedToPeer_NonEmptyEchoCancelsClearGraceTimer_ZeroPacketsSent()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Manual };
        await using var winPort = cm.CreatePort("win");

        var (fsm, limiter) = await CreateConnectedReadyFsmAsync(winPort, time, PlatformKind.Windows, 0x1A5, ct);
        await using var _1 = fsm;
        await using var _2 = limiter;

        // Win has a local candidate but yields to Android
        await fsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Genshin Impact", true, 1), ct);
        await fsm.OnOwnPersonaObservedAsync(MakePersona(fsm.ConstantGameId, "Genshin Impact"), ct);

        ulong andGameId = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Android, 0x2B6);
        await fsm.OnOwnPersonaObservedAsync(MakePersona(andGameId, "Arknights"), ct);
        Assert.Equal(ArbitrationStateKind.YieldedToPeer, fsm.State);
        winPort.ClearRecordedMetrics();

        // Peer sends Clear(0, "") -> starts 4s ClearGraceTimer
        await fsm.OnOwnPersonaObservedAsync(MakePersona(0, string.Empty), ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(1), ct);

        // At t+1s: Peer reports "New Game" -> MUST cancel ClearGraceTimer and refresh peer metadata!
        await fsm.OnOwnPersonaObservedAsync(MakePersona(andGameId, "New Game"), ct);
        Assert.Equal("New Game", fsm.ObservedPeerName);

        // Advance +10s -> Win MUST remain YieldedToPeer with 0 packets sent!
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(10), ct);
        Assert.Equal(ArbitrationStateKind.YieldedToPeer, fsm.State);
        Assert.Equal(0, winPort.TotalPresencePacketsSent);
    }

    // =========================================================================
    // S10: Latest Deliberate User Action vs Music Auto-Advance (A3+A4)
    // =========================================================================

    [Fact]
    public async Task S10_LatestDeliberateActionWins_WhileMusicAutoAdvanceNeverPreemptsPeer()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Delayed };

        // Windows Supervisor
        await using var winPort = cm.CreatePort("win", TimeSpan.FromMilliseconds(50));
        var winAct = new TestActivityMonitor();
        var winMed = new TestMediaMonitor();
        var winIdle = new TestIdleMonitor();
        var winLocalSteam = new TestLocalSteamDetector();
        var winNet = new TestNetworkMonitor();
        var winCreds = new InMemoryCredentialStore();
        await winCreds.WriteSteamCredentialsAsync(TestHelpers.CreateCredentials(), ct);
        var winStore = new InMemoryConfigStore(PlatformKind.Windows, time, fixedDeviceTag: 0x1A5);
        await winStore.SaveAppConfigAsync(AppConfig.CreateDefault("en-US", nowUtc: BaseUtc) with
        {
            EntryDebounceSeconds = 12,
            MediaTrackDebounceSeconds = 7
        }, ct);
        await using var winSup = new SteamSessionSupervisor(
            PlatformKind.Windows, winPort, winAct, winMed, winIdle, winLocalSteam, winNet, winCreds, winStore, time,
            new DiagnosticRingBuffer(time), jitterFactorProvider: () => 0.0, fsmJitterMsProvider: () => 0);

        // Android Supervisor
        await using var andPort = cm.CreatePort("and", TimeSpan.FromMilliseconds(50));
        var andAct = new TestActivityMonitor();
        var andMed = new TestMediaMonitor();
        var andIdle = new TestIdleMonitor();
        var andLocalSteam = new TestLocalSteamDetector();
        var andNet = new TestNetworkMonitor();
        var andCreds = new InMemoryCredentialStore();
        await andCreds.WriteSteamCredentialsAsync(TestHelpers.CreateCredentials(), ct);
        var andStore = new InMemoryConfigStore(PlatformKind.Android, time, fixedDeviceTag: 0x2B6);
        await andStore.SaveAppConfigAsync(AppConfig.CreateDefault("en-US", nowUtc: BaseUtc) with
        {
            EntryDebounceSeconds = 12,
            MediaTrackDebounceSeconds = 7
        }, ct);
        var andLocal = await andStore.LoadLocalDeviceConfigAsync(ct);
        await andStore.SaveLocalDeviceConfigAsync(andLocal with { MediaSyncEnabled = true }, ct);
        await using var andSup = new SteamSessionSupervisor(
            PlatformKind.Android, andPort, andAct, andMed, andIdle, andLocalSteam, andNet, andCreds, andStore, time,
            new DiagnosticRingBuffer(time), jitterFactorProvider: () => 0.0, fsmJitterMsProvider: () => 0);

        await winSup.StartAsync(ct);
        await andSup.StartAsync(ct);
        await TestPump.WaitConnectedAndFinishBootstrapAsync(time, ct, winSup, andSup);

        // Win launches "Genshin Impact" and becomes ActiveOwner
        var genshin = new ObservedApp("genshinimpact.exe", "Genshin Impact", "Genshin Impact", null, null, true, false, true, true, 100);
        winAct.Push(new ActivitySnapshot(time.GetUtcNow(), time.GetTimestamp(), PlatformKind.Windows, genshin, [genshin], TransientInterruptionKind.None));
        await TestPump.WaitUntilAsync(() => winSup.GetDashboardSnapshot().LiveMatch.IsDebouncing, ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(12), ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(100), ct);
        await TestPump.WaitUntilAsync(() =>
            winSup.StateMachine.State == ArbitrationStateKind.ActiveOwner
            && andSup.StateMachine.State == ArbitrationStateKind.YieldedToPeer, ct);

        int winPacketsBeforeMedia = winPort.TotalPresencePacketsSent;
        Assert.Equal(0, andPort.TotalPresencePacketsSent);

        // Android Spotify plays Track A -> Track B -> Track C (30+ seconds elapsed > 20s anti-flap!)
        foreach (string track in new[] { "Track A", "Track B", "Track C" })
        {
            andMed.Push(new MediaSnapshot(time.GetUtcNow(), time.GetTimestamp(), "com.spotify.music", "Spotify", track, "Artist", null, true, false));
            await TestPump.WaitUntilAsync(() => andSup.GetDashboardSnapshot().LiveMatch.IsDebouncing, ct);
            await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(13), ct);
        }

        // Music auto-advance MUST NEVER preempt Win -> 0 packets from Android!
        Assert.Equal(0, andPort.TotalPresencePacketsSent);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, winSup.StateMachine.State);
        Assert.Equal(ArbitrationStateKind.YieldedToPeer, andSup.StateMachine.State);

        // Now user deliberately launches Arknights (Tier 3) on Android (12s debounce; > 20s since yield!)
        var arknights = new ObservedApp("com.hypergryph.arknights", "Arknights", null, null, null, true, false, true, true, 0);
        andAct.Push(new ActivitySnapshot(time.GetUtcNow(), time.GetTimestamp(), PlatformKind.Android, arknights, [arknights], TransientInterruptionKind.None));
        await TestPump.WaitUntilAsync(() => andSup.GetDashboardSnapshot().LiveMatch.IsDebouncing, ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(12), ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(100), ct);

        await TestPump.WaitUntilAsync(() =>
            andSup.StateMachine.State == ArbitrationStateKind.ActiveOwner
            && winSup.StateMachine.State == ArbitrationStateKind.YieldedToPeer, ct);

        // Verify constant device game_ids and ZERO fight-back packets from Win!
        Assert.Equal(winPacketsBeforeMedia, winPort.TotalPresencePacketsSent);
        Assert.Single(andPort.SentReports);
        Assert.Equal(ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Android, 0x2B6), andPort.SentReports[0].GameId);
        Assert.Equal("Arknights", andPort.SentReports[0].ExtraInfo);
        Assert.Equal(ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Windows, 0x1A5), winPort.SentReports[0].GameId);
    }

    // =========================================================================
    // S11: Constant game_id Across Tier & Track Changes (P1-4, A4)
    // =========================================================================

    [Fact]
    public async Task S11_ConstantGameIdAcrossAllTiersAndTracks_ZeroIntermediateClears()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Delayed };
        await using var port = cm.CreatePort("win", TimeSpan.FromMilliseconds(50));

        var (fsm, limiter) = await CreateConnectedReadyFsmAsync(port, time, PlatformKind.Windows, 0x1A5, ct);
        await using var _1 = fsm;
        await using var _2 = limiter;

        ulong expectedGameId = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Windows, 0x1A5);

        (PriorityTier Tier, string Name)[] transitions =
        [
            (PriorityTier.Media, "🎵 Track A - Artist"),
            (PriorityTier.Media, "🎵 Track B - Artist"),
            (PriorityTier.WhitelistedApp, "Visual Studio Code"),
            (PriorityTier.NonSteamGame, "Genshin Impact"),
            (PriorityTier.Media, "🎵 Track C - Artist")
        ];

        long instanceId = 1;
        foreach (var (tier, name) in transitions)
        {
            await fsm.OnCandidateChangedAsync(new ActiveCandidate(tier, name, tier >= PriorityTier.WhitelistedApp, instanceId++), ct);
            // Advance 11s between transitions so token bucket always refills and echoes arrive cleanly
            await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(11), ct);
        }

        Assert.Equal(5, port.SentReports.Count);
        Assert.Empty(port.SentClears);
        Assert.All(port.SentReports, r => Assert.Equal(expectedGameId, r.GameId));
        Assert.Equal(
            transitions.Select(t => t.Name).ToArray(),
            port.SentReports.Select(r => r.ExtraInfo).ToArray());
    }

    // =========================================================================
    // S12: AutoOnline Unknown-Gate, Invisible(7) Safety, Post-Bootstrap Trigger & Non-Idle Revert (P0-3, P1-2)
    // =========================================================================

    [Fact]
    public async Task S12_AutoOnline_UnknownGate_PostBootstrapTrigger_InvisibleSafety_AndNonIdle30sRevert()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Manual };

        // --- (a) Unknown-Gate + [P1-2] Post-Bootstrap Trigger ---
        await using var portA = cm.CreatePort("winA");
        var (fsmA, limA) = await CreateConnectedReadyFsmAsync(
            portA, time, PlatformKind.Windows, 0x1A5, ct,
            personaMode: PersonaOnlineMode.AutoOnlineWhenReporting,
            deliverInitialOnlinePersona: false);
        await using var _1 = fsmA;
        await using var _2 = limA;

        await fsmA.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Genshin Impact", true, 1), ct);
        // Advance +5s while ObservedPersona is still Unknown -> MUST stay Idle, NEVER call SetPersonaStateAsync!
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(5), ct);
        Assert.Equal(ArbitrationStateKind.Idle, fsmA.State);
        Assert.Empty(portA.SentPersonaChanges);
        Assert.Empty(portA.SentReports);

        // [P1-2] Initial OwnPersonaObserved(Offline, instances=0) arrives AFTER bootstrap elapsed -> immediately raises Online(1) & promotes!
        await fsmA.OnOwnPersonaObservedAsync(MakePersona(0, string.Empty, 0, ObservedPersonaKind.Offline, instances: 0), ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, fsmA.State);
        Assert.True(fsmA.WeRaisedAutoOnline);
        Assert.Single(portA.SentPersonaChanges);
        Assert.True(portA.SentPersonaChanges[0].Online);
        Assert.Single(portA.SentReports);

        // --- (c1) Revert 30s after ActiveOwner -> YieldedRealGame ---
        await fsmA.OnPlayingSessionChangedAsync(playingBlocked: true, playingAppId: 1245620u, ct);
        Assert.Equal(ArbitrationStateKind.YieldedRealGame, fsmA.State);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(29), ct);
        Assert.Single(portA.SentPersonaChanges); // Not yet reverted at 29s
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(2), ct);
        await TestPump.WaitUntilAsync(() => portA.SentPersonaChanges.Count == 2, ct);
        Assert.False(portA.SentPersonaChanges[1].Online);
        Assert.False(fsmA.WeRaisedAutoOnline);

        // --- (c2) Revert 30s after ActiveOwner -> YieldedToPeer ---
        await fsmA.OnOwnPersonaObservedAsync(MakePersona(0, string.Empty, 0, ObservedPersonaKind.Offline, instances: 0), ct);
        await fsmA.OnPlayingSessionChangedAsync(playingBlocked: false, playingAppId: 0u, ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, fsmA.State);
        Assert.Equal(3, portA.SentPersonaChanges.Count);
        Assert.True(portA.SentPersonaChanges[2].Online);

        // Receive own echo, then yield passively to Android peer
        await fsmA.OnOwnPersonaObservedAsync(MakePersona(fsmA.ConstantGameId, "Genshin Impact", 0, ObservedPersonaKind.Online, 1), ct);
        ulong andGameId = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Android, 0x2B6);
        await fsmA.OnOwnPersonaObservedAsync(MakePersona(andGameId, "Arknights", 0, ObservedPersonaKind.Online, 1), ct);
        Assert.Equal(ArbitrationStateKind.YieldedToPeer, fsmA.State);

        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(30.5), ct);
        await TestPump.WaitUntilAsync(() => portA.SentPersonaChanges.Count == 4, ct);
        Assert.False(portA.SentPersonaChanges[3].Online);
        Assert.False(fsmA.WeRaisedAutoOnline);

        // --- (b) Observed Invisible(7) -> NEVER calls SetPersonaStateAsync(online: true)! ---
        await using var portB = cm.CreatePort("winB");
        var (fsmB, limB) = await CreateConnectedReadyFsmAsync(
            portB, time, PlatformKind.Windows, 0x1A6, ct,
            personaMode: PersonaOnlineMode.AutoOnlineWhenReporting,
            deliverInitialOnlinePersona: true,
            initialPersona: ObservedPersonaKind.Invisible,
            initialInstances: 0);
        await using var _3 = fsmB;
        await using var _4 = limB;

        await fsmB.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Genshin Impact", true, 1), ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, fsmB.State);
        Assert.False(fsmB.WeRaisedAutoOnline);
        Assert.Empty(portB.SentPersonaChanges);
    }

    [Fact]
    public async Task S12b_AutoOnline_PerSessionLifecycle_WorksWithDesktopSteamOpen_ProtectsInvisible_AndRevertsAfter30s()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Manual };

        // Case 1: Desktop Steam ALREADY open (ObservedPersona=Online, OnlineSessionInstances=1)
        // Our separate CM session still starts Offline and MUST raise Online(1) on ActiveOwner entry!
        await using var portOnline = cm.CreatePort("win-desktop-open");
        var (fsmOnline, limOnline) = await CreateConnectedReadyFsmAsync(
            portOnline, time, PlatformKind.Windows, 0x1A7, ct,
            personaMode: PersonaOnlineMode.AutoOnlineWhenReporting,
            deliverInitialOnlinePersona: true,
            initialPersona: ObservedPersonaKind.Online,
            initialInstances: 1);
        await using var _1 = fsmOnline;
        await using var _2 = limOnline;

        await fsmOnline.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.WhitelistedApp, "Antigravity", true, 1), ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, fsmOnline.State);
        Assert.True(fsmOnline.WeRaisedAutoOnline);
        Assert.Single(portOnline.SentPersonaChanges);
        Assert.True(portOnline.SentPersonaChanges[0].Online);
        Assert.Single(portOnline.SentReports);
        Assert.Equal("Antigravity", portOnline.SentReports[0].ExtraInfo);

        // Leave ActiveOwner -> reverts THIS session to Offline 30s later
        await fsmOnline.OnCandidateClearedAsync(isEmergency: false, ct);
        Assert.Equal(ArbitrationStateKind.Idle, fsmOnline.State);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(29), ct);
        Assert.Single(portOnline.SentPersonaChanges);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(2), ct);
        await TestPump.WaitUntilAsync(() => portOnline.SentPersonaChanges.Count == 2, ct);
        Assert.False(portOnline.SentPersonaChanges[1].Online);
        Assert.False(fsmOnline.WeRaisedAutoOnline);

        // Case 2: ObservedPersona=Offline with OnlineSessionInstances=1 -> STILL raises Online(1) & reverts after 30s
        await using var portOfflineWithInst = cm.CreatePort("win-offline-inst1");
        var (fsmOfflineInst, limOfflineInst) = await CreateConnectedReadyFsmAsync(
            portOfflineWithInst, time, PlatformKind.Windows, 0x1A8, ct,
            personaMode: PersonaOnlineMode.AutoOnlineWhenReporting,
            deliverInitialOnlinePersona: true,
            initialPersona: ObservedPersonaKind.Offline,
            initialInstances: 1);
        await using var _3 = fsmOfflineInst;
        await using var _4 = limOfflineInst;

        await fsmOfflineInst.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.WhitelistedApp, "Antigravity", true, 1), ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, fsmOfflineInst.State);
        Assert.True(fsmOfflineInst.WeRaisedAutoOnline);
        Assert.Single(portOfflineWithInst.SentPersonaChanges);
        Assert.True(portOfflineWithInst.SentPersonaChanges[0].Online);

        // If user switches to Invisible(7) while we raised AutoOnline -> immediate revert to Offline!
        await fsmOfflineInst.OnOwnPersonaObservedAsync(
            MakePersona(fsmOfflineInst.ConstantGameId, "Antigravity", 0, ObservedPersonaKind.Invisible, instances: 1), ct);
        Assert.False(fsmOfflineInst.WeRaisedAutoOnline);
        Assert.Equal(2, portOfflineWithInst.SentPersonaChanges.Count);
        Assert.False(portOfflineWithInst.SentPersonaChanges[1].Online);

        // Case 3: Initial Invisible(7) with OnlineSessionInstances=1 -> NEVER calls SetPersonaStateAsync(true)!
        await using var portInv = cm.CreatePort("win-invisible");
        var (fsmInv, limInv) = await CreateConnectedReadyFsmAsync(
            portInv, time, PlatformKind.Windows, 0x1A9, ct,
            personaMode: PersonaOnlineMode.AutoOnlineWhenReporting,
            deliverInitialOnlinePersona: true,
            initialPersona: ObservedPersonaKind.Invisible,
            initialInstances: 1);
        await using var _5 = fsmInv;
        await using var _6 = limInv;

        await fsmInv.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Genshin Impact", true, 1), ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, fsmInv.State);
        Assert.False(fsmInv.WeRaisedAutoOnline);
        Assert.Empty(portInv.SentPersonaChanges);
    }

    [Fact]
    public async Task S12c_SetPersonaOnlineModeAsync_LiveTogglePassiveToAutoOnlineAndBack_ImmediatelyActivatesAndReDispatches()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Manual };
        await using var port = cm.CreatePort("win-live-toggle");

        // Start in PassiveOnly with Offline session (reproducing user's saved preview config)
        var (fsm, limiter) = await CreateConnectedReadyFsmAsync(
            port, time, PlatformKind.Windows, 0x1AA, ct,
            personaMode: PersonaOnlineMode.PassiveOnly,
            deliverInitialOnlinePersona: true,
            initialPersona: ObservedPersonaKind.Offline,
            initialInstances: 0);
        await using var _1 = fsm;
        await using var _2 = limiter;

        await fsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.WhitelistedApp, "Antigravity", true, 1), ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, fsm.State);
        Assert.False(fsm.WeRaisedAutoOnline);
        Assert.Empty(port.SentPersonaChanges);
        Assert.Single(port.SentReports);

        // Wait past 2.5s grace while Steam suppressed the Offline report
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(5), ct);

        // Live toggle PassiveOnly -> AutoOnlineWhenReporting while ALREADY ActiveOwner!
        await fsm.SetPersonaOnlineModeAsync(PersonaOnlineMode.AutoOnlineWhenReporting, ct);
        Assert.Equal(PersonaOnlineMode.AutoOnlineWhenReporting, fsm.PersonaOnlineMode);
        Assert.True(fsm.WeRaisedAutoOnline);
        Assert.Single(port.SentPersonaChanges);
        Assert.True(port.SentPersonaChanges[0].Online);
        // Must bypass dedup cache and immediately re-dispatch "Antigravity" AFTER coming Online!
        Assert.Equal(2, port.SentReports.Count);
        Assert.Equal("Antigravity", port.SentReports[1].ExtraInfo);
        Assert.Equal(fsm.ConstantGameId, port.SentReports[1].GameId);

        // Steam echoes back our ModID cleanly -> Verified!
        await fsm.OnOwnPersonaObservedAsync(
            MakePersona(fsm.ConstantGameId, "Antigravity", 0, ObservedPersonaKind.Online, instances: 1), ct);
        Assert.True(fsm.ModIdEchoVerified);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, fsm.State);

        // Live toggle AutoOnlineWhenReporting -> PassiveOnly while WeRaisedAutoOnline == true -> immediately reverts Offline!
        await fsm.SetPersonaOnlineModeAsync(PersonaOnlineMode.PassiveOnly, ct);
        Assert.Equal(PersonaOnlineMode.PassiveOnly, fsm.PersonaOnlineMode);
        Assert.False(fsm.WeRaisedAutoOnline);
        Assert.Equal(2, port.SentPersonaChanges.Count);
        Assert.False(port.SentPersonaChanges[1].Online);
    }

    [Fact]
    public async Task S12d_Supervisor_ApplyAppConfigAsync_LiveToggleFromPassiveToAutoOnline_DispatchesImmediately()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time)
        {
            EchoMode = EchoDeliveryMode.Manual,
            HubPersonaKind = ObservedPersonaKind.Offline,
            HubOnlineSessionInstances = 0
        };
        await using var port = cm.CreatePort("win-sup-toggle", TimeSpan.FromMilliseconds(20));

        var act = new TestActivityMonitor();
        var med = new TestMediaMonitor();
        var idle = new TestIdleMonitor();
        var localSteam = new TestLocalSteamDetector();
        var net = new TestNetworkMonitor();
        var creds = new InMemoryCredentialStore();
        await creds.WriteSteamCredentialsAsync(TestHelpers.CreateCredentials(), ct);
        var store = new InMemoryConfigStore(PlatformKind.Windows, time, fixedDeviceTag: 0x1AB);
        AppConfig passiveCfg = AppConfig.CreateDefault("zh-CN", nowUtc: BaseUtc) with
        {
            PersonaOnlineMode = PersonaOnlineMode.PassiveOnly,
            EntryDebounceSeconds = 5
        };
        await store.SaveAppConfigAsync(passiveCfg, ct);

        await using var sup = new SteamSessionSupervisor(
            PlatformKind.Windows, port, act, med, idle, localSteam, net, creds, store, time,
            new DiagnosticRingBuffer(time), jitterFactorProvider: () => 0.0, fsmJitterMsProvider: () => 0);

        await sup.StartAsync(ct);
        await TestPump.WaitConnectedAndFinishBootstrapAsync(time, ct, sup);

        var genshin = new ObservedApp("genshinimpact.exe", "Genshin Impact", "Genshin Impact", null, null, true, false, true, true, 100);
        act.Push(new ActivitySnapshot(time.GetUtcNow(), time.GetTimestamp(), PlatformKind.Windows, genshin, [genshin], TransientInterruptionKind.None));
        await TestPump.WaitUntilAsync(() => sup.GetDashboardSnapshot().LiveMatch.IsDebouncing, ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(6), ct);
        await TestPump.WaitUntilAsync(() => sup.StateMachine.State == ArbitrationStateKind.ActiveOwner, ct);

        Assert.Empty(port.SentPersonaChanges);
        Assert.Single(port.SentReports);

        // User clicks 1-click banner -> saves AutoOnlineWhenReporting via ApplyAppConfigAsync
        await sup.ApplyAppConfigAsync(passiveCfg with { PersonaOnlineMode = PersonaOnlineMode.AutoOnlineWhenReporting }, ct);

        Assert.Single(port.SentPersonaChanges);
        Assert.True(port.SentPersonaChanges[0].Online);
        Assert.Equal(2, port.SentReports.Count);
        Assert.Equal(PersonaOnlineMode.AutoOnlineWhenReporting, sup.GetDashboardSnapshot().LiveMatch.ConfiguredPersonaMode);
    }

    // =========================================================================
    // S13: Portable Clone & Cold-Start Self-Tag Collision (P1-1)
    // =========================================================================

    [Fact]
    public async Task S13_PortableClone_ColdStartSelfTagCollision_AutoRotatesDeviceTagAndYieldsWithoutClobbering()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Delayed };

        // Original Windows instance with DeviceTag 0x1A5 is ActiveOwner
        await using var portOrig = cm.CreatePort("win-orig", TimeSpan.FromMilliseconds(20));
        var (fsmOrig, limOrig) = await CreateConnectedReadyFsmAsync(portOrig, time, PlatformKind.Windows, 0x1A5, ct);
        await using var _1 = fsmOrig;
        await using var _2 = limOrig;

        await fsmOrig.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Genshin Impact", true, 1), ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(50), ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, fsmOrig.State);

        // Cloned Portable Windows Supervisor boots cold with IDENTICAL DeviceTag 0x1A5
        await using var portClone = cm.CreatePort("win-clone", TimeSpan.FromMilliseconds(20));
        var cloneAct = new TestActivityMonitor();
        var cloneMed = new TestMediaMonitor();
        var cloneIdle = new TestIdleMonitor();
        var cloneSteam = new TestLocalSteamDetector();
        var cloneNet = new TestNetworkMonitor();
        var cloneCreds = new InMemoryCredentialStore();
        await cloneCreds.WriteSteamCredentialsAsync(TestHelpers.CreateCredentials(), ct);
        var cloneStore = new InMemoryConfigStore(PlatformKind.Windows, time, fixedDeviceTag: 0x1A5);
        await using var cloneSup = new SteamSessionSupervisor(
            PlatformKind.Windows, portClone, cloneAct, cloneMed, cloneIdle, cloneSteam, cloneNet, cloneCreds, cloneStore, time,
            new DiagnosticRingBuffer(time), jitterFactorProvider: () => 0.0, fsmJitterMsProvider: () => 0);

        await cloneSup.StartAsync(ct);
        await TestPump.WaitUntilAsync(() => cloneSup.GetDashboardSnapshot().LiveMatch.IsSteamConnected, ct);

        // Deliver hub's current persona (0x1A5 "Genshin Impact") to the cold-starting clone
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(50), ct);
        await TestPump.WaitUntilAsync(() =>
            cloneSup.StateMachine.State == ArbitrationStateKind.YieldedToPeer
            && cloneSup.StateMachine.DeviceTag != 0x1A5, ct);

        Assert.NotEqual((ushort)0x1A5, cloneSup.StateMachine.DeviceTag);
        Assert.NotEqual((ushort)0x1A5, (await cloneStore.LoadLocalDeviceConfigAsync(ct)).Identity.DeviceTag);
        Assert.Equal(0, portClone.TotalPresencePacketsSent); // Never clobbered original!
        Assert.Equal(ArbitrationStateKind.ActiveOwner, fsmOrig.State);
    }

    // =========================================================================
    // S14: Android 45s Incoming Call Hold & 20s Quick-Switch Hold (UX P1-4, P2-2)
    // =========================================================================

    [Fact]
    public async Task S14_Android45sCallHold_20sQuickSwitchHold_AndSplitScreenNeverDrops()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Delayed };
        await using var port = cm.CreatePort("and", TimeSpan.FromMilliseconds(20));

        var act = new TestActivityMonitor();
        var med = new TestMediaMonitor();
        var idle = new TestIdleMonitor();
        var localSteam = new TestLocalSteamDetector();
        var net = new TestNetworkMonitor();
        var creds = new InMemoryCredentialStore();
        await creds.WriteSteamCredentialsAsync(TestHelpers.CreateCredentials(), ct);
        var store = new InMemoryConfigStore(PlatformKind.Android, time, fixedDeviceTag: 0x2B6);
        await store.SaveAppConfigAsync(AppConfig.CreateDefault("en-US", nowUtc: BaseUtc) with
        {
            EntryDebounceSeconds = 5,
            ExitGraceSeconds = 4
        }, ct);

        await using var sup = new SteamSessionSupervisor(
            PlatformKind.Android, port, act, med, idle, localSteam, net, creds, store, time,
            new DiagnosticRingBuffer(time), jitterFactorProvider: () => 0.0, fsmJitterMsProvider: () => 0);

        await sup.StartAsync(ct);
        await TestPump.WaitConnectedAndFinishBootstrapAsync(time, ct, sup);

        var arknights = new ObservedApp("com.hypergryph.arknights", "Arknights", null, null, null, true, false, true, true, 0);
        var dialer = new ObservedApp("com.google.android.dialer", "Phone", null, null, null, true, false, true, false, 0);
        var chat = new ObservedApp("com.tencent.mm", "WeChat", null, null, null, true, false, true, false, 0);

        // Start Arknights -> ActiveOwner
        act.Push(new ActivitySnapshot(time.GetUtcNow(), time.GetTimestamp(), PlatformKind.Android, arknights, [arknights], TransientInterruptionKind.None));
        await TestPump.WaitUntilAsync(() => sup.GetDashboardSnapshot().LiveMatch.IsDebouncing, ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(6), ct);
        await TestPump.WaitUntilAsync(() => sup.StateMachine.State == ArbitrationStateKind.ActiveOwner, ct);
        Assert.Empty(port.SentClears);

        // 1. Incoming call for 35s -> stays ActiveOwner, 0 Clears!
        act.Push(new ActivitySnapshot(time.GetUtcNow(), time.GetTimestamp(), PlatformKind.Android, dialer, [dialer], TransientInterruptionKind.CallOrDialer));
        await TestPump.SettleAsync(ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(35), ct);
        act.Push(new ActivitySnapshot(time.GetUtcNow(), time.GetTimestamp(), PlatformKind.Android, dialer, [dialer], TransientInterruptionKind.CallOrDialer));
        await TestPump.SettleAsync(ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, sup.StateMachine.State);
        Assert.Empty(port.SentClears);

        // 2. Call continues to 50s (> 45s hold) + 4s exit grace -> cleanly clears!
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(15), ct);
        act.Push(new ActivitySnapshot(time.GetUtcNow(), time.GetTimestamp(), PlatformKind.Android, dialer, [dialer], TransientInterruptionKind.CallOrDialer));
        await TestPump.SettleAsync(ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(5), ct);
        await TestPump.WaitUntilAsync(() => sup.StateMachine.State == ArbitrationStateKind.Idle, ct);
        Assert.Single(port.SentClears);

        // 3. Return to Arknights -> ActiveOwner again
        act.Push(new ActivitySnapshot(time.GetUtcNow(), time.GetTimestamp(), PlatformKind.Android, arknights, [arknights], TransientInterruptionKind.None));
        await TestPump.WaitUntilAsync(() => sup.GetDashboardSnapshot().LiveMatch.IsDebouncing, ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(6), ct);
        await TestPump.WaitUntilAsync(() => sup.StateMachine.State == ArbitrationStateKind.ActiveOwner, ct);

        // 4. Full-screen quick-switch to unwhitelisted chat for 15s -> held!
        act.Push(new ActivitySnapshot(time.GetUtcNow(), time.GetTimestamp(), PlatformKind.Android, chat, [chat], TransientInterruptionKind.None));
        await TestPump.SettleAsync(ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(15), ct);
        act.Push(new ActivitySnapshot(time.GetUtcNow(), time.GetTimestamp(), PlatformKind.Android, chat, [chat], TransientInterruptionKind.None));
        await TestPump.SettleAsync(ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, sup.StateMachine.State);
        Assert.Single(port.SentClears);

        // 5. Split-screen chat + visible Arknights for 60s -> NEVER drops!
        var splitGame = arknights with { IsForeground = false, IsVisibleSplitScreen = true };
        act.Push(new ActivitySnapshot(time.GetUtcNow(), time.GetTimestamp(), PlatformKind.Android, chat, [chat, splitGame], TransientInterruptionKind.None));
        await TestPump.SettleAsync(ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(60), ct);
        act.Push(new ActivitySnapshot(time.GetUtcNow(), time.GetTimestamp(), PlatformKind.Android, chat, [chat, splitGame], TransientInterruptionKind.None));
        await TestPump.SettleAsync(ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, sup.StateMachine.State);
        Assert.Single(port.SentClears);
    }

    // =========================================================================
    // S15: Android 60s Screen-Off Clean Disconnect & Doze Guard (A3, UX P0-2)
    // =========================================================================

    [Fact]
    public async Task S15_Android60sScreenOffCleanDisconnect_8HoursZeroHeartbeats_AndDozeGuard()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Delayed };
        await using var port = cm.CreatePort("and", TimeSpan.FromMilliseconds(20));

        var act = new TestActivityMonitor();
        var med = new TestMediaMonitor();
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

        await sup.StartAsync(ct);
        await TestPump.WaitConnectedAndFinishBootstrapAsync(time, ct, sup);

        var arknights = new ObservedApp("com.hypergryph.arknights", "Arknights", null, null, null, true, false, true, true, 0);
        act.Push(new ActivitySnapshot(time.GetUtcNow(), time.GetTimestamp(), PlatformKind.Android, arknights, [arknights], TransientInterruptionKind.None));
        await TestPump.WaitUntilAsync(() => sup.GetDashboardSnapshot().LiveMatch.IsDebouncing, ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(6), ct);
        await TestPump.WaitUntilAsync(() => sup.StateMachine.State == ArbitrationStateKind.ActiveOwner, ct);

        // Screen off 0..55s -> grace window holds active presence, stays connected!
        idle.Push(new IdleState(true, IdleReason.ScreenOff, TimeSpan.FromSeconds(30), time.GetTimestamp()));
        await TestPump.SettleAsync(ct);
        Assert.True(port.IsConnected);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, sup.StateMachine.State);

        // At 60s -> StandbySleeping -> sends Clear + cleanly disconnects CM!
        idle.Push(new IdleState(true, IdleReason.StandbySleeping, TimeSpan.FromSeconds(60), time.GetTimestamp()));
        await TestPump.WaitUntilAsync(() => !port.IsConnected && sup.StateMachine.State == ArbitrationStateKind.Disconnected, ct);
        Assert.Single(port.SentClears);
        int connectsBeforeSleep = port.ConnectCount;
        int packetsBeforeSleep = port.TotalPresencePacketsSent;

        // Advance 8 simulated hours -> 0 reconnects, 0 packets, 0 heartbeats!
        for (int h = 0; h < 8; h++)
            await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromHours(1), ct, settleMs: 5);

        Assert.False(port.IsConnected);
        Assert.Equal(connectsBeforeSleep, port.ConnectCount);
        Assert.Equal(packetsBeforeSleep, port.TotalPresencePacketsSent);

        // Unlock (IdleReason.Active) -> reconnects cleanly!
        idle.Push(IdleState.CreateActive(time.GetTimestamp()));
        await TestPump.WaitUntilAsync(() => port.IsConnected && port.ConnectCount == connectsBeforeSleep + 1, ct);

        // --- Part 2: Opt-in ScreenOffMusicContinuity + DozeEntered suspends reconnect storm until DozeExited ---
        var local = await store.LoadLocalDeviceConfigAsync(ct);
        await sup.ApplyLocalDeviceConfigAsync(local with { ScreenOffMusicContinuity = true, MediaSyncEnabled = true }, ct);

        cm.InjectDisconnect(port, SteamDisconnectReason.NetworkLost);
        await TestPump.WaitUntilAsync(() => !port.IsConnected, ct);
        net.Push(new NetworkEvent(NetworkEventKind.DozeEntered, false, time.GetTimestamp()));
        await TestPump.SettleAsync(ct);

        int connectsDuringDoze = port.ConnectCount;
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromHours(2), ct);
        Assert.False(port.IsConnected);
        Assert.Equal(connectsDuringDoze, port.ConnectCount); // Reconnect suspended throughout Doze!

        net.Push(new NetworkEvent(NetworkEventKind.DozeExited, false, time.GetTimestamp()));
        await TestPump.WaitUntilAsync(() => port.IsConnected && port.ConnectCount == connectsDuringDoze + 1, ct);
    }

    // =========================================================================
    // S16: Passive Yield ResetLocalState() Prevents Stale Coalesced Leak & Allows Same-Game Reclaim [P0-1]
    // =========================================================================

    [Fact]
    public async Task S16a_PassiveYield_ResetLocalState_PurgesCoalescedSlot_ZeroStaleLeak()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Manual };
        await using var winPort = cm.CreatePort("win");

        var (fsm, limiter) = await CreateConnectedReadyFsmAsync(winPort, time, PlatformKind.Windows, 0x1A5, ct);
        await using var _1 = fsm;
        await using var _2 = limiter;

        // Exhaust 2 tokens so 3rd report parks in _coalescedSlot
        await fsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Game 1", true, 1), ct);
        await fsm.OnOwnPersonaObservedAsync(MakePersona(fsm.ConstantGameId, "Game 1"), ct);
        await fsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Genshin Impact", true, 2), ct);
        await fsm.OnOwnPersonaObservedAsync(MakePersona(fsm.ConstantGameId, "Genshin Impact"), ct);

        await fsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Genshin Impact - Co-op", true, 3), ct);
        Assert.True(limiter.HasPendingCoalescedReport);
        Assert.Equal(2, winPort.SentReports.Count);

        // Passive yield to Android peer (0 packets sent -> ResetLocalState() MUST wipe _coalescedSlot!)
        ulong andGameId = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Android, 0x2B6);
        await fsm.OnOwnPersonaObservedAsync(MakePersona(andGameId, "Arknights"), ct);

        Assert.Equal(ArbitrationStateKind.YieldedToPeer, fsm.State);
        Assert.False(limiter.HasPendingCoalescedReport);
        Assert.Empty(winPort.SentClears);

        // Advance +30s -> stale coalesced "Genshin Impact - Co-op" MUST NEVER leak out!
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(10), ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(20), ct);
        Assert.Equal(2, winPort.SentReports.Count);
        Assert.DoesNotContain(winPort.SentReports, r => r.ExtraInfo == "Genshin Impact - Co-op");
    }

    [Fact]
    public async Task S16b_PassiveYield_ResetLocalState_AllowsRuleC3ReclaimOfExactSameGame()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Manual };
        await using var winPort = cm.CreatePort("win");

        var (fsm, limiter) = await CreateConnectedReadyFsmAsync(winPort, time, PlatformKind.Windows, 0x1A5, ct);
        await using var _1 = fsm;
        await using var _2 = limiter;

        // Win is ActiveOwner reporting "Genshin Impact"
        await fsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Genshin Impact", true, 1), ct);
        await fsm.OnOwnPersonaObservedAsync(MakePersona(fsm.ConstantGameId, "Genshin Impact"), ct);
        Assert.Single(winPort.SentReports);

        // Win yields passively to Android ("Arknights") -> 0 packets, ResetLocalState() wipes _lastDispatched!
        ulong andGameId = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Android, 0x2B6);
        await fsm.OnOwnPersonaObservedAsync(MakePersona(andGameId, "Arknights"), ct);
        Assert.Equal(ArbitrationStateKind.YieldedToPeer, fsm.State);
        Assert.Empty(winPort.SentClears);

        // Android later clears -> 4s ClearGraceTimer -> Rule C.3 reclaims the EXACT SAME game ("Genshin Impact")!
        await fsm.OnOwnPersonaObservedAsync(MakePersona(0, string.Empty), ct);
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(4.1), ct);
        await TestPump.WaitUntilAsync(() => fsm.State == ArbitrationStateKind.ActiveOwner && winPort.SentReports.Count == 2, ct);

        Assert.Equal("Genshin Impact", winPort.SentReports[1].ExtraInfo);
        Assert.Equal(fsm.ConstantGameId, winPort.SentReports[1].GameId);
    }

    // =========================================================================
    // [P1-2] 3-Latch YieldedRealGame Recovery Test
    // =========================================================================

    [Fact]
    public async Task P1_2_ThreeLatchYieldedRealGame_RemoteAppViaOwnPersonaOnly_RecoversCleanlyAndRespectsAll3Latches()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Manual };
        await using var port = cm.CreatePort("and");

        var (fsm, limiter) = await CreateConnectedReadyFsmAsync(port, time, PlatformKind.Android, 0x2B6, ct);
        await using var _1 = fsm;
        await using var _2 = limiter;

        await fsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Arknights", true, 1), ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, fsm.State);

        // Remote PC launches real Steam game -> Android sees ONLY OwnPersonaObserved(GamePlayedAppId=730), NO PlayingSessionChanged!
        await fsm.OnOwnPersonaObservedAsync(MakePersona(730UL, "Counter-Strike 2", gamePlayedAppId: 730u), ct);
        Assert.Equal(ArbitrationStateKind.YieldedRealGame, fsm.State);
        Assert.Single(port.SentClears);

        // Also engage LocalSteamGameRunning latch (2 of 3 latches active)
        await fsm.OnLocalSteamGameRunningAsync(true, ct);

        // Clearing ONLY OwnPersonaObserved(0, "") must NOT exit YieldedRealGame while LocalSteamGameRunning is still true!
        await fsm.OnOwnPersonaObservedAsync(MakePersona(0, string.Empty, gamePlayedAppId: 0u), ct);
        Assert.Equal(ArbitrationStateKind.YieldedRealGame, fsm.State);

        // Clearing the final latch exits YieldedRealGame -> Idle -> ActiveOwner!
        await fsm.OnLocalSteamGameRunningAsync(false, ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, fsm.State);
        Assert.Equal(2, port.SentReports.Count);
    }

    // =========================================================================
    // [P1-3] PresenceRateLimiter Timer-Jitter & Remainder-Preserving Refill
    // =========================================================================

    [Fact]
    public async Task P1_3_PresenceRateLimiter_TimerJitterAndRemainderPreservingRefill_NeverStrandsCoalescedSlot()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Manual };
        await using var port = cm.CreatePort("win");
        await using var limiter = new PresenceRateLimiter(port, time);

        ulong gameId = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Windows, 0x1A5);

        // t=0.000s: consume token 1 (starts 10s refill timer from t=0s)
        await limiter.EnqueueReportAsync(gameId, "Game 1", ct);
        Assert.Equal(1, limiter.AvailableTokens);

        // t=4.000s: consume token 2 -> 0 tokens left, and enqueue coalesced "Game 3"
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(4), ct);
        await limiter.EnqueueReportAsync(gameId, "Game 2", ct);
        Assert.Equal(0, limiter.AvailableTokens);

        await limiter.EnqueueReportAsync(gameId, "Game 3", ct);
        Assert.True(limiter.HasPendingCoalescedReport);
        Assert.Equal(2, port.SentReports.Count);

        // t=9.999s (1ms BEFORE 10s refill from t=0s — simulates early Windows timer jitter!)
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(5999), ct);
        Assert.Equal(2, port.SentReports.Count);
        Assert.True(limiter.HasPendingCoalescedReport);

        // t=10.015s (just past 10s since t=0s — remainder was preserved, NOT reset to t=14s, AND flush loop did NOT strand!)
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(16), ct);
        await TestPump.WaitUntilAsync(() => port.SentReports.Count == 3, ct);

        Assert.False(limiter.HasPendingCoalescedReport);
        Assert.Equal("Game 3", port.SentReports[2].ExtraInfo);
    }

    // =========================================================================
    // [P1-1] Fallback Mode Simultaneous Race: No Mutual-Yield & Rule C.1 Still Works
    // =========================================================================

    [Fact]
    public async Task P1_1_FallbackModeSimultaneousRace_NoMutualYieldAndRuleC1StillAllowed()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseUtc);
        await using var cm = new VirtualSteamCm(time) { EchoMode = EchoDeliveryMode.Manual, StripModId = true };
        await using var winPort = cm.CreatePort("win");
        await using var andPort = cm.CreatePort("and");

        var (winFsm, winLim) = await CreateConnectedReadyFsmAsync(winPort, time, PlatformKind.Windows, 0x1A5, ct);
        var (andFsm, andLim) = await CreateConnectedReadyFsmAsync(andPort, time, PlatformKind.Android, 0x2B6, ct);
        await using var _1 = winFsm;
        await using var _2 = winLim;
        await using var _3 = andFsm;
        await using var _4 = andLim;

        // Simultaneous race under ModID-stripped Fallback Mode
        await winFsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Genshin Impact", true, 1), ct);
        time.Advance(TimeSpan.FromMilliseconds(20));
        await andFsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Arknights", true, 1), ct);

        // CM delivers Win's stripped echo then Android's stripped echo (Android won LWW)
        time.Advance(TimeSpan.FromMilliseconds(130));
        var winStripped = MakePersona(VirtualSteamCm.FallbackNormalizedShortcutGameId, "Genshin Impact");
        await winFsm.OnOwnPersonaObservedAsync(winStripped, ct);
        await andFsm.OnOwnPersonaObservedAsync(winStripped, ct); // MUST latch as FallbackUnknown (NOT bypass as ExternalShortcut!)

        Assert.Equal(ArbitrationStateKind.ActiveOwner, andFsm.State); // No mutual yield!

        time.Advance(TimeSpan.FromMilliseconds(150));
        var andStripped = MakePersona(VirtualSteamCm.FallbackNormalizedShortcutGameId, "Arknights");
        await winFsm.OnOwnPersonaObservedAsync(andStripped, ct);
        await andFsm.OnOwnPersonaObservedAsync(andStripped, ct);

        Assert.Equal(ArbitrationStateKind.ActiveOwner, andFsm.State);
        Assert.Equal(ArbitrationStateKind.YieldedToPeer, winFsm.State);
        Assert.Equal(PeerGameIdClassification.FallbackUnknown, winFsm.YieldedPeerKind); // NOT ExternalShortcut!

        // After 20s anti-flap, Win can still take over via Rule C.1 deliberate launch!
        await TestPump.AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(21), ct);
        await winFsm.OnCandidateChangedAsync(new ActiveCandidate(PriorityTier.NonSteamGame, "Valorant", true, 2), ct);
        Assert.Equal(ArbitrationStateKind.ActiveOwner, winFsm.State);
        Assert.Equal("Valorant", winPort.SentReports[^1].ExtraInfo);
    }
}
