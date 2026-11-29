using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using SteamKit2;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Sanitization;

namespace WhatAmIPlaying.Steam;

/// <summary>
/// Canonical sanitized Steam transport diagnostic &amp; auth error codes.
/// </summary>
internal static class SteamConnectErrorCodes
{
    public const string DnsFailed = "STEAM_DNS_FAILED";
    public const string TlsFailed = "STEAM_TLS_FAILED";
    public const string ProxyFailed = "STEAM_PROXY_FAILED";
    public const string ConnectTimeout = "STEAM_CONNECT_TIMEOUT";
    public const string ConnectFailed = "STEAM_CONNECT_FAILED";
}

/// <summary>
/// Classifies low-level network/TLS/proxy/DNS exceptions into strictly sanitized Steam diagnostic error codes.
/// </summary>
internal static class SteamConnectErrorClassifier
{
    public static string Classify(Exception exception, bool usedProxy)
    {
        ArgumentNullException.ThrowIfNull(exception);

        string best = SteamConnectErrorCodes.ConnectFailed;
        int bestPriority = 0;

        Inspect(exception, usedProxy, ref best, ref bestPriority);
        return best;
    }

    public static string ClassifyHttpStatus(HttpStatusCode statusCode, bool usedProxy)
    {
        if (statusCode == HttpStatusCode.ProxyAuthenticationRequired)
            return SteamConnectErrorCodes.ProxyFailed;

        if (usedProxy && statusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
            return SteamConnectErrorCodes.ProxyFailed;

        if (statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout)
            return SteamConnectErrorCodes.ConnectTimeout;

        return SteamConnectErrorCodes.ConnectFailed;
    }

    public static int GetPriority(string? errorCode) => errorCode switch
    {
        SteamConnectErrorCodes.ProxyFailed => 40,
        SteamConnectErrorCodes.TlsFailed => 40,
        SteamConnectErrorCodes.DnsFailed => 40,
        SteamConnectErrorCodes.ConnectTimeout => 30,
        SteamConnectErrorCodes.ConnectFailed => 10,
        _ => 0
    };

    private static void Inspect(Exception ex, bool usedProxy, ref string best, ref int bestPriority)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is AggregateException agg)
            {
                foreach (Exception inner in agg.InnerExceptions)
                    Inspect(inner, usedProxy, ref best, ref bestPriority);
                continue;
            }

            switch (cur)
            {
                case HttpRequestException httpEx:
                    if (httpEx.HttpRequestError == HttpRequestError.ProxyTunnelError
                        || httpEx.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
                    {
                        Update(SteamConnectErrorCodes.ProxyFailed, 45, ref best, ref bestPriority);
                    }
                    else if (httpEx.HttpRequestError == HttpRequestError.SecureConnectionError)
                    {
                        Update(SteamConnectErrorCodes.TlsFailed, 45, ref best, ref bestPriority);
                    }
                    else if (httpEx.HttpRequestError == HttpRequestError.NameResolutionError)
                    {
                        Update(SteamConnectErrorCodes.DnsFailed, 45, ref best, ref bestPriority);
                    }
                    else if (usedProxy && httpEx.HttpRequestError == HttpRequestError.ConnectionError)
                    {
                        Update(SteamConnectErrorCodes.ProxyFailed, 25, ref best, ref bestPriority);
                    }
                    break;

                case AuthenticationException:
                    Update(SteamConnectErrorCodes.TlsFailed, 45, ref best, ref bestPriority);
                    break;

                case SocketException sockEx:
                    if (sockEx.SocketErrorCode is SocketError.HostNotFound
                        or SocketError.TryAgain
                        or SocketError.NoData
                        or SocketError.NoRecovery)
                    {
                        Update(SteamConnectErrorCodes.DnsFailed, 45, ref best, ref bestPriority);
                    }
                    else if (sockEx.SocketErrorCode == SocketError.TimedOut)
                    {
                        Update(SteamConnectErrorCodes.ConnectTimeout, 30, ref best, ref bestPriority);
                    }
                    else if (usedProxy)
                    {
                        Update(SteamConnectErrorCodes.ProxyFailed, 25, ref best, ref bestPriority);
                    }
                    break;

                case TimeoutException:
                    Update(SteamConnectErrorCodes.ConnectTimeout, 30, ref best, ref bestPriority);
                    break;

                case OperationCanceledException:
                    Update(SteamConnectErrorCodes.ConnectTimeout, 20, ref best, ref bestPriority);
                    break;
            }
        }
    }

    private static void Update(string code, int priority, ref string best, ref int bestPriority)
    {
        if (priority > bestPriority)
        {
            best = code;
            bestPriority = priority;
        }
    }
}

/// <summary>
/// Thread-safe per-attempt diagnostic context shared between <see cref="SteamDiagnosticHttpHandler"/>
/// and the Steam connection host so granular failure codes survive SteamKit2's internal exception swallowing.
/// </summary>
internal sealed class SteamConnectionAttemptContext
{
    private readonly Lock _lock = new();
    private string? _bestErrorCode;
    private int _userCancelled;

