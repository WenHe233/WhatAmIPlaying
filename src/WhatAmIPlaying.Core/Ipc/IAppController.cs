namespace WhatAmIPlaying.Core.Ipc;

using System.Text.Json.Serialization;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;

public sealed record DashboardSnapshot(
    PresenceVisualState VisualState,
    AccountProfile? SignedInAccount,
    string? ActiveBroadcastText,
    PriorityTier ActiveBroadcastTier,
    PrivacyPauseState PrivacyPause,
    MatchExplanation LiveMatch,
    bool IsDaemonRunning,
    string AppVersion
)
{
    /// <summary>
    /// Accurate Steam CM connection indicator derived from <see cref="LiveMatch"/> so hosts and UI
    /// can cleanly distinguish connected-idle from signed-out / stopped / standby states ([P0-8]).
    /// </summary>
    [JsonIgnore]
    public bool IsSteamConnected => LiveMatch.IsSteamConnected;
}

/// <summary>
/// UI / IPC-safe auth progress returned by IAppController.
/// Confirmed carries ONLY AccountProfile — RefreshToken remains strictly inside the daemon/vault and NEVER crosses IPC.
/// Annotated with [JsonPolymorphic] + [JsonDerivedType] for reflection-free NativeAOT serialization ([P0-3]).
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(Connecting), "connecting")]
[JsonDerivedType(typeof(QrCodeReady), "qrReady")]
[JsonDerivedType(typeof(WaitingForChallenge), "challenge")]
[JsonDerivedType(typeof(Confirmed), "confirmed")]
[JsonDerivedType(typeof(Failed), "failed")]
public abstract record UiAuthProgress
{
    public sealed record Connecting : UiAuthProgress;

    public sealed record QrCodeReady(string ChallengeUrl, DateTimeOffset RotatesAtUtc) : UiAuthProgress;

    public sealed record WaitingForChallenge(
        string ChallengeId,
        AuthChallengeKind Kind,
        string? MaskedTargetHint,
        bool PreviousCodeWasIncorrect) : UiAuthProgress;

    public sealed record Confirmed(AccountProfile Profile) : UiAuthProgress;

    public sealed record Failed(string ErrorCode, bool IsExpiredOrCancelled) : UiAuthProgress;
}

/// <summary>
/// Shared UI facade implemented directly in-process by LocalAppController (Android)
/// and over ACL-hardened Named Pipe IPC by NamedPipeAppControllerClient (Windows --ui).
/// </summary>
public interface IAppController : IAsyncDisposable
{
    Task<DashboardSnapshot> GetDashboardSnapshotAsync(CancellationToken ct);
    IAsyncEnumerable<DashboardSnapshot> SubscribeDashboardAsync(CancellationToken ct);

    Task<AppConfig> GetAppConfigAsync(CancellationToken ct);
    Task SaveAppConfigAsync(AppConfig config, CancellationToken ct);

    Task<LocalDeviceConfig> GetLocalDeviceConfigAsync(CancellationToken ct);
    Task SaveLocalDeviceConfigAsync(LocalDeviceConfig config, CancellationToken ct);

    Task<IReadOnlyList<SelectableApp>> ListSelectableAppsAsync(CancellationToken ct);
    Task<IReadOnlyList<PresetRule>> ListBuiltInPresetsAsync(CancellationToken ct);
    Task<Rule> QuickAddRuleAsync(string platformId, string displayName, PriorityTier tier, CancellationToken ct);

    Task SetPrivacyPauseAsync(TimeSpan? duration, bool pause, CancellationToken ct);
    Task ForceClearPresenceAsync(CancellationToken ct);

    IAsyncEnumerable<UiAuthProgress> StartQrLoginAsync(CancellationToken ct);
    IAsyncEnumerable<UiAuthProgress> StartCredentialLoginAsync(
        string username,
        char[] passwordBuffer,
        IAuthChallengeResponder responder,
        CancellationToken ct);
    Task SignOutAsync(CancellationToken ct);

    Task SaveSyncSecretAsync(SyncSecret secret, CancellationToken ct);
    Task<SyncOperationResult> TriggerSyncAsync(CancellationToken ct);
    Task<SyncOperationResult> TestSyncTargetAsync(SyncTargetConfig target, SyncSecret? authSecret, CancellationToken ct);
    Task<string> ExportConfigJsonAsync(CancellationToken ct);
    Task<SyncOperationResult> ImportConfigJsonAsync(string json, CancellationToken ct);

    Task<IReadOnlyList<DiagnosticEvent>> GetRecentDiagnosticsAsync(CancellationToken ct);
    Task<string> BuildSanitizedDiagnosticReportAsync(CancellationToken ct);
    Task RequestDaemonShutdownAsync(CancellationToken ct);
}
