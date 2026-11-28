namespace WhatAmIPlaying.Windows;

using System.Net.Http.Headers;
using System.Text.Json;
using Velopack;
using Velopack.Logging;
using Velopack.Sources;
using WhatAmIPlaying.UI.Services;

/// <summary>
/// Strictly reflection-free, NativeAOT-clean GitHub Releases IUpdateSource for Velopack ([P0-3]).
/// Uses WaipWindowsJsonContext (source-generated STJ) so update checks NEVER fail under
/// JsonSerializerIsReflectionEnabledByDefault=false.
/// </summary>
internal sealed class WaipGithubUpdateSource : IUpdateSource
{
    private const int MaxApiResponseBytes = 512 * 1024;
    private readonly string _releasesApiUrl;
    private readonly HttpClient _http;
    private readonly Dictionary<string, string> _assetDownloadUrls = new(StringComparer.OrdinalIgnoreCase);

    public WaipGithubUpdateSource(string releasesApiUrl)
    {
        _releasesApiUrl = releasesApiUrl;
        _http = CreateHardenedGithubClient();
    }

    public async Task<VelopackAssetFeed> GetReleaseFeed(
        IVelopackLogger logger,
        string? appId,
        string channel,
        Guid? stagingId = null,
        VelopackAsset? latestLocalRelease = null)
    {
        IReadOnlyList<GithubReleaseDto> releases = await FetchReleasesAsync(CancellationToken.None).ConfigureAwait(false);
        string expectedFeedName = $"releases.{channel}.json";

        foreach (GithubReleaseDto rel in releases)
        {
            if (rel.Draft || rel.Prerelease || rel.Assets is null || rel.Assets.Count == 0)
                continue;

            GithubReleaseAssetDto? feedAsset = null;
            foreach (GithubReleaseAssetDto asset in rel.Assets)
            {
                if (!string.IsNullOrWhiteSpace(asset.Name) && !string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl))
                {
                    _assetDownloadUrls[asset.Name] = asset.BrowserDownloadUrl;
                    if (string.Equals(asset.Name, expectedFeedName, StringComparison.OrdinalIgnoreCase))
                        feedAsset = asset;
                }
            }

            if (feedAsset?.BrowserDownloadUrl is not null)
            {
                string feedJson = await DownloadBoundedStringAsync(feedAsset.BrowserDownloadUrl, CancellationToken.None).ConfigureAwait(false);
                return VelopackAssetFeed.FromJson(feedJson);
            }
        }

        return new VelopackAssetFeed();
    }

    public async Task DownloadReleaseEntry(
        IVelopackLogger logger,
        VelopackAsset releaseEntry,
        string localFile,
        Action<int> progress,
        CancellationToken cancelToken = default)
    {
        if (!_assetDownloadUrls.TryGetValue(releaseEntry.FileName, out string? url) || string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException($"Download URL for Velopack asset '{releaseEntry.FileName}' was not found in release feed.");

        using HttpResponseMessage resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancelToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long? totalLength = resp.Content.Headers.ContentLength;
        await using Stream src = await resp.Content.ReadAsStreamAsync(cancelToken).ConfigureAwait(false);
        await using var dst = new FileStream(localFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        byte[] buffer = new byte[81920];
        long copied = 0;
        int lastReportedPct = -1;
        while (true)
        {
            int read = await src.ReadAsync(buffer, cancelToken).ConfigureAwait(false);
            if (read == 0)
                break;

            await dst.WriteAsync(buffer.AsMemory(0, read), cancelToken).ConfigureAwait(false);
            copied += read;

            if (totalLength is > 0)
            {
                int pct = (int)Math.Clamp((copied * 100L) / totalLength.Value, 0, 100);
                if (pct != lastReportedPct)
                {
                    lastReportedPct = pct;
                    progress(pct);
                }
            }
        }

        progress(100);
    }

    /// <summary>
    /// Portable / non-installed GitHub Releases check using source-generated WaipWindowsJsonContext.
    /// </summary>
    public async Task<WindowsUpdateCheckResult> CheckLatestReleasePortableAsync(string currentVersion, bool isPortable, CancellationToken ct)
    {
        IReadOnlyList<GithubReleaseDto> releases = await FetchReleasesAsync(ct).ConfigureAwait(false);
        GithubReleaseDto? latest = null;
        foreach (GithubReleaseDto rel in releases)
        {
            if (!rel.Draft && !rel.Prerelease && !string.IsNullOrWhiteSpace(rel.TagName))
            {
                latest = rel;
                break;
            }
        }

        if (latest?.TagName is null)
        {
            return new WindowsUpdateCheckResult(
                UpdateAvailable: false,
                LatestVersion: currentVersion,
                Message: "No published GitHub releases found yet.",
                IsPortableBuild: isPortable);
        }

        string latestTag = latest.TagName.TrimStart('v', 'V');
        bool isNewer = IsVersionNewer(currentVersion, latestTag);
        string msg = isNewer
            ? (isPortable
                ? $"Update available: v{latestTag} (Portable build — download from GitHub Releases)."
                : $"Update available: v{latestTag}.")
            : $"Up to date (v{currentVersion}).";

        return new WindowsUpdateCheckResult(
            UpdateAvailable: isNewer,
            LatestVersion: latestTag,
            Message: msg,
            IsPortableBuild: isPortable);
    }

    private async Task<IReadOnlyList<GithubReleaseDto>> FetchReleasesAsync(CancellationToken ct)
    {
        string json = await DownloadBoundedStringAsync(_releasesApiUrl, ct).ConfigureAwait(false);
        IReadOnlyList<GithubReleaseDto>? parsed = JsonSerializer.Deserialize(
            json,
            WaipWindowsJsonContext.Default.IReadOnlyListGithubReleaseDto);
        return parsed ?? [];
    }

    private async Task<string> DownloadBoundedStringAsync(string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        if (resp.Content.Headers.ContentLength is > MaxApiResponseBytes)
            throw new InvalidDataException("GitHub API response exceeded 512 KiB safety cap.");

        await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream(8192);
        byte[] buf = new byte[8192];
        int total = 0;
        while (true)
        {
            int read = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (read == 0)
                break;
            total += read;
            if (total > MaxApiResponseBytes)
                throw new InvalidDataException("GitHub API response exceeded 512 KiB safety cap.");
            ms.Write(buf, 0, read);
        }

        return System.Text.Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static bool IsVersionNewer(string current, string candidate)
    {
        if (Version.TryParse(StripPreRelease(current), out Version? curVer)
            && Version.TryParse(StripPreRelease(candidate), out Version? candVer))
        {
            return candVer > curVer;
        }
        return !string.Equals(current, candidate, StringComparison.OrdinalIgnoreCase);
    }

    private static string StripPreRelease(string v)
    {
        int dash = v.IndexOf('-');
        return dash > 0 ? v[..dash] : v;
    }

    private static HttpClient CreateHardenedGithubClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 3,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("WhatAmIPlaying", WindowsPaths.AppVersion));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }
}
