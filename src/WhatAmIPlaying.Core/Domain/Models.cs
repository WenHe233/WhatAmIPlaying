namespace WhatAmIPlaying.Core.Domain;

using WhatAmIPlaying.Core.Rules;

/// <summary>
/// Represents a single observed application/process on the host OS.
/// Platform monitors MUST populate PlatformId in lowercase invariant form and MUST strip all CLI args/paths from JvmMainTarget.
/// </summary>
public sealed record ObservedApp(
    string PlatformId,
    string? DisplayLabel,
    string? WindowTitle,
    string? PathHintNormalized,
    string? JvmMainTarget,
    bool IsForeground,
    bool IsVisibleSplitScreen,
    bool IsFullscreen,
    bool IsAudioActive,
    long ProcessKey
);

public sealed record ActivitySnapshot(
    DateTimeOffset ObservedAtUtc,
    long MonotonicTimestamp,
    PlatformKind Platform,
    ObservedApp? ForegroundApp,
    IReadOnlyList<ObservedApp> RunningApps,
    TransientInterruptionKind Interruption
);

public sealed record SelectableApp(
    string PlatformId,
    string DisplayName,
    PlatformKind Platform,
    bool IsCurrentlyRunning,
    bool IsBlockedByHardDenylist,
    string? MatchedPresetId
);

public sealed record MediaSnapshot(
    DateTimeOffset ObservedAtUtc,
    long MonotonicTimestamp,
    string SourceAppId,
    string SourceDisplayName,
    string Title,
    string? Artist,
    string? Album,
    bool IsPlaying,
    bool IsTransientGap
);

public sealed record IdleState(
    bool IsIdle,
    IdleReason Reason,
    TimeSpan IdleDuration,
    long MonotonicTimestamp
)
{
    public static IdleState CreateActive(long monotonicTimestamp)
        => new(false, IdleReason.Active, TimeSpan.Zero, monotonicTimestamp);
}

public sealed record NetworkEvent(
    NetworkEventKind Kind,
    bool IsMetered,
    long MonotonicTimestamp
);

/// <summary>
/// User-defined or overridden matching rule stored in synced waip-config.json.
/// </summary>
public sealed record Rule(
    string RuleId,
    PlatformKind Platform,
    string TargetPlatformId,
    PriorityTier Tier,
    TrackingMode TrackingMode,
    string DisplayTemplate,
    string? PathContains,
    string? WindowTitleRegex,
    string? JvmMainTargetRegex,
    bool AllowRawWindowTitle,
    bool Enabled,
    DateTimeOffset UpdatedAtUtc
);

public sealed record PresetRule(
    string PresetId,
    PlatformKind Platform,
    string TargetPlatformId,
    PriorityTier Tier,
    TrackingMode TrackingMode,
    IReadOnlyDictionary<string, string> DisplayNameI18n,
    string? PathContains,
    string? JvmMainTargetRegex,
    string Category
)
{
    public string ResolveLocalizedName(string? broadcastLanguage)
    {
        if (!string.IsNullOrWhiteSpace(broadcastLanguage))
        {
            if (DisplayNameI18n.TryGetValue(broadcastLanguage, out string? exact) && !string.IsNullOrWhiteSpace(exact))
                return exact;

            int dash = broadcastLanguage.IndexOf('-');
            if (dash > 0)
            {
                string shortLang = broadcastLanguage[..dash];
                if (DisplayNameI18n.TryGetValue(shortLang, out string? langMatch) && !string.IsNullOrWhiteSpace(langMatch))
                    return langMatch;
            }
        }

        if (DisplayNameI18n.TryGetValue("en-US", out string? enUs) && !string.IsNullOrWhiteSpace(enUs))
            return enUs;
        if (DisplayNameI18n.TryGetValue("en", out string? en) && !string.IsNullOrWhiteSpace(en))
            return en;
        if (DisplayNameI18n.TryGetValue("zh-CN", out string? zh) && !string.IsNullOrWhiteSpace(zh))
            return zh;

        foreach (var pair in DisplayNameI18n)
        {
            if (!string.IsNullOrWhiteSpace(pair.Value))
                return pair.Value;
        }

        return TargetPlatformId;
    }
}

