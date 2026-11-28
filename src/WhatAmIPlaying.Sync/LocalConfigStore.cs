namespace WhatAmIPlaying.Sync;

using System.Globalization;
using WhatAmIPlaying.Core.Arbitration;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;

/// <summary>
/// Atomic, schema-version-guarded JSON configuration store implementing <see cref="IConfigStore"/>.
/// Strictly segregates synced <c>waip-config.json</c> from device-local <c>local-device.json</c>
/// and maintains rolling 5 pre-overwrite backups in <c>backups/</c>.
/// </summary>
public sealed class LocalConfigStore : IConfigStore
{
    public const string AppConfigFileName = "waip-config.json";
    public const string LocalDeviceFileName = "local-device.json";
    public const string SyncBaseFileName = "sync-base.json";
    public const string BackupsDirectoryName = "backups";
    public const int MaxRollingBackups = 5;

    private const string BackupPrefix = "waip-config.";
    private const string BackupSuffix = ".json";
    private const string BackupTimestampFormat = "yyyyMMddTHHmmssfffZ";

    private readonly string _baseDirectory;
    private readonly string _appConfigPath;
    private readonly string _localDevicePath;
    private readonly string _syncBasePath;
    private readonly string _backupsDirectory;
    private readonly PlatformKind _platform;
    private readonly TimeProvider _time;
    private readonly Func<string?>? _machineBindingHashProvider;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    public LocalConfigStore(
        string baseDirectory,
        PlatformKind platform = PlatformKind.Unknown,
        TimeProvider? timeProvider = null,
        Func<string?>? machineBindingHashProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);