    public bool IsUserCancellationRequested
    {
        get => Volatile.Read(ref _userCancelled) != 0;
        set => Volatile.Write(ref _userCancelled, value ? 1 : 0);
    }

    public string? BestErrorCode
    {
        get
        {
            lock (_lock)
                return _bestErrorCode;
        }
    }

    public void RecordFailure(string errorCode)
    {
        if (string.IsNullOrEmpty(errorCode))
            return;

        lock (_lock)
        {
            if (SteamConnectErrorClassifier.GetPriority(errorCode) >= SteamConnectErrorClassifier.GetPriority(_bestErrorCode))
                _bestErrorCode = errorCode;
        }
    }

    public void Reset()
    {
        lock (_lock)
            _bestErrorCode = null;
    }

    public string ResolveFinalErrorCode(bool overallTimedOut)
    {
        lock (_lock)
        {
            if (SteamConnectErrorClassifier.GetPriority(_bestErrorCode) >= 40)
                return _bestErrorCode!;

            if (overallTimedOut || string.Equals(_bestErrorCode, SteamConnectErrorCodes.ConnectTimeout, StringComparison.Ordinal))
                return SteamConnectErrorCodes.ConnectTimeout;

            return _bestErrorCode ?? SteamConnectErrorCodes.ConnectFailed;
        }
    }
}

/// <summary>
/// Lightweight <see cref="DelegatingHandler"/> wrapping SteamKit2's <see cref="SocketsHttpHandler"/>.
/// Enforces a hard 6-second <see cref="CancellationTokenSource"/> ceiling on <see cref="HttpClientPurpose.WebAPI"/>
/// (countering SteamKit2's hardcoded 100s <c>HttpClient.Timeout</c> override) and records strictly sanitized
/// transport diagnostics without exposing PII, tokens, or URLs.
/// </summary>
internal sealed class SteamDiagnosticHttpHandler : DelegatingHandler
{
    private readonly HttpClientPurpose _purpose;
    private readonly TimeProvider _time;
    private readonly DiagnosticRingBuffer? _diagnostics;
    private readonly IWebProxy? _proxy;
    private readonly SteamConnectionAttemptContext? _attemptContext;
    private readonly TimeSpan _webApiTimeout;

    public SteamDiagnosticHttpHandler(
        HttpMessageHandler innerHandler,
        HttpClientPurpose purpose,
        TimeProvider timeProvider,
        DiagnosticRingBuffer? diagnostics = null,
        IWebProxy? proxy = null,
        SteamConnectionAttemptContext? attemptContext = null,
        TimeSpan? webApiTimeout = null)
        : base(innerHandler)
    {
        _purpose = purpose;
        _time = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _diagnostics = diagnostics;
        _proxy = proxy;
        _attemptContext = attemptContext;
        _webApiTimeout = webApiTimeout ?? SteamHttpClientFactory.DefaultWebApiTimeout;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        bool usedProxy = false;
        if (_proxy is not null && request.RequestUri is not null)
        {
            try
            {
                usedProxy = !_proxy.IsBypassed(request.RequestUri);
            }
            catch
            {
                usedProxy = false;
            }
        }

        CancellationTokenSource? webApiTimeoutCts = null;
        CancellationTokenSource? linkedCts = null;
        CancellationToken effectiveCt = cancellationToken;

        if (_purpose == HttpClientPurpose.WebAPI && _webApiTimeout > TimeSpan.Zero && _webApiTimeout != Timeout.InfiniteTimeSpan)
        {
            webApiTimeoutCts = new CancellationTokenSource(_webApiTimeout, _time);
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, webApiTimeoutCts.Token);
            effectiveCt = linkedCts.Token;
        }

