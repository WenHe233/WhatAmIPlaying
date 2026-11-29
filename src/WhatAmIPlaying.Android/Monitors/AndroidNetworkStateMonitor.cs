using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Android.Content;
using Android.Net;
using Android.OS;
using AndroidX.Core.Content;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;

namespace WhatAmIPlaying.Android.Monitors;

/// <summary>
/// Proactive Android ConnectivityManager.RegisterDefaultNetworkCallback + Deep Doze monitor.
/// Immediately signals Wi-Fi &lt;-&gt; 5G/LTE TransportChanged so SteamSessionSupervisor tears down half-open NAT sockets,
/// and signals DozeEntered / DozeExited so reconnect storms never drain battery under OEM Deep Doze.
/// </summary>
public sealed class AndroidNetworkStateMonitor : INetworkStateMonitor, IDisposable
{
    private readonly Context _context;
    private readonly TimeProvider _time;
    private readonly DiagnosticRingBuffer? _diagnostics;
    private readonly ConnectivityManager? _connectivityManager;
    private readonly PowerManager? _powerManager;

    private readonly Lock _stateLock = new();
    private readonly Channel<NetworkEvent> _channel = Channel.CreateBounded<NetworkEvent>(new BoundedChannelOptions(16)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = false,
        SingleWriter = false
    });

    private DefaultNetworkCallback? _networkCallback;
    private DozeModeReceiver? _dozeReceiver;
    private long _currentActiveNetworkHandle = -1;
    private bool _lastObservedDoze;
    private bool _registered;
    private bool _disposed;

    public AndroidNetworkStateMonitor(
        Context context,
        TimeProvider timeProvider,
        DiagnosticRingBuffer? diagnostics = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _time = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _diagnostics = diagnostics;

        _connectivityManager = context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
        _powerManager = context.GetSystemService(Context.PowerService) as PowerManager;
    }

    public async IAsyncEnumerable<NetworkEvent> WatchAsync([EnumeratorCancellation] CancellationToken ct)
    {
        EnsureRegistered();

        await foreach (NetworkEvent ev in _channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            yield return ev;
        }
    }

    private void EnsureRegistered()
    {
        lock (_stateLock)
        {
            if (_registered || _disposed)
                return;

            if (_connectivityManager is not null)
            {
                try
                {
                    Network? active = _connectivityManager.ActiveNetwork;
                    if (active is not null)
                        _currentActiveNetworkHandle = active.NetworkHandle;

                    _networkCallback = new DefaultNetworkCallback(this);
                    _connectivityManager.RegisterDefaultNetworkCallback(_networkCallback);
                }
                catch (Exception ex)
                {
                    _diagnostics?.Record(DiagnosticLevel.Warning, "Monitor", "NET_CALLBACK_REGISTER_FAILED",
                        $"RegisterDefaultNetworkCallback failed: {ex.GetType().Name}.");
                }
            }

            try
            {
                _lastObservedDoze = _powerManager?.IsDeviceIdleMode ?? false;
                _dozeReceiver = new DozeModeReceiver(this);
                using var filter = new IntentFilter(PowerManager.ActionDeviceIdleModeChanged);
                // Protected OS broadcast: use ReceiverExported on Android 14+ so OEM Doze exit broadcasts are never dropped.
                ContextCompat.RegisterReceiver(_context, _dozeReceiver, filter, ContextCompat.ReceiverExported);
            }
            catch (Exception ex)
            {
                _diagnostics?.Record(DiagnosticLevel.Warning, "Monitor", "DOZE_RECEIVER_REGISTER_FAILED",
                    $"Doze BroadcastReceiver registration failed: {ex.GetType().Name}.");
            }

            _registered = true;
        }
    }

    internal void HandleNetworkAvailable(Network network)
    {
        NetworkCapabilities? caps = null;
        try
        {
            caps = _connectivityManager?.GetNetworkCapabilities(network);
        }
        catch
        {
        }

        bool isMetered = caps is null || !caps.HasCapability(NetCapability.NotMetered);
        long handle = network.NetworkHandle;

        NetworkEventKind kind;
        lock (_stateLock)
        {
            if (_disposed)
                return;

            if (_currentActiveNetworkHandle != -1 && _currentActiveNetworkHandle != handle)
                kind = NetworkEventKind.TransportChanged;
            else
                kind = NetworkEventKind.Available;

            _currentActiveNetworkHandle = handle;
        }

        _channel.Writer.TryWrite(new NetworkEvent(kind, isMetered, _time.GetTimestamp()));
    }

    internal void HandleCapabilitiesChanged(Network network, NetworkCapabilities capabilities)
    {
        if (!capabilities.HasCapability(NetCapability.Validated))
            return;

        bool isMetered = !capabilities.HasCapability(NetCapability.NotMetered);
        long handle = network.NetworkHandle;

        bool notifyAvailable = false;
        lock (_stateLock)
        {
            if (_disposed)
                return;

            if (_currentActiveNetworkHandle == -1)
            {
                _currentActiveNetworkHandle = handle;
                notifyAvailable = true;
            }
        }

        if (notifyAvailable)
            _channel.Writer.TryWrite(new NetworkEvent(NetworkEventKind.Available, isMetered, _time.GetTimestamp()));
    }

    internal void HandleNetworkLost(Network network)
    {
        long handle = network.NetworkHandle;
        bool wasActive;

        lock (_stateLock)
        {
            if (_disposed)
                return;

            wasActive = _currentActiveNetworkHandle == handle || _currentActiveNetworkHandle == -1;
            if (_currentActiveNetworkHandle == handle)
                _currentActiveNetworkHandle = -1;
        }

        if (wasActive)
            _channel.Writer.TryWrite(new NetworkEvent(NetworkEventKind.Lost, IsMetered: false, _time.GetTimestamp()));
    }

    internal void HandleDozeModeChanged()
    {
        bool inDoze = _powerManager?.IsDeviceIdleMode ?? false;
        lock (_stateLock)
        {
            if (_disposed)
                return;
            _lastObservedDoze = inDoze;
        }

        var kind = inDoze ? NetworkEventKind.DozeEntered : NetworkEventKind.DozeExited;
        _channel.Writer.TryWrite(new NetworkEvent(kind, IsMetered: false, _time.GetTimestamp()));
    }

    /// <summary>
    /// Reconciles live Doze and default-network state on wake/resume so missed Doze-exit or network-available
    /// callbacks after OEM sleep never leave SteamSessionSupervisor stuck waiting.
    /// </summary>
    public void ReconcileState()
    {
        if (_disposed)
            return;

        bool inDoze = _powerManager?.IsDeviceIdleMode ?? false;
        bool emitDozeExited = false;
        lock (_stateLock)
        {
            if (_disposed)
                return;
            if (_lastObservedDoze && !inDoze)
            {
                _lastObservedDoze = false;
                emitDozeExited = true;
            }
        }

        if (emitDozeExited)
            _channel.Writer.TryWrite(new NetworkEvent(NetworkEventKind.DozeExited, IsMetered: false, _time.GetTimestamp()));

        if (_connectivityManager is null)
            return;

        try
        {
            Network? active = _connectivityManager.ActiveNetwork;
            if (active is null)
                return;

            NetworkCapabilities? caps = _connectivityManager.GetNetworkCapabilities(active);
            if (caps is null || !caps.HasCapability(NetCapability.Internet))
                return;

            bool isMetered = !caps.HasCapability(NetCapability.NotMetered);
            long handle = active.NetworkHandle;
            bool emitAvailable = false;

            lock (_stateLock)
            {
                if (_disposed)
                    return;

                if (_currentActiveNetworkHandle == -1)
                {
                    _currentActiveNetworkHandle = handle;
                    emitAvailable = true;
                }
            }

            if (emitAvailable)
                _channel.Writer.TryWrite(new NetworkEvent(NetworkEventKind.Available, isMetered, _time.GetTimestamp()));
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        DefaultNetworkCallback? callbackToUnregister = null;
        DozeModeReceiver? receiverToUnregister = null;

        lock (_stateLock)
        {
            if (_disposed)
                return;
            _disposed = true;

            if (_registered)
            {
                callbackToUnregister = _networkCallback;
                receiverToUnregister = _dozeReceiver;
                _networkCallback = null;
                _dozeReceiver = null;
                _registered = false;
            }
        }

        if (callbackToUnregister is not null)
        {
            try
            {
                _connectivityManager?.UnregisterNetworkCallback(callbackToUnregister);
            }
            catch
            {
            }
            callbackToUnregister.Dispose();
        }

        if (receiverToUnregister is not null)
        {
            try
            {
                _context.UnregisterReceiver(receiverToUnregister);
            }
            catch
            {
            }
            receiverToUnregister.Dispose();
        }

        _channel.Writer.TryComplete();
    }

    private sealed class DefaultNetworkCallback : ConnectivityManager.NetworkCallback
    {
        private readonly AndroidNetworkStateMonitor _owner;

        public DefaultNetworkCallback(AndroidNetworkStateMonitor owner)
        {
            _owner = owner;
        }

        public override void OnAvailable(Network network)
            => _owner.HandleNetworkAvailable(network);

        public override void OnCapabilitiesChanged(Network network, NetworkCapabilities networkCapabilities)
            => _owner.HandleCapabilitiesChanged(network, networkCapabilities);

        public override void OnLost(Network network)
            => _owner.HandleNetworkLost(network);
    }

    private sealed class DozeModeReceiver : BroadcastReceiver
    {
        private readonly AndroidNetworkStateMonitor _owner;

        public DozeModeReceiver(AndroidNetworkStateMonitor owner)
        {
            _owner = owner;
        }

        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent?.Action == PowerManager.ActionDeviceIdleModeChanged)
                _owner.HandleDozeModeChanged();
        }
    }
}
