namespace WhatAmIPlaying.Core.Arbitration;

using WhatAmIPlaying.Core.Ports;

/// <summary>
/// Token bucket (capacity=2, refill=1 per 10s) + Size-1 Coalescing Slot with atomic monotonic _intentEpoch.
/// Includes all audit fixes:
///   - [P0-1] ResetLocalState(): 0-packet invalidation for passive exits from ActiveOwner (prevents stale coalesced sends &amp; dedup black holes).
///   - [P1-2] Atomic Emergency Clear purging coalesced slot + wire-synchronized PresenceDispatched callback.
///   - [P1-3] Remainder-preserving RefillTokensLocked() &amp; timer-jitter-safe looped FlushAfterDelayAsync().
/// </summary>
public sealed class PresenceRateLimiter : IAsyncDisposable
{
    public const int MaxTokens = 2;
    public static readonly TimeSpan RefillInterval = TimeSpan.FromSeconds(10);

    private readonly ISteamPresencePort _port;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _wireLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();

    private readonly Lock _stateLock = new();
    private long _intentEpoch;
    private int _tokens = MaxTokens;
    private long _lastRefillTimestamp;
    private PendingReport? _coalescedSlot;
    private (ulong GameId, string Name)? _lastDispatched;
    private bool _disposed;

    public event Action<ulong, string, long>? PresenceDispatched;
    public event Action<long>? PresenceCleared;

    private readonly record struct PendingReport(ulong GameId, string ExtraInfo, long Epoch);

    public PresenceRateLimiter(ISteamPresencePort port, TimeProvider time)
    {
        _port = port;
        _time = time;
        _lastRefillTimestamp = time.GetTimestamp();
    }

    public int AvailableTokens
    {
        get
        {
            lock (_stateLock)
            {
                RefillTokensLocked();
                return _tokens;
            }
        }
    }

    public bool HasPendingCoalescedReport
    {
        get
        {
            lock (_stateLock)
                return _coalescedSlot is not null;
        }
    }

    /// <summary>
    /// Local-only invalidation (0 wire packets) ([P0-1]).
    /// MUST be called by FSM on every transition out of ActiveOwner that does NOT invoke ClearAsync
    /// (YieldedToPeer, ExternalClear, Disconnected).
    /// </summary>
    public void ResetLocalState()
    {
        lock (_stateLock)
        {
            ++_intentEpoch;
            _coalescedSlot = null;
            _lastDispatched = null;
        }
    }

    /// <summary>
    /// Synchronously invalidates any coalesced report and reserves an atomic Clear epoch so FSM can release its
    /// state lock immediately without allowing a queued report to slip out before CompleteClearAsync runs.
    /// </summary>
    internal long ReserveClearEpoch(bool isEmergency)
    {
        lock (_stateLock)
        {
            long epoch = ++_intentEpoch;
            _coalescedSlot = null;
            if (!isEmergency)
            {
                RefillTokensLocked();
                if (_tokens > 0)
                {
                    if (_tokens == MaxTokens)
                        _lastRefillTimestamp = _time.GetTimestamp();
                    _tokens--;
                }
            }
            return epoch;
        }
    }

    internal async Task CompleteClearAsync(long epoch, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        await _wireLock.WaitAsync(linked.Token);
        try
        {
            lock (_stateLock)
            {
                if (_intentEpoch != epoch)
                    return;
            }

            await _port.ClearGamesPlayedAsync(linked.Token);
            long sentTs = _time.GetTimestamp();

            lock (_stateLock)
            {
                if (_intentEpoch == epoch)
                    _lastDispatched = null;
            }

            PresenceCleared?.Invoke(sentTs);
        }
        finally
        {
            _wireLock.Release();
        }
    }

    public async Task EnqueueReportAsync(ulong gameId, string extraInfo, CancellationToken ct)
    {
        long epoch;
        bool canSendNow;

        lock (_stateLock)
        {
            if (_disposed)
                return;

            RefillTokensLocked();

            if (_lastDispatched is { } prev
                && prev.GameId == gameId
                && string.Equals(prev.Name, extraInfo, StringComparison.Ordinal)
                && _coalescedSlot is null)
            {
                return; // Strict deduplication
            }

            if (_coalescedSlot is { } existing
                && existing.GameId == gameId
                && string.Equals(existing.ExtraInfo, extraInfo, StringComparison.Ordinal))
            {
                return; // Identical report already parked in coalescing slot
            }

            epoch = ++_intentEpoch;
            if (_tokens > 0)
            {
                if (_tokens == MaxTokens)
                    _lastRefillTimestamp = _time.GetTimestamp();
                _tokens--;
                _coalescedSlot = null;
                canSendNow = true;
            }
            else
            {
                _coalescedSlot = new PendingReport(gameId, extraInfo, epoch);
                canSendNow = false;
            }
        }

        if (canSendNow)
        {
            await DispatchReportOnWireAsync(gameId, extraInfo, epoch, ct);
        }
        else
        {
            ScheduleCoalescedFlush(epoch, ct);
        }
    }

