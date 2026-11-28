namespace WhatAmIPlaying.Core.Arbitration;

using System.Runtime.CompilerServices;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Rules;
using WhatAmIPlaying.Core.Sanitization;

/// <summary>
/// Canonical in-process implementation of IAppController.
/// Consumed directly in-process by WhatAmIPlaying.Android and wrapped by NamedPipeIpcServer on WhatAmIPlaying.Windows.
/// </summary>
public sealed class LocalAppController : IAppController
{
    private readonly PlatformKind _platform;
    private readonly SteamSessionSupervisor _supervisor;
    private readonly ISteamPresencePort _steamPort;
    private readonly IActivityMonitor _activityMonitor;
    private readonly ISecureCredentialStore _credentialStore;
    private readonly IConfigStore _configStore;
    private readonly IConfigSyncPort _syncPort;
    private readonly DiagnosticRingBuffer _diagnostics;
    private readonly TimeProvider _time;
    private readonly string _appVersion;
    private readonly Func<CancellationToken, Task>? _onShutdownRequested;

    public LocalAppController(
        PlatformKind platform,
        SteamSessionSupervisor supervisor,
        ISteamPresencePort steamPort,
        IActivityMonitor activityMonitor,
        ISecureCredentialStore credentialStore,
        IConfigStore configStore,
        IConfigSyncPort syncPort,
        DiagnosticRingBuffer diagnostics,
        TimeProvider time,
        string appVersion = "0.1.0",
        Func<CancellationToken, Task>? onShutdownRequested = null)
    {
        _platform = platform;
        _supervisor = supervisor;
        _steamPort = steamPort;
        _activityMonitor = activityMonitor;
        _credentialStore = credentialStore;
        _configStore = configStore;
        _syncPort = syncPort;
        _diagnostics = diagnostics;
        _time = time;
        _appVersion = appVersion;
        _onShutdownRequested = onShutdownRequested;
    }

    public Task<DashboardSnapshot> GetDashboardSnapshotAsync(CancellationToken ct)
        => Task.FromResult(_supervisor.GetDashboardSnapshot());

    public IAsyncEnumerable<DashboardSnapshot> SubscribeDashboardAsync(CancellationToken ct)
        => _supervisor.SubscribeDashboardAsync(ct);

    public Task<AppConfig> GetAppConfigAsync(CancellationToken ct)
        => _configStore.LoadAppConfigAsync(ct);

    public Task SaveAppConfigAsync(AppConfig config, CancellationToken ct)
        => _supervisor.ApplyAppConfigAsync(config, ct);

    public Task<LocalDeviceConfig> GetLocalDeviceConfigAsync(CancellationToken ct)
        => _configStore.LoadLocalDeviceConfigAsync(ct);

    public Task SaveLocalDeviceConfigAsync(LocalDeviceConfig config, CancellationToken ct)
        => _supervisor.ApplyLocalDeviceConfigAsync(config, ct);

    public Task<IReadOnlyList<SelectableApp>> ListSelectableAppsAsync(CancellationToken ct)
        => _activityMonitor.ListSelectableAppsAsync(ct);

    public Task<IReadOnlyList<PresetRule>> ListBuiltInPresetsAsync(CancellationToken ct)
        => Task.FromResult(PresetCatalog.BuiltIn);

    public async Task<Rule> QuickAddRuleAsync(string platformId, string displayName, PriorityTier tier, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(platformId))
            throw new ArgumentException("PlatformId cannot be empty.", nameof(platformId));

        string normalizedId = platformId.Trim().ToLowerInvariant();
        if (HardSensitiveDenylist.IsBlockedApp(_platform, normalizedId))
            throw new InvalidOperationException($"Application '{normalizedId}' is protected by HardSensitiveDenylist and cannot be added.");

        PriorityTier effectiveTier = tier is PriorityTier.WhitelistedApp or PriorityTier.NonSteamGame
            ? tier
            : PriorityTier.WhitelistedApp;

        TrackingMode trackingMode = KnownBrowserExecutables.Contains(normalizedId) || _platform == PlatformKind.Android
            ? TrackingMode.ForegroundOnly
            : effectiveTier == PriorityTier.NonSteamGame
                ? TrackingMode.ProcessLifetime
                : TrackingMode.ForegroundOnly;

        string sanitizedDisplay = TextSanitizer.SanitizeForSteam(displayName);
        if (sanitizedDisplay.Length == 0)
            sanitizedDisplay = normalizedId;

        DateTimeOffset nowUtc = _time.GetUtcNow();
        var newRule = new Rule(
            RuleId: Guid.NewGuid().ToString("D"),
            Platform: _platform,
            TargetPlatformId: normalizedId,
            Tier: effectiveTier,
            TrackingMode: trackingMode,
            DisplayTemplate: sanitizedDisplay,
            PathContains: null,
            WindowTitleRegex: null,
            JvmMainTargetRegex: null,
            AllowRawWindowTitle: false,
            Enabled: true,
            UpdatedAtUtc: nowUtc);

        AppConfig current = await _configStore.LoadAppConfigAsync(ct);
        var updatedRules = new List<Rule>(current.CustomRules.Count + 1);
        updatedRules.AddRange(current.CustomRules);
        updatedRules.Add(newRule);

        string modTag = DeviceIdentityFactory.BuildOpaqueConfigTag(_platform, _supervisor.CurrentLocalConfig.Identity.DeviceTag);
        AppConfig updatedConfig = current with
        {
            CustomRules = updatedRules,
            LastModifiedUtc = nowUtc,
            LastModifiedByTag = modTag
        };

