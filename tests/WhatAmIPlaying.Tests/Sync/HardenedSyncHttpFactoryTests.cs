namespace WhatAmIPlaying.Tests.Sync;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Time.Testing;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.Sync;
using WhatAmIPlaying.Sync.Http;
using Xunit;

public sealed class HardenedSyncHttpFactoryTests
{
    [Fact]
    public async Task ConnectWithHappyEyeballs_BypassesBlackholedIpv6AndWinsOnIpv4()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var v6 = IPAddress.Parse("2606:2800:220:1:248:1893:25c8:1946");
        var v4 = IPAddress.Parse("93.184.216.34");
        var fakeTime = new FakeTimeProvider();

        var ipv6Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ipv6Cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempted = new ConcurrentQueue<IPAddress>();

        Task<Stream> connectTask = HardenedSyncHttpFactory.ConnectWithHappyEyeballsAsync(
            [v6, v4],
            443,
            ct,
            endpointConnector: async (ep, attemptCt) =>
            {
                attempted.Enqueue(ep.Address);
                if (ep.Address.Equals(v6))
                {
                    ipv6Started.TrySetResult();
                    using CancellationTokenRegistration reg = attemptCt.Register(() => ipv6Cancelled.TrySetResult());
                    await Task.Delay(Timeout.InfiniteTimeSpan, attemptCt);
                }

                return new MemoryStream();
            },
            happyEyeballsDelay: TimeSpan.FromMilliseconds(250),
            perAddressTimeout: TimeSpan.FromSeconds(4),
            timeProvider: fakeTime).AsTask();

        await ipv6Started.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        Assert.False(connectTask.IsCompleted);

