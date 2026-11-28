namespace WhatAmIPlaying.Tests.Arbitration;

using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using WhatAmIPlaying.Core.Arbitration;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;

public enum EchoDeliveryMode
{
    /// <summary>Schedules echoes over FakeTimeProvider after port.EchoLatency (default 50ms).</summary>
    Delayed = 0,
    /// <summary>Test manually injects echoes via VirtualSteamCm helpers.</summary>
    Manual = 1
}

public readonly record struct SentReportRecord(ulong GameId, string ExtraInfo, long Timestamp);
public readonly record struct SentPersonaChangeRecord(bool Online, long Timestamp);

/// <summary>
/// Deterministic, in-memory simulated Steam CM hub hosting multiple concurrent ISteamPresencePort sessions
/// (Windows + Android, or Portable clone pairs) with configurable LWW serialization, ModID stripping (Fallback Mode),
/// per-link echo latency, echo coalescing, and adversarial event injection.
/// </summary>
public sealed class VirtualSteamCm : IAsyncDisposable
{
    public const ulong FallbackNormalizedShortcutGameId = 0x9000_0000_0200_0000UL;

    private readonly FakeTimeProvider _time;
    private readonly Lock _lock = new();
    private readonly List<VirtualSteamPort> _ports = [];
    private readonly List<ITimer> _pendingTimers = [];

    public VirtualSteamCm(FakeTimeProvider time)
    {
        _time = time;
    }

    public EchoDeliveryMode EchoMode { get; set; } = EchoDeliveryMode.Delayed;
    public bool StripModId { get; set; }
    public bool AutoSendInitialPersonaOnConnect { get; set; } = true;
    public ObservedPersonaKind HubPersonaKind { get; set; } = ObservedPersonaKind.Online;
    public uint HubOnlineSessionInstances { get; set; } = 1;

    public ulong CurrentHubGameId { get; private set; }
    public uint CurrentHubGamePlayedAppId { get; private set; }
    public string CurrentHubGameName { get; private set; } = string.Empty;

    public VirtualSteamPort CreatePort(string name, TimeSpan? echoLatency = null)
    {
        var port = new VirtualSteamPort(this, name, _time, echoLatency ?? TimeSpan.FromMilliseconds(50));
        lock (_lock)
            _ports.Add(port);
        return port;
    }

    internal void HandlePortConnect(VirtualSteamPort port, SteamConnectOptions options)
    {
        port.EmitEvent(new SteamSessionEvent.Connected(options.Credentials.SteamId64, HeartbeatSeconds: 30));

        if (!AutoSendInitialPersonaOnConnect)
            return;

        SteamSessionEvent.OwnPersonaObserved snapshot;
        lock (_lock)
        {
            snapshot = BuildHubPersonaSnapshotLocked();
        }

        DeliverPersonaToPort(port, snapshot, port.EchoLatency);
    }

    internal void HandlePortSetGamesPlayed(VirtualSteamPort sender, ulong shortcutGameId, string extraInfo)
    {
        ulong echoedGameId = StripModId ? FallbackNormalizedShortcutGameId : shortcutGameId;
        SteamSessionEvent.OwnPersonaObserved echo;
        List<VirtualSteamPort> targets;

        lock (_lock)
        {
            CurrentHubGamePlayedAppId = 0;
            CurrentHubGameId = echoedGameId;
            CurrentHubGameName = extraInfo;
            echo = BuildHubPersonaSnapshotLocked();
            targets = [.. _ports.Where(p => p.IsConnected)];
        }

        if (EchoMode == EchoDeliveryMode.Manual)
            return;

        foreach (VirtualSteamPort target in targets)
        {
            if (target.DropNextOwnEcho && ReferenceEquals(target, sender))
            {
                target.DropNextOwnEcho = false;
                continue;
            }
            DeliverPersonaToPort(target, echo, target.EchoLatency);
        }
    }

    internal void HandlePortClearGamesPlayed(VirtualSteamPort sender)
    {
        SteamSessionEvent.OwnPersonaObserved echo;
        List<VirtualSteamPort> targets;

        lock (_lock)
        {
            CurrentHubGamePlayedAppId = 0;
            CurrentHubGameId = 0;
            CurrentHubGameName = string.Empty;
            echo = BuildHubPersonaSnapshotLocked();
            targets = [.. _ports.Where(p => p.IsConnected)];
        }

        if (EchoMode == EchoDeliveryMode.Manual)
            return;

        foreach (VirtualSteamPort target in targets)
        {
            DeliverPersonaToPort(target, echo, target.EchoLatency);
        }
    }

