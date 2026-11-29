namespace WhatAmIPlaying.Tests.Steam;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.Extensions.Time.Testing;
using SteamKit2;
using SteamKit2.Discovery;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.Steam;
using Xunit;

public sealed class SteamNetworkHardeningTests
{
    [Fact]
    public async Task SteamPresencePortFactory_AllOverloadsAndSinglePublicTypeGuard_WorkCleanly()
    {
        // Sole public type boundary guard must remain intact.
        Type[] exportedTypes = typeof(SteamPresencePortFactory).Assembly.GetExportedTypes();
        Type solePublicType = Assert.Single(exportedTypes);
        Assert.Equal(typeof(SteamPresencePortFactory), solePublicType);

        var time = new FakeTimeProvider();
        var diag = new DiagnosticRingBuffer(time);
        Func<IWebProxy?> proxyProvider = static () => new WebProxy("http://127.0.0.1:7890");

        // Binary-compatible 2-arg delegate conversion + 1-arg / 2-arg / 3-arg / named-arg call patterns.
        Func<TimeProvider, DiagnosticRingBuffer?, ISteamPresencePort> legacyFactory = SteamPresencePortFactory.Create;
        await using ISteamPresencePort p0 = legacyFactory(time, diag);
        await using ISteamPresencePort p1 = SteamPresencePortFactory.Create(time);
        await using ISteamPresencePort p2 = SteamPresencePortFactory.Create(time, diag);
        await using ISteamPresencePort p3 = SteamPresencePortFactory.Create(time, diag, proxyProvider);
        await using ISteamPresencePort p4 = SteamPresencePortFactory.Create(time, systemProxyProvider: proxyProvider);

        Assert.NotNull(p0);
        Assert.NotNull(p1);
        Assert.NotNull(p2);
        Assert.NotNull(p3);
        Assert.NotNull(p4);
    }

    [Fact]
    public void SteamHttpClientFactory_UsesExplicitSocketsHttpHandlerWithRequiredSettings()
    {
        var time = new FakeTimeProvider();
        var configuredProxy = new WebProxy("http://127.0.0.1:7890");

        using SocketsHttpHandler wsHandler = SteamHttpClientFactory.CreateSocketsHandler(
            HttpClientPurpose.CMWebSocket,
            systemProxyProvider: () => configuredProxy,
            timeProvider: time);

        Assert.IsType<SocketsHttpHandler>(wsHandler);
        Assert.False(wsHandler.UseCookies);
        Assert.Equal(TimeSpan.Zero, wsHandler.PooledConnectionLifetime);
        Assert.Equal(TimeSpan.FromSeconds(5), wsHandler.ConnectTimeout);
        Assert.True(wsHandler.UseProxy);
        Assert.IsType<DynamicWebProxy>(wsHandler.Proxy);
        Assert.Equal(SslProtocols.Tls12 | SslProtocols.Tls13, wsHandler.SslOptions.EnabledSslProtocols);
        Assert.NotNull(wsHandler.ConnectCallback);

        var target = new Uri("wss://cmp1-sea1.steamserver.net:443/cmsocket/");
        Assert.False(wsHandler.Proxy!.IsBypassed(target));
        Assert.Equal(new Uri("http://127.0.0.1:7890"), wsHandler.Proxy.GetProxy(target));

        using SocketsHttpHandler webApiHandler = SteamHttpClientFactory.CreateSocketsHandler(
            HttpClientPurpose.WebAPI,
            systemProxyProvider: () => null,
            timeProvider: time);

        Assert.IsType<SocketsHttpHandler>(webApiHandler);
        Assert.False(webApiHandler.UseCookies);
        Assert.Equal(TimeSpan.FromMinutes(2), webApiHandler.PooledConnectionLifetime);
        Assert.Equal(TimeSpan.FromSeconds(5), webApiHandler.ConnectTimeout);
        Assert.True(webApiHandler.Proxy!.IsBypassed(new Uri("https://api.steampowered.com/")));
    }

