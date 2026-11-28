namespace WhatAmIPlaying.Core.Rules;

using System.Collections.Frozen;
using WhatAmIPlaying.Core.Domain;

/// <summary>
/// Curated lowercase set of music players permitted when AppConfig.AllowedMediaSources is empty.
/// Prevents browser videos or non-music media notifications from accidentally broadcasting by default.
/// </summary>
public static class CuratedMediaPlayers
{
    private static readonly string[] Entries =
    [
        // Windows music players
        "spotify.exe",
        "cloudmusic.exe",
        "qqmusic.exe",
        "kugou.exe",
        "kuwomusic.exe",
        "lx-music-desktop.exe",
        "foobar2000.exe",
        "musicbee.exe",
        "aimp.exe",
        "applemusic.exe",
        "itunes.exe",
        "tidal.exe",
        "deezer.exe",
        "qobuz.exe",
        "youtube music.exe",
        "vlc.exe",
        "potplayermini64.exe",
        "potplayermini.exe",
        "yesplaymusic.exe",
        "cider.exe",
        "winamp.exe",
        "dopamine.exe",
        "strawberry.exe",
        "clementine.exe",
        "microsoft.media.player.exe",

        // Android music players
        "com.spotify.music",
        "com.netease.cloudmusic",
        "com.tencent.qqmusic",
        "com.kugou.android",
        "cn.kuwo.player",
        "com.apple.android.music",
        "com.google.android.apps.youtube.music",
        "com.aspiro.tidal",
        "deezer.android.app",
        "com.qobuz.music",
        "com.maxmpz.audioplayer",
        "com.salt.music",
        "com.piyush.music",
        "in.krosbits.musicolet",
        "app.symfonium.music.player",
        "code.name.monkey.retromusic",
        "com.hiby.music",
        "com.fiio.music",
        "cn.toside.music.mobile",
        "com.amazon.mp3",
        "com.soundcloud.android",
        "org.videolan.vlc",
        "com.foobar2000.foobar2000",
        "com.aimp.player",
        "com.miui.player",
        "com.heytap.music",
        "com.huawei.music",
        "com.sec.android.app.music"
    ];

    public static IReadOnlySet<string> Set { get; }

    static CuratedMediaPlayers()
    {
        foreach (string entry in Entries)
        {
            if (entry != entry.ToLowerInvariant())
                throw new InvalidOperationException($"CuratedMediaPlayers entry '{entry}' violates lowercase invariant.");
        }

        Set = Entries.ToFrozenSet(StringComparer.Ordinal);
    }

    public static bool IsAllowed(PlatformKind platform, string? sourceAppId, IReadOnlyList<string> configuredAllowlist)
    {
        if (string.IsNullOrWhiteSpace(sourceAppId))
            return false;

        string normalized = sourceAppId.ToLowerInvariant();
        if (HardSensitiveDenylist.IsBlockedApp(platform, normalized))
            return false;

        if (configuredAllowlist.Count > 0)
        {
            for (int i = 0; i < configuredAllowlist.Count; i++)
            {
                if (string.Equals(configuredAllowlist[i], normalized, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        return Set.Contains(normalized);
    }
}