    /// <summary>
    /// Atomic Clear: increments _intentEpoch and wipes _coalescedSlot BEFORE wire dispatch.
    /// Emergency clears bypass the token bucket immediately (0ms delay).
    /// </summary>
    public Task ClearAsync(bool isEmergency, CancellationToken ct)
    {
        long epoch = ReserveClearEpoch(isEmergency);
        return CompleteClearAsync(epoch, ct);
    }

    private async Task DispatchReportOnWireAsync(ulong gameId, string extraInfo, long epoch, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        await _wireLock.WaitAsync(linked.Token);
        try
        {
            lock (_stateLock)
            {
                if (_intentEpoch != epoch)
                    return; // Superseded by newer Report, Clear, or ResetLocalState
            }

            await _port.SetGamesPlayedAsync(gameId, extraInfo, linked.Token);
            long sentTs = _time.GetTimestamp();

            lock (_stateLock)
            {
                if (_intentEpoch != epoch)
                    return;
                _lastDispatched = (gameId, extraInfo);
            }

            PresenceDispatched?.Invoke(gameId, extraInfo, sentTs);
        }
        finally
        {
            _wireLock.Release();
        }
    }

    private void RefillTokensLocked()
    {
        TimeSpan elapsed = _time.GetElapsedTime(_lastRefillTimestamp);
        if (elapsed < RefillInterval)
            return;

        int gained = (int)(elapsed / RefillInterval);
        if (gained <= 0)
            return;

        _tokens = Math.Min(MaxTokens, _tokens + gained);
        if (_tokens == MaxTokens)
        {
            _lastRefillTimestamp = _time.GetTimestamp();
        }
        else
        {
            // [P1-3] Preserve fractional remainder ticks instead of discarding them
            long intervalTimestampTicks = (long)Math.Round(RefillInterval.TotalSeconds * _time.TimestampFrequency);
            _lastRefillTimestamp += gained * intervalTimestampTicks;
        }
    }

    private void ScheduleCoalescedFlush(long scheduledEpoch, CancellationToken ct)
    {
        _ = FlushAfterDelayAsync(scheduledEpoch, ct);
    }

    // [P1-3] Looped remainder-aware delay resilient against early Windows timer wakeups
    private async Task FlushAfterDelayAsync(long scheduledEpoch, CancellationToken ct)
    {
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
            while (!linked.IsCancellationRequested)
            {
                TimeSpan wait;
                PendingReport? toSend = null;

                lock (_stateLock)
                {
                    if (_disposed)
                        return;

                    RefillTokensLocked();
                    if (_coalescedSlot is not { } pending
                        || pending.Epoch != scheduledEpoch
                        || _intentEpoch != scheduledEpoch)
                    {
                        return;
                    }

                    if (_tokens > 0)
                    {
                        if (_tokens == MaxTokens)
                            _lastRefillTimestamp = _time.GetTimestamp();
                        _tokens--;
                        _coalescedSlot = null;
                        toSend = pending;
                        wait = TimeSpan.Zero;
                    }
                    else
                    {
                        TimeSpan remaining = RefillInterval - _time.GetElapsedTime(_lastRefillTimestamp);
                        wait = remaining > TimeSpan.FromMilliseconds(10)
                            ? remaining
                            : TimeSpan.FromMilliseconds(10);
                    }
                }

                if (toSend is { } item)
                {
                    await DispatchReportOnWireAsync(item.GameId, item.ExtraInfo, item.Epoch, linked.Token);
                    return;
                }

                await Task.Delay(wait, _time, linked.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown or superseded epoch
        }
        catch (ObjectDisposedException)
        {
            // Expected during disposal
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            if (_disposed)
                return ValueTask.CompletedTask;
            _disposed = true;
            ++_intentEpoch;
            _coalescedSlot = null;
        }

        _disposeCts.Cancel();
        _disposeCts.Dispose();
        _wireLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
