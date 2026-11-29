namespace WhatAmIPlaying.Tests.Sync;

using System.Net;
using System.Security.Authentication;
using System.Text;
using WhatAmIPlaying.Sync.Http;
using Xunit;

public sealed class SyncUrlValidatorTests
{
    [Theory]
    [InlineData("http://dav.example.com/waip/")]
    [InlineData("http://192.168.1.10/dav/")]
    [InlineData("ftp://dav.example.com/waip/")]
    [InlineData("file:///etc/passwd")]
    public void ValidateEndpoint_RejectsNonHttpsSchemes(string url)
    {
        EndpointValidationResult resFalse = SyncUrlValidator.ValidateEndpoint(url, allowPrivateLanNas: false);
        EndpointValidationResult resTrue = SyncUrlValidator.ValidateEndpoint(url, allowPrivateLanNas: true);

        Assert.False(resFalse.IsValid);
        Assert.Equal("SSRF_BLOCKED", resFalse.StatusCode);
        Assert.False(resTrue.IsValid);
        Assert.Equal("SSRF_BLOCKED", resTrue.StatusCode);
    }

    [Theory]
    [InlineData("https://alice:hunter2@dav.example.com/waip/")]
    [InlineData("https://user@dav.example.com/waip/")]
    [InlineData("https://:password@dav.example.com/waip/")]
    public void ValidateEndpoint_RejectsEmbeddedCredentials(string url)
    {
        EndpointValidationResult resFalse = SyncUrlValidator.ValidateEndpoint(url, allowPrivateLanNas: false);
        EndpointValidationResult resTrue = SyncUrlValidator.ValidateEndpoint(url, allowPrivateLanNas: true);

        Assert.False(resFalse.IsValid);
        Assert.Equal("SSRF_BLOCKED", resFalse.StatusCode);
        Assert.False(resTrue.IsValid);
        Assert.Equal("SSRF_BLOCKED", resTrue.StatusCode);
    }