    internal void HandlePortSetPersonaState(VirtualSteamPort sender, bool online)
    {
        lock (_lock)
        {
            if (HubPersonaKind != ObservedPersonaKind.Invisible)
            {
                HubPersonaKind = online ? ObservedPersonaKind.Online : ObservedPersonaKind.Offline;
                HubOnlineSessionInstances = online ? Math.Max(1u, HubOnlineSessionInstances) : 0u;
            }
        }
    }

    public void SetHubPresenceWithoutEcho(ulong gameId, uint gamePlayedAppId, string gameName)
    {
        lock (_lock)
        {
            CurrentHubGameId = gameId;
            CurrentHubGamePlayedAppId = gamePlayedAppId;
            CurrentHubGameName = gameName;
        }
    }

    public void InjectExternalShortcut(ulong externalShortcutGameId, string gameName)
    {
        SteamSessionEvent.OwnPersonaObserved echo;
        List<VirtualSteamPort> targets;
        lock (_lock)
        {
            CurrentHubGamePlayedAppId = 0;
            CurrentHubGameId = externalShortcutGameId;
            CurrentHubGameName = gameName;
            echo = BuildHubPersonaSnapshotLocked();
            targets = [.. _ports.Where(p => p.IsConnected)];
        }

        foreach (var target in targets)
            target.EmitEvent(echo);
    }

    public void InjectExternalClear()
    {
        SteamSessionEvent.OwnPersonaObserved echo;
        List<VirtualSteamPort> targets;
        lock (_lock)
        {
            CurrentHubGamePlayedAppId = 0;
            CurrentHubGameId = 0;
            CurrentHubGameName = string.Empty;
            echo = BuildHubPersonaSnapshotLocked();
            targets = [.. _ports.Where(p => p.IsConnected)];
        }

        foreach (var target in targets)
            target.EmitEvent(echo);
    }

    public void InjectRealSteamGame(uint appId, bool emitPlayingSessionChanged = true, bool emitOwnPersona = true)
    {
        SteamSessionEvent.OwnPersonaObserved echo;
        List<VirtualSteamPort> targets;
        lock (_lock)
        {
            CurrentHubGamePlayedAppId = appId;
            CurrentHubGameId = appId;
            CurrentHubGameName = appId == 0 ? string.Empty : $"SteamApp-{appId}";
            echo = BuildHubPersonaSnapshotLocked();
            targets = [.. _ports.Where(p => p.IsConnected)];
        }

        foreach (var target in targets)
        {
            if (emitOwnPersona)
                target.EmitEvent(echo);
            if (emitPlayingSessionChanged)
                target.EmitEvent(new SteamSessionEvent.PlayingSessionChanged(PlayingBlocked: appId != 0, PlayingAppId: appId));
        }
    }

    public void InjectOwnPersonaToPort(VirtualSteamPort port, SteamSessionEvent.OwnPersonaObserved persona)
        => port.EmitEvent(persona);

    public void InjectDisconnect(VirtualSteamPort port, SteamDisconnectReason reason, int? rawEResult = null)
        => port.ForceDisconnectFromServer(reason, rawEResult);

    private SteamSessionEvent.OwnPersonaObserved BuildHubPersonaSnapshotLocked()
    {
        int rawState = HubPersonaKind switch
        {
            ObservedPersonaKind.Offline => 0,
            ObservedPersonaKind.Online => 1,
            ObservedPersonaKind.Invisible => 7,
            _ => 0
        };

        return new SteamSessionEvent.OwnPersonaObserved(
            PersonaKind: HubPersonaKind,
            RawPersonaState: rawState,
            OnlineSessionInstances: HubOnlineSessionInstances,
            GamePlayedAppId: CurrentHubGamePlayedAppId,
            GameId: CurrentHubGameId,
            GameName: CurrentHubGameName);
    }

    private void DeliverPersonaToPort(VirtualSteamPort target, SteamSessionEvent.OwnPersonaObserved persona, TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
        {
            if (target.IsConnected)
                target.EmitEvent(persona);
            return;
        }

        ITimer? timer = null;
        timer = _time.CreateTimer(_ =>
        {
            if (target.IsConnected)
                target.EmitEvent(persona);

            lock (_lock)
            {
                if (timer is not null)
                    _pendingTimers.Remove(timer);
            }
            timer?.Dispose();
        }, null, delay, Timeout.InfiniteTimeSpan);

        lock (_lock)
            _pendingTimers.Add(timer);
    }

    public ValueTask DisposeAsync()
    {
        lock (_lock)
        {
            foreach (ITimer timer in _pendingTimers)
                timer.Dispose();
            _pendingTimers.Clear();
        }
        return ValueTask.CompletedTask;
    }
}