        _baseDirectory = Path.GetFullPath(baseDirectory);
        _appConfigPath = Path.Combine(_baseDirectory, AppConfigFileName);
        _localDevicePath = Path.Combine(_baseDirectory, LocalDeviceFileName);
        _syncBasePath = Path.Combine(_baseDirectory, SyncBaseFileName);
        _backupsDirectory = Path.Combine(_baseDirectory, BackupsDirectoryName);
        _platform = platform == PlatformKind.Unknown ? DetectCurrentPlatform() : platform;
        _time = timeProvider ?? TimeProvider.System;
        _machineBindingHashProvider = machineBindingHashProvider;
    }

    public string BaseDirectory => _baseDirectory;
    public string AppConfigPath => _appConfigPath;
    public string LocalDevicePath => _localDevicePath;
    public string SyncBasePath => _syncBasePath;
    public string BackupsDirectory => _backupsDirectory;

    public async Task<AppConfig> LoadAppConfigAsync(CancellationToken ct)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_appConfigPath))
                return AppConfig.CreateDefault(nowUtc: _time.GetUtcNow());

            string json = await File.ReadAllTextAsync(_appConfigPath, ct).ConfigureAwait(false);
            return AppConfigJsonCodec.DeserializeAppConfig(json);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveAppConfigAsync(AppConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        // Hard forward-version refusal before acquiring lock or touching any file.
        AppConfigJsonCodec.ValidateAppConfigSchemaVersion(config.SchemaVersion);

        byte[] payload = AppConfigJsonCodec.SerializeAppConfigUtf8(config);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await CreateRollingBackupIfExistingLockedAsync(ct).ConfigureAwait(false);
            await WriteFileAtomicallyAsync(_appConfigPath, payload, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<LocalDeviceConfig> LoadLocalDeviceConfigAsync(CancellationToken ct)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_localDevicePath))
            {
                DeviceIdentity identity = DeviceIdentityFactory.CreateNew(_platform, _machineBindingHashProvider?.Invoke());
                LocalDeviceConfig created = LocalDeviceConfig.CreateDefault(identity);
                byte[] bytes = AppConfigJsonCodec.SerializeLocalDeviceConfigUtf8(created);
                await WriteFileAtomicallyAsync(_localDevicePath, bytes, ct).ConfigureAwait(false);
                return created;
            }

            string json = await File.ReadAllTextAsync(_localDevicePath, ct).ConfigureAwait(false);
            return AppConfigJsonCodec.DeserializeLocalDeviceConfig(json);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveLocalDeviceConfigAsync(LocalDeviceConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        AppConfigJsonCodec.ValidateLocalDeviceSchemaVersion(config.LocalSchemaVersion);

        byte[] payload = AppConfigJsonCodec.SerializeLocalDeviceConfigUtf8(config);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WriteFileAtomicallyAsync(_localDevicePath, payload, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<AppConfig?> LoadSyncBaseConfigAsync(CancellationToken ct)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_syncBasePath))
                return null;

            string json = await File.ReadAllTextAsync(_syncBasePath, ct).ConfigureAwait(false);
            return AppConfigJsonCodec.DeserializeAppConfig(json);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveSyncBaseConfigAsync(AppConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        AppConfigJsonCodec.ValidateAppConfigSchemaVersion(config.SchemaVersion);

        byte[] payload = AppConfigJsonCodec.SerializeAppConfigUtf8(config);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WriteFileAtomicallyAsync(_syncBasePath, payload, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<IReadOnlyList<ConfigBackupEntry>> ListAppConfigBackupsAsync(CancellationToken ct)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(_backupsDirectory))
                return [];

            List<string> files = EnumerateBackupFilesSortedDescendingLocked();
            if (files.Count == 0)
                return [];

            var entries = new List<ConfigBackupEntry>(files.Count);
            foreach (string fullPath in files)
            {
                var info = new FileInfo(fullPath);
                if (!info.Exists)
                    continue;

                DateTimeOffset createdUtc = TryParseBackupTimestamp(info.Name, out DateTimeOffset parsed)
                    ? parsed
                    : new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);

                entries.Add(new ConfigBackupEntry(info.Name, createdUtc, info.Length));
            }

            return entries;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<AppConfig?> RestoreAppConfigBackupAsync(string backupId, CancellationToken ct)
    {
        if (!IsValidBackupFileName(backupId))
            return null;

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string backupPath = Path.Combine(_backupsDirectory, backupId);
            if (!File.Exists(backupPath))
                return null;

            string json = await File.ReadAllTextAsync(backupPath, ct).ConfigureAwait(false);
            AppConfig restored = AppConfigJsonCodec.DeserializeAppConfig(json);
            byte[] payload = AppConfigJsonCodec.SerializeAppConfigUtf8(restored);

            await CreateRollingBackupIfExistingLockedAsync(ct).ConfigureAwait(false);
            await WriteFileAtomicallyAsync(_appConfigPath, payload, ct).ConfigureAwait(false);
            return restored;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task CreateRollingBackupIfExistingLockedAsync(CancellationToken ct)
    {
        if (!File.Exists(_appConfigPath))
            return;

        Directory.CreateDirectory(_backupsDirectory);

        byte[] previousBytes = await File.ReadAllBytesAsync(_appConfigPath, ct).ConfigureAwait(false);
        string backupPath = AllocateUniqueBackupPathLocked(_time.GetUtcNow());
        await WriteFileAtomicallyAsync(backupPath, previousBytes, ct).ConfigureAwait(false);

        PruneOldBackupsLocked();
    }

    private string AllocateUniqueBackupPathLocked(DateTimeOffset utcNow)
    {
        string stamp = utcNow.ToUniversalTime().ToString(BackupTimestampFormat, CultureInfo.InvariantCulture);
        string baseName = $"{BackupPrefix}{stamp}{BackupSuffix}";
        string candidate = Path.Combine(_backupsDirectory, baseName);
        if (!File.Exists(candidate))
            return candidate;

        // Same-millisecond collision guard: underscore ('_' = 95) sorts strictly after '.' (46)
        // in Ordinal comparison, preserving exact chronological ordering.
        for (int seq = 1; seq < 10_000; seq++)
        {
            string suffixed = Path.Combine(_backupsDirectory, $"{BackupPrefix}{stamp}_{seq:D2}{BackupSuffix}");
            if (!File.Exists(suffixed))
                return suffixed;
        }

        return Path.Combine(_backupsDirectory, $"{BackupPrefix}{stamp}_{Guid.NewGuid():N}{BackupSuffix}");
    }

    private void PruneOldBackupsLocked()
    {
        List<string> files = EnumerateBackupFilesSortedDescendingLocked();
        for (int i = MaxRollingBackups; i < files.Count; i++)
        {
            try
            {
                File.Delete(files[i]);
            }
            catch (IOException)
            {
                // Best-effort cleanup of stale backup files.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private List<string> EnumerateBackupFilesSortedDescendingLocked()
    {
        var matches = new List<string>();
        foreach (string path in Directory.EnumerateFiles(_backupsDirectory, $"{BackupPrefix}*{BackupSuffix}"))
        {
            string name = Path.GetFileName(path);
            if (IsValidBackupFileName(name))
                matches.Add(path);
        }

        matches.Sort(static (a, b) => string.CompareOrdinal(Path.GetFileName(b), Path.GetFileName(a)));
        return matches;
    }

    private static bool IsValidBackupFileName(string? backupId)
    {
        if (string.IsNullOrWhiteSpace(backupId))
            return false;

        if (!string.Equals(Path.GetFileName(backupId), backupId, StringComparison.Ordinal))
            return false;

        if (backupId.Contains("..", StringComparison.Ordinal)
            || backupId.Contains('/')
            || backupId.Contains('\\'))
        {
            return false;
        }

        return backupId.StartsWith(BackupPrefix, StringComparison.Ordinal)
               && backupId.EndsWith(BackupSuffix, StringComparison.Ordinal)
               && backupId.Length > BackupPrefix.Length + BackupSuffix.Length;
    }

    private static bool TryParseBackupTimestamp(string fileName, out DateTimeOffset timestampUtc)
    {
        timestampUtc = default;
        if (!IsValidBackupFileName(fileName))
            return false;

        ReadOnlySpan<char> core = fileName.AsSpan(BackupPrefix.Length, fileName.Length - BackupPrefix.Length - BackupSuffix.Length);
        int underscore = core.IndexOf('_');
        if (underscore >= 0)
            core = core[..underscore];

        return DateTimeOffset.TryParseExact(
            core,
            BackupTimestampFormat,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out timestampUtc);
    }

    private static async Task WriteFileAtomicallyAsync(string targetPath, byte[] utf8Bytes, CancellationToken ct)
    {
        string directory = Path.GetDirectoryName(targetPath)
            ?? throw new InvalidOperationException($"Cannot determine directory for target path '{targetPath}'.");
        Directory.CreateDirectory(directory);

        string tempPath = Path.Combine(directory, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.Asynchronous))
            {
                await fs.WriteAsync(utf8Bytes, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteSilently(tempPath);
            throw;
        }
    }

    private static void TryDeleteSilently(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static PlatformKind DetectCurrentPlatform()
    {
        if (OperatingSystem.IsAndroid())
            return PlatformKind.Android;
        if (OperatingSystem.IsWindows())
            return PlatformKind.Windows;
        return PlatformKind.Unknown;
    }
}
