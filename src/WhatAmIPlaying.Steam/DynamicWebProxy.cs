using System.Net;

namespace WhatAmIPlaying.Steam;

/// <summary>
/// Dynamic <see cref="IWebProxy"/> wrapper that evaluates an optional platform system proxy provider
/// on each request (e.g. Android <c>ConnectivityManager.DefaultProxy</c>) or falls back to
/// <see cref="HttpClient.DefaultProxy"/> when no custom provider is supplied.
/// </summary>
internal sealed class DynamicWebProxy : IWebProxy
{
    private readonly Func<IWebProxy?>? _systemProxyProvider;
    private ICredentials? _credentials;

    public DynamicWebProxy(Func<IWebProxy?>? systemProxyProvider = null)
    {
        _systemProxyProvider = systemProxyProvider;
    }

    public ICredentials? Credentials
    {
        get => ResolveProxy()?.Credentials ?? _credentials;
        set => _credentials = value;
    }

    public Uri? GetProxy(Uri destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        IWebProxy? proxy = ResolveProxy();
        if (proxy is null)
            return null;

        try
        {
            Uri? resolved = proxy.GetProxy(destination);
            return IsValidProxyUri(resolved, destination) ? resolved : null;
        }
        catch
        {
            return null;
        }
    }

    public bool IsBypassed(Uri host)
    {
        ArgumentNullException.ThrowIfNull(host);

        IWebProxy? proxy = ResolveProxy();
        if (proxy is null)
            return true;

        try
        {
            if (proxy.IsBypassed(host))
                return true;

            Uri? resolved = proxy.GetProxy(host);
            return !IsValidProxyUri(resolved, host);
        }
        catch
        {
            return true;
        }
    }

    internal static bool IsValidProxyUri(Uri? proxyUri, Uri destination)
    {
        if (proxyUri is null || !proxyUri.IsAbsoluteUri || proxyUri == destination)
            return false;

        if (string.IsNullOrWhiteSpace(proxyUri.Host) || proxyUri.Port is < 1 or > 65535)
            return false;

        return proxyUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || proxyUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || proxyUri.Scheme.Equals("socks4", StringComparison.OrdinalIgnoreCase)
            || proxyUri.Scheme.Equals("socks4a", StringComparison.OrdinalIgnoreCase)
            || proxyUri.Scheme.Equals("socks5", StringComparison.OrdinalIgnoreCase);
    }

    private IWebProxy? ResolveProxy()
    {
        if (_systemProxyProvider is not null)
        {
            try
            {
                return _systemProxyProvider();
            }
            catch
            {
                return null;
            }
        }

        return HttpClient.DefaultProxy;
    }
}
