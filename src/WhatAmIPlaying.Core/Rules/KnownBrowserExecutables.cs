namespace WhatAmIPlaying.Core.Rules;

using System.Collections.Frozen;

/// <summary>
/// Single-source lowercase set of known Windows &amp; Android browsers &amp; PWA hosts forced to ForegroundOnly
/// with raw window title disabled ([P1-7], [P2-2]).
/// Consumed directly by WhatAmIPlaying.Core, WhatAmIPlaying.UI, and WhatAmIPlaying.Windows.
/// </summary>
public static class KnownBrowserExecutables
{
    private static readonly string[] Entries =
    [
        // Windows browsers & PWA hosts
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
        "msedgewebview2.exe",

        // Android browsers ([P2-2])
        "com.android.chrome",
        "org.mozilla.firefox",
        "com.microsoft.emmx",
        "com.brave.browser",
        "com.opera.browser",
        "com.sec.android.app.sbrowser",
        "com.android.browser",
        "com.mi.globalbrowser",
        "mark.via",
        "com.quark.browser",
        "com.ucmobile",
        "com.kiwibrowser.browser"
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
