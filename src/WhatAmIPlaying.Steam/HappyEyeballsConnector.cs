using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;

namespace WhatAmIPlaying.Steam;

/// <summary>
/// Lightweight RFC 8305-inspired Happy Eyeballs TCP connector for <see cref="SocketsHttpHandler.ConnectCallback"/>.
/// Interleaves dual-stack IPv4/IPv6 addresses and starts staggered concurrent attempts after 250ms (or immediately
/// on fast failure) so broken IPv6 blackholes cannot stall connection attempts, while preserving pure IPv6 / NAT64 networks.
/// </summary>
internal static class HappyEyeballsConnector
{
    internal const int MaxCandidateAddresses = 8;
    internal static readonly TimeSpan DefaultAttemptDelay = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan DefaultPerAttemptTimeout = TimeSpan.FromMilliseconds(4500);

    public static IPAddress[] InterleaveAddresses(IReadOnlyList<IPAddress> addresses)
    {
        if (addresses.Count <= 1)
            return addresses.Count == 0 ? [] : [addresses[0]];

        var seen = new HashSet<IPAddress>();
        var primary = new List<IPAddress>(addresses.Count);
        var secondary = new List<IPAddress>(addresses.Count);
        AddressFamily firstFamily = addresses[0].AddressFamily;

        for (int i = 0; i < addresses.Count; i++)
        {
            IPAddress ip = addresses[i];
            if (ip is null || !seen.Add(ip))
                continue;

            if (ip.AddressFamily == firstFamily)
                primary.Add(ip);
            else
                secondary.Add(ip);
        }

        int total = Math.Min(MaxCandidateAddresses, primary.Count + secondary.Count);
        var result = new IPAddress[total];
        int pIdx = 0;
        int sIdx = 0;
        int outIdx = 0;

        while (outIdx < total)
        {
            if (pIdx < primary.Count)
                result[outIdx++] = primary[pIdx++];
            if (outIdx < total && sIdx < secondary.Count)
                result[outIdx++] = secondary[sIdx++];
        }

        return result;
    }

    public static async ValueTask<Stream> ConnectAsync(
        DnsEndPoint endPoint,
        CancellationToken ct,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? endpointConnector = null,
        TimeSpan? attemptDelay = null,
        TimeSpan? perAttemptTimeout = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(endPoint);

        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> connector = endpointConnector ?? DefaultConnectEndpointAsync;

        // IP literals (including proxy addresses like 127.0.0.1:7890) connect directly with zero overhead.
        if (IPAddress.TryParse(endPoint.Host, out IPAddress? literalIp))
        {
            return await connector(new IPEndPoint(literalIp, endPoint.Port), ct).ConfigureAwait(false);
        }

        Func<string, CancellationToken, Task<IPAddress[]>> resolver = dnsResolver ?? Dns.GetHostAddressesAsync;
        IPAddress[] resolved = await resolver(endPoint.Host, ct).ConfigureAwait(false);
        if (resolved is null || resolved.Length == 0)
            throw new SocketException((int)SocketError.HostNotFound);

        return await ConnectResolvedAddressesAsync(
            resolved,
            endPoint.Port,
            ct,
            connector,
            attemptDelay ?? DefaultAttemptDelay,
            perAttemptTimeout ?? DefaultPerAttemptTimeout,
            timeProvider ?? TimeProvider.System).ConfigureAwait(false);
    }