public sealed record RuleOverride(
    string PresetId,
    bool? Enabled,
    string? DisplayTemplateOverride,
    TrackingMode? TrackingModeOverride,
    DateTimeOffset UpdatedAtUtc
);

public sealed record DeletionTombstone(
    string RuleId,
    DateTimeOffset DeletedAtUtc
);

/// <summary>
/// Monotonic-clock-safe privacy pause state.
/// Uses MonotonicExpiresAtTicks inside the active process so NTP/clock jumps cannot end a timed pause early.
/// </summary>
public sealed record PrivacyPauseState(
    bool IsPaused,
    bool IsIndefinite,
    long? MonotonicExpiresAtTicks,
    DateTimeOffset? PersistedUntilUtc
)
{
    public static PrivacyPauseState Inactive { get; } = new(false, false, null, null);

    public bool IsActiveAt(long monotonicTimestamp)
    {
        if (!IsPaused)
            return false;
        if (IsIndefinite)
            return true;
        return MonotonicExpiresAtTicks is { } deadline && monotonicTimestamp < deadline;
    }
}

public sealed record AccountProfile(
    string AccountId,
    string AccountName,
    ulong SteamId64,
    string DisplayPersonaName,
    DateTimeOffset RefreshTokenExpiresAtUtc
)
{
    public override string ToString()
        => $"AccountProfile(AccountId={AccountId}, SteamId64=[REDACTED], Persona={DisplayPersonaName})";
}

