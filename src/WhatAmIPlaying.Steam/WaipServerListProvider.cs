using System.Net;
using SteamKit2;
using SteamKit2.Discovery;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Sanitization;

namespace WhatAmIPlaying.Steam;

/// <summary>
/// Fault-tolerant <see cref="IServerListProvider"/> shared across ephemeral authentication and persistent
/// CM sessions. Loads the CM directory with an explicit 6s ceiling and graceful multi-region fallback
/// (never throwing out of <see cref="FetchServerListAsync()"/>), and retains bad-node demotion scores
/// across reconnects.
/// </summary>
internal sealed class WaipServerListProvider : IServerListProvider
{
    internal static readonly TimeSpan DefaultRefreshInterval = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan DefaultFailureRetryCooldown = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan DefaultDirectoryLoadTimeout = TimeSpan.FromSeconds(6);
    internal static readonly TimeSpan DefaultBadServerMemoryDuration = TimeSpan.FromMinutes(5);

    internal static readonly IReadOnlyList<ServerRecord> FallbackServers =
    [
        ServerRecord.CreateWebSocketServer("cmp1-sea1.steamserver.net:443"),
        ServerRecord.CreateWebSocketServer("cmp2-sea1.steamserver.net:443"),
        ServerRecord.CreateWebSocketServer("cmp1-fra1.steamserver.net:443"),
        ServerRecord.CreateWebSocketServer("cmp1-iad1.steamserver.net:443"),
        ServerRecord.CreateDnsSocketServer("ext1-sea1.steamserver.net:27017"),
        ServerRecord.CreateDnsSocketServer("ext2-sea1.steamserver.net:27017")
    ];

    private readonly TimeProvider _time;
    private readonly DiagnosticRingBuffer? _diagnostics;
    private readonly Func<SteamConfiguration> _directoryConfigFactory;
    private readonly Func<SteamConfiguration, CancellationToken, Task<IReadOnlyCollection<ServerRecord>>> _directoryLoader;
    private readonly TimeSpan _refreshInterval;
    private readonly TimeSpan _failureRetryCooldown;
    private readonly TimeSpan _directoryLoadTimeout;
    private readonly TimeSpan _badServerMemoryDuration;

    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _badServers = new(StringComparer.OrdinalIgnoreCase);

    private List<ServerRecord> _cachedServers = [];
    private DateTimeOffset _lastSuccessfulRefreshUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastFailedRefreshUtc = DateTimeOffset.MinValue;

    public WaipServerListProvider(
        TimeProvider timeProvider,
        DiagnosticRingBuffer? diagnostics,
        Func<SteamConfiguration> directoryConfigFactory,
        Func<SteamConfiguration, CancellationToken, Task<IReadOnlyCollection<ServerRecord>>>? directoryLoader = null,
        TimeSpan? refreshInterval = null,
        TimeSpan? directoryLoadTimeout = null,
        TimeSpan? badServerMemoryDuration = null,
        TimeSpan? failureRetryCooldown = null)
    {
        _time = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _diagnostics = diagnostics;
        _directoryConfigFactory = directoryConfigFactory ?? throw new ArgumentNullException(nameof(directoryConfigFactory));
        _directoryLoader = directoryLoader ?? SteamDirectory.LoadAsync;
        _refreshInterval = refreshInterval ?? DefaultRefreshInterval;
        _directoryLoadTimeout = directoryLoadTimeout ?? DefaultDirectoryLoadTimeout;
        _badServerMemoryDuration = badServerMemoryDuration ?? DefaultBadServerMemoryDuration;
        _failureRetryCooldown = failureRetryCooldown ?? DefaultFailureRetryCooldown;
    }

    /// <summary>
    /// Returns a fresh UTC timestamp so SteamKit2's <see cref="SmartCMServerList"/> (which compares against
    /// <see cref="DateTime.UtcNow"/> with a 7-day threshold) never spuriously replaces its list mid-retry.
    /// Actual refresh TTL (30 minutes) is enforced internally using <see cref="TimeProvider"/>.
    /// </summary>
    public DateTime LastServerListRefresh => DateTime.UtcNow;

    public Task<IEnumerable<ServerRecord>> FetchServerListAsync()
        => FetchServerListAsync(CancellationToken.None);

