namespace WhatAmIPlaying.Sync.Providers;

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.Sync.Http;

/// <summary>
/// Hardened GitHub Secret Gist configuration sync provider ([P0-3], [P0-5], [P1-6], [P1-9]).
/// Always connects to <c>https://api.github.com</c> with private LAN disabled, redirects disabled,
/// per-request Bearer PAT auth, 1 MiB response cap, and source-generated <see cref="WaipSyncJsonContext"/>.
/// </summary>
public sealed partial class GitHubGistSyncProvider : ISyncRemoteProvider
{
    public const string ApiBaseUrl = "https://api.github.com/gists";
    private const string UserAgent = "WhatAmIPlaying-Sync/1.0";
    private const string GitHubApiVersion = "2022-11-28";
    private const string GistDescription = "WhatAmIPlaying synced configuration";

    private readonly Func<bool, HttpClient> _httpClientFactory;

    public GitHubGistSyncProvider(Func<bool, HttpClient>? httpClientFactory = null)
    {
        _httpClientFactory = httpClientFactory ?? HardenedSyncHttpFactory.Create;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_-]{8,64}$", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 50)]
    private static partial Regex ValidGistIdRegex();

    public static bool IsValidGistId(string? gistId)
        => !string.IsNullOrWhiteSpace(gistId) && ValidGistIdRegex().IsMatch(gistId.Trim());

