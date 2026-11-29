using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Android.Content;
using Android.Net;

namespace WhatAmIPlaying.Android.Platform;

/// <summary>
/// Dynamically resolves the active Android system HTTP proxy for managed <see cref="SocketsHttpHandler"/> clients
/// (SteamKit2 WebSocket/WebAPI and ConfigSyncService):
/// 1. Prefers <see cref="ConnectivityManager.DefaultProxy"/> (<see cref="ProxyInfo"/> Host, Port, ExclusionList).
///    If a PAC URL is configured without a static host/port, falls back cleanly.
/// 2. Falls back to JVM system properties (<c>https.proxyHost</c>/<c>http.proxyHost</c> and ports).
/// 3. Returns <c>null</c> for direct connections and TUN-mode VPNs (kernel-routed with no HTTP proxy).
/// </summary>
public sealed class AndroidSystemProxyResolver
{
    private const long SnapshotCacheTtlMs = 500;
    private const int MaxCachedProxyEntries = 16;

    private readonly ConnectivityManager? _connectivityManager;
    private readonly Lock _cacheLock = new();
    private readonly Dictionary<ProxyCacheKey, WebProxy> _proxyInstanceCache = new();
    private long _lastSnapshotTickMs = long.MinValue;
    private IWebProxy? _lastSnapshotProxy;

    public AndroidSystemProxyResolver(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        Context appCtx = context.ApplicationContext ?? context;
        _connectivityManager = appCtx.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
    }

    public IWebProxy? ResolveCurrentProxy()
    {
        long nowMs = Environment.TickCount64;
        lock (_cacheLock)
        {
            if (_lastSnapshotTickMs != long.MinValue && nowMs - _lastSnapshotTickMs < SnapshotCacheTtlMs)
                return _lastSnapshotProxy;
        }

        IWebProxy? resolved = ResolveCurrentProxyUncached();

        lock (_cacheLock)
        {
            _lastSnapshotProxy = resolved;
            _lastSnapshotTickMs = Environment.TickCount64;
        }

        return resolved;
    }

    private IWebProxy? ResolveCurrentProxyUncached()
    {
        try
        {
            using ProxyInfo? defaultProxy = _connectivityManager?.DefaultProxy;
            if (defaultProxy is not null)
            {
                ProxyBuildOutcome outcome = TryBuildProxyFromProxyInfo(defaultProxy, out IWebProxy? resolved);
                if (outcome == ProxyBuildOutcome.Resolved)
                    return resolved;
                if (outcome == ProxyBuildOutcome.BypassAll)
                    return null;
            }
        }
        catch
        {
            // Fall through to Java system properties
        }

        try
        {
            return TryBuildProxyFromJavaProperties();
        }
        catch
        {
            return null;
        }
    }

    private ProxyBuildOutcome TryBuildProxyFromProxyInfo(ProxyInfo proxyInfo, out IWebProxy? proxy)
    {
        proxy = null;
        string? host = proxyInfo.Host?.Trim();
        int port = proxyInfo.Port;

        // PAC-only configs have PacFileUrl set and empty host / port <= 0 -> degrade to Java props or direct.
        if (string.IsNullOrWhiteSpace(host) || port is <= 0 or > 65535)
            return ProxyBuildOutcome.NotConfigured;

        string[]? exclusions = proxyInfo.GetExclusionList();
        if (ContainsGlobalBypassWildcard(exclusions))
            return ProxyBuildOutcome.BypassAll;

        proxy = GetOrBuildCachedWebProxy(host, port, exclusions);
        return proxy is not null ? ProxyBuildOutcome.Resolved : ProxyBuildOutcome.NotConfigured;
    }

    private IWebProxy? TryBuildProxyFromJavaProperties()
    {
        string? host = Java.Lang.JavaSystem.GetProperty("https.proxyHost")?.Trim();
        string? portRaw = Java.Lang.JavaSystem.GetProperty("https.proxyPort")?.Trim();

        if (string.IsNullOrWhiteSpace(host))
        {
            host = Java.Lang.JavaSystem.GetProperty("http.proxyHost")?.Trim();
            portRaw = Java.Lang.JavaSystem.GetProperty("http.proxyPort")?.Trim();
        }

        if (string.IsNullOrWhiteSpace(host)
            || !int.TryParse(portRaw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int port)
            || port is <= 0 or > 65535)
        {
            return null;
        }

        string? nonProxyHosts = Java.Lang.JavaSystem.GetProperty("http.nonProxyHosts");
        string[]? exclusions = string.IsNullOrWhiteSpace(nonProxyHosts)
            ? null
            : nonProxyHosts.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (ContainsGlobalBypassWildcard(exclusions))
            return null;

        return GetOrBuildCachedWebProxy(host, port, exclusions);
    }