        fakeTime.Advance(TimeSpan.FromMilliseconds(250));
        using Stream winner = await connectTask.WaitAsync(TimeSpan.FromSeconds(2), ct);
        Assert.NotNull(winner);
        await ipv6Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        Assert.Equal([v6, v4], attempted.ToArray());
    }

    [Fact]
    public async Task ConnectWithHappyEyeballs_EnforcesPerIpSubTimeoutAcrossMultipleAddresses()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var ip1 = IPAddress.Parse("93.184.216.34");
        var ip2 = IPAddress.Parse("93.184.216.35");
        var fakeTime = new FakeTimeProvider();
        int startedCount = 0;
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<Stream> connectTask = HardenedSyncHttpFactory.ConnectWithHappyEyeballsAsync(
            [ip1, ip2],
            443,
            ct,
            endpointConnector: async (_, attemptCt) =>
            {
                if (Interlocked.Increment(ref startedCount) == 2)
                    bothStarted.TrySetResult();

                await Task.Delay(Timeout.InfiniteTimeSpan, attemptCt);
                return new MemoryStream();
            },
            happyEyeballsDelay: TimeSpan.FromMilliseconds(250),
            perAddressTimeout: TimeSpan.FromSeconds(4),
            timeProvider: fakeTime).AsTask();

        // Advance 250ms to start ip2.
        await Task.Delay(20, ct);
        fakeTime.Advance(TimeSpan.FromMilliseconds(250));
        await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

        // Advance 4.1s so both per-IP sub-timeouts expire (well below 10s total connect budget).
        fakeTime.Advance(TimeSpan.FromMilliseconds(4100));
        await Assert.ThrowsAsync<TimeoutException>(() => connectTask.WaitAsync(TimeSpan.FromSeconds(2), ct));
    }

    [Fact]
    public async Task CreateHandler_DirectDualStackWithForbiddenIp_BlocksBeforeOpeningAnySocket()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int connectCalls = 0;

        using SocketsHttpHandler handler = HardenedSyncHttpFactory.CreateHandlerInternal(
            allowPrivateLanNas: false,
            dnsResolver: (_, _) => Task.FromResult(new[]
            {
                IPAddress.Parse("93.184.216.34"),
                IPAddress.Parse("::ffff:192.168.1.10")
            }),
            systemProxyProvider: null,
            endpointConnector: (_, _) =>
            {
                Interlocked.Increment(ref connectCalls);
                return ValueTask.FromResult<Stream>(new MemoryStream());
            });

        using var client = new HttpClient(handler, disposeHandler: true);
        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync("https://dualstack-rebind.example/waip-config.json", ct));

        Assert.IsType<SyncSsrfBlockedException>(ex.InnerException);
        Assert.Equal(0, Volatile.Read(ref connectCalls));
    }

    [Theory]
    [InlineData("https://127.0.0.1/dav/waip-config.json", true)]
    [InlineData("https://127.0.0.1./dav/waip-config.json", true)]
    [InlineData("https://169.254.169.254./latest/meta-data/", true)]
    [InlineData("https://0.0.0.0./dav/waip-config.json", true)]
    [InlineData("https://192.168.1.10./dav/waip-config.json", true)]
    [InlineData("https://93.184.216.34./dav/waip-config.json", true)]
    [InlineData("https://[::1]/dav/waip-config.json", true)]
    [InlineData("https://[fd00:ec2::254]/latest/meta-data/", true)]
    [InlineData("https://169.254.169.254/latest/meta-data/", true)]
    [InlineData("https://localhost/dav/waip-config.json", true)]
    [InlineData("https://192.168.1.10/dav/waip-config.json", false)]
    [InlineData("http://dav.example.com/waip-config.json", true)]
    public async Task CreateHandler_WithLocalSystemProxy_StillBlocksForbiddenDestinationUrls(
        string forbiddenUrl,
        bool allowPrivateLanNas)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int proxyConnectCalls = 0;
        var localProxy = new WebProxy("http://127.0.0.1:7890");

        using SocketsHttpHandler handler = HardenedSyncHttpFactory.CreateHandlerInternal(
            allowPrivateLanNas: allowPrivateLanNas,
            dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }),
            systemProxyProvider: () => localProxy,
            endpointConnector: (_, _) =>
            {
                Interlocked.Increment(ref proxyConnectCalls);
                return ValueTask.FromResult<Stream>(new MemoryStream());
            });

        using var client = new HttpClient(handler, disposeHandler: true);
        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync(forbiddenUrl, ct));

        Assert.IsType<SyncSsrfBlockedException>(ex.InnerException);
        Assert.Equal(0, Volatile.Read(ref proxyConnectCalls));
    }

    [Theory]
    [InlineData("https://127.0.0.1./dav/waip-config.json")]
    [InlineData("https://169.254.169.254./latest/meta-data/")]
    [InlineData("https://0.0.0.0./dav/waip-config.json")]
    public async Task HardenedSyncHttpFactory_BlocksTrailingDotIpLiterals_InBothDirectAndProxyModes(string trailingDotUrl)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int directConnects = 0;

        // Direct mode (no proxy)
        using SocketsHttpHandler directInner = HardenedSyncHttpFactory.CreateHandlerInternal(
            allowPrivateLanNas: true,
            dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }),
            systemProxyProvider: null,
            endpointConnector: (_, _) =>
            {
                Interlocked.Increment(ref directConnects);
                return ValueTask.FromResult<Stream>(new MemoryStream());
            });
        using var directClient = new HttpClient(directInner, disposeHandler: true);
        HttpRequestException directEx = await Assert.ThrowsAsync<HttpRequestException>(
            () => directClient.GetAsync(trailingDotUrl, ct));
        Assert.IsType<SyncSsrfBlockedException>(directEx.InnerException);
        Assert.Equal(0, Volatile.Read(ref directConnects));

        // Public CreateHandler / Create in proxy mode
        var localProxy = new WebProxy("http://127.0.0.1:7890");
        using HttpMessageHandler publicHandler = HardenedSyncHttpFactory.CreateHandler(
            allowPrivateLanNas: true,
            systemProxyProvider: () => localProxy);
        using var proxyClient = new HttpClient(publicHandler, disposeHandler: true);
        HttpRequestException proxyEx = await Assert.ThrowsAsync<HttpRequestException>(
            () => proxyClient.GetAsync(trailingDotUrl, ct));
        Assert.IsType<SyncSsrfBlockedException>(proxyEx.InnerException);
    }

    [Fact]
    public async Task CreateHandler_PublicPipeline_BlocksConnectMethodMismatchedHostHeaderAndEmbeddedCreds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var localProxy = new WebProxy("http://127.0.0.1:7890");

        using HttpMessageHandler handler = HardenedSyncHttpFactory.CreateHandler(
            allowPrivateLanNas: false,
            systemProxyProvider: () => localProxy);
        using var client = new HttpClient(handler, disposeHandler: true);

        // 1. Direct HttpMethod.Connect must be rejected by SyncUrlEnforcingHandler
        using var connectReq = new HttpRequestMessage(HttpMethod.Connect, "https://api.github.com:443/");
        connectReq.Headers.Host = "api.github.com:443";
        HttpRequestException connectEx = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.SendAsync(connectReq, ct));
        Assert.IsType<SyncSsrfBlockedException>(connectEx.InnerException);

        // 2. Mismatched custom Host header must be rejected
        using var mismatchedHostReq = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/gists");
        mismatchedHostReq.Headers.Host = "169.254.169.254";
        HttpRequestException hostEx = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.SendAsync(mismatchedHostReq, ct));
        Assert.IsType<SyncSsrfBlockedException>(hostEx.InnerException);

        // 3. Embedded credentials must be rejected even through public CreateHandler + proxy
        HttpRequestException credEx = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync("https://alice:secret@dav.example.com/waip/", ct));
        Assert.IsType<SyncSsrfBlockedException>(credEx.InnerException);
    }

    [Fact]
    public void SyncDynamicWebProxy_RejectsMalformedAndUnsupportedProxyUris()
    {
        var destination = new Uri("https://api.github.com/gists");

        var relativeProxy = new SyncDynamicWebProxy(() => new StubRawProxy(new Uri("/relative", UriKind.Relative)));
        Assert.True(relativeProxy.IsBypassed(destination));
        Assert.Null(relativeProxy.GetProxy(destination));

        var fileProxy = new SyncDynamicWebProxy(() => new StubRawProxy(new Uri("file:///etc/passwd")));
        Assert.True(fileProxy.IsBypassed(destination));
        Assert.Null(fileProxy.GetProxy(destination));

        var selfEchoProxy = new SyncDynamicWebProxy(() => new StubRawProxy(destination));
        Assert.True(selfEchoProxy.IsBypassed(destination));
        Assert.Null(selfEchoProxy.GetProxy(destination));

        var validHttpProxy = new SyncDynamicWebProxy(() => new StubRawProxy(new Uri("http://127.0.0.1:7890")));
        Assert.False(validHttpProxy.IsBypassed(destination));
        Assert.Equal(new Uri("http://127.0.0.1:7890"), validHttpProxy.GetProxy(destination));

        var validSocksProxy = new SyncDynamicWebProxy(() => new StubRawProxy(new Uri("socks5://127.0.0.1:1080")));
        Assert.False(validSocksProxy.IsBypassed(destination));
        Assert.Equal(new Uri("socks5://127.0.0.1:1080"), validSocksProxy.GetProxy(destination));
    }

    [Fact]
    public async Task CreateHandler_WithLocalSystemProxy_AllowsConnectingToProxyForValidPublicHttpsTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        IPEndPoint? connectedProxyEndPoint = null;
        var localProxy = new WebProxy("http://127.0.0.1:7890");

        using SocketsHttpHandler handler = HardenedSyncHttpFactory.CreateHandlerInternal(
            allowPrivateLanNas: false,
            dnsResolver: (_, _) => throw new InvalidOperationException("Proxy IP literal should not invoke DNS"),
            systemProxyProvider: () => localProxy,
            endpointConnector: (ep, _) =>
            {
                connectedProxyEndPoint = ep;
                // Fail immediately with a non-SSRF sentinel exception after verifying ConnectCallback permitted the proxy endpoint.
                return ValueTask.FromException<Stream>(new SocketException((int)SocketError.ConnectionRefused));
            });

        Assert.True(handler.UseProxy);
        Assert.NotNull(handler.Proxy);

        using var client = new HttpClient(handler, disposeHandler: true);
        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync("https://api.github.com/gists", ct));

        Assert.IsNotType<SyncSsrfBlockedException>(ex);
        Assert.IsNotType<SyncSsrfBlockedException>(ex.InnerException);
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 7890), connectedProxyEndPoint);

        // Also verify HardenedSyncHttpFactory.Create with a local proxy still rejects embedded credentials before tunneling.
        using HttpClient proxyClient = HardenedSyncHttpFactory.Create(
            allowPrivateLanNas: false,
            systemProxyProvider: () => localProxy);
        HttpRequestException credEx = await Assert.ThrowsAsync<HttpRequestException>(
            () => proxyClient.GetAsync("https://alice:secret@dav.example.com/waip/", ct));
        Assert.IsType<SyncSsrfBlockedException>(credEx.InnerException);
    }

    [Fact]
    public async Task ConfigSyncService_WithOptionalSystemProxyProvider_ConstructsAndPreservesSsrfChecks()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string tempDir = Path.Combine(Path.GetTempPath(), $"waip-sync-proxy-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero));
            var store = new LocalConfigStore(tempDir, PlatformKind.Android, time);
            var creds = new StubCredentialStore();
            var diag = new DiagnosticRingBuffer(time);
            Func<IWebProxy?> proxyProvider = static () => new WebProxy("http://127.0.0.1:7890");

            // Verify both HardenedSyncHttpFactory overloads and ConfigSyncService constructor accept systemProxyProvider.
            using HttpClient proxyClient = HardenedSyncHttpFactory.Create(allowPrivateLanNas: false, systemProxyProvider: proxyProvider);
            Assert.NotNull(proxyClient);

            var service = new ConfigSyncService(
                store,
                creds,
                time,
                diag,
                systemProxyProvider: proxyProvider);

            SyncOperationResult blocked = await service.TestConnectionAsync(
                SyncTargetConfig.Empty with
                {
                    Provider = SyncProviderKind.WebDav,
                    WebDavEndpointUrl = "https://[fd00:ec2::254]/dav/",
                    AllowPrivateLanWebDav = true
                },
                authSecret: null,
                ct);

            Assert.False(blocked.Succeeded);
            Assert.Equal("SSRF_BLOCKED", blocked.StatusCode);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class StubRawProxy(Uri? returnedUri) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }
        public Uri? GetProxy(Uri destination) => returnedUri;
        public bool IsBypassed(Uri host) => false;
    }

    private sealed class StubCredentialStore : ISecureCredentialStore
    {
        public Task<CredentialReadResult<SteamCredentials>> ReadSteamCredentialsAsync(CancellationToken ct)
            => Task.FromResult(new CredentialReadResult<SteamCredentials>(CredentialReadStatus.NotFound, null));
        public Task WriteSteamCredentialsAsync(SteamCredentials credentials, CancellationToken ct) => Task.CompletedTask;
        public Task DeleteSteamCredentialsAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<CredentialReadResult<SyncSecret>> ReadSyncSecretAsync(SyncSecretKind kind, CancellationToken ct)
            => Task.FromResult(new CredentialReadResult<SyncSecret>(CredentialReadStatus.NotFound, null));
        public Task WriteSyncSecretAsync(SyncSecret secret, CancellationToken ct) => Task.CompletedTask;
        public Task DeleteSyncSecretAsync(SyncSecretKind kind, CancellationToken ct) => Task.CompletedTask;
    }
}