public sealed class VirtualSteamPort : ISteamPresencePort
{
    private readonly VirtualSteamCm _cm;
    private readonly FakeTimeProvider _time;
    private readonly Channel<SteamSessionEvent> _events = Channel.CreateUnbounded<SteamSessionEvent>();
    private readonly Lock _logLock = new();

    private readonly List<SentReportRecord> _sentReports = [];
    private readonly List<long> _sentClears = [];
    private readonly List<SentPersonaChangeRecord> _sentPersonaChanges = [];
    private int _connectCount;
    private int _disconnectCount;
    private bool _isConnected;

    internal VirtualSteamPort(VirtualSteamCm cm, string name, FakeTimeProvider time, TimeSpan echoLatency)
    {
        _cm = cm;
        Name = name;
        _time = time;
        EchoLatency = echoLatency;
    }

    public string Name { get; }
    public TimeSpan EchoLatency { get; set; }
    public bool DropNextOwnEcho { get; set; }
    public bool IsConnected => _isConnected;

    public int ConnectCount => Volatile.Read(ref _connectCount);
    public int DisconnectCount => Volatile.Read(ref _disconnectCount);

    public IReadOnlyList<SentReportRecord> SentReports
    {
        get { lock (_logLock) return [.. _sentReports]; }
    }

    public IReadOnlyList<long> SentClears
    {
        get { lock (_logLock) return [.. _sentClears]; }
    }

    public IReadOnlyList<SentPersonaChangeRecord> SentPersonaChanges
    {
        get { lock (_logLock) return [.. _sentPersonaChanges]; }
    }

    public int TotalPresencePacketsSent
    {
        get { lock (_logLock) return _sentReports.Count + _sentClears.Count; }
    }

    public void ClearRecordedMetrics()
    {
        lock (_logLock)
        {
            _sentReports.Clear();
            _sentClears.Clear();
            _sentPersonaChanges.Clear();
        }
    }

    public IAsyncEnumerable<SteamSessionEvent> Events => _events.Reader.ReadAllAsync();

    internal void EmitEvent(SteamSessionEvent ev) => _events.Writer.TryWrite(ev);

    internal void ForceDisconnectFromServer(SteamDisconnectReason reason, int? rawEResult)
    {
        _isConnected = false;
        EmitEvent(new SteamSessionEvent.Disconnected(reason, rawEResult));
    }

    public async IAsyncEnumerable<AuthProgress> BeginQrAuthAsync(string deviceFriendlyName, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return new AuthProgress.Connecting();
        await Task.CompletedTask;
    }

    public async IAsyncEnumerable<AuthProgress> BeginCredentialAuthAsync(
        string username,
        char[] passwordBuffer,
        string deviceFriendlyName,
        IAuthChallengeResponder responder,
        [EnumeratorCancellation] CancellationToken ct)
    {
        Array.Clear(passwordBuffer, 0, passwordBuffer.Length);
        yield return new AuthProgress.Connecting();
        await Task.CompletedTask;
    }

    public Task ConnectAsync(SteamConnectOptions options, CancellationToken ct)
    {
        _isConnected = true;
        Interlocked.Increment(ref _connectCount);
        _cm.HandlePortConnect(this, options);
        return Task.CompletedTask;
    }

    public Task SetGamesPlayedAsync(ulong shortcutGameId, string sanitizedExtraInfo, CancellationToken ct)
    {
        lock (_logLock)
            _sentReports.Add(new SentReportRecord(shortcutGameId, sanitizedExtraInfo, _time.GetTimestamp()));
        _cm.HandlePortSetGamesPlayed(this, shortcutGameId, sanitizedExtraInfo);
        return Task.CompletedTask;
    }

    public Task ClearGamesPlayedAsync(CancellationToken ct)
    {
        lock (_logLock)
            _sentClears.Add(_time.GetTimestamp());
        _cm.HandlePortClearGamesPlayed(this);
        return Task.CompletedTask;
    }

    public Task SetPersonaStateAsync(bool online, CancellationToken ct)
    {
        lock (_logLock)
            _sentPersonaChanges.Add(new SentPersonaChangeRecord(online, _time.GetTimestamp()));
        _cm.HandlePortSetPersonaState(this, online);
        return Task.CompletedTask;
    }

    public Task<bool> TryRotateRefreshTokenAsync(SteamCredentials current, CancellationToken ct)
        => Task.FromResult(false);