    public async Task<IEnumerable<ServerRecord>> FetchServerListAsync(CancellationToken ct)
    {
        DateTimeOffset now = _time.GetUtcNow();
        if (!NeedsRefreshLocked(now))
            return BuildOrderedSnapshot(now);

        await _refreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = _time.GetUtcNow();
            if (!NeedsRefreshLocked(now))
                return BuildOrderedSnapshot(now);

            await RefreshFromDirectorySafeAsync(ct).ConfigureAwait(false);
            return BuildOrderedSnapshot(_time.GetUtcNow());
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public Task UpdateServerListAsync(IEnumerable<ServerRecord> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        List<ServerRecord> normalized = NormalizeLoadedServers(endpoints, appendMissingFallbacks: false);
        if (normalized.Count > 0)
        {
            lock (_stateLock)
            {
                _cachedServers = normalized;
                _lastSuccessfulRefreshUtc = _time.GetUtcNow();
            }
        }

        return Task.CompletedTask;
    }

    public void MarkBad(ServerRecord? record)
    {
        if (record is null)
            return;

        MarkBad(record.EndPoint, record.ProtocolTypes);
    }

    public void MarkBad(EndPoint? endPoint, ProtocolTypes protocolTypes)
    {
        if (endPoint is null)
            return;

        string key = BuildServerKey(endPoint, protocolTypes);
        lock (_stateLock)
        {
            _badServers[key] = _time.GetUtcNow();
        }
    }

    public void MarkGood(ServerRecord? record)
    {
        if (record is null)
            return;

        MarkGood(record.EndPoint, record.ProtocolTypes);
    }

    public void MarkGood(EndPoint? endPoint, ProtocolTypes protocolTypes)
    {
        if (endPoint is null)
            return;

        string key = BuildServerKey(endPoint, protocolTypes);
        lock (_stateLock)
        {
            _badServers.Remove(key);
        }
    }

    public async Task<ServerRecord?> SelectNextCandidateAsync(
        ProtocolTypes protocolMask,
        ISet<string>? excludeKeys = null,
        CancellationToken ct = default)
    {
        IEnumerable<ServerRecord> ordered = await FetchServerListAsync(ct).ConfigureAwait(false);

        foreach (ServerRecord candidate in ordered)
        {
            ProtocolTypes matching = candidate.ProtocolTypes & protocolMask;
            if (matching == 0)
                continue;

            ProtocolTypes chosenProtocol = (matching & ProtocolTypes.WebSocket) != 0
                ? ProtocolTypes.WebSocket
                : (matching & ProtocolTypes.Tcp) != 0
                    ? ProtocolTypes.Tcp
                    : matching;

            string key = BuildServerKey(candidate.EndPoint, chosenProtocol);
            if (excludeKeys is not null && excludeKeys.Contains(key))
                continue;

            return ServerRecord.CreateServer(candidate.GetHost(), candidate.GetPort(), chosenProtocol);
        }

        return null;
    }

    public static string BuildServerKey(ServerRecord record)
        => BuildServerKey(record.EndPoint, record.ProtocolTypes);

    public static string BuildServerKey(EndPoint endPoint, ProtocolTypes protocolTypes)
    {
        string host;
        int port;
        if (endPoint is DnsEndPoint dns)
        {
            host = dns.Host;
            port = dns.Port;
        }
        else if (endPoint is IPEndPoint ip)
        {
            host = ip.Address.ToString();
            port = ip.Port;
        }
        else
        {
            host = endPoint.ToString() ?? string.Empty;
            port = 0;
        }

        string protoTag = (protocolTypes & ProtocolTypes.WebSocket) != 0
            ? "ws"
            : (protocolTypes & ProtocolTypes.Tcp) != 0
                ? "tcp"
                : ((int)protocolTypes).ToString();

        return $"{host.ToLowerInvariant()}:{port}|{protoTag}";
    }

    private bool NeedsRefreshLocked(DateTimeOffset now)
    {
        lock (_stateLock)
        {
            if (_cachedServers.Count > 0
                && _lastSuccessfulRefreshUtc != DateTimeOffset.MinValue
                && now - _lastSuccessfulRefreshUtc < _refreshInterval)
            {
                return false;
            }

            if (_lastFailedRefreshUtc != DateTimeOffset.MinValue
                && now - _lastFailedRefreshUtc < _failureRetryCooldown)
            {
                return false;
            }

            return true;
        }
    }

    private async Task RefreshFromDirectorySafeAsync(CancellationToken ct)
    {
        using var timeoutCts = new CancellationTokenSource(_directoryLoadTimeout, _time);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        int loadedCount = 0;
        bool loadedSucceeded = false;

        try
        {
            SteamConfiguration dirConfig = _directoryConfigFactory();
            IReadOnlyCollection<ServerRecord> loaded = await _directoryLoader(dirConfig, linkedCts.Token).ConfigureAwait(false);
            List<ServerRecord> normalized = NormalizeLoadedServers(loaded, appendMissingFallbacks: true);

            if (normalized.Count > 0)
            {
                lock (_stateLock)
                {
                    _cachedServers = normalized;
                    _lastSuccessfulRefreshUtc = _time.GetUtcNow();
                    _lastFailedRefreshUtc = DateTimeOffset.MinValue;
                }

                loadedCount = normalized.Count;
                loadedSucceeded = true;
            }
            else
            {
                RecordDirectoryFallback("EMPTY_LIST");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            RecordDirectoryFallback(SteamConnectErrorCodes.ConnectTimeout);
        }
        catch (Exception ex)
        {
            string classified = SteamConnectErrorClassifier.Classify(ex, usedProxy: false);
            RecordDirectoryFallback($"{classified}:{ex.GetType().Name}");
        }

        if (loadedSucceeded)
        {
            _diagnostics?.Record(
                DiagnosticLevel.Info,
                "Steam",
                "STEAM_DIR_FETCH_OK",
                $"Loaded {loadedCount} Steam CM server candidates.");
        }
    }

    private void RecordDirectoryFallback(string reasonCode)
    {
        lock (_stateLock)
        {
            _lastFailedRefreshUtc = _time.GetUtcNow();
        }

        _diagnostics?.Record(
            DiagnosticLevel.Warning,
            "Steam",
            "STEAM_DIR_FETCH_FAILED",
            $"SteamDirectory load failed ({reasonCode}); using multi-region built-in CM fallback list.");
    }

    private ServerRecord[] BuildOrderedSnapshot(DateTimeOffset now)
    {
        lock (_stateLock)
        {
            // Prune expired bad-node timestamps.
            if (_badServers.Count > 0)
            {
                List<string>? expired = null;
                foreach (KeyValuePair<string, DateTimeOffset> entry in _badServers)
                {
                    if (now - entry.Value >= _badServerMemoryDuration)
                    {
                        expired ??= [];
                        expired.Add(entry.Key);
                    }
                }

                if (expired is not null)
                {
                    foreach (string key in expired)
                        _badServers.Remove(key);
                }
            }

            IReadOnlyList<ServerRecord> source = _cachedServers.Count > 0 ? _cachedServers : FallbackServers;
            var indexed = new (ServerRecord Record, DateTimeOffset BadTimestamp, int Index)[source.Count];
            for (int i = 0; i < source.Count; i++)
            {
                ServerRecord rec = source[i];
                string key = BuildServerKey(rec);
                DateTimeOffset badTs = _badServers.TryGetValue(key, out DateTimeOffset ts)
                    ? ts
                    : DateTimeOffset.MinValue;
                indexed[i] = (rec, badTs, i);
            }

            Array.Sort(indexed, static (a, b) =>
            {
                int badCmp = a.BadTimestamp.CompareTo(b.BadTimestamp);
                return badCmp != 0 ? badCmp : a.Index.CompareTo(b.Index);
            });

            var result = new ServerRecord[indexed.Length];
            for (int i = 0; i < indexed.Length; i++)
                result[i] = indexed[i].Record;

            return result;
        }
    }

    private static List<ServerRecord> NormalizeLoadedServers(IEnumerable<ServerRecord>? raw, bool appendMissingFallbacks)
    {
        var result = new List<ServerRecord>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasWs = false;
        bool hasTcp = false;

        if (raw is not null)
        {
            foreach (ServerRecord record in raw)
            {
                if (record is null)
                    continue;

                if ((record.ProtocolTypes & (ProtocolTypes.WebSocket | ProtocolTypes.Tcp)) == 0)
                    continue;

                string key = BuildServerKey(record);
                if (!seen.Add(key))
                    continue;

                result.Add(record);
                if ((record.ProtocolTypes & ProtocolTypes.WebSocket) != 0)
                    hasWs = true;
                if ((record.ProtocolTypes & ProtocolTypes.Tcp) != 0)
                    hasTcp = true;
            }
        }

        if (appendMissingFallbacks && result.Count > 0)
        {
            if (!hasWs)
            {
                foreach (ServerRecord fb in FallbackServers)
                {
                    if ((fb.ProtocolTypes & ProtocolTypes.WebSocket) != 0 && seen.Add(BuildServerKey(fb)))
                        result.Add(fb);
                }
            }

            if (!hasTcp)
            {
                foreach (ServerRecord fb in FallbackServers)
                {
                    if ((fb.ProtocolTypes & ProtocolTypes.Tcp) != 0 && seen.Add(BuildServerKey(fb)))
                        result.Add(fb);
                }
            }
        }

        return result;
    }
}