    public static async ValueTask<Stream> ConnectResolvedAddressesAsync(
        IReadOnlyList<IPAddress> resolvedAddresses,
        int port,
        CancellationToken ct,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? endpointConnector = null,
        TimeSpan? attemptDelay = null,
        TimeSpan? perAttemptTimeout = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(resolvedAddresses);
        if (resolvedAddresses.Count == 0)
            throw new SocketException((int)SocketError.HostNotFound);

        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> connector = endpointConnector ?? DefaultConnectEndpointAsync;
        IPAddress[] candidates = InterleaveAddresses(resolvedAddresses);
        if (candidates.Length == 0)
            throw new SocketException((int)SocketError.HostNotFound);

        if (candidates.Length == 1)
        {
            return await connector(new IPEndPoint(candidates[0], port), ct).ConfigureAwait(false);
        }

        TimeSpan stagger = attemptDelay ?? DefaultAttemptDelay;
        TimeSpan perAttemptCap = perAttemptTimeout ?? DefaultPerAttemptTimeout;
        TimeProvider time = timeProvider ?? TimeProvider.System;

        var raceState = new RaceState(ct);
        var inFlight = new List<Task<AttemptOutcome>>(candidates.Length);
        Exception? lastNonCancelException = null;
        Exception? lastAnyException = null;
        int nextIndex = 0;

        try
        {
            LaunchNextAttempt();

            while (inFlight.Count > 0 || (nextIndex < candidates.Length && !raceState.HasWinner && !ct.IsCancellationRequested))
            {
                if (inFlight.Count == 0)
                {
                    LaunchNextAttempt();
                }

                if (nextIndex < candidates.Length && !raceState.HasWinner && !ct.IsCancellationRequested)
                {
                    using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(raceState.Token);
                    Task delayTask = DelaySafeAsync(stagger, time, delayCts.Token);

                    var waitList = new Task[inFlight.Count + 1];
                    for (int i = 0; i < inFlight.Count; i++)
                        waitList[i] = inFlight[i];
                    waitList[inFlight.Count] = delayTask;

                    Task completed = await Task.WhenAny(waitList).ConfigureAwait(false);
                    if (ReferenceEquals(completed, delayTask))
                    {
                        if (!raceState.HasWinner && !ct.IsCancellationRequested && nextIndex < candidates.Length)
                        {
                            LaunchNextAttempt();
                        }
                    }
                    else
                    {
                        await delayCts.CancelAsync().ConfigureAwait(false);
                        var attemptTask = (Task<AttemptOutcome>)completed;
                        inFlight.Remove(attemptTask);
                        AttemptOutcome outcome = await attemptTask.ConfigureAwait(false);
                        if (outcome.Stream is not null)
                        {
                            if (ct.IsCancellationRequested)
                            {
                                outcome.Stream.Dispose();
                                ct.ThrowIfCancellationRequested();
                            }

                            raceState.CancelRace();
                            return outcome.Stream;
                        }

                        RecordFailure(outcome.Exception);

                        // Fast failure before stagger expires: immediately launch next candidate (RFC 8305 Section 5).
                        if (!raceState.HasWinner && !ct.IsCancellationRequested && nextIndex < candidates.Length)
                        {
                            LaunchNextAttempt();
                        }
                    }
                }
                else
                {
                    Task<AttemptOutcome> completedAttempt = await Task.WhenAny(inFlight).ConfigureAwait(false);
                    inFlight.Remove(completedAttempt);
                    AttemptOutcome outcome = await completedAttempt.ConfigureAwait(false);
                    if (outcome.Stream is not null)
                    {
                        if (ct.IsCancellationRequested)
                        {
                            outcome.Stream.Dispose();
                            ct.ThrowIfCancellationRequested();
                        }

                        raceState.CancelRace();
                        return outcome.Stream;
                    }

                    RecordFailure(outcome.Exception);
                }
            }

            ct.ThrowIfCancellationRequested();

            if (lastNonCancelException is not null)
                ExceptionDispatchInfo.Capture(lastNonCancelException).Throw();

            if (lastAnyException is not null)
                ExceptionDispatchInfo.Capture(lastAnyException).Throw();

            throw new SocketException((int)SocketError.TimedOut);
        }
        finally
        {
            raceState.CancelRace();
            raceState.ReleaseRef();
        }

        void LaunchNextAttempt()
        {
            IPAddress ip = candidates[nextIndex++];
            raceState.AcquireRef();
            inFlight.Add(RunAttemptCoreAsync(ip, port, connector, perAttemptCap, time, raceState));
        }

        void RecordFailure(Exception? ex)
        {
            if (ex is null)
                return;

            lastAnyException = ex;
            if (ex is not OperationCanceledException)
                lastNonCancelException = ex;
        }
    }

    private static async Task<AttemptOutcome> RunAttemptCoreAsync(
        IPAddress ip,
        int port,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> connector,
        TimeSpan perAttemptTimeout,
        TimeProvider time,
        RaceState raceState)
    {
        CancellationTokenSource? perAttemptCts = null;
        CancellationTokenSource? linkedCts = null;

        try
        {
            CancellationToken attemptCt = raceState.Token;
            if (perAttemptTimeout > TimeSpan.Zero && perAttemptTimeout != Timeout.InfiniteTimeSpan)
            {
                perAttemptCts = new CancellationTokenSource(perAttemptTimeout, time);
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(raceState.Token, perAttemptCts.Token);
                attemptCt = linkedCts.Token;
            }

            Stream stream = await connector(new IPEndPoint(ip, port), attemptCt).ConfigureAwait(false);
            if (raceState.TryClaimWinner(stream))
            {
                raceState.CancelRace();
                return AttemptOutcome.Won(stream);
            }

            stream.Dispose();
            return AttemptOutcome.Lost();
        }
        catch (OperationCanceledException) when (perAttemptCts is { IsCancellationRequested: true } && !raceState.Token.IsCancellationRequested)
        {
            return AttemptOutcome.Failed(new TimeoutException($"Connection attempt timed out after {perAttemptTimeout.TotalMilliseconds:F0}ms."));
        }
        catch (Exception ex)
        {
            return AttemptOutcome.Failed(ex);
        }
        finally
        {
            linkedCts?.Dispose();
            perAttemptCts?.Dispose();
            raceState.ReleaseRef();
        }
    }

    private static async Task DelaySafeAsync(TimeSpan delay, TimeProvider time, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, time, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected when an attempt completes before stagger delay expires.
        }
    }

    private static async ValueTask<Stream> DefaultConnectEndpointAsync(IPEndPoint endPoint, CancellationToken ct)
    {
        var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true
        };
        try
        {
            await socket.ConnectAsync(endPoint, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private readonly record struct AttemptOutcome(Stream? Stream, Exception? Exception)
    {
        public static AttemptOutcome Won(Stream stream) => new(stream, null);
        public static AttemptOutcome Lost() => new(null, null);
        public static AttemptOutcome Failed(Exception ex) => new(null, ex);
    }

    private sealed class RaceState
    {
        private readonly CancellationTokenSource _cts;
        private int _refs = 1;
        private int _cancelled;
        private int _winnerClaimed;

        public RaceState(CancellationToken outerCt)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        }

        public CancellationToken Token => _cts.Token;
        public bool HasWinner => Volatile.Read(ref _winnerClaimed) != 0;

        public bool TryClaimWinner(Stream stream)
        {
            ArgumentNullException.ThrowIfNull(stream);
            return Interlocked.CompareExchange(ref _winnerClaimed, 1, 0) == 0;
        }

        public void AcquireRef() => Interlocked.Increment(ref _refs);

        public void CancelRace()
        {
            if (Interlocked.Exchange(ref _cancelled, 1) == 0)
            {
                try
                {
                    _cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        public void ReleaseRef()
        {
            if (Interlocked.Decrement(ref _refs) == 0)
            {
                _cts.Dispose();
            }
        }
    }
}
