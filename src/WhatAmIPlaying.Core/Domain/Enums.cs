namespace WhatAmIPlaying.Core.Domain;

public enum PlatformKind : byte
{
    Unknown = 0,
    Windows = 1,
    Android = 2
}

/// <summary>
/// Local activity priority ladder used strictly for local candidate selection and Tuesday bootstrap staggering.
/// NEVER encoded into Steam shortcut ModID so game_id remains constant per device.
/// </summary>
public enum PriorityTier : byte
{
    Idle = 0,
    Media = 1,
    WhitelistedApp = 2,
    NonSteamGame = 3,
    RealSteamGame = 4
}

/// <summary>
/// Canonical visual grammar shared across Windows Tray, Android Notification/QS Tile, and Avalonia UI.
/// Numeric values 0..7 remain wire-stable for IPC and native tray state mapping; Disconnected (8) explicitly
/// represents signed-out, stopped, standby-sleeping, or not-yet-connected states without misreporting ConnectedIdle.
/// </summary>
public enum PresenceVisualState
{
    Playing = 0,
    Listening = 1,
    ConnectedIdle = 2,
    YieldedRealGame = 3,
    YieldedToPeer = 4,
    PrivacyPaused = 5,
    Reconnecting = 6,
    AuthExpired = 7,
    Disconnected = 8
}

public enum TrackingMode : byte
{
    ProcessLifetime = 0,
    ForegroundOnly = 1
}

public enum PersonaOnlineMode : byte
{
    /// <summary>Opt-in silent mode: Never calls CMsgClientChangeStatus. Steam CM suppresses custom non-Steam status while the reporting session remains Offline.</summary>
    PassiveOnly = 0,

    /// <summary>Default: Raises THIS CM session Online(1) with persona_set_by_user=false while ActiveOwner (except when Unknown or Invisible(7)); reverts THIS session to Offline 30s after leaving ActiveOwner without disturbing Desktop Steam.</summary>
    AutoOnlineWhenReporting = 1
}

public enum MusicDisplayMode : byte
{
    LiveTrack = 0,
    StaticApp = 1
}

public enum ObservedPersonaKind : byte
{
    /// <summary>Initial state before first OwnPersonaObserved arrives (hard gate for AutoOnlineWhenReporting).</summary>
    Unknown = 0,
    Offline = 1,
    Online = 2,
    Invisible = 3
}

public enum TransientInterruptionKind : byte
{
    None = 0,
    /// <summary>Android incoming/active cellular or VoIP dialer/InCallUI interruption (45s game hold, zero READ_PHONE_STATE).</summary>
    CallOrDialer = 1
}

/// <summary>
/// Unified platform idle / power states ([P1-4] ScreenOff vs ScreenOffMediaOnly vs StandbySleeping vs SessionLocked).
/// </summary>
public enum IdleReason : byte
{
    Active = 0,
    UserInputIdle = 1,
    /// <summary>Windows WTS_SESSION_LOCK / WTS_REMOTE_DISCONNECT / WTS_CONSOLE_DISCONNECT.</summary>
    SessionLocked = 2,
    /// <summary>Windows GUID_CONSOLE_DISPLAY_STATE==0 AND inputIdle &gt; 30s (Sunshine/Moonlight safe).</summary>
    DisplayOffIdle = 3,
    /// <summary>Android ACTION_SCREEN_OFF during initial 0..60s grace window (UsageStats paused at 0 Hz; holds last candidate).</summary>
    ScreenOff = 4,
    /// <summary>Windows PBT_APMSUSPEND / Modern Standby sleep.</summary>
    SystemSuspending = 5,
    /// <summary>Android &gt;=60s screen-off without opt-in screen-off music continuity -&gt; immediate clear &amp; clean CM disconnect.</summary>
    StandbySleeping = 6,
    /// <summary>Android &gt;=60s screen-off WITH opt-in ScreenOffMusicContinuity &amp; active audio -&gt; Tier 1 Media only.</summary>
    ScreenOffMediaOnly = 7
}

public enum NetworkEventKind : byte
{
    Available = 0,
    Lost = 1,
    TransportChanged = 2,
    DozeEntered = 3,
    DozeExited = 4
}

public enum SyncProviderKind : byte
{
    None = 0,
    WebDav = 1,
    GitHubGist = 2
}

public enum RuleVerdictKind : byte
{
    NoActivityDetected = 0,
    BlockedByHardDenylist = 1,
    BlockedBySensitiveTitle = 2,
    IgnoredLauncher = 3,
    PrivacyPaused = 4,
    NoRuleMatched = 5,
    RuleFaulted = 6,
    MatchedRule = 7,
    MatchedMedia = 8
}

public enum ArbitrationStateKind : byte
{
    Disconnected = 0,
    YieldedRealGame = 1,
    Idle = 2,
    ActiveOwner = 3,
    YieldedToPeer = 4
}

public enum DiagnosticLevel : byte
{
    Info = 0,
    Warning = 1,
    Error = 2
}
