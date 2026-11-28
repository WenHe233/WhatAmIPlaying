namespace WhatAmIPlaying.Sync.Providers;

using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;

public sealed record RemoteConfigFetchResult(
    bool Succeeded,
    bool Exists,
    string? PayloadJson,
    string? Etag,
    string? StatusCode = null,
    string? SanitizedErrorDetail = null
);

public sealed record RemoteConfigPushResult(
    bool Succeeded,
    string? NewEtag,
    string? CreatedResourceId = null,
    string? StatusCode = null,
    string? SanitizedErrorDetail = null
);

/// <summary>
/// Transport abstraction for remote configuration storage backends (WebDAV, GitHub Secret Gist).
/// </summary>
public interface ISyncRemoteProvider
{
    Task<RemoteConfigFetchResult> FetchAsync(
        SyncTargetConfig target,
        SyncSecret? authSecret,
        string fileName,
        CancellationToken ct);

    Task<RemoteConfigPushResult> PushAsync(
        SyncTargetConfig target,
        SyncSecret? authSecret,
        string fileName,
        string payloadJson,
        string? expectedEtag,
        CancellationToken ct);

    Task<SyncOperationResult> TestConnectionAsync(
        SyncTargetConfig target,
        SyncSecret? authSecret,
        CancellationToken ct);
}
