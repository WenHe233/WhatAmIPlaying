namespace WhatAmIPlaying.Core.Ports;

using WhatAmIPlaying.Core.Domain;

public interface IActivityMonitor
{
    IAsyncEnumerable<ActivitySnapshot> WatchAsync(CancellationToken ct);
    Task<IReadOnlyList<SelectableApp>> ListSelectableAppsAsync(CancellationToken ct);
}

public interface IMediaSessionMonitor
{
    IAsyncEnumerable<MediaSnapshot?> WatchAsync(CancellationToken ct);
}

public interface IIdleStateMonitor
{
    IAsyncEnumerable<IdleState> WatchAsync(CancellationToken ct);
}

public interface ILocalSteamDetector
{
    /// <summary>
    /// Windows: watches HKCU\Software\Valve\Steam\RunningAppID != 0 via RegNotifyChangeKeyValue.
    /// Android: emits false once and waits until cancelled.
    /// </summary>
    IAsyncEnumerable<bool> WatchLocalSteamGameRunningAsync(CancellationToken ct);
}

public interface INetworkStateMonitor
{
    IAsyncEnumerable<NetworkEvent> WatchAsync(CancellationToken ct);
}