    [Fact]
    public void DynamicWebProxy_ReflectsLiveChangesAndHandlesProviderExceptionsGracefully()
    {
        IWebProxy? activeProxy = null;
        var dynamicProxy = new DynamicWebProxy(() => activeProxy);
        var destination = new Uri("https://api.steampowered.com/ISteamDirectory/GetCMListForConnect/v1/");

        // Direct (e.g. TUN VPN / no Wi-Fi proxy)
        Assert.True(dynamicProxy.IsBypassed(destination));
        Assert.Null(dynamicProxy.GetProxy(destination));

        // Switch dynamically to Wi-Fi / VPN HTTP proxy
        activeProxy = new WebProxy("http://127.0.0.1:7890");
        Assert.False(dynamicProxy.IsBypassed(destination));
        Assert.Equal(new Uri("http://127.0.0.1:7890"), dynamicProxy.GetProxy(destination));

        // Switch dynamically to a different proxy
        activeProxy = new WebProxy("http://10.0.0.2:8080");
        Assert.Equal(new Uri("http://10.0.0.2:8080"), dynamicProxy.GetProxy(destination));

        // Faulting provider degrades safely to direct instead of crashing
        var faultyProxy = new DynamicWebProxy(() => throw new InvalidOperationException("Proxy service unavailable"));
        Assert.True(faultyProxy.IsBypassed(destination));
        Assert.Null(faultyProxy.GetProxy(destination));

        // Malformed or unsupported scheme proxy URIs are rejected safely
        var invalidSchemeProxy = new DynamicWebProxy(() => new RawUriProxy(new Uri("file:///etc/passwd")));
        Assert.True(invalidSchemeProxy.IsBypassed(destination));
        Assert.Null(invalidSchemeProxy.GetProxy(destination));

        var relativeProxy = new DynamicWebProxy(() => new RawUriProxy(new Uri("/relative/proxy", UriKind.Relative)));
        Assert.True(relativeProxy.IsBypassed(destination));
        Assert.Null(relativeProxy.GetProxy(destination));
    }

    [Fact]
    public async Task TimeoutBoundaryCtsDisposal_NeverThrowsUnhandledObjectDisposedException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var v6 = IPAddress.Parse("2001:db8::1");
        var v4 = IPAddress.Parse("93.184.216.34");