        try
        {
            HttpResponseMessage response = await base.SendAsync(request, effectiveCt).ConfigureAwait(false);

            if (_purpose == HttpClientPurpose.CMWebSocket
                && response.StatusCode != HttpStatusCode.SwitchingProtocols
                && !response.IsSuccessStatusCode)
            {
                string statusCodeError = SteamConnectErrorClassifier.ClassifyHttpStatus(response.StatusCode, usedProxy);
                _attemptContext?.RecordFailure(statusCodeError);
                _diagnostics?.Record(
                    DiagnosticLevel.Warning,
                    "Steam",
                    statusCodeError,
                    $"Steam CM WebSocket handshake rejected (status={(int)response.StatusCode}, usedProxy={usedProxy}).");
            }
            else if (_purpose == HttpClientPurpose.WebAPI && response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
            {
                _diagnostics?.Record(
                    DiagnosticLevel.Warning,
                    "Steam",
                    SteamConnectErrorCodes.ProxyFailed,
                    $"Steam WebAPI request rejected by proxy (status={(int)response.StatusCode}).");
            }

            return response;
        }
        catch (OperationCanceledException) when (webApiTimeoutCts is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested)
        {
            _diagnostics?.Record(
                DiagnosticLevel.Warning,
                "Steam",
                SteamConnectErrorCodes.ConnectTimeout,
                $"Steam WebAPI request timed out after {_webApiTimeout.TotalSeconds:F1}s (usedProxy={usedProxy}).");
            throw new TaskCanceledException(
                $"Steam WebAPI request timed out after {_webApiTimeout.TotalSeconds:F1}s.",
                new TimeoutException());
        }
        catch (OperationCanceledException) when (_purpose == HttpClientPurpose.CMWebSocket)
        {
            if (_attemptContext?.IsUserCancellationRequested != true)
            {
                _attemptContext?.RecordFailure(SteamConnectErrorCodes.ConnectTimeout);
                _diagnostics?.Record(
                    DiagnosticLevel.Warning,
                    "Steam",
                    SteamConnectErrorCodes.ConnectTimeout,
                    $"Steam CM WebSocket connect timed out (usedProxy={usedProxy}).");
            }

            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            string classified = SteamConnectErrorClassifier.Classify(ex, usedProxy);
            if (_purpose == HttpClientPurpose.CMWebSocket)
            {
                _attemptContext?.RecordFailure(classified);
            }

            string detail = DescribeSanitizedException(ex);
            _diagnostics?.Record(
                DiagnosticLevel.Warning,
                "Steam",
                classified,
                $"Steam {_purpose} transport failed ({detail}, usedProxy={usedProxy}).");
            throw;
        }
        finally
        {
            linkedCts?.Dispose();
            webApiTimeoutCts?.Dispose();
        }
    }

    private static string DescribeSanitizedException(Exception ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is HttpRequestException httpEx && httpEx.HttpRequestError != HttpRequestError.Unknown)
                return $"{httpEx.GetType().Name}:{httpEx.HttpRequestError}";

            if (cur is SocketException sockEx)
                return $"{sockEx.GetType().Name}:{sockEx.SocketErrorCode}";

            if (cur is AuthenticationException)
                return cur.GetType().Name;
        }

        return ex.GetType().Name;
    }
}

/// <summary>
/// Builds explicit <see cref="SocketsHttpHandler"/>-backed <see cref="HttpClient"/> instances for SteamKit2,
/// bypassing Android's <c>AndroidMessageHandler</c> (which rejects <c>wss://</c> and cannot handle 101 Upgrade).
/// </summary>
internal static class SteamHttpClientFactory
{
    internal static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan DefaultWebApiTimeout = TimeSpan.FromSeconds(6);
    internal static readonly TimeSpan DefaultWebApiPooledConnectionLifetime = TimeSpan.FromMinutes(2);

    private static readonly ProductInfoHeaderValue SteamKitUserAgent = BuildUserAgent();

    public static SocketsHttpHandler CreateSocketsHandler(
        HttpClientPurpose purpose,
        Func<IWebProxy?>? systemProxyProvider = null,
        TimeProvider? timeProvider = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? endpointConnector = null)
    {
        TimeProvider time = timeProvider ?? TimeProvider.System;
        var dynamicProxy = new DynamicWebProxy(systemProxyProvider);

        return new SocketsHttpHandler
        {
            UseCookies = false,
            PooledConnectionLifetime = purpose == HttpClientPurpose.CMWebSocket
                ? TimeSpan.Zero
                : DefaultWebApiPooledConnectionLifetime,
            ConnectTimeout = DefaultConnectTimeout,
            UseProxy = true,
            Proxy = dynamicProxy,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            },
            ConnectCallback = (context, ct) => HappyEyeballsConnector.ConnectAsync(
                context.DnsEndPoint,
                ct,
                dnsResolver: dnsResolver,
                endpointConnector: endpointConnector,
                attemptDelay: HappyEyeballsConnector.DefaultAttemptDelay,
                perAttemptTimeout: HappyEyeballsConnector.DefaultPerAttemptTimeout,
                timeProvider: time)
        };
    }

    public static HttpClient Create(
        HttpClientPurpose purpose,
        TimeProvider timeProvider,
        DiagnosticRingBuffer? diagnostics = null,
        Func<IWebProxy?>? systemProxyProvider = null,
        SteamConnectionAttemptContext? attemptContext = null,
        TimeSpan? webApiTimeout = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? endpointConnector = null)
    {
        SocketsHttpHandler socketsHandler = CreateSocketsHandler(
            purpose,
            systemProxyProvider,
            timeProvider,
            dnsResolver,
            endpointConnector);

        var diagnosticHandler = new SteamDiagnosticHttpHandler(
            socketsHandler,
            purpose,
            timeProvider,
            diagnostics,
            socketsHandler.Proxy,
            attemptContext,
            webApiTimeout);

        var client = new HttpClient(diagnosticHandler, disposeHandler: true);
        client.DefaultRequestHeaders.UserAgent.Add(SteamKitUserAgent);
        return client;
    }

    private static ProductInfoHeaderValue BuildUserAgent()
    {
        string version = typeof(SteamConfiguration).Assembly.GetName().Version?.ToString(3) ?? "4.0.0";
        return new ProductInfoHeaderValue("SteamKit", version);
    }
}
