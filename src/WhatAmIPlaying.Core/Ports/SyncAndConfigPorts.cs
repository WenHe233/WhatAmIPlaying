namespace WhatAmIPlaying.Core.Ports;

using WhatAmIPlaying.Core.Domain;

public sealed record SyncOperationResult(
    bool Succeeded,
    string StatusCode,
    int RulesAdded,
    int RulesUpdated,
    int RulesDeleted,
    string? SanitizedErrorDetail = null
);

public interface IConfigSyncPort
{
    Task<SyncOperationResult> SyncNowAsync(CancellationToken ct);
    Task<SyncOperationResult> TestConnectionAsync(SyncTargetConfig target, SyncSecret? authSecret, CancellationToken ct);
    Task<string> ExportSanitizedJsonAsync(CancellationToken ct);
    Task<SyncOperationResult> ImportJsonAsync(string jsonPayload, CancellationToken ct);
}

public interface IConfigStore
{
    Task<AppConfig> LoadAppConfigAsync(CancellationToken ct);
    Task SaveAppConfigAsync(AppConfig config, CancellationToken ct);

    Task<LocalDeviceConfig> LoadLocalDeviceConfigAsync(CancellationToken ct);
    Task SaveLocalDeviceConfigAsync(LocalDeviceConfig config, CancellationToken ct);

    Task<AppConfig?> LoadSyncBaseConfigAsync(CancellationToken ct);
    Task SaveSyncBaseConfigAsync(AppConfig config, CancellationToken ct);

    Task<IReadOnlyList<ConfigBackupEntry>> ListAppConfigBackupsAsync(CancellationToken ct);
    Task<AppConfig?> RestoreAppConfigBackupAsync(string backupId, CancellationToken ct);
}
