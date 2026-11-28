namespace WhatAmIPlaying.Core.Ports;

using WhatAmIPlaying.Core.Domain;

public enum SteamDisconnectReason : byte
{
    GracefulLocal = 0,
    NetworkLost = 1,
    ServerUnavailable = 2,
    RateLimited = 3,
    /// <summary>EResult.LogonSessionReplaced (34) or LoggedInElsewhere (6) -&gt; coupled rotation of LoginId + MachineId + DeviceTag.</summary>
    LogonSessionReplaced = 4,
    /// <summary>EResult.InvalidPassword (5) / AccessDenied (15) / Expired (27) -&gt; halt reconnects &amp; alert user.</summary>
    AuthRevoked = 5
}

public enum AuthChallengeKind : byte
{
    /// <summary>Steam Mobile App "Approve sign-in" push confirmation (primary on Android).</summary>
    DeviceConfirmationPush = 0,
    /// <summary>5-char Steam Guard mobile TOTP code.</summary>
    DeviceTotpCode = 1,
    /// <summary>Steam Guard email verification code.</summary>
    EmailCode = 2
}

public abstract record AuthProgress
{
    public sealed record Connecting : AuthProgress;

    public sealed record QrCodeReady(string ChallengeUrl, DateTimeOffset RotatesAtUtc) : AuthProgress;

    public sealed record WaitingForChallenge(
        AuthChallengeKind Kind,
        string? MaskedTargetHint,
        bool PreviousCodeWasIncorrect) : AuthProgress;

    /// <summary>Overrides ToString() to prevent RefreshToken exposure.</summary>
    public sealed record Confirmed(SteamCredentials Credentials) : AuthProgress
    {
        public override string ToString() => $"AuthProgress.Confirmed({Credentials})";
    }

    public sealed record Failed(string ErrorCode, bool IsExpiredOrCancelled) : AuthProgress;
}

/// <summary>
/// Callback bridge supplied by UI/Controller during BeginCredentialAuthAsync for TOTP / Email code submission.
/// </summary>
public interface IAuthChallengeResponder
{
    Task<string?> RequestCodeAsync(AuthChallengeKind kind, string? maskedHint, bool previousIncorrect, CancellationToken ct);
    Task NotifyPushConfirmationRequiredAsync(CancellationToken ct);
}

public sealed record SteamConnectOptions(
    SteamCredentials Credentials,
    DeviceIdentity Identity,
    PlatformKind Platform
);

public abstract record SteamSessionEvent
{
    public sealed record Connected(ulong SteamId64, int HeartbeatSeconds) : SteamSessionEvent;

    public sealed record Disconnected(SteamDisconnectReason Reason, int? RawEResult) : SteamSessionEvent;

    public sealed record PlayingSessionChanged(bool PlayingBlocked, uint PlayingAppId) : SteamSessionEvent;

    public sealed record OwnPersonaObserved(
        ObservedPersonaKind PersonaKind,
        int RawPersonaState,
        uint OnlineSessionInstances,
        uint GamePlayedAppId,
        ulong GameId,
        string GameName
    ) : SteamSessionEvent;

    /// <summary>Overrides ToString() to prevent RefreshToken exposure.</summary>
    public sealed record RefreshTokenRotated(string NewRefreshToken, long NewExpiresAtUnixSec) : SteamSessionEvent
    {
        public override string ToString()
            => $"SteamSessionEvent.RefreshTokenRotated(NewRefreshToken=[REDACTED], NewExpiresAt={NewExpiresAtUnixSec})";
    }
}

public interface ISteamPresencePort : IAsyncDisposable
{
    IAsyncEnumerable<SteamSessionEvent> Events { get; }

    /// <summary>Primary on Windows, secondary on Android. Rotates QR challenge URL every ~30s until confirmed or expired.</summary>
    IAsyncEnumerable<AuthProgress> BeginQrAuthAsync(string deviceFriendlyName, CancellationToken ct);

    /// <summary>
    /// Primary on Android (same-device Steam Guard Push Approval + TOTP/Email fallback), secondary on Windows.
    /// Implementations MUST clear passwordBuffer in a finally block immediately after BeginAuthSessionViaCredentialsAsync returns.
    /// </summary>
    IAsyncEnumerable<AuthProgress> BeginCredentialAuthAsync(
        string username,
        char[] passwordBuffer,
        string deviceFriendlyName,
        IAuthChallengeResponder responder,
        CancellationToken ct);

    Task ConnectAsync(SteamConnectOptions options, CancellationToken ct);
    Task SetGamesPlayedAsync(ulong shortcutGameId, string sanitizedExtraInfo, CancellationToken ct);
    Task ClearGamesPlayedAsync(CancellationToken ct);

    /// <summary>
    /// Sends CMsgClientChangeStatus with persona_set_by_user = false strictly when allowed by EPersonaState policy.
    /// </summary>
    Task SetPersonaStateAsync(bool online, CancellationToken ct);

    Task<bool> TryRotateRefreshTokenAsync(SteamCredentials current, CancellationToken ct);
    Task DisconnectAsync(CancellationToken ct);
}
