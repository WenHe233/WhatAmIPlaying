namespace WhatAmIPlaying.Sync.Providers;

using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.Sync.Http;

/// <summary>
/// Hardened HTTPS WebDAV configuration sync provider ([P0-5], [P1-9]).
/// Enforces strict HTTPS, empty UserInfo, SSRF/DNS-rebinding protection, redirect refusal,
/// 1 MiB streaming body cap, and strictly per-request Basic Authorization headers.
/// </summary>
public sealed class WebDavSyncProvider : ISyncRemoteProvider
{
    private const string UserAgent = "WhatAmIPlaying-Sync/1.0";
    private readonly Func<bool, HttpClient> _httpClientFactory;

    public WebDavSyncProvider(Func<bool, HttpClient>? httpClientFactory = null)
    {
        _httpClientFactory = httpClientFactory ?? HardenedSyncHttpFactory.Create;
    }

    public async Task<RemoteConfigFetchResult> FetchAsync(
        SyncTargetConfig target,
        SyncSecret? authSecret,
        string fileName,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        if (!TryBuildTargetFileUri(target, fileName, out Uri? fileUri, out string? errCode, out string? errDetail))
            return new RemoteConfigFetchResult(false, false, null, null, errCode, errDetail);

        try
        {
            using HttpClient client = _httpClientFactory(target.AllowPrivateLanWebDav);
            using var request = new HttpRequestMessage(HttpMethod.Get, fileUri);
            ApplyPerRequestHeaders(request, target.WebDavUsername, authSecret?.SecretValue);

            using HttpResponseMessage response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (IsRedirectStatus(response.StatusCode))
            {
                return new RemoteConfigFetchResult(
                    false, false, null, null,
                    "SSRF_BLOCKED",
                    "HTTP redirects are disabled for WebDAV sync.");
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
                return new RemoteConfigFetchResult(true, false, null, null, "OK");

            if (!response.IsSuccessStatusCode)
            {
                return new RemoteConfigFetchResult(
                    false, false, null, null,
                    "HTTP_ERROR",
                    $"WebDAV GET failed with HTTP {(int)response.StatusCode}.");
            }

            string body = await HardenedSyncHttpFactory
                .ReadResponseStringBoundedAsync(response, ct: ct)
                .ConfigureAwait(false);
            string? etag = response.Headers.ETag?.Tag;

            return new RemoteConfigFetchResult(true, true, body, etag, "OK");
        }
        catch (Exception ex) when (FindSsrfException(ex) is { } ssrf)
        {
            return new RemoteConfigFetchResult(false, false, null, null, "SSRF_BLOCKED", LogSanitizer.ScrubForExport(ssrf.Message));
        }
        catch (ResponseSizeLimitExceededException)
        {
            return new RemoteConfigFetchResult(false, false, null, null, "HTTP_ERROR", "Remote WebDAV file exceeded 1 MiB size cap.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new RemoteConfigFetchResult(false, false, null, null, "HTTP_ERROR", LogSanitizer.ScrubForExport(ex.Message));
        }
    }

    public async Task<RemoteConfigPushResult> PushAsync(
        SyncTargetConfig target,
        SyncSecret? authSecret,
        string fileName,
        string payloadJson,
        string? expectedEtag,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(payloadJson);

        if (!TryBuildTargetFileUri(target, fileName, out Uri? fileUri, out string? errCode, out string? errDetail))
            return new RemoteConfigPushResult(false, null, null, errCode, errDetail);

        try
        {
            using HttpClient client = _httpClientFactory(target.AllowPrivateLanWebDav);
            using var request = new HttpRequestMessage(HttpMethod.Put, fileUri)
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
            };
            ApplyPerRequestHeaders(request, target.WebDavUsername, authSecret?.SecretValue);

            if (IsStrongQuotedEtag(expectedEtag))
                request.Headers.TryAddWithoutValidation("If-Match", expectedEtag);

            using HttpResponseMessage response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (IsRedirectStatus(response.StatusCode))
            {
                return new RemoteConfigPushResult(
                    false, null, null,
                    "SSRF_BLOCKED",
                    "HTTP redirects are disabled for WebDAV sync.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new RemoteConfigPushResult(
                    false, null, null,
                    "HTTP_ERROR",
                    $"WebDAV PUT failed with HTTP {(int)response.StatusCode}.");
            }

            string? newEtag = response.Headers.ETag?.Tag;
            return new RemoteConfigPushResult(true, newEtag, null, "OK");
        }
        catch (Exception ex) when (FindSsrfException(ex) is { } ssrf)
        {
            return new RemoteConfigPushResult(false, null, null, "SSRF_BLOCKED", LogSanitizer.ScrubForExport(ssrf.Message));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new RemoteConfigPushResult(false, null, null, "HTTP_ERROR", LogSanitizer.ScrubForExport(ex.Message));
        }
    }

    public async Task<SyncOperationResult> TestConnectionAsync(
        SyncTargetConfig target,
        SyncSecret? authSecret,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);

        EndpointValidationResult validation = SyncUrlValidator.ValidateEndpoint(
            target.WebDavEndpointUrl,
            target.AllowPrivateLanWebDav);
        if (!validation.IsValid || validation.ValidatedUri is null)
        {
            return new SyncOperationResult(
                false,
                validation.StatusCode ?? "SSRF_BLOCKED",
                0, 0, 0,
                validation.SanitizedErrorDetail);
        }

        Uri probeUri = BuildProbeDirectoryUri(validation.ValidatedUri);

        try
        {
            using HttpClient client = _httpClientFactory(target.AllowPrivateLanWebDav);

            HttpStatusCode status = await SendProbeAsync(client, HttpMethod.Options, probeUri, target.WebDavUsername, authSecret?.SecretValue, ct)
                .ConfigureAwait(false);

            if (status is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
            {
                status = await SendProbeAsync(client, HttpMethod.Head, probeUri, target.WebDavUsername, authSecret?.SecretValue, ct)
                    .ConfigureAwait(false);
            }

            if (IsRedirectStatus(status))
                return new SyncOperationResult(false, "SSRF_BLOCKED", 0, 0, 0, "HTTP redirects are disabled for WebDAV sync.");

            if ((int)status is >= 200 and <= 299)
                return new SyncOperationResult(true, "OK", 0, 0, 0);

            return new SyncOperationResult(false, "HTTP_ERROR", 0, 0, 0, $"WebDAV probe returned HTTP {(int)status}.");
        }
        catch (Exception ex) when (FindSsrfException(ex) is { } ssrf)
        {
            return new SyncOperationResult(false, "SSRF_BLOCKED", 0, 0, 0, LogSanitizer.ScrubForExport(ssrf.Message));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new SyncOperationResult(false, "HTTP_ERROR", 0, 0, 0, LogSanitizer.ScrubForExport(ex.Message));
        }
    }

    internal static bool TryBuildTargetFileUri(
        SyncTargetConfig target,
        string fileName,
        out Uri? fileUri,
        out string? errorCode,
        out string? errorDetail)
    {
        fileUri = null;
        EndpointValidationResult validation = SyncUrlValidator.ValidateEndpoint(
            target.WebDavEndpointUrl,
            target.AllowPrivateLanWebDav);

        if (!validation.IsValid || validation.ValidatedUri is null)
        {
            errorCode = validation.StatusCode ?? "SSRF_BLOCKED";
            errorDetail = validation.SanitizedErrorDetail;
            return false;
        }

        Uri baseUri = validation.ValidatedUri;
        var builder = new UriBuilder(baseUri)
        {
            Query = string.Empty,
            Fragment = string.Empty
        };

        string path = builder.Path;
        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            int lastSlash = path.LastIndexOf('/');
            string parentDir = lastSlash >= 0 ? path[..(lastSlash + 1)] : "/";
            builder.Path = parentDir + fileName;
        }
        else
        {
            builder.Path = path.EndsWith('/') ? path + fileName : path + "/" + fileName;
        }

        EndpointValidationResult recheck = SyncUrlValidator.ValidateEndpoint(
            builder.Uri.AbsoluteUri,
            target.AllowPrivateLanWebDav);
        if (!recheck.IsValid || recheck.ValidatedUri is null)
        {
            errorCode = recheck.StatusCode ?? "SSRF_BLOCKED";
            errorDetail = recheck.SanitizedErrorDetail;
            return false;
        }

        fileUri = recheck.ValidatedUri;
        errorCode = null;
        errorDetail = null;
        return true;
    }

