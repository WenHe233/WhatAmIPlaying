using System.Net;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;

namespace WhatAmIPlaying.Steam;

/// <summary>
/// Sole public factory entry point for <c>WhatAmIPlaying.Steam</c>.
/// Keeps all SteamKit2 types strictly internal to this assembly.
/// </summary>
public static class SteamPresencePortFactory
{
    public static ISteamPresencePort Create(TimeProvider timeProvider, DiagnosticRingBuffer? diagnostics)
        => Create(timeProvider, diagnostics, systemProxyProvider: null);

    public static ISteamPresencePort Create(
        TimeProvider timeProvider,
        DiagnosticRingBuffer? diagnostics = null,
        Func<IWebProxy?>? systemProxyProvider = null)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        return new SteamKit2Adapter(timeProvider, diagnostics, systemProxyProvider);
    }
}
