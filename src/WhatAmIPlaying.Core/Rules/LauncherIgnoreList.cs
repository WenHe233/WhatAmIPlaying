namespace WhatAmIPlaying.Core.Rules;

using System.Collections.Frozen;

/// <summary>
/// Single-source lowercase set of 26 launchers &amp; helper shells excluded from rule matching and Quick-Add suggestions ([P1-7]).
/// Consumed directly by WhatAmIPlaying.Core, WhatAmIPlaying.Windows, and WhatAmIPlaying.Android.
/// </summary>
public static class LauncherIgnoreList
{
    private static readonly string[] Entries =
    [
        "steam.exe",
        "steamwebhelper.exe",
        "epicgameslauncher.exe",
        "battle.net.exe",
        "wegame.exe",
        "tgp_daemon.exe",
        "riotclientservices.exe",
        "riotclientux.exe",
        "hyp.exe",
        "mihoyolauncher.exe",
        "launcher.exe",
        "krlauncher.exe",
        "eadesktop.exe",
        "eaapp.exe",
        "upc.exe",
        "ubisoftconnect.exe",
        "playnite.desktopapp.exe",
        "playnite.fullscreenapp.exe",
        "goggalaxy.exe",
        "xboxpcapp.exe",
        "hmcl.exe",
        "pcl2.exe",
        "prismlauncher.exe",
        "modrinth app.exe",
        "rockstarlauncher.exe",
        "whatamiplaying.exe"
    ];

    public static IReadOnlySet<string> Set { get; }

    static LauncherIgnoreList()
    {
        foreach (string entry in Entries)
        {
            if (entry != entry.ToLowerInvariant())
                throw new InvalidOperationException($"LauncherIgnoreList entry '{entry}' violates lowercase invariant.");
        }

        Set = Entries.ToFrozenSet(StringComparer.Ordinal);
    }

    public static bool Contains(string? platformId)
    {
        if (string.IsNullOrWhiteSpace(platformId))
            return false;

        return Set.Contains(platformId.ToLowerInvariant());
    }
}
