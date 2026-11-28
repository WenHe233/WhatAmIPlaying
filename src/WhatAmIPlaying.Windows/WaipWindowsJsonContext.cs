namespace WhatAmIPlaying.Windows;

using System.Text.Json.Serialization;
using WhatAmIPlaying.Core.Domain;

/// <summary>
/// Response payload from LX Music Desktop local HTTP status API (http://127.0.0.1:23330/status).
/// </summary>
public sealed record LxMusicStatusDto(
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("singer")] string? Singer,
    [property: JsonPropertyName("albumName")] string? AlbumName
);

/// <summary>
/// AOT-clean GitHub Releases API DTOs for WaipGithubUpdateSource ([P0-3]).
/// </summary>
public sealed record GithubReleaseDto(
    [property: JsonPropertyName("tag_name")] string? TagName,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("draft")] bool Draft,
    [property: JsonPropertyName("prerelease")] bool Prerelease,
    [property: JsonPropertyName("html_url")] string? HtmlUrl,
    [property: JsonPropertyName("assets")] IReadOnlyList<GithubReleaseAssetDto>? Assets
);

public sealed record GithubReleaseAssetDto(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("browser_download_url")] string? BrowserDownloadUrl,
    [property: JsonPropertyName("size")] long Size
);

/// <summary>
/// IPC payload for "ui.focus" and "ui.requestFocus" deep-link route activation ([P2-1]).
/// </summary>
public sealed record UiFocusRequestDto(
    string? Route
);

/// <summary>
/// Strictly reflection-free System.Text.Json source generation context for Windows host DTOs ([P0-3]).
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LxMusicStatusDto))]
[JsonSerializable(typeof(GithubReleaseDto))]
[JsonSerializable(typeof(IReadOnlyList<GithubReleaseDto>))]
[JsonSerializable(typeof(GithubReleaseAssetDto))]
[JsonSerializable(typeof(UiFocusRequestDto))]
[JsonSerializable(typeof(WindowBounds))]
public sealed partial class WaipWindowsJsonContext : JsonSerializerContext;
