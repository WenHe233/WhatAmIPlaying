namespace WhatAmIPlaying.Core.Arbitration;

using System.Security.Cryptography;
using WhatAmIPlaying.Core.Domain;

public enum PeerGameIdClassification : byte
{
    Empty = 0,
    Self = 1,
    SiblingPeer = 2,
    ExternalShortcut = 3,
    RealSteamApp = 4,
    /// <summary>
    /// [P1-1] Non-WA shortcut observed while ModIdEchoVerified == false (Fallback Mode or before first echo confirms ModID).
    /// Obeys 2.5s grace and allows Rule C.1 transitions without permanent ExternalShortcut lockout.
    /// </summary>
    FallbackUnknown = 5
}

public readonly record struct DecodedPeerGameId(
    PeerGameIdClassification Classification,
    PlatformKind PeerPlatform,
    ushort PeerDeviceTag
);

/// <summary>
/// Single constant per-device 64-bit Steam shortcut game_id codec.
/// Bit layout (64 bits):
///   [63]     = 1 (Steam shortcut MSB)
///   [62..48] = 0x5741 (15-bit magic 'WA')
///   [47..46] = 0b00 (reserved; PriorityTier intentionally omitted -> zero cross-tier friend toasts!)
///   [45..44] = PlatformClass (1=Windows, 2=Android, 3=Other)
///   [43..32] = 12-bit DeviceTag (0x001..0xFFF)
///   [31..24] = 0x02 (k_EGameIDTypeShortcut)
///   [23..0]  = 0x000000 (AppID = 0)
/// </summary>
public static class ModIdCodec
{
    public const ushort MagicWa = 0x5741;
    public const byte ShortcutAppType = 0x02;

    public static ushort DeriveDeviceTag(Guid installId)
    {
        Span<byte> input = stackalloc byte[16];
        installId.TryWriteBytes(input);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        ushort raw = (ushort)(((hash[0] << 8) | hash[1]) & 0x0FFF);
        return (ushort)(raw == 0 ? 1 : raw);
    }

    public static ulong EncodeConstantDeviceGameId(PlatformKind platform, ushort deviceTag)
    {
        if (deviceTag is < 1 or > 0x0FFF)
            throw new ArgumentOutOfRangeException(nameof(deviceTag), "DeviceTag must be in 0x001..0xFFF.");

        uint platformBits = platform switch
        {
            PlatformKind.Windows => 1u,
            PlatformKind.Android => 2u,
            _ => 3u
        };

        uint modId = 0x8000_0000u
                     | ((uint)MagicWa << 16)
                     | (platformBits << 12)
                     | ((uint)deviceTag & 0x0FFFu);

        return ((ulong)modId << 32) | ((ulong)ShortcutAppType << 24);
    }

    /// <summary>
    /// Classifies an observed Steam persona game_id.
    /// [P1-1] Only classifies magic != 0x5741 shortcuts as ExternalShortcut when modIdEchoVerified is true;
    /// otherwise returns FallbackUnknown to prevent Fallback Mode mutual-yield &amp; Rule C.1 lockout.
    /// </summary>
    public static DecodedPeerGameId Classify(
        ulong observedGameId,
        uint observedGamePlayedAppId,
        PlatformKind selfPlatform,
        ushort selfDeviceTag,
        bool modIdEchoVerified = true)
    {
        if (observedGamePlayedAppId != 0)
            return new DecodedPeerGameId(PeerGameIdClassification.RealSteamApp, PlatformKind.Unknown, 0);

        if (observedGameId == 0)
            return new DecodedPeerGameId(PeerGameIdClassification.Empty, PlatformKind.Unknown, 0);

        uint appId = (uint)(observedGameId & 0x00FF_FFFFUL);
        byte appType = (byte)((observedGameId >> 24) & 0xFFUL);
        if (appId != 0 || appType != ShortcutAppType)
            return new DecodedPeerGameId(PeerGameIdClassification.RealSteamApp, PlatformKind.Unknown, 0);

        uint modId = (uint)(observedGameId >> 32);
        bool msbSet = (modId & 0x8000_0000u) != 0;
        ushort magic = (ushort)((modId >> 16) & 0x7FFFu);

        if (!msbSet || magic != MagicWa)
        {
            PeerGameIdClassification classification = modIdEchoVerified
                ? PeerGameIdClassification.ExternalShortcut
                : PeerGameIdClassification.FallbackUnknown;
            return new DecodedPeerGameId(classification, PlatformKind.Unknown, 0);
        }

        // Bits 15..14 (reserved) ignored on decode for forward compatibility
        PlatformKind peerPlatform = ((modId >> 12) & 0x3u) switch
        {
            1u => PlatformKind.Windows,
            2u => PlatformKind.Android,
            _ => PlatformKind.Unknown
        };
        ushort peerTag = (ushort)(modId & 0x0FFFu);

        bool isSelf = peerPlatform == selfPlatform && peerTag == selfDeviceTag;
        return new DecodedPeerGameId(
            isSelf ? PeerGameIdClassification.Self : PeerGameIdClassification.SiblingPeer,
            peerPlatform,
            peerTag);
    }
}