    private WebProxy? GetOrBuildCachedWebProxy(string host, int port, string[]? exclusions)
    {
        string exclusionKey = BuildExclusionKey(exclusions);
        var cacheKey = new ProxyCacheKey(host, port, exclusionKey);

        lock (_cacheLock)
        {
            if (_proxyInstanceCache.TryGetValue(cacheKey, out WebProxy? cached))
                return cached;
        }

        System.Uri? proxyUri = TryBuildHttpProxyUri(host, port);
        if (proxyUri is null)
            return null;

        string[]? bypassList = ConvertExclusionPatternsToRegexes(exclusions);
        WebProxy built = bypassList is { Length: > 0 }
            ? new WebProxy(proxyUri, BypassOnLocal: true, bypassList)
            : new WebProxy(proxyUri, BypassOnLocal: true);

        lock (_cacheLock)
        {
            if (_proxyInstanceCache.Count >= MaxCachedProxyEntries)
                _proxyInstanceCache.Clear();
            _proxyInstanceCache[cacheKey] = built;
        }

        return built;
    }

    internal static System.Uri? TryBuildHttpProxyUri(string host, int port)
    {
        if (string.IsNullOrWhiteSpace(host) || port is <= 0 or > 65535)
            return null;

        string trimmedHost = host.Trim();
        foreach (char c in trimmedHost)
        {
            if (c is '/' or '\\' or '@' or '?' or '#' || char.IsWhiteSpace(c))
                return null;
        }

        try
        {
            var builder = new UriBuilder("http", trimmedHost, port);
            System.Uri uri = builder.Uri;
            if (!uri.IsAbsoluteUri
                || !string.Equals(uri.Scheme, System.Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || uri.Port != port
                || !string.IsNullOrEmpty(uri.UserInfo)
                || !string.Equals(uri.AbsolutePath, "/", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(uri.Host))
            {
                return null;
            }

            return uri;
        }
        catch
        {
            return null;
        }
    }

    private static bool ContainsGlobalBypassWildcard(string[]? exclusions)
    {
        if (exclusions is null || exclusions.Length == 0)
            return false;

        foreach (string raw in exclusions)
        {
            if (!string.IsNullOrWhiteSpace(raw) && string.Equals(raw.Trim(), "*", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static string BuildExclusionKey(string[]? exclusions)
    {
        if (exclusions is null || exclusions.Length == 0)
            return string.Empty;

        var sb = new StringBuilder();
        foreach (string raw in exclusions)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            if (sb.Length > 0)
                sb.Append('|');
            sb.Append(raw.Trim());
        }

        return sb.ToString();
    }

    private static string[]? ConvertExclusionPatternsToRegexes(string[]? exclusions)
    {
        if (exclusions is null || exclusions.Length == 0)
            return null;

        var regexes = new List<string>(exclusions.Length);
        foreach (string raw in exclusions)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            string pattern = raw.Trim();
            string? regex = TryConvertHostGlobToBypassRegex(pattern);
            if (regex is not null)
                regexes.Add(regex);
        }

        return regexes.Count > 0 ? regexes.ToArray() : null;
    }

    private static string? TryConvertHostGlobToBypassRegex(string pattern)
    {
        // Android ExclusionList entries use glob/suffix syntax (e.g., ".corp.local", "*.lan", "192.168.*").
        // Convert safely to a regex matching URI host so WebProxy never throws ArgumentException on raw '*'.
        var sb = new StringBuilder("^[a-zA-Z][a-zA-Z0-9+.-]*://");
        int start = 0;
        if (pattern[0] == '.')
        {
            sb.Append("([^/@:]+\\.)*");
            start = 1;
        }

        for (int i = start; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c == '*')
            {
                sb.Append("[^/@:]*");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        sb.Append("(:[0-9]+)?(/.*)?$");
        string candidate = sb.ToString();

        try
        {
            _ = new Regex(candidate, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return candidate;
        }
        catch
        {
            return null;
        }
    }

    private enum ProxyBuildOutcome
    {
        NotConfigured,
        Resolved,
        BypassAll
    }

    private readonly record struct ProxyCacheKey(string Host, int Port, string ExclusionKey);
}