    public async Task<RemoteConfigFetchResult> FetchAsync(
        SyncTargetConfig target,
        SyncSecret? authSecret,
        string fileName,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        if (string.IsNullOrWhiteSpace(authSecret?.SecretValue))
            return new RemoteConfigFetchResult(false, false, null, null, "AUTH_MISSING", "GitHub Gist token is not configured.");

        if (string.IsNullOrWhiteSpace(target.GitHubGistId))
            return new RemoteConfigFetchResult(true, false, null, null, "OK");

        string gistId = target.GitHubGistId.Trim();
        if (!IsValidGistId(gistId))
            return new RemoteConfigFetchResult(false, false, null, null, "INVALID_GIST_ID", "GitHub Gist ID contains invalid characters.");

        try
        {
            // GitHub API is public internet only — never allow private LAN targets.
            using HttpClient client = _httpClientFactory(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiBaseUrl}/{gistId}");
            ApplyPerRequestHeaders(request, authSecret.SecretValue);

            using HttpResponseMessage response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (IsRedirectStatus(response.StatusCode))
                return new RemoteConfigFetchResult(false, false, null, null, "SSRF_BLOCKED", "HTTP redirects are disabled for GitHub Gist sync.");

            if (response.StatusCode == HttpStatusCode.NotFound)
                return new RemoteConfigFetchResult(true, false, null, null, "OK");

            if (!response.IsSuccessStatusCode)
            {
                return new RemoteConfigFetchResult(
                    false, false, null, null,
                    "HTTP_ERROR",
                    $"GitHub Gist GET failed with HTTP {(int)response.StatusCode}.");
            }

            string body = await HardenedSyncHttpFactory
                .ReadResponseStringBoundedAsync(response, ct: ct)
                .ConfigureAwait(false);

            GistApiResponse? gist = JsonSerializer.Deserialize(body, WaipSyncJsonContext.Default.GistApiResponse);
            if (gist?.Files is null || !gist.Files.TryGetValue(fileName, out GistFileContent? file))
                return new RemoteConfigFetchResult(true, false, null, response.Headers.ETag?.Tag, "OK");

            if (file.Truncated == true)
            {
                return new RemoteConfigFetchResult(
                    false, false, null, null,
                    "HTTP_ERROR",
                    "Remote GitHub Gist file was truncated because it exceeded inline size limits.");
            }

            string? etag = response.Headers.ETag?.Tag ?? gist.UpdatedAt?.ToString("O");
            return new RemoteConfigFetchResult(true, true, file.Content ?? string.Empty, etag, "OK");
        }
        catch (Exception ex) when (FindSsrfException(ex) is { } ssrf)
        {
            return new RemoteConfigFetchResult(false, false, null, null, "SSRF_BLOCKED", LogSanitizer.ScrubForExport(ssrf.Message));
        }
        catch (ResponseSizeLimitExceededException)
        {
            return new RemoteConfigFetchResult(false, false, null, null, "HTTP_ERROR", "GitHub Gist API response exceeded 1 MiB size cap.");
        }
        catch (JsonException)
        {
            return new RemoteConfigFetchResult(false, false, null, null, "HTTP_ERROR", "GitHub Gist API returned malformed JSON.");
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

        if (string.IsNullOrWhiteSpace(authSecret?.SecretValue))
            return new RemoteConfigPushResult(false, null, null, "AUTH_MISSING", "GitHub Gist token is not configured.");

        bool isCreate = string.IsNullOrWhiteSpace(target.GitHubGistId);
        string? gistId = isCreate ? null : target.GitHubGistId!.Trim();
        if (!isCreate && !IsValidGistId(gistId))
            return new RemoteConfigPushResult(false, null, null, "INVALID_GIST_ID", "GitHub Gist ID contains invalid characters.");

        var payload = new GistPatchRequest(
            Files: new Dictionary<string, GistFileContent>(StringComparer.Ordinal)
            {
                [fileName] = new GistFileContent(payloadJson)
            },
            Description: isCreate ? GistDescription : null,
            IsPublic: isCreate ? false : null);

        string requestBody = JsonSerializer.Serialize(payload, WaipSyncJsonContext.Default.GistPatchRequest);
        HttpMethod method = isCreate ? HttpMethod.Post : HttpMethod.Patch;
        string url = isCreate ? ApiBaseUrl : $"{ApiBaseUrl}/{gistId}";

        try
        {
            using HttpClient client = _httpClientFactory(false);
            using var request = new HttpRequestMessage(method, url)
            {
                Content = new StringContent(requestBody, Encoding.UTF8, "application/json")
            };
            ApplyPerRequestHeaders(request, authSecret.SecretValue);

            using HttpResponseMessage response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (IsRedirectStatus(response.StatusCode))
                return new RemoteConfigPushResult(false, null, null, "SSRF_BLOCKED", "HTTP redirects are disabled for GitHub Gist sync.");

            if (!response.IsSuccessStatusCode)
            {
                return new RemoteConfigPushResult(
                    false, null, null,
                    "HTTP_ERROR",
                    $"GitHub Gist {(isCreate ? "POST" : "PATCH")} failed with HTTP {(int)response.StatusCode}.");
            }

            string responseText = await HardenedSyncHttpFactory
                .ReadResponseStringBoundedAsync(response, ct: ct)
                .ConfigureAwait(false);

            GistApiResponse? parsed = string.IsNullOrWhiteSpace(responseText)
                ? null
                : JsonSerializer.Deserialize(responseText, WaipSyncJsonContext.Default.GistApiResponse);

            string? resolvedGistId = !string.IsNullOrWhiteSpace(parsed?.Id) ? parsed.Id : gistId;
            string? newEtag = response.Headers.ETag?.Tag ?? parsed?.UpdatedAt?.ToString("O");

            return new RemoteConfigPushResult(true, newEtag, resolvedGistId, "OK");
        }
        catch (Exception ex) when (FindSsrfException(ex) is { } ssrf)
        {
            return new RemoteConfigPushResult(false, null, null, "SSRF_BLOCKED", LogSanitizer.ScrubForExport(ssrf.Message));
        }
        catch (ResponseSizeLimitExceededException)
        {
            return new RemoteConfigPushResult(false, null, null, "HTTP_ERROR", "GitHub Gist API response exceeded 1 MiB size cap.");
        }
        catch (JsonException)
        {
            return new RemoteConfigPushResult(false, null, null, "HTTP_ERROR", "GitHub Gist API returned malformed JSON.");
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

        if (string.IsNullOrWhiteSpace(authSecret?.SecretValue))
            return new SyncOperationResult(false, "AUTH_MISSING", 0, 0, 0, "GitHub Gist token is not configured.");

        string url;
        if (!string.IsNullOrWhiteSpace(target.GitHubGistId))
        {
            string gistId = target.GitHubGistId.Trim();
            if (!IsValidGistId(gistId))
                return new SyncOperationResult(false, "INVALID_GIST_ID", 0, 0, 0, "GitHub Gist ID contains invalid characters.");
            url = $"{ApiBaseUrl}/{gistId}";
        }
        else
        {
            url = $"{ApiBaseUrl}?per_page=1";
        }

        try
        {
            using HttpClient client = _httpClientFactory(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyPerRequestHeaders(request, authSecret.SecretValue);

            using HttpResponseMessage response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (IsRedirectStatus(response.StatusCode))
                return new SyncOperationResult(false, "SSRF_BLOCKED", 0, 0, 0, "HTTP redirects are disabled for GitHub Gist sync.");

            if (response.IsSuccessStatusCode)
                return new SyncOperationResult(true, "OK", 0, 0, 0);

            return new SyncOperationResult(false, "HTTP_ERROR", 0, 0, 0, $"GitHub Gist probe returned HTTP {(int)response.StatusCode}.");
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

    private static void ApplyPerRequestHeaders(HttpRequestMessage request, string pat)
    {
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", GitHubApiVersion);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pat.Trim());
    }

    private static bool IsRedirectStatus(HttpStatusCode statusCode)
        => (int)statusCode is >= 300 and < 400;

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
