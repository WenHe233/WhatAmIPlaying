namespace WhatAmIPlaying.Sync.Providers;

using System.Text.Json.Serialization;
using WhatAmIPlaying.Sync.Crypto;

public sealed record GistFileContent(
    [property: JsonPropertyName("content")] string? Content,
    [property: JsonPropertyName("filename")] string? Filename = null,
    [property: JsonPropertyName("truncated")] bool? Truncated = null,
    [property: JsonPropertyName("size")] long? Size = null
);

public sealed record GistApiResponse(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("public")] bool? IsPublic,
    [property: JsonPropertyName("updated_at")] DateTimeOffset? UpdatedAt,
    [property: JsonPropertyName("files")] Dictionary<string, GistFileContent>? Files
);

public sealed record GistPatchRequest(
    [property: JsonPropertyName("files")] Dictionary<string, GistFileContent> Files,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("public")] bool? IsPublic = null
);

/// <summary>
/// NativeAOT System.Text.Json source-generation context for sync transport DTOs
/// and E2E encrypted envelopes ([P0-3]).
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(EncryptedConfigEnvelope))]
[JsonSerializable(typeof(GistApiResponse))]
[JsonSerializable(typeof(GistPatchRequest))]
[JsonSerializable(typeof(GistFileContent))]
[JsonSerializable(typeof(Dictionary<string, GistFileContent>))]
public sealed partial class WaipSyncJsonContext : JsonSerializerContext;
