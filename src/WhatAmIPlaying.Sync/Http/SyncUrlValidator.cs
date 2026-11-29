namespace WhatAmIPlaying.Sync.Http;

using System.Net;
using System.Net.Sockets;

/// <summary>
/// Validation outcome for a remote synchronization endpoint URL.
/// </summary>
public sealed record EndpointValidationResult(
    bool IsValid,
    Uri? ValidatedUri,
    string? StatusCode,
    string? SanitizedErrorDetail
)
{
    public static EndpointValidationResult Ok(Uri uri) => new(true, uri, null, null);
    public static EndpointValidationResult Blocked(string detail) => new(false, null, "SSRF_BLOCKED", detail);
    public static EndpointValidationResult Invalid(string detail) => new(false, null, "INVALID_URL", detail);
}

/// <summary>
/// Strict HTTPS + SSRF URL and IP address validator ([P0-5], [P1-9]).
/// Blocks non-HTTPS schemes, embedded URL credentials, loopback, link-local/cloud metadata
/// (including AWS IPv6 IMDS <c>fd00:ec2::254</c>), multicast, broadcast, and private/CGNAT ranges
/// unless explicitly opted in via <c>allowPrivateLanNas</c>.
/// </summary>
public static class SyncUrlValidator
{
    // AWS EC2 IPv6 Instance Metadata Service (fd00:ec2::254) — unconditionally blocked even when allowPrivateLanNas == true.
    private static readonly byte[] AwsIpv6ImdsBytes = IPAddress.Parse("fd00:ec2::254").GetAddressBytes();

    public static EndpointValidationResult ValidateEndpoint(string? rawUrl, bool allowPrivateLanNas)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return EndpointValidationResult.Invalid("Sync endpoint URL cannot be empty.");

