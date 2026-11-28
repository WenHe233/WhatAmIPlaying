namespace WhatAmIPlaying.Sync.Http;

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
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
/// using pure .NET 10 <see cref="SocketsHttpHandler"/> ([P0-5], [P1-9]).
/// </summary>
public static class HardenedSyncHttpFactory
{
    public const int MaxResponseBytes = 1_048_576; // 1 MiB hard cap
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);

    public static HttpClient Create(bool allowPrivateLanNas)
        => Create(allowPrivateLanNas, dnsResolver: null);

    public static HttpClient Create(
        bool allowPrivateLanNas,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver)
    {
        SocketsHttpHandler handler = CreateHandler(allowPrivateLanNas, dnsResolver);
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = DefaultTimeout
        };
    }

    public static SocketsHttpHandler CreateHandler(
        bool allowPrivateLanNas,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null)
    {
        Func<string, CancellationToken, Task<IPAddress[]>> resolver = dnsResolver ?? Dns.GetHostAddressesAsync;

        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = DefaultConnectTimeout,
            MaxResponseHeadersLength = 16,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            },
            ConnectCallback = async (context, ct) =>
            {
                string host = context.DnsEndPoint.Host;
                if (SyncUrlValidator.IsForbiddenHostName(host))
                    throw new SyncSsrfBlockedException("Blocked SSRF target hostname.");

                IPAddress[] addresses;
                if (IPAddress.TryParse(host, out IPAddress? literalIp))
                {
                    addresses = [literalIp];
                }
                else
                {
                    addresses = await resolver(host, ct).ConfigureAwait(false);
                }

                // [P1-9] Guard empty DNS result before touching sockets.
                if (addresses is null || addresses.Length == 0)
                    throw new HttpRequestException("DNS resolution returned no addresses for sync host.");

                // [P1-9] Validate EVERY resolved IP address BEFORE attempting any TCP connection.
                foreach (IPAddress ip in addresses)
                {
                    if (SyncUrlValidator.IsForbiddenIp(ip, allowPrivateLanNas))
                        throw new SyncSsrfBlockedException("Blocked SSRF target IP class.");
                }

                // [P1-9] Iterate resolved IPs using matching ip.AddressFamily (IPv4-only Android kernel safe).
                Exception? lastException = null;
                foreach (IPAddress ip in addresses)
                {
                    var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true
                    };
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(ip, context.DnsEndPoint.Port), ct).ConfigureAwait(false);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        socket.Dispose();
                        throw;
                    }
                    catch (Exception ex)
                    {
                        socket.Dispose();
                        lastException = ex;
                    }
                }

                throw lastException ?? new HttpRequestException("Failed to connect to any resolved sync endpoint address.");
            }
        };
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
}