    public Task DisconnectAsync(CancellationToken ct)
    {
        bool wasConnected = _isConnected;
        _isConnected = false;
        Interlocked.Increment(ref _disconnectCount);
        if (wasConnected)
            EmitEvent(new SteamSessionEvent.Disconnected(SteamDisconnectReason.GracefulLocal, null));
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _events.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}

public sealed class TestActivityMonitor : IActivityMonitor
{
    private readonly Channel<ActivitySnapshot> _channel = Channel.CreateUnbounded<ActivitySnapshot>();
    public void Push(ActivitySnapshot snap) => _channel.Writer.TryWrite(snap);
    public IAsyncEnumerable<ActivitySnapshot> WatchAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);
    public Task<IReadOnlyList<SelectableApp>> ListSelectableAppsAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<SelectableApp>>([]);
}

public sealed class TestMediaMonitor : IMediaSessionMonitor
{
    private readonly Channel<MediaSnapshot?> _channel = Channel.CreateUnbounded<MediaSnapshot?>();
    public void Push(MediaSnapshot? snap) => _channel.Writer.TryWrite(snap);
    public IAsyncEnumerable<MediaSnapshot?> WatchAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);
}

public sealed class TestIdleMonitor : IIdleStateMonitor
{
    private readonly Channel<IdleState> _channel = Channel.CreateUnbounded<IdleState>();
    public void Push(IdleState idle) => _channel.Writer.TryWrite(idle);
    public IAsyncEnumerable<IdleState> WatchAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);
}

public sealed class TestLocalSteamDetector : ILocalSteamDetector
{
    private readonly Channel<bool> _channel = Channel.CreateUnbounded<bool>();
    public void Push(bool isRunning) => _channel.Writer.TryWrite(isRunning);
    public IAsyncEnumerable<bool> WatchLocalSteamGameRunningAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);
}

public sealed class TestNetworkMonitor : INetworkStateMonitor
{
    private readonly Channel<NetworkEvent> _channel = Channel.CreateUnbounded<NetworkEvent>();
    public void Push(NetworkEvent net) => _channel.Writer.TryWrite(net);
    public IAsyncEnumerable<NetworkEvent> WatchAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);
}

public sealed class InMemoryCredentialStore : ISecureCredentialStore
{
    private SteamCredentials? _steam;
    private readonly Dictionary<SyncSecretKind, SyncSecret> _secrets = [];

    public Task<CredentialReadResult<SteamCredentials>> ReadSteamCredentialsAsync(CancellationToken ct)
        => Task.FromResult(_steam is null
            ? new CredentialReadResult<SteamCredentials>(CredentialReadStatus.NotFound, null)
            : new CredentialReadResult<SteamCredentials>(CredentialReadStatus.Found, _steam));

    public Task WriteSteamCredentialsAsync(SteamCredentials credentials, CancellationToken ct)
    {
        _steam = credentials;
        return Task.CompletedTask;
    }

    public Task DeleteSteamCredentialsAsync(CancellationToken ct)
    {
        _steam = null;
        return Task.CompletedTask;
    }

    public Task<CredentialReadResult<SyncSecret>> ReadSyncSecretAsync(SyncSecretKind kind, CancellationToken ct)
        => Task.FromResult(_secrets.TryGetValue(kind, out SyncSecret? value)
            ? new CredentialReadResult<SyncSecret>(CredentialReadStatus.Found, value)
            : new CredentialReadResult<SyncSecret>(CredentialReadStatus.NotFound, null));

    public Task WriteSyncSecretAsync(SyncSecret secret, CancellationToken ct)
    {
        _secrets[secret.Kind] = secret;
        return Task.CompletedTask;
    }