        // Repeatedly race attempt completion against tiny real-time per-attempt timeouts (regression for P0-2 timer race).
        for (int i = 0; i < 40; i++)
        {
            using Stream stream = await HappyEyeballsConnector.ConnectResolvedAddressesAsync(
                [v6, v4],
                443,
                ct,
                endpointConnector: async (ep, attemptCt) =>
                {
                    if (ep.Address.Equals(v6))
                        await Task.Delay(1, attemptCt);
                    return new MemoryStream();
                },
                attemptDelay: TimeSpan.FromMilliseconds(1),
                perAttemptTimeout: TimeSpan.FromMilliseconds(2),
                timeProvider: TimeProvider.System);
            Assert.NotNull(stream);
        }
    }

    [Fact]
    public async Task SteamDiagnosticHttpHandler_WebApiEnforcesHard6SecondTimeoutOver100sClientTimeout()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero));
        var diag = new DiagnosticRingBuffer(time);
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var hangingInner = new DelegateHttpMessageHandler(async (_, innerCt) =>
        {
            requestStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, innerCt);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var diagnosticHandler = new SteamDiagnosticHttpHandler(
            hangingInner,
            HttpClientPurpose.WebAPI,
            time,
            diag,
            proxy: new DynamicWebProxy(() => null));

        // Emulate SteamConfigurationWebAPIExtensions.GetHttpClientForWebAPI() overwriting Timeout to 100s!
        using var client = new HttpClient(diagnosticHandler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(100)
        };

        Task<HttpResponseMessage> pending = client.GetAsync(
            "https://api.steampowered.com/ISteamDirectory/GetCMListForConnect/v1/?cellid=0&token=secret_should_not_log",
            ct);

        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

        // At 5.9s the request must still be in flight.
        time.Advance(TimeSpan.FromMilliseconds(5900));
        await Task.Delay(20, ct);
        Assert.False(pending.IsCompleted);

        // At 6.1s the hard 6s DelegatingHandler ceiling fires despite HttpClient.Timeout == 100s!
        time.Advance(TimeSpan.FromMilliseconds(200));
        TaskCanceledException ex = await Assert.ThrowsAsync<TaskCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2), ct));
        Assert.IsType<TimeoutException>(ex.InnerException);

        var events = diag.Snapshot();
        Assert.Contains(events, e => e.EventCode == SteamConnectErrorCodes.ConnectTimeout);
        Assert.DoesNotContain(events, e => e.SanitizedMessage.Contains("secret_should_not_log", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SteamConnectErrorClassifier_AndDiagnosticHandler_ClassifyAllErrorCategoriesWithZeroPii()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        Assert.Equal(SteamConnectErrorCodes.DnsFailed,
            SteamConnectErrorClassifier.Classify(new HttpRequestException(HttpRequestError.NameResolutionError), usedProxy: false));
        Assert.Equal(SteamConnectErrorCodes.DnsFailed,
            SteamConnectErrorClassifier.Classify(new SocketException((int)SocketError.HostNotFound), usedProxy: false));
        Assert.Equal(SteamConnectErrorCodes.TlsFailed,
            SteamConnectErrorClassifier.Classify(new AuthenticationException("cert expired"), usedProxy: false));
        Assert.Equal(SteamConnectErrorCodes.TlsFailed,
            SteamConnectErrorClassifier.Classify(new HttpRequestException(HttpRequestError.SecureConnectionError), usedProxy: true));
        Assert.Equal(SteamConnectErrorCodes.ProxyFailed,
            SteamConnectErrorClassifier.Classify(new HttpRequestException(HttpRequestError.ProxyTunnelError), usedProxy: true));
        Assert.Equal(SteamConnectErrorCodes.ProxyFailed,
            SteamConnectErrorClassifier.Classify(new HttpRequestException("407", null, HttpStatusCode.ProxyAuthenticationRequired), usedProxy: true));
        Assert.Equal(SteamConnectErrorCodes.ProxyFailed,
            SteamConnectErrorClassifier.Classify(new SocketException((int)SocketError.ConnectionRefused), usedProxy: true));
        Assert.Equal(SteamConnectErrorCodes.ConnectFailed,
            SteamConnectErrorClassifier.Classify(new SocketException((int)SocketError.ConnectionRefused), usedProxy: false));
        Assert.Equal(SteamConnectErrorCodes.ConnectTimeout,
            SteamConnectErrorClassifier.Classify(new TimeoutException("timed out"), usedProxy: false));
        Assert.Equal(SteamConnectErrorCodes.ConnectTimeout,
            SteamConnectErrorClassifier.Classify(new SocketException((int)SocketError.TimedOut), usedProxy: false));

        // Verify CMWebSocket DelegatingHandler records classified error into attempt context & DiagnosticRingBuffer with 0 PII.
        var time = new FakeTimeProvider();
        var diag = new DiagnosticRingBuffer(time);
        var attemptContext = new SteamConnectionAttemptContext();

        var tlsInner = new DelegateHttpMessageHandler((_, _) =>
            throw new HttpRequestException(
                HttpRequestError.SecureConnectionError,
                "TLS handshake failed for eyJhbGciOiJFZERTQSJ9.eyJzdWIiOiI3NjU2MTE5ODAxMjM0NTY3OCJ9.sig123456789",
                new AuthenticationException("RemoteCertificateChainErrors")));

        using var handler = new SteamDiagnosticHttpHandler(
            tlsInner,
            HttpClientPurpose.CMWebSocket,
            time,
            diag,
            proxy: new DynamicWebProxy(() => null),
            attemptContext: attemptContext);
        using var client = new HttpClient(handler, disposeHandler: true);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://cmp1-sea1.steamserver.net:443/cmsocket/", ct));

        Assert.Equal(SteamConnectErrorCodes.TlsFailed, attemptContext.BestErrorCode);
        var events = diag.Snapshot();
        var diagEvent = Assert.Single(events, e => e.EventCode == SteamConnectErrorCodes.TlsFailed);
        Assert.DoesNotContain("eyJ", diagEvent.SanitizedMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("76561198012345678", diagEvent.SanitizedMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WaipServerListProvider_DirectoryFailureAndTimeout_DegradeToMultiRegionFallbackAndPreserveBadDemotion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero));
        var diag = new DiagnosticRingBuffer(time);
        int loaderCalls = 0;

        var failingProvider = new WaipServerListProvider(
            time,
            diag,
            directoryConfigFactory: () => SteamConfiguration.Create(b => b.WithDirectoryFetch(false)),
            directoryLoader: (_, _) =>
            {
                loaderCalls++;
                throw new HttpRequestException(HttpRequestError.NameResolutionError);
            });

        // 1. Directory exception MUST NOT throw; returns multi-region WS + TCP fallback list.
        ServerRecord[] firstList = (await failingProvider.FetchServerListAsync(ct)).ToArray();
        Assert.Equal(1, loaderCalls);
        Assert.Contains(firstList, s => s.GetHost() == "cmp1-sea1.steamserver.net" && (s.ProtocolTypes & ProtocolTypes.WebSocket) != 0);
        Assert.Contains(firstList, s => s.GetHost() == "cmp2-sea1.steamserver.net" && (s.ProtocolTypes & ProtocolTypes.WebSocket) != 0);
        Assert.Contains(firstList, s => s.GetHost() == "cmp1-fra1.steamserver.net" && (s.ProtocolTypes & ProtocolTypes.WebSocket) != 0);
        Assert.Contains(firstList, s => s.GetHost() == "cmp1-iad1.steamserver.net" && (s.ProtocolTypes & ProtocolTypes.WebSocket) != 0);
        Assert.Contains(firstList, s => s.GetHost() == "ext1-sea1.steamserver.net" && (s.ProtocolTypes & ProtocolTypes.Tcp) != 0);
        Assert.Contains(firstList, s => s.GetHost() == "ext2-sea1.steamserver.net" && (s.ProtocolTypes & ProtocolTypes.Tcp) != 0);
        Assert.Contains(diag.Snapshot(), e => e.EventCode == "STEAM_DIR_FETCH_FAILED");

        // 2. Cooldown avoids hammering a dead directory during immediate retries.
        _ = await failingProvider.FetchServerListAsync(ct);
        Assert.Equal(1, loaderCalls);

        // 3. Marking first WS node Bad demotes it across subsequent FetchServerListAsync / SelectNextCandidateAsync calls!
        ServerRecord? firstWs = await failingProvider.SelectNextCandidateAsync(ProtocolTypes.WebSocket, ct: ct);
        Assert.NotNull(firstWs);
        Assert.Equal("cmp1-sea1.steamserver.net", firstWs.GetHost());

        failingProvider.MarkBad(firstWs);
        ServerRecord? secondWs = await failingProvider.SelectNextCandidateAsync(ProtocolTypes.WebSocket, ct: ct);
        Assert.NotNull(secondWs);
        Assert.Equal("cmp2-sea1.steamserver.net", secondWs.GetHost());

        // After MarkGood, cmp1-sea1 returns to head priority.
        failingProvider.MarkGood(firstWs);
        ServerRecord? restoredWs = await failingProvider.SelectNextCandidateAsync(ProtocolTypes.WebSocket, ct: ct);
        Assert.Equal("cmp1-sea1.steamserver.net", restoredWs?.GetHost());

        // 4. Directory hanging past 6s times out cleanly without throwing and returns fallback list.
        var hangStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeoutProvider = new WaipServerListProvider(
            time,
            diag,
            directoryConfigFactory: () => SteamConfiguration.Create(b => b.WithDirectoryFetch(false)),
            directoryLoader: async (_, loaderCt) =>
            {
                hangStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, loaderCt);
                return [];
            });

        Task<IEnumerable<ServerRecord>> pendingFetch = timeoutProvider.FetchServerListAsync(ct);
        await hangStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        time.Advance(TimeSpan.FromSeconds(6.1));

        ServerRecord[] timedOutFallback = (await pendingFetch.WaitAsync(TimeSpan.FromSeconds(2), ct)).ToArray();
        Assert.Equal(WaipServerListProvider.FallbackServers.Count, timedOutFallback.Length);
    }

    [Fact]
    public async Task WaipServerListProvider_CachesDirectoryFor30MinutesAndRefreshesAfterExpiry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero));
        int calls = 0;

        var provider = new WaipServerListProvider(
            time,
            diagnostics: null,
            directoryConfigFactory: () => SteamConfiguration.Create(b => b.WithDirectoryFetch(false)),
            directoryLoader: (_, _) =>
            {
                calls++;
                IReadOnlyCollection<ServerRecord> list =
                [
                    ServerRecord.CreateWebSocketServer($"cmp{calls}-tyo1.steamserver.net:443")
                ];
                return Task.FromResult(list);
            });

        ServerRecord[] first = (await provider.FetchServerListAsync(ct)).ToArray();
        Assert.Equal(1, calls);
        Assert.Equal("cmp1-tyo1.steamserver.net", first[0].GetHost());
        // Missing TCP entries should be automatically supplemented by built-in TCP fallbacks.
        Assert.Contains(first, s => (s.ProtocolTypes & ProtocolTypes.Tcp) != 0);

        // At 29 minutes: served from cache.
        time.Advance(TimeSpan.FromMinutes(29));
        ServerRecord[] cached = (await provider.FetchServerListAsync(ct)).ToArray();
        Assert.Equal(1, calls);
        Assert.Equal("cmp1-tyo1.steamserver.net", cached[0].GetHost());

        // At 31 minutes: refreshes from directory.
        time.Advance(TimeSpan.FromMinutes(2));
        ServerRecord[] refreshed = (await provider.FetchServerListAsync(ct)).ToArray();
        Assert.Equal(2, calls);
        Assert.Equal("cmp2-tyo1.steamserver.net", refreshed[0].GetHost());
    }

    [Fact]
    public async Task AuthConnectRetryCoordinator_RetriesThreeDistinctWsNodesThenFallsBackToTcp()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero));
        var diag = new DiagnosticRingBuffer(time);
        var serverListProvider = new WaipServerListProvider(
            time,
            diag,
            directoryConfigFactory: () => SteamConfiguration.Create(b => b.WithDirectoryFetch(false)),
            directoryLoader: (_, _) => Task.FromResult<IReadOnlyCollection<ServerRecord>>([]));

        var attemptContext = new SteamConnectionAttemptContext();
        var tried = new List<(string Host, ProtocolTypes Protocol)>();

        SteamKit2Adapter.EphemeralConnectResult result = await SteamKit2Adapter.AuthConnectRetryCoordinator.ConnectWithRetriesAsync(
            serverListProvider,
            attemptContext,
            time,
            diag,
            TimeSpan.FromSeconds(15),
            (candidate, _) =>
            {
                tried.Add((candidate.GetHost(), candidate.ProtocolTypes));
                if ((candidate.ProtocolTypes & ProtocolTypes.WebSocket) != 0)
                {
                    attemptContext.RecordFailure(SteamConnectErrorCodes.ConnectTimeout);
                    return Task.FromResult(false);
                }

                // 4th attempt (TCP fallback) succeeds!
                return Task.FromResult(true);
            },
            ct);

        Assert.True(result.Connected);
        Assert.Equal(4, result.AttemptsMade);
        Assert.True(result.UsedTcpFallback);
        Assert.Equal(4, tried.Count);

        // First 3 attempts must be 3 distinct WebSocket hosts; 4th must be TCP.
        Assert.All(tried.Take(3), t => Assert.Equal(ProtocolTypes.WebSocket, t.Protocol));
        Assert.Equal(3, tried.Take(3).Select(t => t.Host).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(ProtocolTypes.Tcp, tried[3].Protocol);
        Assert.Contains(diag.Snapshot(), e => e.EventCode == "STEAM_TCP_FALLBACK_ATTEMPT");
    }

    [Fact]
    public async Task AuthConnectRetryCoordinator_AllAttemptsFail_PropagatesSpecificClassifiedErrorCode()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero));
        var diag = new DiagnosticRingBuffer(time);
        var serverListProvider = new WaipServerListProvider(
            time,
            diag,
            directoryConfigFactory: () => SteamConfiguration.Create(b => b.WithDirectoryFetch(false)),
            directoryLoader: (_, _) => Task.FromResult<IReadOnlyCollection<ServerRecord>>([]));

        string[] specificCodes =
        [
            SteamConnectErrorCodes.ProxyFailed,
            SteamConnectErrorCodes.TlsFailed,
            SteamConnectErrorCodes.DnsFailed,
            SteamConnectErrorCodes.ConnectTimeout,
            SteamConnectErrorCodes.ConnectFailed
        ];

        foreach (string expectedCode in specificCodes)
        {
            var ctx = new SteamConnectionAttemptContext();
            SteamKit2Adapter.EphemeralConnectResult res = await SteamKit2Adapter.AuthConnectRetryCoordinator.ConnectWithRetriesAsync(
                serverListProvider,
                ctx,
                time,
                diag,
                TimeSpan.FromSeconds(15),
                (candidate, _) =>
                {
                    if ((candidate.ProtocolTypes & ProtocolTypes.WebSocket) != 0)
                        ctx.RecordFailure(expectedCode);
                    return Task.FromResult(false);
                },
                ct);

            Assert.False(res.Connected);
            Assert.Equal(4, res.AttemptsMade);
            Assert.True(res.UsedTcpFallback);
            Assert.Equal(expectedCode, res.ErrorCode);
        }
    }

    [Fact]
    public async Task SteamKit2Adapter_BeginQrAndCredentialAuth_PropagateGranularConnectErrorToUi()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero));
        var diag = new DiagnosticRingBuffer(time);

        // Supply WS-only server list via UpdateServerListAsync so no real external TCP sockets are opened during test.
        var serverListProvider = new WaipServerListProvider(
            time,
            diag,
            directoryConfigFactory: () => SteamConfiguration.Create(b => b.WithDirectoryFetch(false)),
            directoryLoader: (_, _) => Task.FromResult<IReadOnlyCollection<ServerRecord>>([]));
        await serverListProvider.UpdateServerListAsync(
        [
            ServerRecord.CreateWebSocketServer("ws1.invalid:443"),
            ServerRecord.CreateWebSocketServer("ws2.invalid:443"),
            ServerRecord.CreateWebSocketServer("ws3.invalid:443")
        ]);

        var proxy = new DynamicWebProxy(() => new WebProxy("http://127.0.0.1:7890"));
        await using var adapter = new SteamKit2Adapter(
            time,
            diag,
            systemProxyProvider: () => proxy,
            serverListProvider: serverListProvider,
            httpClientFactoryOverride: (purpose, attemptCtx) =>
            {
                var failingInner = new DelegateHttpMessageHandler((_, _) =>
                    throw new HttpRequestException(HttpRequestError.ProxyTunnelError, "Proxy refused tunnel"));
                return new HttpClient(
                    new SteamDiagnosticHttpHandler(failingInner, purpose, time, diag, proxy, attemptCtx),
                    disposeHandler: true);
            });

        // Verify SteamConfiguration enforces WithDirectoryFetch(false) and shared provider.
        SteamConfiguration builtConfig = adapter.CreateSteamConfiguration(
            new WaipMachineInfoProvider(new byte[20]),
            ProtocolTypes.WebSocket | ProtocolTypes.Tcp);
        Assert.False(builtConfig.AllowDirectoryFetch);
        Assert.Same(serverListProvider, builtConfig.ServerListProvider);
        Assert.Equal(TimeSpan.FromSeconds(5), builtConfig.ConnectionTimeout);

        // End-to-end QR auth failure surfaces STEAM_PROXY_FAILED (not generic STEAM_CONNECT_FAILED).
        var qrEvents = new List<AuthProgress>();
        await foreach (AuthProgress p in adapter.BeginQrAuthAsync("XiaomiPad", ct))
            qrEvents.Add(p);

        Assert.Equal(2, qrEvents.Count);
        Assert.IsType<AuthProgress.Connecting>(qrEvents[0]);
        var qrFailed = Assert.IsType<AuthProgress.Failed>(qrEvents[1]);
        Assert.Equal(SteamConnectErrorCodes.ProxyFailed, qrFailed.ErrorCode);

        // End-to-end Credential auth failure also surfaces STEAM_PROXY_FAILED and still zeroizes password buffer.
        char[] passwordBuf = "TopSecretPassword123".ToCharArray();
        var credEvents = new List<AuthProgress>();
        await foreach (AuthProgress p in adapter.BeginCredentialAuthAsync("alice", passwordBuf, "XiaomiPad", new NoOpResponder(), ct))
            credEvents.Add(p);

        Assert.Equal(2, credEvents.Count);
        Assert.IsType<AuthProgress.Connecting>(credEvents[0]);
        var credFailed = Assert.IsType<AuthProgress.Failed>(credEvents[1]);
        Assert.Equal(SteamConnectErrorCodes.ProxyFailed, credFailed.ErrorCode);
        Assert.All(passwordBuf, c => Assert.Equal('\0', c));
    }

    [Fact]
    public async Task HappyEyeballsConnector_InterleavesDualStackAndWinsIpv4WhenIpv6Blackholed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var v6First = IPAddress.Parse("2001:db8::1");
        var v6Second = IPAddress.Parse("2001:db8::2");
        var v4First = IPAddress.Parse("93.184.216.34");
        var v4Second = IPAddress.Parse("93.184.216.35");

        IPAddress[] interleaved = HappyEyeballsConnector.InterleaveAddresses([v6First, v6Second, v4First, v4Second]);
        Assert.Equal([v6First, v4First, v6Second, v4Second], interleaved);

        // Simulate IPv6 blackhole + fast IPv4: IPv4 must start after stagger delay, win, and cancel IPv6 attempt.
        var ipv6Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ipv6Cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempted = new ConcurrentQueue<IPAddress>();
        var fakeTime = new FakeTimeProvider();

        Task<Stream> connectTask = HappyEyeballsConnector.ConnectAsync(
            new DnsEndPoint("cmp1-sea1.steamserver.net", 443),
            ct,
            dnsResolver: (_, _) => Task.FromResult(new[] { v6First, v4First }),
            endpointConnector: async (ep, attemptCt) =>
            {
                attempted.Enqueue(ep.Address);
                if (ep.Address.Equals(v6First))
                {
                    ipv6Started.TrySetResult();
                    using CancellationTokenRegistration reg = attemptCt.Register(() => ipv6Cancelled.TrySetResult());
                    await Task.Delay(Timeout.InfiniteTimeSpan, attemptCt);
                }

                return new MemoryStream();
            },
            attemptDelay: TimeSpan.FromMilliseconds(250),
            perAttemptTimeout: TimeSpan.FromSeconds(4),
            timeProvider: fakeTime).AsTask();

        await ipv6Started.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        Assert.Single(attempted);
        Assert.False(connectTask.IsCompleted);

        // Advance stagger by 250ms -> IPv4 immediately launches and wins, cancelling blackholed IPv6!
        fakeTime.Advance(TimeSpan.FromMilliseconds(250));
        using Stream winner = await connectTask.WaitAsync(TimeSpan.FromSeconds(2), ct);
        Assert.NotNull(winner);
        await ipv6Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        Assert.Equal([v6First, v4First], attempted.ToArray());
    }

    [Fact]
    public async Task HappyEyeballsConnector_FastIpv6FailureStartsIpv4ImmediatelyAndLiteralIpSkipsDns()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var v6 = IPAddress.Parse("2001:db8::1");
        var v4 = IPAddress.Parse("93.184.216.34");
        var fakeTime = new FakeTimeProvider();

        // Fast IPv6 failure must trigger IPv4 IMMEDIATELY without advancing fakeTime!
        using Stream stream = await HappyEyeballsConnector.ConnectAsync(
            new DnsEndPoint("dual.example", 443),
            ct,
            dnsResolver: (_, _) => Task.FromResult(new[] { v6, v4 }),
            endpointConnector: (ep, _) => ep.Address.Equals(v6)
                ? ValueTask.FromException<Stream>(new SocketException((int)SocketError.NetworkUnreachable))
                : ValueTask.FromResult<Stream>(new MemoryStream()),
            attemptDelay: TimeSpan.FromSeconds(30),
            timeProvider: fakeTime);
        Assert.NotNull(stream);

        // Literal IP (e.g. proxy 127.0.0.1:7890) must skip DNS entirely and connect directly.
        bool dnsCalled = false;
        IPEndPoint? connectedEp = null;
        using Stream literalStream = await HappyEyeballsConnector.ConnectAsync(
            new DnsEndPoint("127.0.0.1", 7890),
            ct,
            dnsResolver: (_, _) =>
            {
                dnsCalled = true;
                return Task.FromResult(Array.Empty<IPAddress>());
            },
            endpointConnector: (ep, _) =>
            {
                connectedEp = ep;
                return ValueTask.FromResult<Stream>(new MemoryStream());
            });

        Assert.False(dnsCalled);
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 7890), connectedEp);
    }

    private sealed class RawUriProxy(Uri? returnedUri) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }
        public Uri? GetProxy(Uri destination) => returnedUri;
        public bool IsBypassed(Uri host) => false;
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private sealed class NoOpResponder : IAuthChallengeResponder
    {
        public Task<string?> RequestCodeAsync(AuthChallengeKind kind, string? maskedHint, bool previousIncorrect, CancellationToken ct)
            => Task.FromResult<string?>(null);

        public Task NotifyPushConfirmationRequiredAsync(CancellationToken ct)
            => Task.CompletedTask;
    }
}
