namespace WhatAmIPlaying.Tests.Sync;

using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Serialization;
using WhatAmIPlaying.Sync;
using Xunit;

public sealed class LocalConfigStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly FakeTimeProvider _time;

    public LocalConfigStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"waip-store-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task AppConfig_AtomicWriteAndReadRoundtrip_PersistsAllFieldsAndLeavesNoTempFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new LocalConfigStore(_tempDir, PlatformKind.Windows, _time);

        // Missing file returns default config with current schemaVersion = 1 and AutoOnlineWhenReporting default.
        AppConfig initial = await store.LoadAppConfigAsync(ct);
        Assert.Equal(AppConfig.CurrentSchemaVersion, initial.SchemaVersion);
        Assert.Equal(PersonaOnlineMode.AutoOnlineWhenReporting, AppConfig.CreateDefault().PersonaOnlineMode);
        Assert.Equal(PersonaOnlineMode.AutoOnlineWhenReporting, initial.PersonaOnlineMode);
        Assert.Equal(_time.GetUtcNow(), initial.LastModifiedUtc);
        Assert.False(File.Exists(store.AppConfigPath));

        DateTimeOffset ruleTime = _time.GetUtcNow().AddMinutes(-5);
        DateTimeOffset overrideTime = _time.GetUtcNow().AddMinutes(-2);
        DateTimeOffset tombTime = _time.GetUtcNow().AddDays(-1);

        var config = AppConfig.CreateDefault("en-US", "dev-win", _time.GetUtcNow()) with
        {
            PersonaOnlineMode = PersonaOnlineMode.AutoOnlineWhenReporting,
            MusicDisplayMode = MusicDisplayMode.StaticApp,
            MusicTemplate = "Playing {title} by {artist}",
            MusicStaticTemplate = "Listening on {source}",
            AllowedMediaSources = ["spotify.exe", "musicbee.exe"],
            EntryDebounceSeconds = 999, // clamped to 60
            ExitGraceSeconds = 1,       // clamped to 2
            MediaTrackDebounceSeconds = 10,
            WindowsAfkMinutes = 8,
            WindowsFullscreenAfkMinutes = 25,
            CustomRules =
            [
                new Rule(
                    RuleId: "rule-hsr",
                    Platform: PlatformKind.Windows,
                    TargetPlatformId: "starrail.exe",
                    Tier: PriorityTier.NonSteamGame,
                    TrackingMode: TrackingMode.ProcessLifetime,
                    DisplayTemplate: "Honkai: Star Rail",
                    PathContains: "Star Rail",
                    WindowTitleRegex: null,
                    JvmMainTargetRegex: null,
                    AllowRawWindowTitle: false,
                    Enabled: true,
                    UpdatedAtUtc: ruleTime)
            ],
            PresetOverrides =
            [
                new RuleOverride("preset-genshin", false, "Genshin Impact", TrackingMode.ForegroundOnly, overrideTime)
            ],
            Tombstones =
            [
                new DeletionTombstone("rule-old", tombTime)
            ]
        };

        await store.SaveAppConfigAsync(config, ct);
        Assert.True(File.Exists(store.AppConfigPath));

        // Verify atomic move left no stray .tmp files behind.
        string[] tempFiles = Directory.GetFiles(_tempDir, "*.tmp");
        Assert.Empty(tempFiles);

        AppConfig reloaded = await store.LoadAppConfigAsync(ct);
        Assert.Equal(1, reloaded.SchemaVersion);
        Assert.Equal("en-US", reloaded.BroadcastLanguage);
        Assert.Equal(PersonaOnlineMode.AutoOnlineWhenReporting, reloaded.PersonaOnlineMode);
        Assert.Equal(MusicDisplayMode.StaticApp, reloaded.MusicDisplayMode);
        Assert.Equal(["spotify.exe", "musicbee.exe"], reloaded.AllowedMediaSources);
        Assert.Equal(60, reloaded.EntryDebounceSeconds);
        Assert.Equal(2, reloaded.ExitGraceSeconds);
        Assert.Equal(10, reloaded.MediaTrackDebounceSeconds);
        Assert.Equal(8, reloaded.WindowsAfkMinutes);
        Assert.Equal(25, reloaded.WindowsFullscreenAfkMinutes);
        Assert.Single(reloaded.CustomRules);
        Assert.Equal("rule-hsr", reloaded.CustomRules[0].RuleId);
        Assert.Equal("Honkai: Star Rail", reloaded.CustomRules[0].DisplayTemplate);
        Assert.Single(reloaded.PresetOverrides);
        Assert.Equal("preset-genshin", reloaded.PresetOverrides[0].PresetId);
        Assert.Single(reloaded.Tombstones);
        Assert.Equal("rule-old", reloaded.Tombstones[0].RuleId);
        Assert.Equal("dev-win", reloaded.LastModifiedByTag);
    }

    [Fact]
    public async Task LocalDeviceConfig_AutoInitializesAndRoundtrips_AndSegregatesFromSyncBase()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new LocalConfigStore(
            _tempDir,
            PlatformKind.Windows,
            _time,
            machineBindingHashProvider: () => "binding-hash-test-123");

        LocalDeviceConfig created = await store.LoadLocalDeviceConfigAsync(ct);
        Assert.True(File.Exists(store.LocalDevicePath));
        Assert.Equal(LocalDeviceConfig.CurrentLocalSchemaVersion, created.LocalSchemaVersion);
        Assert.NotEqual(Guid.Empty, created.Identity.InstallId);
        Assert.Equal(20, created.Identity.MachineId.Length);
        Assert.InRange(created.Identity.DeviceTag, (ushort)0x001, (ushort)0x0FFF);
        Assert.Equal("binding-hash-test-123", created.Identity.MachineBindingHash);

        // Reloading returns the exact same persisted DeviceIdentity.
        LocalDeviceConfig secondLoad = await store.LoadLocalDeviceConfigAsync(ct);
        Assert.Equal(created.Identity.InstallId, secondLoad.Identity.InstallId);
        Assert.Equal(created.Identity.LoginId, secondLoad.Identity.LoginId);
        Assert.Equal(created.Identity.DeviceTag, secondLoad.Identity.DeviceTag);
        Assert.Equal(created.Identity.MachineId, secondLoad.Identity.MachineId);

        LocalDeviceConfig updated = created with
        {
            AutoStartEnabled = true,
            MediaSyncEnabled = true,
            MediaPauseGraceMs = 5_000, // clamped to 15_000
            EnableNetEaseFallback = true,
            LastWindowBounds = new WindowBounds(120, 80, 1280, 720),
            UiTheme = "Dark",
            SyncTarget = new SyncTargetConfig(
                Provider: SyncProviderKind.WebDav,
                WebDavEndpointUrl: "https://dav.example.com/waip/",
                WebDavUsername: "alice",
                AllowPrivateLanWebDav: false,
                GitHubGistId: null,
                E2eEncryptionEnabled: true,
                LastSyncedUtc: _time.GetUtcNow(),
                LastSyncedRemoteEtag: "\"etag-1\"")
        };

        await store.SaveLocalDeviceConfigAsync(updated, ct);
        LocalDeviceConfig reloadedDevice = await store.LoadLocalDeviceConfigAsync(ct);
        Assert.True(reloadedDevice.AutoStartEnabled);
        Assert.True(reloadedDevice.MediaSyncEnabled);
        Assert.Equal(15_000, reloadedDevice.MediaPauseGraceMs);
        Assert.True(reloadedDevice.EnableNetEaseFallback);
        Assert.Equal(new WindowBounds(120, 80, 1280, 720), reloadedDevice.LastWindowBounds);
        Assert.Equal("Dark", reloadedDevice.UiTheme);
        Assert.Equal(SyncProviderKind.WebDav, reloadedDevice.SyncTarget.Provider);
        Assert.Equal("\"etag-1\"", reloadedDevice.SyncTarget.LastSyncedRemoteEtag);

        // Verify invalid theme values normalize cleanly to "Default" and legacy JSON missing uiTheme deserializes as "Default".
        await store.SaveLocalDeviceConfigAsync(reloadedDevice with { UiTheme = "unknown-theme" }, ct);
        LocalDeviceConfig normalizedDevice = await store.LoadLocalDeviceConfigAsync(ct);
        Assert.Equal("Default", normalizedDevice.UiTheme);

        string rawJson = await File.ReadAllTextAsync(store.LocalDevicePath, ct);
        string legacyJsonWithoutTheme = rawJson.Replace("\"uiTheme\": \"Default\"", "\"uiTheme\": null", StringComparison.Ordinal);
        await File.WriteAllTextAsync(store.LocalDevicePath, legacyJsonWithoutTheme, Encoding.UTF8, ct);
        LocalDeviceConfig legacyLoaded = await store.LoadLocalDeviceConfigAsync(ct);
        Assert.Equal("Default", legacyLoaded.UiTheme);

        // sync-base.json roundtrip is independent from waip-config.json and local-device.json.
        Assert.Null(await store.LoadSyncBaseConfigAsync(ct));

        AppConfig syncBase = AppConfig.CreateDefault("ja-JP", "sync-tag", _time.GetUtcNow());
        await store.SaveSyncBaseConfigAsync(syncBase, ct);
        Assert.True(File.Exists(store.SyncBasePath));

        AppConfig? loadedBase = await store.LoadSyncBaseConfigAsync(ct);
        Assert.NotNull(loadedBase);
        Assert.Equal("ja-JP", loadedBase.BroadcastLanguage);
        Assert.Equal("sync-tag", loadedBase.LastModifiedByTag);
        Assert.Empty(await store.ListAppConfigBackupsAsync(ct));
    }

    [Fact]
    public async Task RollingBackups_RetainsMax5NewestSnapshots_AndRestoresCleanly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new LocalConfigStore(_tempDir, PlatformKind.Windows, _time);

        // Save v1..v8: first write creates file (0 backups); next 7 overwrites create 7 snapshots, pruned to 5.
        for (int version = 1; version <= 8; version++)
        {
            AppConfig cfg = AppConfig.CreateDefault($"lang-v{version}", $"tag-{version}", _time.GetUtcNow());
            await store.SaveAppConfigAsync(cfg, ct);
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        IReadOnlyList<ConfigBackupEntry> backups = await store.ListAppConfigBackupsAsync(ct);
        Assert.Equal(LocalConfigStore.MaxRollingBackups, backups.Count);

        // Backups are sorted descending (newest first), holding pre-overwrite snapshots v7, v6, v5, v4, v3.
        for (int i = 0; i < backups.Count - 1; i++)
            Assert.True(backups[i].CreatedAtUtc >= backups[i + 1].CreatedAtUtc);

        string[] diskBackupFiles = Directory.GetFiles(store.BackupsDirectory, "waip-config.*.json");
        Assert.Equal(5, diskBackupFiles.Length);

        // Verify newest backup contains lang-v7 and oldest retained backup contains lang-v3 (v1 and v2 pruned).
        string newestBackupJson = await File.ReadAllTextAsync(Path.Combine(store.BackupsDirectory, backups[0].BackupId), ct);
        string oldestBackupJson = await File.ReadAllTextAsync(Path.Combine(store.BackupsDirectory, backups[^1].BackupId), ct);
        Assert.Contains("\"lang-v7\"", newestBackupJson, StringComparison.Ordinal);
        Assert.Contains("\"lang-v3\"", oldestBackupJson, StringComparison.Ordinal);

        // Restore the oldest retained backup (lang-v3) and verify active config switches to lang-v3.
        AppConfig? restored = await store.RestoreAppConfigBackupAsync(backups[^1].BackupId, ct);
        Assert.NotNull(restored);
        Assert.Equal("lang-v3", restored.BroadcastLanguage);

        AppConfig active = await store.LoadAppConfigAsync(ct);
        Assert.Equal("lang-v3", active.BroadcastLanguage);

        // Restore itself backed up the overwritten lang-v8 and kept rolling count capped at 5.
        IReadOnlyList<ConfigBackupEntry> backupsAfterRestore = await store.ListAppConfigBackupsAsync(ct);
        Assert.Equal(LocalConfigStore.MaxRollingBackups, backupsAfterRestore.Count);
        string latestBackupJson = await File.ReadAllTextAsync(Path.Combine(store.BackupsDirectory, backupsAfterRestore[0].BackupId), ct);
        Assert.Contains("\"lang-v8\"", latestBackupJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RollingBackups_SameMillisecondCollisionGuard_PreservesOrderAndCap()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new LocalConfigStore(_tempDir, PlatformKind.Windows, _time);

        // Do NOT advance _time: multiple saves at the exact same millisecond.
        for (int i = 1; i <= 7; i++)
        {
            await store.SaveAppConfigAsync(AppConfig.CreateDefault($"same-ms-{i}", "tag", _time.GetUtcNow()), ct);
        }

        IReadOnlyList<ConfigBackupEntry> backups = await store.ListAppConfigBackupsAsync(ct);
        Assert.Equal(LocalConfigStore.MaxRollingBackups, backups.Count);
        Assert.Equal(backups.Count, backups.Select(b => b.BackupId).Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../waip-config.json")]
    [InlineData("..\\waip-config.json")]
    [InlineData("subdir/waip-config.20261128T120000000Z.json")]
    [InlineData("waip-config.json")]
    [InlineData("waip-config.20261128T120000000Z.json")] // valid pattern but nonexistent
    public async Task RestoreAppConfigBackupAsync_RejectsInvalidOrMissingBackupId_WithoutTouchingActiveConfig(string badBackupId)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new LocalConfigStore(_tempDir, PlatformKind.Windows, _time);

        await store.SaveAppConfigAsync(AppConfig.CreateDefault("zh-CN", "tag", _time.GetUtcNow()), ct);
        byte[] beforeBytes = await File.ReadAllBytesAsync(store.AppConfigPath, ct);

        AppConfig? restored = await store.RestoreAppConfigBackupAsync(badBackupId, ct);
        Assert.Null(restored);

        byte[] afterBytes = await File.ReadAllBytesAsync(store.AppConfigPath, ct);
        Assert.Equal(beforeBytes, afterBytes);
    }

    [Fact]
    public async Task HardForwardVersionRefusal_SaveSchemaVersion2_ThrowsRejectedFutureSchemaWithoutModifyingDisk()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new LocalConfigStore(_tempDir, PlatformKind.Windows, _time);

        AppConfig validV1 = AppConfig.CreateDefault("zh-CN", "tag-v1", _time.GetUtcNow());
        await store.SaveAppConfigAsync(validV1, ct);
        byte[] existingAppConfigBytes = await File.ReadAllBytesAsync(store.AppConfigPath, ct);

        await store.SaveSyncBaseConfigAsync(validV1, ct);
        byte[] existingSyncBaseBytes = await File.ReadAllBytesAsync(store.SyncBasePath, ct);

        AppConfig futureV2 = validV1 with { SchemaVersion = 2, BroadcastLanguage = "future-lang" };

        FutureSchemaVersionException appEx = await Assert.ThrowsAsync<FutureSchemaVersionException>(
            () => store.SaveAppConfigAsync(futureV2, ct));
        Assert.Equal("REJECTED_FUTURE_SCHEMA", appEx.StatusCode);
        Assert.Equal(2, appEx.ObservedSchemaVersion);
        Assert.Equal(1, appEx.MaxSupportedSchemaVersion);

        // Existing waip-config.json MUST remain byte-identical and no backup created.
        Assert.Equal(existingAppConfigBytes, await File.ReadAllBytesAsync(store.AppConfigPath, ct));
        Assert.Empty(await store.ListAppConfigBackupsAsync(ct));

        FutureSchemaVersionException baseEx = await Assert.ThrowsAsync<FutureSchemaVersionException>(
            () => store.SaveSyncBaseConfigAsync(futureV2, ct));
        Assert.Equal("REJECTED_FUTURE_SCHEMA", baseEx.StatusCode);
        Assert.Equal(existingSyncBaseBytes, await File.ReadAllBytesAsync(store.SyncBasePath, ct));

        // LocalDeviceConfig also enforces localSchemaVersion <= 1.
        LocalDeviceConfig validDevice = await store.LoadLocalDeviceConfigAsync(ct);
        byte[] existingDeviceBytes = await File.ReadAllBytesAsync(store.LocalDevicePath, ct);
        FutureSchemaVersionException devEx = await Assert.ThrowsAsync<FutureSchemaVersionException>(
            () => store.SaveLocalDeviceConfigAsync(validDevice with { LocalSchemaVersion = 2 }, ct));
        Assert.Equal("REJECTED_FUTURE_SCHEMA", devEx.StatusCode);
        Assert.Equal(existingDeviceBytes, await File.ReadAllBytesAsync(store.LocalDevicePath, ct));
    }

    [Fact]
    public async Task HardForwardVersionRefusal_LoadAndRestoreSchemaVersion2Json_ThrowsRejectedFutureSchemaWithoutMutation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new LocalConfigStore(_tempDir, PlatformKind.Windows, _time);

        // Save valid v1 active config first.
        AppConfig validV1 = AppConfig.CreateDefault("zh-CN", "tag-v1", _time.GetUtcNow());
        await store.SaveAppConfigAsync(validV1, ct);
        byte[] validActiveBytes = await File.ReadAllBytesAsync(store.AppConfigPath, ct);

        // Craft a future v2 JSON with unknown future enum value and unknown future property.
        const string futureV2Json = """
            {
              "schemaVersion": 2,
              "broadcastLanguage": "zh-CN",
              "personaOnlineMode": "FutureQuantumMode",
              "brandNewFutureField": { "nested": true }
            }
            """;

        // Place v2 file in backups/ and verify Restore refuses before modifying active waip-config.json!
        Directory.CreateDirectory(store.BackupsDirectory);
        const string futureBackupId = "waip-config.20261128T123000000Z.json";
        await File.WriteAllTextAsync(Path.Combine(store.BackupsDirectory, futureBackupId), futureV2Json, Encoding.UTF8, ct);

        FutureSchemaVersionException restoreEx = await Assert.ThrowsAsync<FutureSchemaVersionException>(
            () => store.RestoreAppConfigBackupAsync(futureBackupId, ct));
        Assert.Equal("REJECTED_FUTURE_SCHEMA", restoreEx.StatusCode);
        Assert.Equal(2, restoreEx.ObservedSchemaVersion);
        Assert.Equal(validActiveBytes, await File.ReadAllBytesAsync(store.AppConfigPath, ct));

        // Directly placing v2 JSON into waip-config.json also throws REJECTED_FUTURE_SCHEMA on load.
        await File.WriteAllTextAsync(store.AppConfigPath, futureV2Json, Encoding.UTF8, ct);
        FutureSchemaVersionException loadEx = await Assert.ThrowsAsync<FutureSchemaVersionException>(
            () => store.LoadAppConfigAsync(ct));
        Assert.Equal("REJECTED_FUTURE_SCHEMA", loadEx.StatusCode);
        Assert.Equal(futureV2Json, await File.ReadAllTextAsync(store.AppConfigPath, ct));

        // Verify schemaVersion = 0 throws InvalidDataException.
        string zeroVersionJson = JsonSerializer.Serialize(
            validV1 with { SchemaVersion = 0 },
            WaipConfigJsonContext.Default.AppConfig);
        await File.WriteAllTextAsync(store.AppConfigPath, zeroVersionJson, Encoding.UTF8, ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAppConfigAsync(ct));
    }

    [Fact]
    public async Task AppConfig_LegacyJsonWithoutDisabledPresetCategories_DeserializesCleanlyAndNormalizesOnRoundtrip()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = new LocalConfigStore(_tempDir, PlatformKind.Windows, _time);

        const string legacyV1JsonWithoutDisabledCategories = """
            {
              "schemaVersion": 1,
              "broadcastLanguage": "en-US",
              "personaOnlineMode": "AutoOnlineWhenReporting",
              "musicDisplayMode": "LiveTrack",
              "musicTemplate": "🎵 {title} - {artist}",
              "musicStaticTemplate": "🎵 Listening on {source}",
              "allowedMediaSources": ["spotify.exe"],
              "entryDebounceSeconds": 12,
              "exitGraceSeconds": 4,
              "mediaTrackDebounceSeconds": 7,
              "windowsAfkMinutes": 5,
              "windowsFullscreenAfkMinutes": 15,
              "customRules": [],
              "presetOverrides": [],
              "tombstones": [],
              "lastModifiedUtc": "2026-11-28T12:00:00+00:00",
              "lastModifiedByTag": "legacy-win"
            }
            """;

        await File.WriteAllTextAsync(store.AppConfigPath, legacyV1JsonWithoutDisabledCategories, Encoding.UTF8, ct);
        AppConfig loadedLegacy = await store.LoadAppConfigAsync(ct);

        Assert.Equal(1, loadedLegacy.SchemaVersion);
        Assert.Equal("en-US", loadedLegacy.BroadcastLanguage);
        Assert.NotNull(loadedLegacy.DisabledPresetCategories);
        Assert.Empty(loadedLegacy.DisabledPresetCategories);

        // Explicit null value in JSON also normalizes cleanly to empty list.
        string legacyNullFieldJson = legacyV1JsonWithoutDisabledCategories.Replace(
            "\"lastModifiedByTag\": \"legacy-win\"",
            "\"lastModifiedByTag\": \"legacy-win\",\n  \"disabledPresetCategories\": null",
            StringComparison.Ordinal);
        await File.WriteAllTextAsync(store.AppConfigPath, legacyNullFieldJson, Encoding.UTF8, ct);
        AppConfig loadedNullField = await store.LoadAppConfigAsync(ct);
        Assert.NotNull(loadedNullField.DisabledPresetCategories);
        Assert.Empty(loadedNullField.DisabledPresetCategories);

        // Mixed-case, whitespace, and duplicate category entries normalize and pass SecretLeakScanner cleanly.
        AppConfig updated = loadedLegacy with
        {
            DisabledPresetCategories = [" Dev ", "ANIME_GAME", "", "   ", "dev"]
        };
        await store.SaveAppConfigAsync(updated, ct);

        string persistedJson = await File.ReadAllTextAsync(store.AppConfigPath, ct);
        Assert.Contains("\"disabledPresetCategories\"", persistedJson, StringComparison.Ordinal);
        Assert.False(SecretLeakScanner.ContainsPotentialSecret(persistedJson));

        AppConfig reloaded = await store.LoadAppConfigAsync(ct);
        Assert.Equal(["anime_game", "dev"], reloaded.DisabledPresetCategories);
    }
}