    public Task DeleteSyncSecretAsync(SyncSecretKind kind, CancellationToken ct)
    {
        _secrets.Remove(kind);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryConfigStore : IConfigStore
{
    private AppConfig _appConfig;
    private LocalDeviceConfig _localConfig;
    private AppConfig? _syncBase;

    public InMemoryConfigStore(PlatformKind platform, TimeProvider time, ushort? fixedDeviceTag = null)
    {
        _appConfig = AppConfig.CreateDefault(broadcastLanguage: "en-US", nowUtc: time.GetUtcNow());
        var identity = DeviceIdentityFactory.CreateNew(platform);
        if (fixedDeviceTag is { } tag)
            identity = identity with { DeviceTag = tag };
        _localConfig = LocalDeviceConfig.CreateDefault(identity);
    }

    public Task<AppConfig> LoadAppConfigAsync(CancellationToken ct) => Task.FromResult(_appConfig);
    public Task SaveAppConfigAsync(AppConfig config, CancellationToken ct) { _appConfig = config; return Task.CompletedTask; }
    public Task<LocalDeviceConfig> LoadLocalDeviceConfigAsync(CancellationToken ct) => Task.FromResult(_localConfig);
    public Task SaveLocalDeviceConfigAsync(LocalDeviceConfig config, CancellationToken ct) { _localConfig = config; return Task.CompletedTask; }
    public Task<AppConfig?> LoadSyncBaseConfigAsync(CancellationToken ct) => Task.FromResult(_syncBase);
    public Task SaveSyncBaseConfigAsync(AppConfig config, CancellationToken ct) { _syncBase = config; return Task.CompletedTask; }
    public Task<IReadOnlyList<ConfigBackupEntry>> ListAppConfigBackupsAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<ConfigBackupEntry>>([]);
    public Task<AppConfig?> RestoreAppConfigBackupAsync(string backupId, CancellationToken ct)
        => Task.FromResult<AppConfig?>(null);
}

public sealed class NoOpConfigSyncPort : IConfigSyncPort
{
    public Task<SyncOperationResult> SyncNowAsync(CancellationToken ct)
        => Task.FromResult(new SyncOperationResult(true, "NO_CHANGES", 0, 0, 0));
    public Task<SyncOperationResult> TestConnectionAsync(SyncTargetConfig target, SyncSecret? authSecret, CancellationToken ct)
        => Task.FromResult(new SyncOperationResult(true, "OK", 0, 0, 0));
    public Task<string> ExportSanitizedJsonAsync(CancellationToken ct) => Task.FromResult("{}");
    public Task<SyncOperationResult> ImportJsonAsync(string jsonPayload, CancellationToken ct)
        => Task.FromResult(new SyncOperationResult(true, "OK", 0, 0, 0));
}

public static class TestHelpers
{
    public static SteamCredentials CreateCredentials(ulong steamId64 = 76561198012345678UL)
        => new("steam:test", "test_user", steamId64, "eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJ0ZXN0In0.sig1234567890", 1900000000);
}

/// <summary>
/// Wraps FakeTimeProvider so tests can inject NTP wall-clock jumps (+/- hours via SetWallClockSkew)
/// without altering the monotonic GetTimestamp() counter or prematurely firing monotonic timers.
/// </summary>
public sealed class NtpSkewableTimeProvider : TimeProvider
{
    private readonly FakeTimeProvider _inner;

    public NtpSkewableTimeProvider(DateTimeOffset startUtc)
    {
        _inner = new FakeTimeProvider(startUtc);
    }

    public FakeTimeProvider Inner => _inner;
    public TimeSpan WallClockSkew { get; set; } = TimeSpan.Zero;

    public void AdvanceMonotonic(TimeSpan delta) => _inner.Advance(delta);

    public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow() + WallClockSkew;
    public override long GetTimestamp() => _inner.GetTimestamp();
    public override long TimestampFrequency => _inner.TimestampFrequency;
    public override TimeZoneInfo LocalTimeZone => _inner.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        => _inner.CreateTimer(callback, state, dueTime, period);
}

public static class TestPump
{
    public static async Task SettleAsync(CancellationToken ct, int delayMs = 20)
    {
        for (int i = 0; i < 4; i++)
            await Task.Yield();
        await Task.Delay(delayMs, ct);
    }

    public static async Task AdvanceAndSettleAsync(FakeTimeProvider time, TimeSpan delta, CancellationToken ct, int settleMs = 20)
    {
        time.Advance(delta);
        await SettleAsync(ct, settleMs);
    }

    public static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct, int timeoutMs = 2000)
    {
        if (predicate())
            return;

        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            ct.ThrowIfCancellationRequested();
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("Timed out waiting for asynchronous state transition in test.");
            await Task.Delay(2, ct);
        }
    }

    public static async Task WaitConnectedAndFinishBootstrapAsync(
        FakeTimeProvider time,
        CancellationToken ct,
        params SteamSessionSupervisor[] supervisors)
    {
        await WaitUntilAsync(() => supervisors.All(s => s.GetDashboardSnapshot().LiveMatch.IsSteamConnected), ct);
        // Deliver 50ms initial OwnPersonaObserved from VirtualSteamCm
        await AdvanceAndSettleAsync(time, TimeSpan.FromMilliseconds(100), ct);
        await WaitUntilAsync(() => supervisors.All(s => s.StateMachine.ObservedPersona != ObservedPersonaKind.Unknown), ct);
        // Complete initial Idle bootstrap window (1.5s)
        await AdvanceAndSettleAsync(time, TimeSpan.FromSeconds(2), ct);
    }
}
