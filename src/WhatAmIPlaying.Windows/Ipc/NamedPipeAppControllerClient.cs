namespace WhatAmIPlaying.Windows.Ipc;

using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Serialization;

/// <summary>
/// Multiplexed ACL-hardened Named Pipe IPC client implementing <see cref="IAppController"/> for the Windows --ui subprocess.
/// Passes PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly ([P0-2]) to block local pipe-squatting.
/// Handles bidirectional 2FA challenge replies ("auth.cred.submitCode") and daemon-pushed "ui.focus" activations ([P2-1]).
/// </summary>
internal sealed class NamedPipeAppControllerClient : IAppController, IDisposable
{
    private readonly string _pipeName;
    private readonly NamedPipeClientStream _pipe;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _readCts = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<IpcResponseEnvelope>> _pendingUnary = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Channel<IpcResponseEnvelope>> _activeStreams = new(StringComparer.Ordinal);

    private Task? _readLoopTask;
    private long _nextRequestId;
    private bool _disposed;

    public NamedPipeAppControllerClient(string userSid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userSid);
        _pipeName = IDaemonIpcContract.BuildPipeName(userSid);

        // [P0-2] Client MUST pass PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
        _pipe = new NamedPipeClientStream(
            serverName: ".",
            pipeName: _pipeName,
            direction: PipeDirection.InOut,
            options: PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    /// <summary>Raised when the daemon pushes a "ui.focus" notification with optional deep-link route.</summary>
    public event Action<string?>? FocusRequested;

    /// <summary>Raised when the daemon pipe reaches EOF or breaks so the --ui subprocess can exit cleanly.</summary>
    public event Action? Disconnected;

    public async Task ConnectAsync(int timeoutMs = 4000, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _pipe.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);
        _readLoopTask = Task.Run(() => ReadLoopAsync(_readCts.Token), CancellationToken.None);
    }

    public async Task<bool> RequestUiFocusAsync(string? route, CancellationToken ct)
    {
        string payloadJson = JsonSerializer.Serialize(
            new UiFocusRequestDto(route),
            WaipWindowsJsonContext.Default.UiFocusRequestDto);
        return await InvokeUnaryRawAsync(
            IDaemonIpcContract.UiRequestFocus,
            payloadJson,
            WaipIpcJsonContext.Default.Boolean,
            scrubOutbound: false,
            ct).ConfigureAwait(false);
    }

    public Task<DashboardSnapshot> GetDashboardSnapshotAsync(CancellationToken ct)
        => InvokeUnaryAsync(IDaemonIpcContract.DashboardGet, WaipIpcJsonContext.Default.DashboardSnapshot, ct);