        await _supervisor.ApplyAppConfigAsync(updatedConfig, ct);
        _diagnostics.Record(DiagnosticLevel.Info, "Rules", "RULE_QUICK_ADDED",
            $"Quick-added rule {newRule.RuleId} for tier={(int)newRule.Tier}.");
        return newRule;
    }

    public Task SetPrivacyPauseAsync(TimeSpan? duration, bool pause, CancellationToken ct)
        => _supervisor.SetPrivacyPauseAsync(duration, pause, ct);

    public Task ForceClearPresenceAsync(CancellationToken ct)
        => _supervisor.ForceClearPresenceAsync(ct);

    public async IAsyncEnumerable<UiAuthProgress> StartQrLoginAsync([EnumeratorCancellation] CancellationToken ct)
    {
        LocalDeviceConfig local = await _configStore.LoadLocalDeviceConfigAsync(ct);
        await foreach (AuthProgress progress in _steamPort.BeginQrAuthAsync(local.Identity.MachineName, ct))
        {
            yield return await MapAuthProgressAsync(progress, ct);
        }
    }

    public async IAsyncEnumerable<UiAuthProgress> StartCredentialLoginAsync(
        string username,
        char[] passwordBuffer,
        IAuthChallengeResponder responder,
        [EnumeratorCancellation] CancellationToken ct)
    {
        LocalDeviceConfig local = await _configStore.LoadLocalDeviceConfigAsync(ct);
        try
        {
            await foreach (AuthProgress progress in _steamPort.BeginCredentialAuthAsync(
                username, passwordBuffer, local.Identity.MachineName, responder, ct))
            {
                yield return await MapAuthProgressAsync(progress, ct);
            }
        }
        finally
        {
            Array.Clear(passwordBuffer, 0, passwordBuffer.Length);
        }
    }

    public Task SignOutAsync(CancellationToken ct)
        => _supervisor.SignOutAsync(ct);

    public Task SaveSyncSecretAsync(SyncSecret secret, CancellationToken ct)
        => _credentialStore.WriteSyncSecretAsync(secret, ct);

    public async Task<SyncOperationResult> TriggerSyncAsync(CancellationToken ct)
    {
        SyncOperationResult result = await _syncPort.SyncNowAsync(ct);
        if (result.Succeeded)
        {
            AppConfig reloaded = await _configStore.LoadAppConfigAsync(ct);
            await _supervisor.ApplyAppConfigAsync(reloaded, ct);
        }
        return result;
    }

    public Task<SyncOperationResult> TestSyncTargetAsync(SyncTargetConfig target, SyncSecret? authSecret, CancellationToken ct)
        => _syncPort.TestConnectionAsync(target, authSecret, ct);

    public Task<string> ExportConfigJsonAsync(CancellationToken ct)
        => _syncPort.ExportSanitizedJsonAsync(ct);

    public async Task<SyncOperationResult> ImportConfigJsonAsync(string json, CancellationToken ct)
    {
        SyncOperationResult result = await _syncPort.ImportJsonAsync(json, ct);
        if (result.Succeeded)
        {
            AppConfig reloaded = await _configStore.LoadAppConfigAsync(ct);
            await _supervisor.ApplyAppConfigAsync(reloaded, ct);
        }
        return result;
    }

    public Task<IReadOnlyList<DiagnosticEvent>> GetRecentDiagnosticsAsync(CancellationToken ct)
        => Task.FromResult(_diagnostics.Snapshot());

    public Task<string> BuildSanitizedDiagnosticReportAsync(CancellationToken ct)
    {
        DashboardSnapshot snap = _supervisor.GetDashboardSnapshot();
        return Task.FromResult(_diagnostics.BuildSanitizedReport(_appVersion, _platform, snap.LiveMatch));
    }

    public Task RequestDaemonShutdownAsync(CancellationToken ct)
        => _onShutdownRequested is not null ? _onShutdownRequested(ct) : Task.CompletedTask;

    private async Task<UiAuthProgress> MapAuthProgressAsync(AuthProgress progress, CancellationToken ct)
    {
        switch (progress)
        {
            case AuthProgress.Connecting:
                return new UiAuthProgress.Connecting();

            case AuthProgress.QrCodeReady qr:
                return new UiAuthProgress.QrCodeReady(qr.ChallengeUrl, qr.RotatesAtUtc);

            case AuthProgress.WaitingForChallenge challenge:
                return new UiAuthProgress.WaitingForChallenge(
                    ChallengeId: Guid.NewGuid().ToString("N"),
                    Kind: challenge.Kind,
                    MaskedTargetHint: challenge.MaskedTargetHint,
                    PreviousCodeWasIncorrect: challenge.PreviousCodeWasIncorrect);

            case AuthProgress.Confirmed confirmed:
                await _supervisor.OnSignedInAsync(confirmed.Credentials, ct);
                var profile = new AccountProfile(
                    AccountId: confirmed.Credentials.AccountId,
                    AccountName: confirmed.Credentials.AccountName,
                    SteamId64: confirmed.Credentials.SteamId64,
                    DisplayPersonaName: confirmed.Credentials.AccountName,
                    RefreshTokenExpiresAtUtc: DateTimeOffset.FromUnixTimeSeconds(confirmed.Credentials.ExpiresAtUnixSec));
                return new UiAuthProgress.Confirmed(profile);

            case AuthProgress.Failed failed:
                return new UiAuthProgress.Failed(failed.ErrorCode, failed.IsExpiredOrCancelled);

            default:
                return new UiAuthProgress.Failed("UNKNOWN_AUTH_STATE", IsExpiredOrCancelled: false);
        }
    }

    public ValueTask DisposeAsync()
        => _supervisor.DisposeAsync();
}
