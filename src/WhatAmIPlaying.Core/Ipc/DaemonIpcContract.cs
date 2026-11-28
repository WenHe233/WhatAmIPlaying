namespace WhatAmIPlaying.Core.Ipc;

using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;

/// <summary>
/// Length-prefixed JSON-RPC contract for Windows Named Pipe IPC (\\.\pipe\WhatAmIPlaying_IPC_&lt;UserSID&gt;).
/// Max single frame size: 256 KiB. Protocol version verified on every request.
/// </summary>
public interface IDaemonIpcContract
{
    public const int ProtocolVersion = 1;
    public const int MaxFrameBytes = 262_144;

    public const string DashboardGet = "dashboard.get";
    public const string DashboardSubscribe = "dashboard.subscribe";
    public const string ConfigGet = "config.get";
    public const string ConfigSave = "config.save";
    public const string LocalConfigGet = "localConfig.get";
    public const string LocalConfigSave = "localConfig.save";
    public const string AppsList = "apps.list";
    public const string PresetsList = "presets.list";
    public const string RuleQuickAdd = "rule.quickAdd";
    public const string PrivacyPauseSet = "privacy.pause";
    public const string PresenceForceClear = "presence.forceClear";
    public const string AuthQrStart = "auth.qr.start";
    public const string AuthCredStart = "auth.cred.start";
    public const string AuthCredSubmitCode = "auth.cred.submitCode";
    public const string AuthSignOut = "auth.signOut";
    public const string SyncSecretSave = "sync.secret.save";
    public const string SyncTrigger = "sync.trigger";
    public const string SyncTest = "sync.test";
    public const string ConfigExport = "config.export";
    public const string ConfigImport = "config.import";
    public const string DiagnosticsRecent = "diagnostics.recent";
    public const string DiagnosticsReport = "diagnostics.report";
    public const string DaemonShutdown = "daemon.shutdown";

    /// <summary>Daemon -&gt; active --ui window push notification to bring itself to foreground ([P2-1]).</summary>
    public const string UiFocus = "ui.focus";

    /// <summary>Second instance -&gt; daemon RPC requesting existing --ui window focus ([P2-1]).</summary>
    public const string UiRequestFocus = "ui.requestFocus";

    public static string BuildPipeName(string userSid) => $"WhatAmIPlaying_IPC_{userSid}";
}

public sealed record IpcRequestEnvelope(
    int ProtocolVersion,
    string RequestId,
    string Method,
    string? PayloadJson
);

public sealed record IpcResponseEnvelope(
    string RequestId,
    bool IsStreamChunk,
    bool IsStreamEnd,
    bool Ok,
    string? ErrorCode,
    string? PayloadJson
);

/// <summary>
/// Ephemeral IPC DTO for Windows --ui secondary credential login ([P2-1]).
/// Uses mutable char[] Password so both sender and receiver can immediately Array.Clear it after use.
/// </summary>
public sealed record IpcCredentialLoginPayload(
    string Username,
    char[] Password
)
{
    public void ClearPassword()
    {
        if (Password is not null)
            Array.Clear(Password, 0, Password.Length);
    }

    public override string ToString() => "IpcCredentialLoginPayload([REDACTED])";
}

public sealed record QuickAddRuleRequest(
    string PlatformId,
    string DisplayName,
    PriorityTier Tier
);

public sealed record SetPrivacyPauseRequest(
    TimeSpan? Duration,
    bool Pause
);

public sealed record TestSyncTargetRequest(
    SyncTargetConfig Target,
    SyncSecret? AuthSecret
);

public sealed record ImportConfigJsonRequest(
    string Json
);

/// <summary>
/// Bidirectional 2FA challenge reply sent over IPC for "auth.cred.submitCode" ([P0-3]).
/// Null Code indicates user cancellation. Overrides ToString() to avoid logging 2FA codes.
/// </summary>
public sealed record SubmitAuthChallengeCodeRequest(
    string ChallengeId,
    string? Code
)
{
    public override string ToString()
        => $"SubmitAuthChallengeCodeRequest(ChallengeId={ChallengeId}, Code={(Code is null ? "null" : "[REDACTED]")})";
}
