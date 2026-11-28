namespace WhatAmIPlaying.Tests;

using WhatAmIPlaying.Core.Arbitration;
using WhatAmIPlaying.Core.Domain;
using Xunit;

public sealed class ModIdCodecTests
{
    [Fact]
    public void EncodeConstantDeviceGameId_MatchesGoldenVectors()
    {
        ulong winId = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Windows, 0x1A5);
        ulong androidId = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Android, 0xFFF);

        Assert.Equal(0xD741_11A5_0200_0000UL, winId);
        Assert.Equal(15510697992041529344UL, winId);

        Assert.Equal(0xD741_2FFF_0200_0000UL, androidId);
        Assert.Equal(15510731363937419264UL, androidId);
    }

    [Theory]
    [InlineData(PlatformKind.Windows, (ushort)0x001)]
    [InlineData(PlatformKind.Windows, (ushort)0x1A5)]
    [InlineData(PlatformKind.Windows, (ushort)0xFFF)]
    [InlineData(PlatformKind.Android, (ushort)0x001)]
    [InlineData(PlatformKind.Android, (ushort)0x7C2)]
    [InlineData(PlatformKind.Android, (ushort)0xFFF)]
    [InlineData(PlatformKind.Unknown, (ushort)0x042)]
    public void EncodeConstantDeviceGameId_SatisfiesBitLayoutAndZeroReservedPriorityBits(
        PlatformKind platform,
        ushort deviceTag)
    {
        ulong gameId = ModIdCodec.EncodeConstantDeviceGameId(platform, deviceTag);

        // Bit 63: mandatory Steam shortcut MSB = 1
        Assert.Equal(1UL, (gameId >> 63) & 0x1UL);
        // Bits 62..48: 15-bit ASCII 'WA' magic = 0x5741
        Assert.Equal((ulong)ModIdCodec.MagicWa, (gameId >> 48) & 0x7FFFUL);
        // Bits 47..46: strictly 0b00 (NO PriorityTier bits!)
        Assert.Equal(0UL, (gameId >> 46) & 0x3UL);
        // Bits 45..44: PlatformClass (1=Windows, 2=Android, 3=Other)
        ulong expectedPlatformBits = platform switch
        {
            PlatformKind.Windows => 1UL,
            PlatformKind.Android => 2UL,
            _ => 3UL
        };
        Assert.Equal(expectedPlatformBits, (gameId >> 44) & 0x3UL);
        // Bits 43..32: 12-bit DeviceTag
        Assert.Equal((ulong)deviceTag, (gameId >> 32) & 0x0FFFUL);
        // Bits 31..24: AppType = 0x02 (k_EGameIDTypeShortcut)
        Assert.Equal((ulong)ModIdCodec.ShortcutAppType, (gameId >> 24) & 0xFFUL);
        // Bits 23..0: AppID = 0
        Assert.Equal(0UL, gameId & 0x00FF_FFFFUL);

        // Roundtrip self classification
        DecodedPeerGameId decoded = ModIdCodec.Classify(gameId, 0, platform, deviceTag, modIdEchoVerified: true);
        Assert.Equal(PeerGameIdClassification.Self, decoded.Classification);
        Assert.Equal(platform, decoded.PeerPlatform);
        Assert.Equal(deviceTag, decoded.PeerDeviceTag);
    }

    [Fact]
    public void EncodeAndClassify_AllValid12BitTagsRoundtripBitExactly()
    {
        for (ushort tag = 0x001; tag <= 0x0FFF; tag++)
        {
            ulong winId = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Windows, tag);
            ulong andId = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Android, tag);

            Assert.Equal(0UL, (winId >> 46) & 0x3UL);
            Assert.Equal(0UL, (andId >> 46) & 0x3UL);
            Assert.NotEqual(winId, andId);

            var winSelf = ModIdCodec.Classify(winId, 0, PlatformKind.Windows, tag);
            Assert.Equal(PeerGameIdClassification.Self, winSelf.Classification);
            Assert.Equal(PlatformKind.Windows, winSelf.PeerPlatform);
            Assert.Equal(tag, winSelf.PeerDeviceTag);

            // Same tag on opposite platform is strictly SiblingPeer
            var crossPlatform = ModIdCodec.Classify(andId, 0, PlatformKind.Windows, tag);
            Assert.Equal(PeerGameIdClassification.SiblingPeer, crossPlatform.Classification);
            Assert.Equal(PlatformKind.Android, crossPlatform.PeerPlatform);
            Assert.Equal(tag, crossPlatform.PeerDeviceTag);
        }
    }

    [Theory]
    [InlineData((ushort)0x000)]
    [InlineData((ushort)0x1000)]
    [InlineData((ushort)0xFFFF)]
    public void EncodeConstantDeviceGameId_InvalidDeviceTag_Throws(ushort invalidTag)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Windows, invalidTag));
    }

    [Fact]
    public void DeriveDeviceTag_IsDeterministicAndWithinValidNonZeroRange()
    {
        var guid = Guid.Parse("12345678-9abc-def0-1234-56789abcdef0");
        ushort first = ModIdCodec.DeriveDeviceTag(guid);
        ushort second = ModIdCodec.DeriveDeviceTag(guid);

        Assert.Equal(first, second);
        Assert.InRange(first, (ushort)0x001, (ushort)0x0FFF);

        for (int i = 0; i < 256; i++)
        {
            ushort derived = ModIdCodec.DeriveDeviceTag(Guid.NewGuid());
            Assert.InRange(derived, (ushort)0x001, (ushort)0x0FFF);
        }
    }

    [Fact]
    public void Classify_DistinguishesEmptyRealAppSelfAndSiblingPeer()
    {
        var empty = ModIdCodec.Classify(0UL, 0u, PlatformKind.Windows, 0x1A5);
        Assert.Equal(PeerGameIdClassification.Empty, empty.Classification);

        // Real Steam App via GamePlayedAppId != 0 (even if gameId looks like a shortcut)
        ulong winShortcut = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Windows, 0x1A5);
        var realViaAppId = ModIdCodec.Classify(winShortcut, 1245620u, PlatformKind.Windows, 0x1A5);
        Assert.Equal(PeerGameIdClassification.RealSteamApp, realViaAppId.Classification);

        // Real Steam App via lower 24-bit AppID != 0
        var realViaGameIdApp = ModIdCodec.Classify(730UL, 0u, PlatformKind.Windows, 0x1A5);
        Assert.Equal(PeerGameIdClassification.RealSteamApp, realViaGameIdApp.Classification);

        // Non-shortcut AppType (e.g. AppType = 1 Mod)
        var nonShortcutType = ModIdCodec.Classify(0xD741_11A5_0100_0000UL, 0u, PlatformKind.Windows, 0x1A5);
        Assert.Equal(PeerGameIdClassification.RealSteamApp, nonShortcutType.Classification);

        // Sibling peer on same platform with different tag
        ulong otherWin = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Windows, 0x2B6);
        var siblingSamePlatform = ModIdCodec.Classify(otherWin, 0u, PlatformKind.Windows, 0x1A5);
        Assert.Equal(PeerGameIdClassification.SiblingPeer, siblingSamePlatform.Classification);
        Assert.Equal(PlatformKind.Windows, siblingSamePlatform.PeerPlatform);
        Assert.Equal((ushort)0x2B6, siblingSamePlatform.PeerDeviceTag);

        // Forward compatibility: reserved bits 47..46 set on incoming peer echo still decode cleanly
        ulong futureReservedBits = otherWin | (0b11UL << 46);
        var decodedFuture = ModIdCodec.Classify(futureReservedBits, 0u, PlatformKind.Windows, 0x1A5);
        Assert.Equal(PeerGameIdClassification.SiblingPeer, decodedFuture.Classification);
        Assert.Equal(PlatformKind.Windows, decodedFuture.PeerPlatform);
        Assert.Equal((ushort)0x2B6, decodedFuture.PeerDeviceTag);
    }

    [Theory]
    [InlineData(0x9A12_3456_0200_0000UL)] // MSB=1, non-WA magic (Playnite / manual Steam shortcut)
    [InlineData(0x1234_5678_0200_0000UL)] // MSB=0, non-WA shortcut
    [InlineData(0x5741_11A5_0200_0000UL)] // WA bits present but MSB=0
    public void Classify_NonWaShortcut_RespectsModIdEchoVerifiedFlag_P1_1(ulong nonWaShortcutGameId)
    {
        // When ModID echo is verified: non-WA shortcut is ExternalShortcut (bypasses grace, blocks Rule C.1)
        var verified = ModIdCodec.Classify(
            nonWaShortcutGameId, 0u, PlatformKind.Windows, 0x1A5, modIdEchoVerified: true);
        Assert.Equal(PeerGameIdClassification.ExternalShortcut, verified.Classification);
        Assert.Equal(PlatformKind.Unknown, verified.PeerPlatform);
        Assert.Equal((ushort)0, verified.PeerDeviceTag);

        // When ModID echo is NOT verified (Fallback Mode or pre-verification): MUST be FallbackUnknown!
        var unverified = ModIdCodec.Classify(
            nonWaShortcutGameId, 0u, PlatformKind.Windows, 0x1A5, modIdEchoVerified: false);
        Assert.Equal(PeerGameIdClassification.FallbackUnknown, unverified.Classification);
        Assert.Equal(PlatformKind.Unknown, unverified.PeerPlatform);
        Assert.Equal((ushort)0, unverified.PeerDeviceTag);
    }

    [Fact]
    public void Classify_ValidWaShortcut_StillRecognizedEvenWhenModIdUnverified()
    {
        ulong androidPeer = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Android, 0x333);
        var decoded = ModIdCodec.Classify(androidPeer, 0u, PlatformKind.Windows, 0x1A5, modIdEchoVerified: false);

        Assert.Equal(PeerGameIdClassification.SiblingPeer, decoded.Classification);
        Assert.Equal(PlatformKind.Android, decoded.PeerPlatform);
        Assert.Equal((ushort)0x333, decoded.PeerDeviceTag);
    }
}