    [Theory]
    [InlineData("https://localhost/dav/")]
    [InlineData("https://LOCALHOST./dav/")]
    [InlineData("https://sub.localhost/dav/")]
    [InlineData("https://localhost.localdomain/dav/")]
    [InlineData("https://ip6-localhost/dav/")]
    [InlineData("https://metadata.google.internal/computeMetadata/v1/")]
    [InlineData("https://metadata.goog/computeMetadata/v1/")]
    [InlineData("https://instance-data/latest/meta-data/")]
    [InlineData("https://127.0.0.1/dav/")]
    [InlineData("https://127.255.255.254/dav/")]
    [InlineData("https://[::1]/dav/")]
    [InlineData("https://0.0.0.0/dav/")]
    [InlineData("https://0.1.2.3/dav/")]
    [InlineData("https://[::]/dav/")]
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    [InlineData("https://169.254.1.1/dav/")]
    [InlineData("https://[fe80::1]/dav/")]
    [InlineData("https://[::ffff:127.0.0.1]/dav/")]
    [InlineData("https://[::ffff:169.254.169.254]/latest/meta-data/")]
    [InlineData("https://[fd00:ec2::254]/latest/meta-data/")] // AWS IPv6 IMDS MUST ALWAYS be blocked!
    [InlineData("https://224.0.0.1/dav/")]
    [InlineData("https://239.255.255.250/dav/")]
    [InlineData("https://255.255.255.255/dav/")]
    [InlineData("https://240.0.0.1/dav/")]
    [InlineData("https://[ff02::1]/dav/")]
    [InlineData("https://127.0.0.1./dav/")]
    [InlineData("https://169.254.169.254./latest/meta-data/")]
    [InlineData("https://0.0.0.0./dav/")]
    [InlineData("https://127.1./dav/")]
    [InlineData("https://192.168.1.10./dav/")]
    [InlineData("https://93.184.216.34./dav/")]
    public void ValidateEndpoint_AlwaysBlocksLoopbackImdsLinkLocalMulticastBroadcastAndAwsIpv6Imds(string url)
    {
        // Must remain blocked EVEN WHEN allowPrivateLanNas == true!
        EndpointValidationResult whenFalse = SyncUrlValidator.ValidateEndpoint(url, allowPrivateLanNas: false);
        EndpointValidationResult whenTrue = SyncUrlValidator.ValidateEndpoint(url, allowPrivateLanNas: true);

        Assert.False(whenFalse.IsValid);
        Assert.Equal("SSRF_BLOCKED", whenFalse.StatusCode);
        Assert.False(whenTrue.IsValid);
        Assert.Equal("SSRF_BLOCKED", whenTrue.StatusCode);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("169.254.169.254")]
    [InlineData("fe80::1")]
    [InlineData("fe80::1%12")]
    [InlineData("fec0::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("::127.0.0.1")]                // IPv4-compatible IPv6
    [InlineData("64:ff9b::169.254.169.254")]   // NAT64 wrapping IMDS
    [InlineData("64:ff9b::127.0.0.1")]         // NAT64 wrapping loopback
    [InlineData("fd00:ec2::254")]              // AWS IPv6 IMDS
    [InlineData("fd00:ec2::254%5")]            // AWS IPv6 IMDS with ScopeId zone bypass attempt
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("ff02::1")]
    public void IsForbiddenIp_UnconditionallyBlocksReservedAndImdsIpsEvenWithPrivateLanEnabled(string ipText)
    {
        IPAddress ip = IPAddress.Parse(ipText);
        Assert.True(SyncUrlValidator.IsForbiddenIp(ip, allowPrivateLanNas: false));
        Assert.True(SyncUrlValidator.IsForbiddenIp(ip, allowPrivateLanNas: true));
    }

    [Theory]
    [InlineData("192.168.1.10")]
    [InlineData("10.0.0.5")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.254")]
    [InlineData("100.64.0.1")]
    [InlineData("100.127.255.254")]
    [InlineData("::ffff:192.168.1.10")]
    [InlineData("::ffff:10.0.0.5")]
    [InlineData("::ffff:100.64.0.1")]
    [InlineData("64:ff9b::192.168.1.10")]
    [InlineData("fc00::1")]
    [InlineData("fd12:3456:789a::1")]
    public void IsForbiddenIp_GatesRfc1918CgnatAndUlaStrictlyOnAllowPrivateLanNas(string ipText)
    {
        IPAddress ip = IPAddress.Parse(ipText);
        Assert.True(SyncUrlValidator.IsForbiddenIp(ip, allowPrivateLanNas: false));
        Assert.False(SyncUrlValidator.IsForbiddenIp(ip, allowPrivateLanNas: true));
    }

    [Theory]
    [InlineData("https://192.168.1.10/dav/waip/")]
    [InlineData("https://10.0.0.5:8443/remote.php/dav/")]
    [InlineData("https://100.64.0.1/dav/")]
    [InlineData("https://[fd12:3456:789a::1]/dav/")]
    public void ValidateEndpoint_GatesPrivateLanAndCgnatUrlsStrictlyOnAllowPrivateLanNas(string url)
    {
        EndpointValidationResult blocked = SyncUrlValidator.ValidateEndpoint(url, allowPrivateLanNas: false);
        Assert.False(blocked.IsValid);
        Assert.Equal("SSRF_BLOCKED", blocked.StatusCode);

        EndpointValidationResult allowed = SyncUrlValidator.ValidateEndpoint(url, allowPrivateLanNas: true);
        Assert.True(allowed.IsValid);
        Assert.NotNull(allowed.ValidatedUri);
    }

    [Theory]
    [InlineData("https://api.github.com/gists")]
    [InlineData("https://dav.nextcloud.example/remote.php/dav/files/alice/")]
    [InlineData("https://93.184.216.34/dav/")]
    [InlineData("https://172.15.255.254/dav/")]   // just below 172.16.0.0/12
    [InlineData("https://172.32.0.1/dav/")]       // just above 172.31.255.255
    [InlineData("https://100.63.255.255/dav/")]   // just below 100.64.0.0/10
    [InlineData("https://100.128.0.1/dav/")]      // just above 100.127.255.255
    [InlineData("https://[2606:2800:220:1:248:1893:25c8:1946]/dav/")]
    public void ValidateEndpoint_AllowsPublicHttpsEndpoints(string url)
    {
        EndpointValidationResult res = SyncUrlValidator.ValidateEndpoint(url, allowPrivateLanNas: false);

        Assert.True(res.IsValid);
        Assert.NotNull(res.ValidatedUri);
        Assert.Null(res.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-valid-url")]
    [InlineData("/relative/path")]
    [InlineData("//example.com/dav/")]
    public void ValidateEndpoint_RejectsEmptyOrMalformedUrlsAsInvalid(string? rawUrl)
    {
        EndpointValidationResult res = SyncUrlValidator.ValidateEndpoint(rawUrl, allowPrivateLanNas: true);

        Assert.False(res.IsValid);
        Assert.Equal("INVALID_URL", res.StatusCode);
    }

    [Fact]
    public void HardenedSyncHttpFactory_ConfiguresNoRedirectsNoCookiesAndTls12Or13Only()
    {
        using HttpMessageHandler pipeline = HardenedSyncHttpFactory.CreateHandler(allowPrivateLanNas: false);
        DelegatingHandler delegating = Assert.IsAssignableFrom<DelegatingHandler>(pipeline);
        SocketsHttpHandler handler = Assert.IsType<SocketsHttpHandler>(delegating.InnerHandler);

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.Equal(SslProtocols.Tls12 | SslProtocols.Tls13, handler.SslOptions.EnabledSslProtocols);
        Assert.NotNull(handler.ConnectCallback);
    }

    [Fact]
    public async Task HardenedSyncHttpFactory_DnsRebindingCallback_BlocksForbiddenResolvedIpsBeforeConnect()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Mixed DNS answer containing a public IP AND AWS IPv6 IMDS -> MUST block even with allowPrivateLanNas == true!
        using HttpClient client = HardenedSyncHttpFactory.Create(
            allowPrivateLanNas: true,
            dnsResolver: (_, _) => Task.FromResult(new[]
            {
                IPAddress.Parse("93.184.216.34"),
                IPAddress.Parse("fd00:ec2::254")
            }));

        // SocketsHttpHandler wraps ConnectCallback exceptions inside HttpRequestException;
        // verify the InnerException is specifically SyncSsrfBlockedException.
        HttpRequestException rebindEx = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync("https://rebind.example/waip-config.json", ct));
        Assert.IsType<SyncSsrfBlockedException>(rebindEx.InnerException);

        // Empty DNS answer throws clean HttpRequestException (not IndexOutOfRangeException or SyncSsrfBlockedException).
        using HttpClient emptyDnsClient = HardenedSyncHttpFactory.Create(
            allowPrivateLanNas: false,
            dnsResolver: (_, _) => Task.FromResult(Array.Empty<IPAddress>()));

        HttpRequestException dnsEx = await Assert.ThrowsAsync<HttpRequestException>(
            () => emptyDnsClient.GetAsync("https://nxdomain.example/waip-config.json", ct));
        Assert.IsNotType<SyncSsrfBlockedException>(dnsEx);
        Assert.IsNotType<SyncSsrfBlockedException>(dnsEx.InnerException);
    }

    [Fact]
    public async Task HardenedSyncHttpFactory_BoundedResponseReader_EnforcesMaxBytesLimit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Exactly at limit passes.
        byte[] exactData = Encoding.UTF8.GetBytes(new string('a', 64));
        using (var exactStream = new MemoryStream(exactData))
        {
            byte[] read = await HardenedSyncHttpFactory.ReadStreamBoundedAsync(exactStream, maxBytes: 64, ct);
            Assert.Equal(exactData, read);
        }

        // One byte over limit throws ResponseSizeLimitExceededException.
        byte[] oversizeData = new byte[65];
        using (var overStream = new MemoryStream(oversizeData))
        {
            ResponseSizeLimitExceededException ex = await Assert.ThrowsAsync<ResponseSizeLimitExceededException>(
                () => HardenedSyncHttpFactory.ReadStreamBoundedAsync(overStream, maxBytes: 64, ct));
            Assert.Equal(64, ex.MaxBytes);
        }

        // Oversized Content-Length header fails fast before streaming.
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[128])
        };
        await Assert.ThrowsAsync<ResponseSizeLimitExceededException>(
            () => HardenedSyncHttpFactory.ReadResponseBytesBoundedAsync(response, maxBytes: 64, ct));
    }
}
