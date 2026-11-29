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

    /// <summary>
    /// Notifies the platform media monitor to refresh session bindings or re-evaluate
    /// immediately after AllowedMediaSources or MediaSyncEnabled changes ([P1-7]).
    /// </summary>
    void RefreshBinding() { }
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
