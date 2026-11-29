namespace WhatAmIPlaying.Sync.Http;

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Authentication;
using System.Text;

/// <summary>
/// Thrown by <see cref="HardenedSyncHttpFactory"/> when a DNS resolution or connection attempt
/// targets a forbidden IP address class (SSRF / DNS-rebinding defense).
/// </summary>
public sealed class SyncSsrfBlockedException : HttpRequestException
{
    public SyncSsrfBlockedException(string message) : base(message)
    {
    }
}

/// <summary>
/// Thrown when an HTTP sync response exceeds <see cref="HardenedSyncHttpFactory.MaxResponseBytes"/> (1 MiB).
/// </summary>
public sealed class ResponseSizeLimitExceededException : IOException
{
    public long MaxBytes { get; }

    public ResponseSizeLimitExceededException(long maxBytes)
        : base($"Sync HTTP response exceeded the maximum allowed size of {maxBytes} bytes.")
    {
        MaxBytes = maxBytes;
    }
}

/// <summary>
/// Builds SSRF-hardened, redirect-disabled, TLS 1.2/1.3-only <see cref="HttpClient"/> instances
/// using pure .NET 10 <see cref="SocketsHttpHandler"/> ([P0-5], [P1-9], [P1-11]), with dynamic
/// system proxy support and Happy Eyeballs dual-stack connection racing.
/// </summary>
public static class HardenedSyncHttpFactory
{
    public const int MaxResponseBytes = 1_048_576; // 1 MiB hard cap
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);

    internal const int MaxCandidateAddresses = 8;
    internal static readonly TimeSpan DefaultHappyEyeballsDelay = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan DefaultPerAddressTimeout = TimeSpan.FromSeconds(4);

    public static HttpClient Create(bool allowPrivateLanNas)
        => Create(allowPrivateLanNas, dnsResolver: null, systemProxyProvider: null);

    public static HttpClient Create(
        bool allowPrivateLanNas,
        Func<IWebProxy?>? systemProxyProvider)
        => Create(allowPrivateLanNas, dnsResolver: null, systemProxyProvider: systemProxyProvider);

    public static HttpClient Create(
        bool allowPrivateLanNas,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver,
        Func<IWebProxy?>? systemProxyProvider = null)
    {
        HttpMessageHandler pipeline = CreateHandler(allowPrivateLanNas, dnsResolver, systemProxyProvider);
        return new HttpClient(pipeline, disposeHandler: true)
        {
            Timeout = DefaultTimeout
        };
    }

    public static HttpMessageHandler CreateHandler(
        bool allowPrivateLanNas,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null,
        Func<IWebProxy?>? systemProxyProvider = null)
    {
        SocketsHttpHandler inner = CreateHandlerInternal(allowPrivateLanNas, dnsResolver, systemProxyProvider);
        return new SyncUrlEnforcingHandler(inner, allowPrivateLanNas);
    }

    internal static SocketsHttpHandler CreateHandlerInternal(
        bool allowPrivateLanNas,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null,
        Func<IWebProxy?>? systemProxyProvider = null,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? endpointConnector = null,
        TimeSpan? happyEyeballsDelay = null,
        TimeSpan? perAddressTimeout = null,
        TimeProvider? timeProvider = null)
    {
        Func<string, CancellationToken, Task<IPAddress[]>> resolver = dnsResolver ?? Dns.GetHostAddressesAsync;
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> connector = endpointConnector ?? DefaultConnectEndpointAsync;
        TimeSpan stagger = happyEyeballsDelay ?? DefaultHappyEyeballsDelay;
        TimeSpan perIpTimeout = perAddressTimeout ?? DefaultPerAddressTimeout;
        TimeProvider time = timeProvider ?? TimeProvider.System;

        // When a custom dnsResolver is supplied without an explicit proxy provider (unit tests),
        // disable ambient OS proxy lookup so DNS-rebinding tests always exercise the injected resolver.
        bool useProxy = systemProxyProvider is not null || dnsResolver is null;
        IWebProxy? dynamicProxy = useProxy ? new SyncDynamicWebProxy(systemProxyProvider) : null;

        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = useProxy,
            Proxy = dynamicProxy,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = DefaultConnectTimeout,
            MaxResponseHeadersLength = 16,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            },
            ConnectCallback = async (context, ct) =>
            {
                HttpRequestMessage? initialRequest = context.InitialRequestMessage;
                Uri? requestUri = initialRequest?.RequestUri;
                bool isProxyConnection = false;

                if (initialRequest is not null && initialRequest.Method == HttpMethod.Connect)
                {
                    // For HTTPS proxy tunnels, SocketsHttpHandler passes Method=CONNECT, RequestUri=proxyUri,
                    // and Headers.Host="{originHost}:{originPort}". Enforce URL-level SSRF policy on the tunnel target!
                    string? tunnelAuthority = initialRequest.Headers.Host?.Trim();
                    if (string.IsNullOrWhiteSpace(tunnelAuthority) || ContainsInvalidAuthorityChars(tunnelAuthority))
                        throw new SyncSsrfBlockedException("Blocked malformed HTTP CONNECT tunnel authority.");

                    EndpointValidationResult tunnelValidation = SyncUrlValidator.ValidateEndpoint(
                        $"https://{tunnelAuthority}/",
                        allowPrivateLanNas);
                    if (!tunnelValidation.IsValid || tunnelValidation.ValidatedUri is null)
                        throw new SyncSsrfBlockedException(tunnelValidation.SanitizedErrorDetail ?? "Blocked SSRF proxy tunnel target.");

                    if (!IsConnectingToActiveProxy(dynamicProxy, tunnelValidation.ValidatedUri, context.DnsEndPoint))
                        throw new SyncSsrfBlockedException("Blocked unexpected HTTP CONNECT target.");

                    isProxyConnection = true;
                }
                else if (requestUri is not null)
                {
                    // Enforce URL-level SSRF policy on direct (and non-CONNECT) destination URIs.
                    EndpointValidationResult urlValidation = SyncUrlValidator.ValidateEndpoint(
                        requestUri.AbsoluteUri,
                        allowPrivateLanNas);
                    if (!urlValidation.IsValid)
                        throw new SyncSsrfBlockedException(urlValidation.SanitizedErrorDetail ?? "Blocked SSRF target endpoint.");

                    if (!string.IsNullOrWhiteSpace(initialRequest?.Headers.Host)
                        && !IsHostHeaderMatchingRequestUri(initialRequest.Headers.Host, requestUri, allowPrivateLanNas))
                    {
                        throw new SyncSsrfBlockedException("Blocked mismatched custom Host header.");
                    }

                    isProxyConnection = IsConnectingToActiveProxy(dynamicProxy, requestUri, context.DnsEndPoint);
                }

                string host = context.DnsEndPoint.Host;
                string trimmedHost = host.Trim();
                string normalizedHost = trimmedHost.TrimEnd('.');

                if (!isProxyConnection && (string.IsNullOrEmpty(normalizedHost) || SyncUrlValidator.IsForbiddenHostName(normalizedHost)))
                    throw new SyncSsrfBlockedException("Blocked SSRF target hostname.");

                IPAddress[] addresses;
                if (IPAddress.TryParse(normalizedHost, out IPAddress? literalIp))
                {
                    if (!isProxyConnection && trimmedHost.Length != normalizedHost.Length)
                        throw new SyncSsrfBlockedException("Blocked trailing-dot IP literal target.");
                    addresses = [literalIp];
                }
                else
                {
                    addresses = await resolver(host, ct).ConfigureAwait(false);
                }

                // [P1-9] Guard empty DNS result before touching sockets.
                if (addresses is null || addresses.Length == 0)
                    throw new HttpRequestException("DNS resolution returned no addresses for sync host.");

                // [P1-9] For direct connections, validate EVERY resolved IP address BEFORE attempting any TCP connection.
                if (!isProxyConnection)
                {
                    foreach (IPAddress ip in addresses)
                    {
                        if (SyncUrlValidator.IsForbiddenIp(ip, allowPrivateLanNas))
                            throw new SyncSsrfBlockedException("Blocked SSRF target IP class.");
                    }
                }

                // [P1-11] Use Happy Eyeballs interleaving + per-IP sub-timeout across validated addresses so
                // blackholed IPv6 AAAA records cannot exhaust the 10s connect budget on Android networks.
                return await ConnectWithHappyEyeballsAsync(
                    addresses,
                    context.DnsEndPoint.Port,
                    ct,
                    connector,
                    stagger,
                    perIpTimeout,
                    time).ConfigureAwait(false);
            }
        };
    }

    internal static IPAddress[] InterleaveAddresses(IReadOnlyList<IPAddress> addresses)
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

    internal static async ValueTask<Stream> ConnectWithHappyEyeballsAsync(
        IReadOnlyList<IPAddress> validatedAddresses,
        int port,
        CancellationToken ct,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? endpointConnector = null,
        TimeSpan? happyEyeballsDelay = null,
        TimeSpan? perAddressTimeout = null,
        TimeProvider? timeProvider = null)
    {
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> connector = endpointConnector ?? DefaultConnectEndpointAsync;
        IPAddress[] candidates = InterleaveAddresses(validatedAddresses);
        if (candidates.Length == 0)
            throw new HttpRequestException("DNS resolution returned no addresses for sync host.");

        if (candidates.Length == 1)
        {
            return await connector(new IPEndPoint(candidates[0], port), ct).ConfigureAwait(false);
        }

        TimeSpan stagger = happyEyeballsDelay ?? DefaultHappyEyeballsDelay;
        TimeSpan perIpCap = perAddressTimeout ?? DefaultPerAddressTimeout;
        TimeProvider time = timeProvider ?? TimeProvider.System;

        var raceState = new ConnectRaceState(ct);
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

            throw new HttpRequestException("Failed to connect to any resolved sync endpoint address.");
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
            inFlight.Add(RunAttemptAsync(ip, port, connector, perIpCap, time, raceState));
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

    public static async Task<byte[]> ReadResponseBytesBoundedAsync(
        HttpResponseMessage response,
        int maxBytes = MaxResponseBytes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);

        if (response.Content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
            throw new ResponseSizeLimitExceededException(maxBytes);

        await using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await ReadStreamBoundedAsync(stream, maxBytes, ct).ConfigureAwait(false);
    }

    public static async Task<string> ReadResponseStringBoundedAsync(
        HttpResponseMessage response,
        int maxBytes = MaxResponseBytes,
        CancellationToken ct = default)
    {
        byte[] bytes = await ReadResponseBytesBoundedAsync(response, maxBytes, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes);
    }

    public static async Task<byte[]> ReadStreamBoundedAsync(
        Stream stream,
        int maxBytes = MaxResponseBytes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);

        using var ms = new MemoryStream();
        byte[] buffer = new byte[8192];
        int totalRead = 0;

        while (true)
        {
            int bytesRead = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (bytesRead == 0)
                break;

            if (bytesRead > maxBytes - totalRead)
                throw new ResponseSizeLimitExceededException(maxBytes);

            ms.Write(buffer, 0, bytesRead);
            totalRead += bytesRead;
        }

        return ms.ToArray();
    }

    private static bool IsConnectingToActiveProxy(IWebProxy? proxy, Uri? requestUri, DnsEndPoint targetEndPoint)
    {
        if (proxy is null || requestUri is null)
            return false;

        try
        {
            if (proxy.IsBypassed(requestUri))
                return false;

            Uri? proxyUri = proxy.GetProxy(requestUri);
            if (proxyUri is null || proxyUri == requestUri)
                return false;

            return proxyUri.Port == targetEndPoint.Port
                && AreHostsEqual(targetEndPoint.Host, proxyUri.DnsSafeHost);
        }
        catch
        {
            return false;
        }
    }

    private static bool AreHostsEqual(string hostA, string hostB)
    {
        string normA = hostA.Trim().TrimStart('[').TrimEnd(']');
        string normB = hostB.Trim().TrimStart('[').TrimEnd(']');

        if (IPAddress.TryParse(normA, out IPAddress? ipA) && IPAddress.TryParse(normB, out IPAddress? ipB))
            return ipA.Equals(ipB);

        return string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<AttemptOutcome> RunAttemptAsync(
        IPAddress ip,
        int port,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> connector,
        TimeSpan perAddressTimeout,
        TimeProvider time,
        ConnectRaceState raceState)
    {
        CancellationTokenSource? perAttemptCts = null;
        CancellationTokenSource? linkedCts = null;

        try
        {
            CancellationToken attemptCt = raceState.Token;
            if (perAddressTimeout > TimeSpan.Zero && perAddressTimeout != Timeout.InfiniteTimeSpan)
            {
                perAttemptCts = new CancellationTokenSource(perAddressTimeout, time);
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(raceState.Token, perAttemptCts.Token);
                attemptCt = linkedCts.Token;
            }

            Stream stream = await connector(new IPEndPoint(ip, port), attemptCt).ConfigureAwait(false);
            if (raceState.TryClaimWinner())
            {
                raceState.CancelRace();
                return AttemptOutcome.Won(stream);
            }

            stream.Dispose();
            return AttemptOutcome.Lost();
        }
        catch (OperationCanceledException) when (perAttemptCts is { IsCancellationRequested: true } && !raceState.Token.IsCancellationRequested)
        {
            return AttemptOutcome.Failed(new TimeoutException($"Sync endpoint connect attempt timed out after {perAddressTimeout.TotalMilliseconds:F0}ms."));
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

    private sealed class ConnectRaceState
    {
        private readonly CancellationTokenSource _cts;
        private int _refs = 1;
        private int _cancelled;
        private int _winnerClaimed;

        public ConnectRaceState(CancellationToken outerCt)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        }

        public CancellationToken Token => _cts.Token;
        public bool HasWinner => Volatile.Read(ref _winnerClaimed) != 0;

        public bool TryClaimWinner() => Interlocked.CompareExchange(ref _winnerClaimed, 1, 0) == 0;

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
                _cts.Dispose();
        }
    }

    private static bool ContainsInvalidAuthorityChars(string authority)
    {
        foreach (char c in authority)
        {
            if (c is '/' or '\\' or '@' or '?' or '#' || char.IsWhiteSpace(c))
                return true;
        }

        return false;
    }

    private static bool IsHostHeaderMatchingRequestUri(string rawHostHeader, Uri requestUri, bool allowPrivateLanNas)
    {
        string trimmed = rawHostHeader.Trim();
        if (string.IsNullOrEmpty(trimmed) || ContainsInvalidAuthorityChars(trimmed))
            return false;

        EndpointValidationResult hostValidation = SyncUrlValidator.ValidateEndpoint($"https://{trimmed}/", allowPrivateLanNas);
        if (!hostValidation.IsValid || hostValidation.ValidatedUri is null)
            return false;

        Uri hostUri = hostValidation.ValidatedUri;
        if (!string.Equals(hostUri.AbsolutePath, "/", StringComparison.Ordinal)
            || !string.IsNullOrEmpty(hostUri.UserInfo))
        {
            return false;
        }

        return AreHostsEqual(hostUri.DnsSafeHost, requestUri.DnsSafeHost)
            && hostUri.Port == requestUri.Port;
    }

    private sealed class SyncUrlEnforcingHandler : DelegatingHandler
    {
        private readonly bool _allowPrivateLanNas;

        public SyncUrlEnforcingHandler(HttpMessageHandler innerHandler, bool allowPrivateLanNas)
            : base(innerHandler)
        {
            _allowPrivateLanNas = allowPrivateLanNas;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (string.Equals(request.Method.Method, HttpMethod.Connect.Method, StringComparison.OrdinalIgnoreCase))
            {
                const string detail = "HTTP CONNECT method is not permitted for sync requests.";
                throw new HttpRequestException(detail, new SyncSsrfBlockedException(detail));
            }

            Uri? uri = request.RequestUri;
            if (uri is null || !uri.IsAbsoluteUri)
            {
                const string detail = "Sync request must specify an absolute HTTPS URI.";
                throw new HttpRequestException(detail, new SyncSsrfBlockedException(detail));
            }

            EndpointValidationResult validation = SyncUrlValidator.ValidateEndpoint(uri.AbsoluteUri, _allowPrivateLanNas);
            if (!validation.IsValid)
            {
                string detail = validation.SanitizedErrorDetail ?? "Blocked SSRF target endpoint.";
                throw new HttpRequestException(detail, new SyncSsrfBlockedException(detail));
            }

            if (!string.IsNullOrWhiteSpace(request.Headers.Host)
                && !IsHostHeaderMatchingRequestUri(request.Headers.Host, uri, _allowPrivateLanNas))
            {
                const string detail = "Custom Host header does not match request URI authority.";
                throw new HttpRequestException(detail, new SyncSsrfBlockedException(detail));
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}
