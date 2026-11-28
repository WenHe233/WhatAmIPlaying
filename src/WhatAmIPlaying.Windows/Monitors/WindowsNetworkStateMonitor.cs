namespace WhatAmIPlaying.Windows.Monitors;

using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;

/// <summary>
/// Windows network availability &amp; transport change monitor implementing <see cref="INetworkStateMonitor"/>.
/// </summary>
internal sealed class WindowsNetworkStateMonitor : INetworkStateMonitor
{
    private readonly TimeProvider _time;

    public WindowsNetworkStateMonitor(TimeProvider time)
    {
        _time = time;
    }

    public async IAsyncEnumerable<NetworkEvent> WatchAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var channel = Channel.CreateBounded<NetworkEvent>(new BoundedChannelOptions(16)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        bool lastAvailable = NetworkInterface.GetIsNetworkAvailable();
        long lastAddressEventTs = 0;

        void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
        {
            lastAvailable = e.IsAvailable;
            channel.Writer.TryWrite(new NetworkEvent(
                e.IsAvailable ? NetworkEventKind.Available : NetworkEventKind.Lost,
                IsMetered: false,
                MonotonicTimestamp: _time.GetTimestamp()));
        }

        void OnAddressChanged(object? sender, EventArgs e)
        {
            long nowTs = _time.GetTimestamp();
            // Debounce bursty DHCP/adapter address notifications
            if (lastAddressEventTs != 0 && _time.GetElapsedTime(lastAddressEventTs, nowTs) < TimeSpan.FromSeconds(2))
                return;
            lastAddressEventTs = nowTs;

            bool available = NetworkInterface.GetIsNetworkAvailable();
            NetworkEventKind kind = !available
                ? NetworkEventKind.Lost
                : lastAvailable
                    ? NetworkEventKind.TransportChanged
                    : NetworkEventKind.Available;
            lastAvailable = available;

            channel.Writer.TryWrite(new NetworkEvent(
                kind,
                IsMetered: false,
                MonotonicTimestamp: nowTs));
        }

        NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
        NetworkChange.NetworkAddressChanged += OnAddressChanged;

        try
        {
            // Immediate initial state emission
            yield return new NetworkEvent(
                lastAvailable ? NetworkEventKind.Available : NetworkEventKind.Lost,
                IsMetered: false,
                MonotonicTimestamp: _time.GetTimestamp());

            await foreach (NetworkEvent ev in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return ev;
            }
        }
        finally
        {
            NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
            NetworkChange.NetworkAddressChanged -= OnAddressChanged;
            channel.Writer.TryComplete();
        }
    }
}