    public async IAsyncEnumerable<DashboardSnapshot> SubscribeDashboardAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (IpcResponseEnvelope chunk in InvokeStreamRawAsync(IDaemonIpcContract.DashboardSubscribe, null, scrubOutbound: false, ct).ConfigureAwait(false))
        {
            if (string.IsNullOrWhiteSpace(chunk.PayloadJson))
                continue;

            DashboardSnapshot? snap = JsonSerializer.Deserialize(chunk.PayloadJson, WaipIpcJsonContext.Default.DashboardSnapshot);
            if (snap is not null)
                yield return snap;
        }
    }

    public Task<AppConfig> GetAppConfigAsync(CancellationToken ct)
        => InvokeUnaryAsync(IDaemonIpcContract.ConfigGet, WaipIpcJsonContext.Default.AppConfig, ct);

    public Task SaveAppConfigAsync(AppConfig config, CancellationToken ct)
        => InvokeUnaryNoResultAsync(IDaemonIpcContract.ConfigSave, config, WaipIpcJsonContext.Default.AppConfig, scrubOutbound: false, ct);

    public Task<LocalDeviceConfig> GetLocalDeviceConfigAsync(CancellationToken ct)
        => InvokeUnaryAsync(IDaemonIpcContract.LocalConfigGet, WaipIpcJsonContext.Default.LocalDeviceConfig, ct);

    public Task SaveLocalDeviceConfigAsync(LocalDeviceConfig config, CancellationToken ct)
        => InvokeUnaryNoResultAsync(IDaemonIpcContract.LocalConfigSave, config, WaipIpcJsonContext.Default.LocalDeviceConfig, scrubOutbound: false, ct);

    public Task<IReadOnlyList<SelectableApp>> ListSelectableAppsAsync(CancellationToken ct)
        => InvokeUnaryAsync(IDaemonIpcContract.AppsList, WaipIpcJsonContext.Default.IReadOnlyListSelectableApp, ct);

    public Task<IReadOnlyList<PresetRule>> ListBuiltInPresetsAsync(CancellationToken ct)
        => InvokeUnaryAsync(IDaemonIpcContract.PresetsList, WaipIpcJsonContext.Default.IReadOnlyListPresetRule, ct);

    public Task<Rule> QuickAddRuleAsync(string platformId, string displayName, PriorityTier tier, CancellationToken ct)
    {
        var req = new QuickAddRuleRequest(platformId, displayName, tier);
        string payload = JsonSerializer.Serialize(req, WaipIpcJsonContext.Default.QuickAddRuleRequest);
        return InvokeUnaryRawAsync(IDaemonIpcContract.RuleQuickAdd, payload, WaipIpcJsonContext.Default.Rule, scrubOutbound: false, ct);
    }

    public Task SetPrivacyPauseAsync(TimeSpan? duration, bool pause, CancellationToken ct)
        => InvokeUnaryNoResultAsync(
            IDaemonIpcContract.PrivacyPauseSet,
            new SetPrivacyPauseRequest(duration, pause),
            WaipIpcJsonContext.Default.SetPrivacyPauseRequest,
            scrubOutbound: false,
            ct);

    public Task ForceClearPresenceAsync(CancellationToken ct)
        => InvokeUnaryNoResultRawAsync(IDaemonIpcContract.PresenceForceClear, null, scrubOutbound: false, ct);

    public async IAsyncEnumerable<UiAuthProgress> StartQrLoginAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (IpcResponseEnvelope chunk in InvokeStreamRawAsync(IDaemonIpcContract.AuthQrStart, null, scrubOutbound: false, ct).ConfigureAwait(false))
        {
            if (string.IsNullOrWhiteSpace(chunk.PayloadJson))
                continue;

            UiAuthProgress? progress = JsonSerializer.Deserialize(chunk.PayloadJson, WaipIpcJsonContext.Default.UiAuthProgress);
            if (progress is not null)
                yield return progress;
        }
    }

    public async IAsyncEnumerable<UiAuthProgress> StartCredentialLoginAsync(
        string username,
        char[] passwordBuffer,
        IAuthChallengeResponder responder,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(passwordBuffer);
        ArgumentNullException.ThrowIfNull(responder);

        var credPayload = new IpcCredentialLoginPayload(username, passwordBuffer);
        string payloadJson;
        try
        {
            payloadJson = JsonSerializer.Serialize(credPayload, WaipIpcJsonContext.Default.IpcCredentialLoginPayload);
        }
        finally
        {
            // Immediately clear mutable char[] buffer after serialization ([P2-1])
            credPayload.ClearPassword();
        }

        var challengeTasks = new List<Task>();
        try
        {
            await foreach (IpcResponseEnvelope chunk in InvokeStreamRawAsync(IDaemonIpcContract.AuthCredStart, payloadJson, scrubOutbound: true, ct).ConfigureAwait(false))
            {
                if (string.IsNullOrWhiteSpace(chunk.PayloadJson))
                    continue;

                UiAuthProgress? progress = JsonSerializer.Deserialize(chunk.PayloadJson, WaipIpcJsonContext.Default.UiAuthProgress);
                if (progress is null)
                    continue;

                if (progress is UiAuthProgress.WaitingForChallenge challenge)
                {
                    if (challenge.Kind == AuthChallengeKind.DeviceConfirmationPush)
                    {
                        await responder.NotifyPushConfirmationRequiredAsync(ct).ConfigureAwait(false);
                    }
                    else
                    {
                        // [P0-3] Respond asynchronously on multiplexed pipe via "auth.cred.submitCode"
                        challengeTasks.Add(HandleInteractiveCodeChallengeAsync(challenge, responder, ct));
                    }
                }

                yield return progress;
            }
        }
        finally
        {
            if (challengeTasks.Count > 0)
            {
                try { await Task.WhenAll(challengeTasks).WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
            }
        }
    }

    private async Task HandleInteractiveCodeChallengeAsync(
        UiAuthProgress.WaitingForChallenge challenge,
        IAuthChallengeResponder responder,
        CancellationToken ct)
    {
        string? code = null;
        try
        {
            code = await responder.RequestCodeAsync(
                challenge.Kind,
                challenge.MaskedTargetHint,
                challenge.PreviousCodeWasIncorrect,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            code = null;
        }

        try
        {
            var submit = new SubmitAuthChallengeCodeRequest(challenge.ChallengeId, code);
            string json = JsonSerializer.Serialize(submit, WaipIpcJsonContext.Default.SubmitAuthChallengeCodeRequest);
            using var sendCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await InvokeUnaryRawAsync(
                IDaemonIpcContract.AuthCredSubmitCode,
                json,
                WaipIpcJsonContext.Default.Boolean,
                scrubOutbound: true,
                sendCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Stream may already be closing/cancelled
        }
    }

    public Task SignOutAsync(CancellationToken ct)
        => InvokeUnaryNoResultRawAsync(IDaemonIpcContract.AuthSignOut, null, scrubOutbound: false, ct);

    public Task SaveSyncSecretAsync(SyncSecret secret, CancellationToken ct)
        => InvokeUnaryNoResultAsync(IDaemonIpcContract.SyncSecretSave, secret, WaipIpcJsonContext.Default.SyncSecret, scrubOutbound: true, ct);

    public Task<SyncOperationResult> TriggerSyncAsync(CancellationToken ct)
        => InvokeUnaryAsync(IDaemonIpcContract.SyncTrigger, WaipIpcJsonContext.Default.SyncOperationResult, ct);

    public Task<SyncOperationResult> TestSyncTargetAsync(SyncTargetConfig target, SyncSecret? authSecret, CancellationToken ct)
    {
        var req = new TestSyncTargetRequest(target, authSecret);
        string payload = JsonSerializer.Serialize(req, WaipIpcJsonContext.Default.TestSyncTargetRequest);
        return InvokeUnaryRawAsync(
            IDaemonIpcContract.SyncTest,
            payload,
            WaipIpcJsonContext.Default.SyncOperationResult,
            scrubOutbound: authSecret is not null,
            ct);
    }

    public Task<string> ExportConfigJsonAsync(CancellationToken ct)
        => InvokeUnaryAsync(IDaemonIpcContract.ConfigExport, WaipIpcJsonContext.Default.String, ct);

    public Task<SyncOperationResult> ImportConfigJsonAsync(string json, CancellationToken ct)
    {
        string payload = JsonSerializer.Serialize(new ImportConfigJsonRequest(json), WaipIpcJsonContext.Default.ImportConfigJsonRequest);
        return InvokeUnaryRawAsync(
            IDaemonIpcContract.ConfigImport,
            payload,
            WaipIpcJsonContext.Default.SyncOperationResult,
            scrubOutbound: false,
            ct);
    }

    public Task<IReadOnlyList<DiagnosticEvent>> GetRecentDiagnosticsAsync(CancellationToken ct)
        => InvokeUnaryAsync(IDaemonIpcContract.DiagnosticsRecent, WaipIpcJsonContext.Default.IReadOnlyListDiagnosticEvent, ct);

    public Task<string> BuildSanitizedDiagnosticReportAsync(CancellationToken ct)
        => InvokeUnaryAsync(IDaemonIpcContract.DiagnosticsReport, WaipIpcJsonContext.Default.String, ct);

    public Task RequestDaemonShutdownAsync(CancellationToken ct)
        => InvokeUnaryNoResultRawAsync(IDaemonIpcContract.DaemonShutdown, null, scrubOutbound: false, ct);

    private Task<T> InvokeUnaryAsync<T>(string method, JsonTypeInfo<T> responseTypeInfo, CancellationToken ct)
        => InvokeUnaryRawAsync(method, null, responseTypeInfo, scrubOutbound: false, ct);

    private async Task<T> InvokeUnaryRawAsync<T>(
        string method,
        string? payloadJson,
        JsonTypeInfo<T> responseTypeInfo,
        bool scrubOutbound,
        CancellationToken ct)
    {
        IpcResponseEnvelope resp = await SendUnaryRequestAsync(method, payloadJson, scrubOutbound, ct).ConfigureAwait(false);
        if (!resp.Ok)
            throw new InvalidOperationException($"IPC call '{method}' failed: {resp.ErrorCode ?? "UNKNOWN_ERROR"}");

        if (string.IsNullOrWhiteSpace(resp.PayloadJson))
            throw new InvalidDataException($"IPC call '{method}' returned an empty payload.");

        T? value = JsonSerializer.Deserialize(resp.PayloadJson, responseTypeInfo);
        if (value is null)
            throw new InvalidDataException($"IPC call '{method}' deserialized to null.");

        return value;
    }

    private Task InvokeUnaryNoResultAsync<T>(
        string method,
        T payload,
        JsonTypeInfo<T> payloadTypeInfo,
        bool scrubOutbound,
        CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(payload, payloadTypeInfo);
        return InvokeUnaryNoResultRawAsync(method, json, scrubOutbound, ct);
    }

    private async Task InvokeUnaryNoResultRawAsync(
        string method,
        string? payloadJson,
        bool scrubOutbound,
        CancellationToken ct)
    {
        IpcResponseEnvelope resp = await SendUnaryRequestAsync(method, payloadJson, scrubOutbound, ct).ConfigureAwait(false);
        if (!resp.Ok)
            throw new InvalidOperationException($"IPC call '{method}' failed: {resp.ErrorCode ?? "UNKNOWN_ERROR"}");
    }

    private async Task<IpcResponseEnvelope> SendUnaryRequestAsync(
        string method,
        string? payloadJson,
        bool scrubOutbound,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string reqId = AllocateRequestId();
        var tcs = new TaskCompletionSource<IpcResponseEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingUnary[reqId] = tcs;

        try
        {
            await WriteRequestAsync(reqId, method, payloadJson, scrubOutbound, ct).ConfigureAwait(false);
            using CancellationTokenRegistration reg = ct.Register(
                static state => ((TaskCompletionSource<IpcResponseEnvelope>)state!).TrySetCanceled(),
                tcs);
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pendingUnary.TryRemove(reqId, out _);
        }
    }

    private async IAsyncEnumerable<IpcResponseEnvelope> InvokeStreamRawAsync(
        string method,
        string? payloadJson,
        bool scrubOutbound,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string reqId = AllocateRequestId();
        var channel = Channel.CreateUnbounded<IpcResponseEnvelope>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        _activeStreams[reqId] = channel;

        bool streamCompletedNormally = false;
        try
        {
            await WriteRequestAsync(reqId, method, payloadJson, scrubOutbound, ct).ConfigureAwait(false);

            await foreach (IpcResponseEnvelope env in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (!env.Ok)
                    throw new InvalidOperationException($"IPC stream '{method}' failed: {env.ErrorCode ?? "STREAM_ERROR"}");

                if (env.IsStreamEnd)
                {
                    streamCompletedNormally = true;
                    yield break;
                }

                yield return env;
            }

            streamCompletedNormally = true;
        }
        finally
        {
            _activeStreams.TryRemove(reqId, out _);
            channel.Writer.TryComplete();

            if (!streamCompletedNormally && !_disposed && _pipe.IsConnected)
            {
                _ = TryCancelRemoteStreamAsync(reqId);
            }
        }
    }

    private async Task TryCancelRemoteStreamAsync(string targetStreamRequestId)
    {
        try
        {
            string cancelReqId = AllocateRequestId();
            string payload = JsonSerializer.Serialize(targetStreamRequestId, WaipIpcJsonContext.Default.String);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await WriteRequestAsync(cancelReqId, NamedPipeIpcServer.StreamCancelMethod, payload, scrubOutbound: false, cts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task WriteRequestAsync(
        string requestId,
        string method,
        string? payloadJson,
        bool scrubOutbound,
        CancellationToken ct)
    {
        var envelope = new IpcRequestEnvelope(
            ProtocolVersion: IDaemonIpcContract.ProtocolVersion,
            RequestId: requestId,
            Method: method,
            PayloadJson: payloadJson);

        byte[] frameBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, WaipIpcJsonContext.Default.IpcRequestEnvelope);
        try
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await NamedPipeFrameIo.WriteFrameAsync(_pipe, frameBytes, ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        finally
        {
            if (scrubOutbound)
                CryptographicOperations.ZeroMemory(frameBytes);
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _pipe.IsConnected)
            {
                byte[]? rawFrame = await NamedPipeFrameIo.ReadFrameAsync(_pipe, ct).ConfigureAwait(false);
                if (rawFrame is null)
                    break;

                IpcResponseEnvelope? env = JsonSerializer.Deserialize(rawFrame, WaipIpcJsonContext.Default.IpcResponseEnvelope);
                if (env is null)
                    continue;

                // Daemon -> UI focus push notification ([P2-1])
                if (string.Equals(env.RequestId, IDaemonIpcContract.UiFocus, StringComparison.Ordinal))
                {
                    string? route = null;
                    if (!string.IsNullOrWhiteSpace(env.PayloadJson))
                    {
                        try
                        {
                            route = JsonSerializer.Deserialize(env.PayloadJson, WaipWindowsJsonContext.Default.UiFocusRequestDto)?.Route;
                        }
                        catch (JsonException) { }
                    }

                    FocusRequested?.Invoke(route);
                    continue;
                }

                if (_activeStreams.TryGetValue(env.RequestId, out Channel<IpcResponseEnvelope>? streamChannel))
                {
                    streamChannel.Writer.TryWrite(env);
                    if (env.IsStreamEnd || !env.Ok)
                        streamChannel.Writer.TryComplete();
                    continue;
                }

                if (_pendingUnary.TryRemove(env.RequestId, out TaskCompletionSource<IpcResponseEnvelope>? unaryTcs))
                {
                    unaryTcs.TrySetResult(env);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch
        {
            // Pipe broken / daemon exited
        }
        finally
        {
            var eofEx = new IOException("Named pipe connection to WhatAmIPlaying daemon closed.");
            foreach (TaskCompletionSource<IpcResponseEnvelope> tcs in _pendingUnary.Values)
                tcs.TrySetException(eofEx);
            _pendingUnary.Clear();

            foreach (Channel<IpcResponseEnvelope> ch in _activeStreams.Values)
                ch.Writer.TryComplete();
            _activeStreams.Clear();

            if (!_disposed)
                Disconnected?.Invoke();
        }
    }

    private string AllocateRequestId() => Interlocked.Increment(ref _nextRequestId).ToString("x");

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;

        await _readCts.CancelAsync().ConfigureAwait(false);

        try { await _pipe.DisposeAsync().ConfigureAwait(false); } catch { }

        if (_readLoopTask is not null)
        {
            try { await _readLoopTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
        }

        _writeLock.Dispose();
        _readCts.Dispose();
    }
}
