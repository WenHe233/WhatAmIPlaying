namespace WhatAmIPlaying.Core.Rules;

using System.Collections.Frozen;

/// <summary>
/// Single-source lowercase set of 20 known browsers &amp; PWA hosts forced to ForegroundOnly with raw window title disabled ([P1-7]).
/// Consumed directly by WhatAmIPlaying.Core and WhatAmIPlaying.Windows.
/// </summary>
public static class KnownBrowserExecutables
{
    private static readonly string[] Entries =
    [
        "chrome.exe",
        "msedge.exe",
        "firefox.exe",
        "brave.exe",
        "vivaldi.exe",
        "opera.exe",
        "opera_gx.exe",
        "arc.exe",
        "zen.exe",
        "floorp.exe",
        "librewolf.exe",
        "waterfox.exe",
        "thorium.exe",
        "qqbrowser.exe",
        "360chrome.exe",
        "360se.exe",
        "quark.exe",
        "chrome_proxy.exe",
        "msedge_proxy.exe",
        "msedgewebview2.exe"
    ];

    public static IReadOnlySet<string> Set { get; }

    static KnownBrowserExecutables()
    {
        foreach (string entry in Entries)
        {
            if (entry != entry.ToLowerInvariant())
                throw new InvalidOperationException($"KnownBrowserExecutables entry '{entry}' violates lowercase invariant.");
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