        string trimmed = rawUrl.Trim();
        // On Unix (Linux/Android), Uri.TryCreate treats rooted paths like "/relative/path" as implicit file:// URIs,
        // and on Windows/Unix UNC paths ("//host/path") also become implicit file:// URIs.
        // Reject any implicit file URI lacking an explicit "file:" scheme as INVALID_URL across all OSes.
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
            || (uri.IsFile && !trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase)))
            return EndpointValidationResult.Invalid("Sync endpoint URL is not a valid absolute URI.");

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return EndpointValidationResult.Blocked("Only HTTPS sync endpoints are permitted.");

        if (!string.IsNullOrEmpty(uri.UserInfo) || AuthorityContainsAtSign(trimmed))
            return EndpointValidationResult.Blocked("Embedded URL credentials are not permitted.");

        if (string.IsNullOrWhiteSpace(uri.Host) || uri.Port is < 1 or > 65535)
            return EndpointValidationResult.Invalid("Sync endpoint URL must specify a valid host and port.");

        string host = uri.DnsSafeHost;
        string trimmedHost = host.Trim();
        string normalizedHost = trimmedHost.TrimEnd('.');
        if (string.IsNullOrEmpty(normalizedHost) || IsForbiddenHostName(normalizedHost))
            return EndpointValidationResult.Blocked("Target host is blocked by SSRF policy.");

        if (IPAddress.TryParse(normalizedHost, out IPAddress? literalIp))
        {
            if (trimmedHost.Length != normalizedHost.Length)
                return EndpointValidationResult.Blocked("Trailing-dot IP literals are blocked by SSRF policy.");

            if (IsForbiddenIp(literalIp, allowPrivateLanNas))
                return EndpointValidationResult.Blocked("Target IP address class is blocked by SSRF policy.");
        }

        return EndpointValidationResult.Ok(uri);
    }

    public static bool TryValidateEndpoint(
        string? rawUrl,
        bool allowPrivateLanNas,
        out Uri? validatedUri,
        out string? errorCode,
        out string? sanitizedErrorDetail)
    {
        EndpointValidationResult result = ValidateEndpoint(rawUrl, allowPrivateLanNas);
        validatedUri = result.ValidatedUri;
        errorCode = result.StatusCode;
        sanitizedErrorDetail = result.SanitizedErrorDetail;
        return result.IsValid;
    }

    public static bool IsForbiddenHostName(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return true;

        string normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (normalized.Length == 0)
            return true;

        return normalized is "localhost"
               or "localhost.localdomain"
               or "ip6-localhost"
               or "ip6-loopback"
               or "metadata.google.internal"
               or "metadata.goog"
               or "instance-data"
               || normalized.EndsWith(".localhost", StringComparison.Ordinal);
    }

    /// <summary>
    /// Evaluates whether an IP address is forbidden under SSRF policy ([P1-9]).
    /// Unwraps IPv4-mapped IPv6 addresses, unconditionally blocks loopback, 0.0.0.0/8,
    /// link-local/cloud metadata (169.254.0.0/16, fe80::/10, fd00:ec2::254), multicast,
    /// broadcast/reserved, and blocks RFC1918/ULA/CGNAT unless <paramref name="allowPrivateLanNas"/> is true.
    /// </summary>
    public static bool IsForbiddenIp(IPAddress ip, bool allowPrivateLanNas)
    {
        ArgumentNullException.ThrowIfNull(ip);

        IPAddress normalized = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

        if (normalized.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            if (!normalized.TryWriteBytes(b, out int written) || written != 4)
                return true;

            return IsForbiddenIpv4(b, allowPrivateLanNas);
        }

        if (normalized.AddressFamily == AddressFamily.InterNetworkV6)
        {
            Span<byte> b = stackalloc byte[16];
            if (!normalized.TryWriteBytes(b, out int written) || written != 16)
                return true;

            return IsForbiddenIpv6(b, normalized, allowPrivateLanNas);
        }

        // Fail closed for any unknown address family.
        return true;
    }

    private static bool IsForbiddenIpv4(ReadOnlySpan<byte> b, bool allowPrivateLanNas)
    {
        byte b0 = b[0];
        byte b1 = b[1];

        // 0.0.0.0/8 (unspecified / "this network") — ALWAYS blocked
        if (b0 == 0)
            return true;

        // 127.0.0.0/8 (loopback) — ALWAYS blocked
        if (b0 == 127)
            return true;

        // 169.254.0.0/16 (link-local & AWS/GCP/Azure IMDS 169.254.169.254) — ALWAYS blocked
        if (b0 == 169 && b1 == 254)
            return true;

        // 224.0.0.0/4 (multicast: 224..239) — ALWAYS blocked
        if ((b0 & 0xF0) == 224)
            return true;

        // 240.0.0.0/4 (reserved + limited broadcast 255.255.255.255) — ALWAYS blocked
        if ((b0 & 0xF0) == 240)
            return true;

        if (!allowPrivateLanNas)
        {
            // 10.0.0.0/8 (RFC 1918)
            if (b0 == 10)
                return true;

            // 172.16.0.0/12 (RFC 1918)
            if (b0 == 172 && b1 is >= 16 and <= 31)
                return true;

            // 192.168.0.0/16 (RFC 1918)
            if (b0 == 192 && b1 == 168)
                return true;

            // 100.64.0.0/10 (RFC 6598 CGNAT)
            if (b0 == 100 && (b1 & 0xC0) == 64)
                return true;
        }

        return false;
    }

    private static bool IsForbiddenIpv6(ReadOnlySpan<byte> b, IPAddress addr, bool allowPrivateLanNas)
    {
        // :: (unspecified) — ALWAYS blocked
        if (IsAllZero(b))
            return true;

        // ::1 (loopback) — ALWAYS blocked
        if (IPAddress.IsLoopback(addr) || IsIpv6LoopbackBytes(b))
            return true;

        // fe80::/10 (link-local) — ALWAYS blocked
        if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80)
            return true;

        // fec0::/10 (deprecated site-local) — ALWAYS blocked
        if (b[0] == 0xFE && (b[1] & 0xC0) == 0xC0)
            return true;

        // ff00::/8 (multicast) — ALWAYS blocked
        if (b[0] == 0xFF)
            return true;

        // AWS IPv6 IMDS (fd00:ec2::254) — ALWAYS blocked even when allowPrivateLanNas == true ([P1-9]).
        // Byte-level comparison prevents %zone ScopeId bypass.
        if (b.SequenceEqual(AwsIpv6ImdsBytes))
            return true;

        // Deprecated IPv4-compatible IPv6 (::a.b.c.d) — unwrap and validate embedded IPv4
        if (IsAllZero(b[..12]))
            return IsForbiddenIpv4(b[12..16], allowPrivateLanNas);

        // Well-known NAT64 prefix (64:ff9b::/96) — unwrap and validate embedded IPv4
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B && IsAllZero(b[4..12]))
            return IsForbiddenIpv4(b[12..16], allowPrivateLanNas);

        // fc00::/7 (Unique Local Addresses / ULA) — blocked unless allowPrivateLanNas == true
        if ((b[0] & 0xFE) == 0xFC && !allowPrivateLanNas)
            return true;

        return false;
    }

    private static bool IsAllZero(ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != 0)
                return false;
        }

        return true;
    }

    private static bool IsIpv6LoopbackBytes(ReadOnlySpan<byte> b)
        => IsAllZero(b[..15]) && b[15] == 1;

    private static bool AuthorityContainsAtSign(string rawUrl)
    {
        int schemeSep = rawUrl.IndexOf("://", StringComparison.Ordinal);
        if (schemeSep < 0)
            return false;

        int authorityStart = schemeSep + 3;
        int authorityEnd = rawUrl.IndexOfAny(['/', '?', '#'], authorityStart);
        ReadOnlySpan<char> authority = authorityEnd < 0
            ? rawUrl.AsSpan(authorityStart)
            : rawUrl.AsSpan(authorityStart, authorityEnd - authorityStart);

        return authority.Contains('@');
    }
}