/// <summary>
/// Synced cross-device configuration (waip-config.json, schemaVersion = 1).
/// STRICTLY NEVER contains tokens, URLs, passwords, loginId, machineId, deviceTag, or platform-local toggles.
/// </summary>
public sealed record AppConfig(
    int SchemaVersion,
    string BroadcastLanguage,
    PersonaOnlineMode PersonaOnlineMode,
    MusicDisplayMode MusicDisplayMode,
    string MusicTemplate,
    string MusicStaticTemplate,
    IReadOnlyList<string> AllowedMediaSources,
    int EntryDebounceSeconds,
    int ExitGraceSeconds,
    int MediaTrackDebounceSeconds,
    int WindowsAfkMinutes,
    int WindowsFullscreenAfkMinutes,
    IReadOnlyList<Rule> CustomRules,
    IReadOnlyList<RuleOverride> PresetOverrides,
    IReadOnlyList<DeletionTombstone> Tombstones,
    DateTimeOffset LastModifiedUtc,
    string LastModifiedByTag,
    IReadOnlyList<string>? DisabledPresetCategories = null
)
{
    public const int CurrentSchemaVersion = 1;

    public static AppConfig CreateDefault(
        string broadcastLanguage = "zh-CN",
        string lastModifiedByTag = "init",
        DateTimeOffset? nowUtc = null) =>
        new(
            SchemaVersion: CurrentSchemaVersion,
            BroadcastLanguage: broadcastLanguage,
            PersonaOnlineMode: PersonaOnlineMode.AutoOnlineWhenReporting,
            MusicDisplayMode: MusicDisplayMode.LiveTrack,
            MusicTemplate: "🎵 {title} - {artist}",
            MusicStaticTemplate: "🎵 Listening on {source}",
            AllowedMediaSources: [],
            EntryDebounceSeconds: 12,
            ExitGraceSeconds: 4,
            MediaTrackDebounceSeconds: 7,
            WindowsAfkMinutes: 5,
            WindowsFullscreenAfkMinutes: 15,
            CustomRules: [],
            PresetOverrides: [],
            Tombstones: [],
            LastModifiedUtc: nowUtc ?? DateTimeOffset.UtcNow,
            LastModifiedByTag: lastModifiedByTag,
            DisabledPresetCategories: []
        );

    public AppConfig WithClampedTimings() =>
        this with
        {
            EntryDebounceSeconds = Math.Clamp(EntryDebounceSeconds, 5, 60),
            ExitGraceSeconds = Math.Clamp(ExitGraceSeconds, 2, 15),
            MediaTrackDebounceSeconds = Math.Clamp(MediaTrackDebounceSeconds, 4, 20),
            WindowsAfkMinutes = Math.Clamp(WindowsAfkMinutes, 2, 60),
            WindowsFullscreenAfkMinutes = Math.Clamp(WindowsFullscreenAfkMinutes, 5, 120),
            DisabledPresetCategories = PresetCategories.NormalizeCategoryList(DisabledPresetCategories)
        };

    public bool IsPresetCategoryDisabled(string? category)
    {
        if (DisabledPresetCategories is null || DisabledPresetCategories.Count == 0)
            return false;

        string normalized = PresetCategories.Normalize(category);
        if (normalized.Length == 0)
            return false;

        for (int i = 0; i < DisabledPresetCategories.Count; i++)
        {
            if (string.Equals(PresetCategories.Normalize(DisabledPresetCategories[i]), normalized, StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}

/// <summary>
/// Sole authoritative owner of per-installation Steam &amp; arbitration identity.
/// Stored ONLY in local-device.json; NEVER synced or exported.
/// </summary>
public sealed record DeviceIdentity(
    Guid InstallId,
    uint LoginId,
    byte[] MachineId,
    ushort DeviceTag,
    string MachineName,
    string? MachineBindingHash
)
{
    public override string ToString()
        => $"DeviceIdentity(InstallId={InstallId:D}, DeviceTag=0x{DeviceTag:X3}, MachineName={MachineName}, HasBinding={MachineBindingHash is not null})";
}

/// <summary>
/// Strictly local sync endpoint configuration (NEVER stored in synced waip-config.json).
/// Secrets live exclusively in ISecureCredentialStore.
/// </summary>
public sealed record SyncTargetConfig(
    SyncProviderKind Provider,
    string? WebDavEndpointUrl,
    string? WebDavUsername,
    bool AllowPrivateLanWebDav,
    string? GitHubGistId,
    bool E2eEncryptionEnabled,
    DateTimeOffset? LastSyncedUtc,
    string? LastSyncedRemoteEtag
)
{
    public static SyncTargetConfig Empty { get; } = new(
        Provider: SyncProviderKind.None,
        WebDavEndpointUrl: null,
        WebDavUsername: null,
        AllowPrivateLanWebDav: false,
        GitHubGistId: null,
        E2eEncryptionEnabled: false,
        LastSyncedUtc: null,
        LastSyncedRemoteEtag: null);
}

/// <summary>
/// Desktop UI window placement persistence ([P1-7]).
/// </summary>
public sealed record WindowBounds(
    int X,
    int Y,
    int Width,
    int Height
);

/// <summary>
/// Strictly device-local settings (local-device.json). NEVER synced or included in diagnostics.
/// </summary>
public sealed record LocalDeviceConfig(
    int LocalSchemaVersion,
    DeviceIdentity Identity,
    SyncTargetConfig SyncTarget,
    bool AutoStartEnabled,
    bool MediaSyncEnabled,
    int MediaPauseGraceMs,
    bool EnableRawInputHid,
    bool ScreenOffMusicContinuity,
    bool OnboardingCompleted,
    string UiLanguage,
    DateTimeOffset? PrivacyPauseUntilUtc,
    bool EnableNetEaseFallback = false,
    bool EnableFoobar2000Fallback = false,
    bool EnableLxMusicFallback = false,
    WindowBounds? LastWindowBounds = null,
    string UiTheme = "Default"
)
{
    public const int CurrentLocalSchemaVersion = 1;

    public static LocalDeviceConfig CreateDefault(DeviceIdentity identity) =>
        new(
            LocalSchemaVersion: CurrentLocalSchemaVersion,
            Identity: identity,
            SyncTarget: SyncTargetConfig.Empty,
            AutoStartEnabled: false,
            MediaSyncEnabled: false,
            MediaPauseGraceMs: 60_000,
            EnableRawInputHid: false,
            ScreenOffMusicContinuity: false,
            OnboardingCompleted: false,
            UiLanguage: "auto",
            PrivacyPauseUntilUtc: null,
            EnableNetEaseFallback: false,
            EnableFoobar2000Fallback: false,
            EnableLxMusicFallback: false,
            LastWindowBounds: null,
            UiTheme: "Default"
        );

    public LocalDeviceConfig WithClampedTimings() =>
        this with
        {
            MediaPauseGraceMs = Math.Clamp(MediaPauseGraceMs, 15_000, 180_000),
            UiTheme = NormalizeUiTheme(UiTheme)
        };

    public static string NormalizeUiTheme(string? uiTheme) =>
        uiTheme?.Trim() switch
        {
            string s when string.Equals(s, "Light", StringComparison.OrdinalIgnoreCase) => "Light",
            string s when string.Equals(s, "Dark", StringComparison.OrdinalIgnoreCase) => "Dark",
            _ => "Default"
        };
}

/// <summary>
/// 5-stage live match explanation powering the "Why isn't my game showing?" inspector.
/// </summary>
public sealed record MatchExplanation(
    string? ForegroundPlatformId,
    string? ForegroundDisplayLabel,
    string? ActiveMediaSource,
    IdleReason CurrentIdleReason,
    TimeSpan CurrentIdleDuration,
    RuleVerdictKind Verdict,
    string? MatchedRuleId,
    string? ProposedDisplayText,
    PriorityTier ProposedTier,
    string? QuickAddPlatformId,
    string? RuleFaultDetail,
    bool IsDebouncing,
    TimeSpan DebounceElapsed,
    TimeSpan DebounceRequired,
    bool IsHoldingTransientCall,
    bool IsHoldingQuickSwitch,
    ArbitrationStateKind ArbitrationState,
    PlatformKind? YieldedPeerPlatform,
    bool YieldedToExternalShortcut,
    uint? BlockingRealSteamAppId,
    ObservedPersonaKind ObservedPersona,
    PersonaOnlineMode ConfiguredPersonaMode,
    bool IsSteamConnected,
    bool ModIdEchoVerified,
    bool IsFallbackMode,
    bool IsStandbySleeping,
    int ConsecutiveReconnectAttempts,
    TimeSpan? NextReconnectIn
)
{
    public static MatchExplanation Initial { get; } = new(
        ForegroundPlatformId: null,
        ForegroundDisplayLabel: null,
        ActiveMediaSource: null,
        CurrentIdleReason: IdleReason.Active,
        CurrentIdleDuration: TimeSpan.Zero,
        Verdict: RuleVerdictKind.NoActivityDetected,
        MatchedRuleId: null,
        ProposedDisplayText: null,
        ProposedTier: PriorityTier.Idle,
        QuickAddPlatformId: null,
        RuleFaultDetail: null,
        IsDebouncing: false,
        DebounceElapsed: TimeSpan.Zero,
        DebounceRequired: TimeSpan.Zero,
        IsHoldingTransientCall: false,
        IsHoldingQuickSwitch: false,
        ArbitrationState: ArbitrationStateKind.Disconnected,
        YieldedPeerPlatform: null,
        YieldedToExternalShortcut: false,
        BlockingRealSteamAppId: null,
        ObservedPersona: ObservedPersonaKind.Unknown,
        ConfiguredPersonaMode: PersonaOnlineMode.AutoOnlineWhenReporting,
        IsSteamConnected: false,
        ModIdEchoVerified: false,
        IsFallbackMode: false,
        IsStandbySleeping: false,
        ConsecutiveReconnectAttempts: 0,
        NextReconnectIn: null
    );
}

/// <summary>
/// Strictly typed diagnostic event. NEVER stores raw titles, tokens, URLs, paths, or SteamIDs.
/// </summary>
public sealed record DiagnosticEvent(
    DateTimeOffset TimestampUtc,
    DiagnosticLevel Level,
    string Category,
    string EventCode,
    string SanitizedMessage,
    string? RedactedTextSummary = null
);

public sealed record ConfigBackupEntry(
    string BackupId,
    DateTimeOffset CreatedAtUtc,
    long SizeBytes
);