    private static Uri BuildProbeDirectoryUri(Uri validatedUri)
    {
        if (!validatedUri.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return validatedUri;

        var builder = new UriBuilder(validatedUri)
        {
            Query = string.Empty,
            Fragment = string.Empty
        };
        int lastSlash = builder.Path.LastIndexOf('/');
        builder.Path = lastSlash >= 0 ? builder.Path[..(lastSlash + 1)] : "/";
        return builder.Uri;
    }

    private static async Task<HttpStatusCode> SendProbeAsync(
        HttpClient client,
        HttpMethod method,
        Uri uri,
        string? username,
        string? password,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, uri);
        ApplyPerRequestHeaders(request, username, password);

        using HttpResponseMessage response = await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        return response.StatusCode;
    }

    private static void ApplyPerRequestHeaders(HttpRequestMessage request, string? username, string? password)
    {
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

        if (string.IsNullOrEmpty(username) && string.IsNullOrEmpty(password))
            return;

        string user = username ?? string.Empty;
        string pass = password ?? string.Empty;
        int byteCount = Encoding.UTF8.GetByteCount(user) + 1 + Encoding.UTF8.GetByteCount(pass);
        byte[] credBytes = new byte[byteCount];

        try
        {
            int pos = Encoding.UTF8.GetBytes(user, credBytes);
            credBytes[pos++] = (byte)':';
            Encoding.UTF8.GetBytes(pass, credBytes.AsSpan(pos));

            string encoded = Convert.ToBase64String(credBytes);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", encoded);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(credBytes);
        }
    }

    private static bool IsRedirectStatus(HttpStatusCode statusCode)
        => (int)statusCode is >= 300 and < 400;

    private static bool IsStrongQuotedEtag(string? etag)
        => !string.IsNullOrWhiteSpace(etag)
           && etag.Length >= 2
           && etag[0] == '"'
           && etag[^1] == '"';

    private static SyncSsrfBlockedException? FindSsrfException(Exception ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is SyncSsrfBlockedException ssrf)
                return ssrf;

            if (cur is AggregateException agg)
            {
                foreach (Exception inner in agg.InnerExceptions)
                {
                    if (FindSsrfException(inner) is { } found)
                        return found;
                }
            }
        }

        return null;
    }
}
