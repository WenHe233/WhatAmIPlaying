namespace WhatAmIPlaying.Tests.Steam;

using System.Buffers.Text;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using SteamKit2;
using SteamKit2.Internal;
using WhatAmIPlaying.Core.Arbitration;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.Steam;
using Xunit;

public sealed class SteamAdapterUnitTests
{
    private static string BuildJwt(string payloadJson, bool includePadding = false, string headerJson = """{"alg":"EdDSA","typ":"JWT"}""")
    {
        string header = EncodeBase64Url(headerJson, includePadding);
        string payload = EncodeBase64Url(payloadJson, includePadding);
        string sig = EncodeBase64Url("synthetic-signature-bytes-0123456789", includePadding);
        return $"{header}.{payload}.{sig}";
    }

    private static string EncodeBase64Url(string utf8Text, bool includePadding)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(utf8Text);
        if (!includePadding)
            return Base64Url.EncodeToString(bytes);

        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_');
    }

    [Fact]
    public void JwtExpiryParser_ValidUnpaddedAndPaddedJwts_ParsesExpAndSteamId64Losslessly()
    {
        const ulong expectedSteamId = 76561198012345678UL;
        const long futureExp = 1893456000L; // 2030-01-01T00:00:00Z

        // Unpadded standard Base64Url JWT (lengths chosen to exercise URL-safe chars and missing '=' padding)
        string unpaddedJwt = BuildJwt(
            $$"""{"iss":"steam","sub":"{{expectedSteamId}}","exp":{{futureExp}},"aud":["client"],"note":"?>?>"}""",
            includePadding: false);

        Assert.True(JwtExpiryParser.TryParseExpUnixSec(unpaddedJwt, out long parsedExp));
        Assert.Equal(futureExp, parsedExp);
        Assert.Equal(futureExp, JwtExpiryParser.ParseExpUnixSec(unpaddedJwt));

        Assert.True(JwtExpiryParser.TryParseSubjectSteamId64(unpaddedJwt, out ulong parsedSub));
        Assert.Equal(expectedSteamId, parsedSub);

        // Padded Base64Url JWT with '=' suffixes (1 or 2 chars depending on length)
        string paddedJwt1 = BuildJwt("""{"sub":"76561198012345678","exp":1893456001}""", includePadding: true);
        string paddedJwt2 = BuildJwt("""{"sub":76561198012345679,"exp":1893456002.5}""", includePadding: true);

        Assert.Equal(1893456001L, JwtExpiryParser.ParseExpUnixSec(paddedJwt1));
        Assert.True(JwtExpiryParser.TryParseSubjectSteamId64(paddedJwt1, out ulong sub1));
        Assert.Equal(76561198012345678UL, sub1);

        Assert.Equal(1893456002L, JwtExpiryParser.ParseExpUnixSec(paddedJwt2));
        Assert.True(JwtExpiryParser.TryParseSubjectSteamId64(paddedJwt2, out ulong sub2));
        Assert.Equal(76561198012345679UL, sub2);
    }

    [Fact]
    public void JwtExpiryParser_ExpiredJwt_ReturnsPastUnixTimestampAccurately()
    {
        const long pastExp = 1577836800L; // 2020-01-01T00:00:00Z
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

        string expiredJwt = BuildJwt($$"""{"sub":"76561198000000001","exp":{{pastExp}}}""");

        Assert.True(JwtExpiryParser.TryParseExpUnixSec(expiredJwt, out long parsedExp));
        Assert.Equal(pastExp, parsedExp);
        Assert.True(parsedExp < now.ToUnixTimeSeconds());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-jwt")]
    [InlineData("only.two-segments")]
    [InlineData("too.many.dot.segments")]
    [InlineData(".empty-header.sig")]
    [InlineData("hdr..sig")]
    [InlineData("hdr.!!!invalid-base64!!!.sig")]
    public void JwtExpiryParser_MalformedJwts_FailCleanlyWithZero(string? badJwt)
    {
        Assert.False(JwtExpiryParser.TryParseExpUnixSec(badJwt, out long exp));
        Assert.Equal(0L, exp);
        Assert.Equal(0L, JwtExpiryParser.ParseExpUnixSec(badJwt));

        Assert.False(JwtExpiryParser.TryParseSubjectSteamId64(badJwt, out ulong sub));
        Assert.Equal(0UL, sub);
    }

    [Fact]
    public void JwtExpiryParser_NonObjectOrMissingOrInvalidClaims_FailCleanlyWithZero()
    {
        string[] invalidPayloadJwts =
        [
            BuildJwt("not valid json"),
            BuildJwt("[1, 2, 3]"),
            BuildJwt("""{"sub":"76561198012345678"}"""),          // missing exp
            BuildJwt("""{"exp":"1893456000"}"""),                 // exp is string, not number
            BuildJwt("""{"exp":0}"""),                            // non-positive exp
            BuildJwt("""{"exp":-500}""")                          // negative exp
        ];

        foreach (string jwt in invalidPayloadJwts)
        {
            Assert.False(JwtExpiryParser.TryParseExpUnixSec(jwt, out long exp));
            Assert.Equal(0L, exp);
        }

        string badSubJwt = BuildJwt("""{"sub":"not-a-number","exp":1893456000}""");
        Assert.True(JwtExpiryParser.TryParseExpUnixSec(badSubJwt, out long validExp));
        Assert.Equal(1893456000L, validExp);
        Assert.False(JwtExpiryParser.TryParseSubjectSteamId64(badSubJwt, out ulong badSub));
        Assert.Equal(0UL, badSub);
    }

    [Fact]
    public void WaipMachineInfoProvider_DeterministicDomainSeparatedAndDefensivelyCloned()
    {
        byte[] seedA = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20];
        byte[] seedB = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 21];

        var providerA1 = new WaipMachineInfoProvider(seedA);
        var providerA2 = new WaipMachineInfoProvider(seedA);
        var providerB = new WaipMachineInfoProvider(seedB);

        byte[] guidA1 = providerA1.GetMachineGuid();
        byte[] macA1 = providerA1.GetMacAddress();
        byte[] diskA1 = providerA1.GetDiskId();

        // SHA-256 outputs (32 bytes each)
        Assert.Equal(32, guidA1.Length);
        Assert.Equal(32, macA1.Length);
        Assert.Equal(32, diskA1.Length);

        // Deterministic across instances initialized with the same 20-byte seed
        Assert.Equal(guidA1, providerA2.GetMachineGuid());
        Assert.Equal(macA1, providerA2.GetMacAddress());
        Assert.Equal(diskA1, providerA2.GetDiskId());

        // Strict domain separation: Guid != Mac != DiskId
        Assert.NotEqual(guidA1, macA1);
        Assert.NotEqual(guidA1, diskA1);
        Assert.NotEqual(macA1, diskA1);

        // Distinct seeds produce distinct outputs across all three hardware IDs
        Assert.NotEqual(guidA1, providerB.GetMachineGuid());
        Assert.NotEqual(macA1, providerB.GetMacAddress());
        Assert.NotEqual(diskA1, providerB.GetDiskId());

        // Defensive clone: mutating returned buffers does not corrupt cached values
        byte[] originalGuidCopy = (byte[])guidA1.Clone();
        guidA1[0] ^= 0xFF;
        Assert.Equal(originalGuidCopy, providerA1.GetMachineGuid());

        // Null / empty seed guards
        Assert.Throws<ArgumentNullException>(() => new WaipMachineInfoProvider(null!));
        Assert.Throws<ArgumentException>(() => new WaipMachineInfoProvider([]));
    }

    [Fact]
    public async Task SteamPresencePortFactory_SolePublicTypeBoundaryGuard_AndReleaseDebugLogDisabled()
    {
        // Sole public exported type in WhatAmIPlaying.Steam MUST be SteamPresencePortFactory (SteamKit2 isolated).
        Type[] exportedTypes = typeof(SteamPresencePortFactory).Assembly.GetExportedTypes();
        Type solePublicType = Assert.Single(exportedTypes);
        Assert.Equal(typeof(SteamPresencePortFactory), solePublicType);

        // Trigger SteamKit2Adapter static constructor and verify Release disables SteamKit2.DebugLog.
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        await using ISteamPresencePort port = SteamPresencePortFactory.Create(fakeTime);
        Assert.NotNull(port);

#if !DEBUG
        Assert.False(DebugLog.Enabled);
#endif
    }

    [Fact]
    public void PresencePacketHandler_ProtobufRoundtrip_DecodesPersonaStateAndPlayingSessionLosslessly()
    {
        const ulong ownSteamId = 76561198012345678UL;
        const ulong otherFriendId = 76561198099999999UL;
        ulong waipGameId = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Windows, 0x1A5);
        ulong androidPeerGameId = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Android, 0x2B6);

        var events = new List<SteamSessionEvent>();
        var diag = new DiagnosticRingBuffer(new FakeTimeProvider());
        var handler = new PresencePacketHandler(events.Add, () => ownSteamId, diag);

        // 1. Full ClientPersonaState protobuf packet with own + other friend -> filters strictly to ownSteamId
        var personaMsg = new ClientMsgProtobuf<CMsgClientPersonaState>(EMsg.ClientPersonaState, SteamKitProtobuf.Model);
        personaMsg.Body.status_flags = (uint)(EClientPersonaStateFlag.Status | EClientPersonaStateFlag.Presence | EClientPersonaStateFlag.GameExtraInfo);
        personaMsg.Body.friends.Add(new CMsgClientPersonaState.Friend
        {
            friendid = otherFriendId,
            persona_state = (uint)EPersonaState.Online,
            gameid = 730UL,
            game_played_app_id = 730u,
            game_name = "Counter-Strike 2"
        });
        personaMsg.Body.friends.Add(new CMsgClientPersonaState.Friend
        {
            friendid = ownSteamId,
            persona_state = (uint)EPersonaState.Online,
            online_session_instances = 2u,
            game_played_app_id = 0u,
            gameid = waipGameId,
            game_name = "Honkai: Star Rail"
        });

        handler.HandleMsg(new PacketClientMsgProtobuf(EMsg.ClientPersonaState, personaMsg.Serialize()));

        var first = Assert.IsType<SteamSessionEvent.OwnPersonaObserved>(Assert.Single(events));
        Assert.Equal(ObservedPersonaKind.Online, first.PersonaKind);
        Assert.Equal((int)EPersonaState.Online, first.RawPersonaState);
        Assert.Equal(2u, first.OnlineSessionInstances);
        Assert.Equal(0u, first.GamePlayedAppId);
        Assert.Equal(waipGameId, first.GameId);
        Assert.Equal("Honkai: Star Rail", first.GameName);

        // 2. Partial GameExtraInfo update preserves cached persona state & online_session_instances
        var gameOnlyMsg = new ClientMsgProtobuf<CMsgClientPersonaState>(EMsg.ClientPersonaState, SteamKitProtobuf.Model);
        gameOnlyMsg.Body.status_flags = (uint)EClientPersonaStateFlag.GameExtraInfo;
        gameOnlyMsg.Body.friends.Add(new CMsgClientPersonaState.Friend
        {
            friendid = ownSteamId,
            game_played_app_id = 0u,
            gameid = androidPeerGameId,
            game_name = "Arknights"
        });

        handler.HandleMsg(new PacketClientMsgProtobuf(EMsg.ClientPersonaState, gameOnlyMsg.Serialize()));

        Assert.Equal(2, events.Count);
        var second = Assert.IsType<SteamSessionEvent.OwnPersonaObserved>(events[1]);
        Assert.Equal(ObservedPersonaKind.Online, second.PersonaKind);
        Assert.Equal(2u, second.OnlineSessionInstances);
        Assert.Equal(androidPeerGameId, second.GameId);
        Assert.Equal("Arknights", second.GameName);

        // 3. Invisible status maps strictly to ObservedPersonaKind.Invisible
        var invisibleMsg = new ClientMsgProtobuf<CMsgClientPersonaState>(EMsg.ClientPersonaState, SteamKitProtobuf.Model);
        invisibleMsg.Body.status_flags = (uint)EClientPersonaStateFlag.Status;
        invisibleMsg.Body.friends.Add(new CMsgClientPersonaState.Friend
        {
            friendid = ownSteamId,
            persona_state = (uint)EPersonaState.Invisible
        });

        handler.HandleMsg(new PacketClientMsgProtobuf(EMsg.ClientPersonaState, invisibleMsg.Serialize()));
        var third = Assert.IsType<SteamSessionEvent.OwnPersonaObserved>(events[2]);
        Assert.Equal(ObservedPersonaKind.Invisible, third.PersonaKind);
        Assert.Equal((int)EPersonaState.Invisible, third.RawPersonaState);

        // 4. Offline status resets OnlineSessionInstances to 0 when field omitted
        var offlineMsg = new ClientMsgProtobuf<CMsgClientPersonaState>(EMsg.ClientPersonaState, SteamKitProtobuf.Model);
        offlineMsg.Body.status_flags = (uint)EClientPersonaStateFlag.Status;
        offlineMsg.Body.friends.Add(new CMsgClientPersonaState.Friend
        {
            friendid = ownSteamId,
            persona_state = (uint)EPersonaState.Offline
        });

        handler.HandleMsg(new PacketClientMsgProtobuf(EMsg.ClientPersonaState, offlineMsg.Serialize()));
        var fourth = Assert.IsType<SteamSessionEvent.OwnPersonaObserved>(events[3]);
        Assert.Equal(ObservedPersonaKind.Offline, fourth.PersonaKind);
        Assert.Equal(0u, fourth.OnlineSessionInstances);

        // 5. ResetSessionCache restores Unknown persona until Status arrives again
        handler.ResetSessionCache();
        handler.HandleMsg(new PacketClientMsgProtobuf(EMsg.ClientPersonaState, gameOnlyMsg.Serialize()));
        var fifth = Assert.IsType<SteamSessionEvent.OwnPersonaObserved>(events[4]);
        Assert.Equal(ObservedPersonaKind.Unknown, fifth.PersonaKind);
        Assert.Equal(androidPeerGameId, fifth.GameId);

        // 6. ClientPlayingSessionState protobuf roundtrip
        var playingBlockedMsg = new ClientMsgProtobuf<CMsgClientPlayingSessionState>(EMsg.ClientPlayingSessionState, SteamKitProtobuf.Model);
        playingBlockedMsg.Body.playing_blocked = true;
        playingBlockedMsg.Body.playing_app = 1245620u;
        handler.HandleMsg(new PacketClientMsgProtobuf(EMsg.ClientPlayingSessionState, playingBlockedMsg.Serialize()));

        var playingClearedMsg = new ClientMsgProtobuf<CMsgClientPlayingSessionState>(EMsg.ClientPlayingSessionState, SteamKitProtobuf.Model);
        playingClearedMsg.Body.playing_blocked = false;
        playingClearedMsg.Body.playing_app = 0u;
        handler.HandleMsg(new PacketClientMsgProtobuf(EMsg.ClientPlayingSessionState, playingClearedMsg.Serialize()));

        var sixth = Assert.IsType<SteamSessionEvent.PlayingSessionChanged>(events[5]);
        Assert.True(sixth.PlayingBlocked);
        Assert.Equal(1245620u, sixth.PlayingAppId);

        var seventh = Assert.IsType<SteamSessionEvent.PlayingSessionChanged>(events[6]);
        Assert.False(seventh.PlayingBlocked);
        Assert.Equal(0u, seventh.PlayingAppId);

        // 7. Corrupted protobuf body does NOT throw and logs sanitized warning diagnostic
        byte[] malformedProto = new byte[12];
        // Valid 8-byte header with proto EMsg + 0 header length, followed by truncated invalid varint body
        BitConverter.TryWriteBytes(malformedProto.AsSpan(0, 4), (uint)EMsg.ClientPersonaState | 0x80000000u);
        BitConverter.TryWriteBytes(malformedProto.AsSpan(4, 4), 0);
        malformedProto[8] = 0xFF;
        malformedProto[9] = 0xFF;
        malformedProto[10] = 0xFF;
        malformedProto[11] = 0xFF;

        int countBefore = events.Count;
        handler.HandleMsg(new PacketClientMsgProtobuf(EMsg.ClientPersonaState, malformedProto));
        Assert.Equal(countBefore, events.Count);
        var diagSnapshot = diag.Snapshot();
        Assert.Contains(diagSnapshot, d => d.EventCode == "PERSONA_PACKET_DECODE_FAILED");
        Assert.Contains(diagSnapshot, d => d.EventCode == "STEAM_OWN_PERSONA_OBSERVED");
        // Strictly verify sanitized diagnostics NEVER contain raw game names!
        Assert.DoesNotContain(diagSnapshot, d =>
            d.SanitizedMessage.Contains("Honkai: Star Rail", StringComparison.Ordinal)
            || d.SanitizedMessage.Contains("Arknights", StringComparison.Ordinal)
            || d.SanitizedMessage.Contains("Counter-Strike 2", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(EResult.InvalidPassword, false, SteamDisconnectReason.AuthRevoked)]
    [InlineData(EResult.AccessDenied, false, SteamDisconnectReason.AuthRevoked)]
    [InlineData(EResult.Expired, false, SteamDisconnectReason.AuthRevoked)]
    [InlineData(EResult.Revoked, false, SteamDisconnectReason.AuthRevoked)]
    [InlineData(EResult.LogonSessionReplaced, false, SteamDisconnectReason.LogonSessionReplaced)]
    [InlineData(EResult.LoggedInElsewhere, false, SteamDisconnectReason.LogonSessionReplaced)]
    [InlineData(EResult.RateLimitExceeded, false, SteamDisconnectReason.RateLimited)]
    [InlineData(EResult.ServiceUnavailable, false, SteamDisconnectReason.ServerUnavailable)]
    [InlineData(EResult.TryAnotherCM, false, SteamDisconnectReason.ServerUnavailable)]
    [InlineData(EResult.OK, true, SteamDisconnectReason.GracefulLocal)]
    [InlineData(EResult.OK, false, SteamDisconnectReason.NetworkLost)]
    public void SteamKit2Adapter_ClassifyDisconnectReason_MapsAllCategoriesDeterministically(
        EResult result,
        bool userInitiated,
        SteamDisconnectReason expected)
    {
        Assert.Equal(expected, SteamKit2Adapter.ClassifyDisconnectReason(result, userInitiated));
    }

    [Fact]
    public async Task SteamKit2Adapter_BeginCredentialAuth_ZeroizesPasswordBufferOnEarlyInvalidInput()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var fakeTime = new FakeTimeProvider();
        await using ISteamPresencePort port = SteamPresencePortFactory.Create(fakeTime);

        char[] passwordBuf = "SuperSecretPassword!123".ToCharArray();
        var progressItems = new List<AuthProgress>();

        await foreach (AuthProgress p in port.BeginCredentialAuthAsync("   ", passwordBuf, "TestPC", new StubResponder(), ct))
        {
            progressItems.Add(p);
        }

        var failed = Assert.IsType<AuthProgress.Failed>(Assert.Single(progressItems));
        Assert.Equal("INVALID_CREDENTIALS_INPUT", failed.ErrorCode);
        Assert.All(passwordBuf, c => Assert.Equal('\0', c));

        // Verify platform OS type mapping helpers
        Assert.Equal(EOSType.Win11, SteamKit2Adapter.ResolveClientOsType(PlatformKind.Windows));
        Assert.Equal(EOSType.AndroidUnknown, SteamKit2Adapter.ResolveClientOsType(PlatformKind.Android));
    }

    private sealed class StubResponder : IAuthChallengeResponder
    {
        public Task<string?> RequestCodeAsync(AuthChallengeKind kind, string? maskedHint, bool previousIncorrect, CancellationToken ct)
            => Task.FromResult<string?>(null);

        public Task NotifyPushConfirmationRequiredAsync(CancellationToken ct)
            => Task.CompletedTask;
    }
}
