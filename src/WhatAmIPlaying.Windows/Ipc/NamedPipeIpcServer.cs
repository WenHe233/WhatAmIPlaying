namespace WhatAmIPlaying.Windows.Ipc;

using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.Core.Serialization;

/// <summary>
/// ACL-hardened local Named Pipe IPC server hosted inside the headless Windows daemon.
/// Implements [P0-2] (PipeOptions.Asynchronous ONLY with explicit PipeSecurity),
/// [P0-3] (multiplexed streaming + bidirectional 2FA "auth.cred.submitCode"),
/// [P2-1] (immediate UTF-8 buffer &amp; password zeroing + "ui.requestFocus" / "ui.focus" push).
/// </summary>
internal sealed class NamedPipeIpcServer : IAsyncDisposable
{
    public const string StreamCancelMethod = "stream.cancel";

    private const int MaxServerInstances = 2;

    private readonly string _userSid;
    private readonly string _pipeName;
    private readonly IAppController _controller;
    private readonly DiagnosticRingBuffer _diagnostics;
    private readonly CancellationTokenSource _serverCts = new();
    private readonly ConcurrentDictionary<long, ClientConnection> _connections = new();
    private readonly List<Task> _acceptTasks = [];

    private long _nextConnectionId;
    private bool _disposed;

    public NamedPipeIpcServer(
        string userSid,
        IAppController controller,
        DiagnosticRingBuffer diagnostics)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userSid);
        ArgumentNullException.ThrowIfNull(controller);
        ArgumentNullException.ThrowIfNull(diagnostics);

        _userSid = userSid;
        _pipeName = IDaemonIpcContract.BuildPipeName(userSid);
        _controller = controller;
        _diagnostics = diagnostics;
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        for (int i = 0; i < MaxServerInstances; i++)
        {
            _acceptTasks.Add(Task.Run(() => AcceptLoopAsync(_serverCts.Token), CancellationToken.None));
        }
    }

    /// <summary>
    /// Pushes "ui.focus" to any currently attached --ui client.
    /// Returns true if an active UI session received the focus request.
    /// </summary>
    public async Task<bool> TryNotifyUiFocusAsync(string? route, CancellationToken ct)
    {
        bool notified = false;
        string payloadJson = JsonSerializer.Serialize(
            new UiFocusRequestDto(route),
            WaipWindowsJsonContext.Default.UiFocusRequestDto);

        var envelope = new IpcResponseEnvelope(
            RequestId: IDaemonIpcContract.UiFocus,
            IsStreamChunk: true,
            IsStreamEnd: false,
            Ok: true,
            ErrorCode: null,
            PayloadJson: payloadJson);

        foreach (ClientConnection conn in _connections.Values)
        {
            if (!conn.IsActiveUiSession)
                continue;

            try
            {
                await conn.SendAsync(envelope, ct).ConfigureAwait(false);
                notified = true;
            }
            catch
            {
                // Ignore broken client pipe; connection loop handles cleanup.
            }
        }

        return notified;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreateHardenedServerPipe(_pipeName, _userSid);
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);

                long connId = Interlocked.Increment(ref _nextConnectionId);
                var connection = new ClientConnection(connId, pipe, this);
                _connections[connId] = connection;

                try
                {
                    await connection.RunAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    _connections.TryRemove(connId, out _);
                    await connection.DisposeAsync().ConfigureAwait(false);
                    pipe = null; // owned & disposed by ClientConnection
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _diagnostics.Record(DiagnosticLevel.Warning, "IPC", "PIPE_ACCEPT_ERROR",
                    $"Named pipe accept loop recovered from {ex.GetType().Name}.");
                try { await Task.Delay(250, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            }
            finally
            {
                if (pipe is not null)
                {
                    try { await pipe.DisposeAsync().ConfigureAwait(false); } catch { }
                }
            }
        }
    }

    /// <summary>
    /// [P0-2] MANDATORY FIX: Pass PipeOptions.Asynchronous ONLY (NEVER combine with PipeOptions.CurrentUserOnly!)
    /// when supplying explicit PipeSecurity to NamedPipeServerStreamAcl.Create.
    /// </summary>
    private static NamedPipeServerStream CreateHardenedServerPipe(string pipeName, string expectedUserSid)
    {
        SecurityIdentifier userSid = WindowsIdentity.GetCurrent().User
            ?? new SecurityIdentifier(expectedUserSid);

        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(
            userSid,
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Deny));

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: MaxServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, // NEVER combine with PipeOptions.CurrentUserOnly!
            inBufferSize: 0,
            outBufferSize: 0,
            pipeSecurity: security);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;

        await _serverCts.CancelAsync().ConfigureAwait(false);

        foreach (ClientConnection conn in _connections.Values)
        {
            try { await conn.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _connections.Clear();

        if (_acceptTasks.Count > 0)
        {
            try { await Task.WhenAll(_acceptTasks).ConfigureAwait(false); } catch { }
        }

        _serverCts.Dispose();
    }

    private sealed class ClientConnection : IAsyncDisposable
    {
        private readonly long _id;
        private readonly NamedPipeServerStream _pipe;
        private readonly NamedPipeIpcServer _server;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly CancellationTokenSource _connCts = new();
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeStreams = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, TaskCompletionSource<string?>> _pendingChallenges = new(StringComparer.Ordinal);
        private readonly ConcurrentBag<Task> _backgroundTasks = [];

        private volatile bool _isActiveUiSession;
        private bool _disposed;

        public ClientConnection(long id, NamedPipeServerStream pipe, NamedPipeIpcServer server)
        {
            _id = id;
            _pipe = pipe;
            _server = server;
        }

        public bool IsActiveUiSession => _isActiveUiSession;

        public async Task RunAsync(CancellationToken serverCt)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt, _connCts.Token);
            CancellationToken ct = linkedCts.Token;

            try
            {
                while (!ct.IsCancellationRequested && _pipe.IsConnected)
                {
                    byte[]? rawFrame = await NamedPipeFrameIo.ReadFrameAsync(_pipe, ct).ConfigureAwait(false);
                    if (rawFrame is null)
                        break;

                    IpcRequestEnvelope? request = null;
                    bool shouldScrubFrame = false;
                    try
                    {
                        request = JsonSerializer.Deserialize(rawFrame, WaipIpcJsonContext.Default.IpcRequestEnvelope);
                        if (request is not null)
                        {
                            shouldScrubFrame = request.Method is IDaemonIpcContract.AuthCredStart
                                or IDaemonIpcContract.AuthCredSubmitCode
                                or IDaemonIpcContract.SyncSecretSave
                                or IDaemonIpcContract.SyncTest;
                        }
                    }
                    catch (JsonException)
                    {
                        shouldScrubFrame = true;
                        await SendErrorAsync(string.Empty, "INVALID_ENVELOPE", isStreamEnd: false, ct).ConfigureAwait(false);
                        continue;
                    }
                    finally
                    {
                        // [P2-1] Immediately zero raw UTF-8 receive buffer for credential / secret payloads
                        if (shouldScrubFrame)
                            CryptographicOperations.ZeroMemory(rawFrame);
                    }

                    if (request is null || string.IsNullOrWhiteSpace(request.Method))
                    {
                        await SendErrorAsync(request?.RequestId ?? string.Empty, "INVALID_REQUEST", false, ct).ConfigureAwait(false);
                        continue;
                    }

                    if (request.ProtocolVersion != IDaemonIpcContract.ProtocolVersion)
                    {
                        await SendErrorAsync(request.RequestId, "PROTOCOL_VERSION_MISMATCH", false, ct).ConfigureAwait(false);
                        continue;
                    }

                    // Dispatch concurrently so streams (dashboard.subscribe, auth.cred.start) and unary RPCs
                    // (auth.cred.submitCode, config.save, stream.cancel) multiplex cleanly over one pipe.
                    Task dispatchTask = Task.Run(() => HandleRequestAsync(request, ct), CancellationToken.None);
                    _backgroundTasks.Add(dispatchTask);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (IOException)
            {
                // Client disconnected
            }
            catch (Exception ex)
            {
                _server._diagnostics.Record(DiagnosticLevel.Warning, "IPC", "PIPE_CONN_ERROR",
                    $"IPC connection #{_id} closed due to {ex.GetType().Name}.");
            }
        }

        private async Task HandleRequestAsync(IpcRequestEnvelope req, CancellationToken connCt)
        {
            try
            {
                switch (req.Method)
                {
                    case IDaemonIpcContract.DashboardGet:
                        await SendOkAsync(
                            req.RequestId,
                            await _server._controller.GetDashboardSnapshotAsync(connCt).ConfigureAwait(false),
                            WaipIpcJsonContext.Default.DashboardSnapshot,
                            connCt).ConfigureAwait(false);
                        break;

                    case IDaemonIpcContract.DashboardSubscribe:
                        _isActiveUiSession = true;
                        await RunStreamAsync(req.RequestId, connCt, async streamCt =>
                        {
                            await foreach (DashboardSnapshot snap in _server._controller.SubscribeDashboardAsync(streamCt).ConfigureAwait(false))
                            {
                                await SendStreamChunkAsync(req.RequestId, snap, WaipIpcJsonContext.Default.DashboardSnapshot, streamCt).ConfigureAwait(false);
                            }
                        }).ConfigureAwait(false);
                        break;

                    case IDaemonIpcContract.ConfigGet:
                        await SendOkAsync(
                            req.RequestId,
                            await _server._controller.GetAppConfigAsync(connCt).ConfigureAwait(false),
                            WaipIpcJsonContext.Default.AppConfig,
                            connCt).ConfigureAwait(false);
                        break;

                    case IDaemonIpcContract.ConfigSave:
                        {
                            AppConfig cfg = DeserializeRequired(req.PayloadJson, WaipIpcJsonContext.Default.AppConfig);
                            await _server._controller.SaveAppConfigAsync(cfg, connCt).ConfigureAwait(false);
                            await SendOkEmptyAsync(req.RequestId, connCt).ConfigureAwait(false);
                        }
                        break;

                    case IDaemonIpcContract.LocalConfigGet:
                        await SendOkAsync(
                            req.RequestId,
                            await _server._controller.GetLocalDeviceConfigAsync(connCt).ConfigureAwait(false),
                            WaipIpcJsonContext.Default.LocalDeviceConfig,
                            connCt).ConfigureAwait(false);
                        break;

                    case IDaemonIpcContract.LocalConfigSave:
                        {
                            LocalDeviceConfig local = DeserializeRequired(req.PayloadJson, WaipIpcJsonContext.Default.LocalDeviceConfig);
                            await _server._controller.SaveLocalDeviceConfigAsync(local, connCt).ConfigureAwait(false);
                            await SendOkEmptyAsync(req.RequestId, connCt).ConfigureAwait(false);
                        }
                        break;

                    case IDaemonIpcContract.AppsList:
                        await SendOkAsync(
                            req.RequestId,
                            await _server._controller.ListSelectableAppsAsync(connCt).ConfigureAwait(false),
                            WaipIpcJsonContext.Default.IReadOnlyListSelectableApp,
                            connCt).ConfigureAwait(false);
                        break;

                    case IDaemonIpcContract.PresetsList:
                        await SendOkAsync(
                            req.RequestId,
                            await _server._controller.ListBuiltInPresetsAsync(connCt).ConfigureAwait(false),
                            WaipIpcJsonContext.Default.IReadOnlyListPresetRule,
                            connCt).ConfigureAwait(false);
                        break;

                    case IDaemonIpcContract.RuleQuickAdd:
                        {
                            QuickAddRuleRequest p = DeserializeRequired(req.PayloadJson, WaipIpcJsonContext.Default.QuickAddRuleRequest);
                            Rule created = await _server._controller.QuickAddRuleAsync(p.PlatformId, p.DisplayName, p.Tier, connCt).ConfigureAwait(false);
                            await SendOkAsync(req.RequestId, created, WaipIpcJsonContext.Default.Rule, connCt).ConfigureAwait(false);
                        }
                        break;

                    case IDaemonIpcContract.PrivacyPauseSet:
                        {
                            SetPrivacyPauseRequest p = DeserializeRequired(req.PayloadJson, WaipIpcJsonContext.Default.SetPrivacyPauseRequest);
                            await _server._controller.SetPrivacyPauseAsync(p.Duration, p.Pause, connCt).ConfigureAwait(false);
                            await SendOkEmptyAsync(req.RequestId, connCt).ConfigureAwait(false);
                        }
                        break;

                    case IDaemonIpcContract.PresenceForceClear:
                        await _server._controller.ForceClearPresenceAsync(connCt).ConfigureAwait(false);
                        await SendOkEmptyAsync(req.RequestId, connCt).ConfigureAwait(false);
                        break;

                    case IDaemonIpcContract.AuthQrStart:
                        await RunStreamAsync(req.RequestId, connCt, async streamCt =>
                        {
                            await foreach (UiAuthProgress progress in _server._controller.StartQrLoginAsync(streamCt).ConfigureAwait(false))
                            {
                                await SendStreamChunkAsync(req.RequestId, progress, WaipIpcJsonContext.Default.UiAuthProgress, streamCt).ConfigureAwait(false);
                            }
                        }).ConfigureAwait(false);
                        break;

                    case IDaemonIpcContract.AuthCredStart:
                        await HandleCredentialLoginStreamAsync(req, connCt).ConfigureAwait(false);
                        break;

                    case IDaemonIpcContract.AuthCredSubmitCode:
                        {
                            SubmitAuthChallengeCodeRequest submit = DeserializeRequired(
                                req.PayloadJson,
                                WaipIpcJsonContext.Default.SubmitAuthChallengeCodeRequest);

                            bool delivered = false;
                            if (_pendingChallenges.TryRemove(submit.ChallengeId, out TaskCompletionSource<string?>? tcs))
                            {
                                delivered = tcs.TrySetResult(submit.Code);
                            }

                            await SendOkAsync(req.RequestId, delivered, WaipIpcJsonContext.Default.Boolean, connCt).ConfigureAwait(false);
                        }
                        break;

                    case IDaemonIpcContract.AuthSignOut:
                        await _server._controller.SignOutAsync(connCt).ConfigureAwait(false);
                        await SendOkEmptyAsync(req.RequestId, connCt).ConfigureAwait(false);
                        break;

                    case IDaemonIpcContract.SyncSecretSave:
                        {
                            SyncSecret secret = DeserializeRequired(req.PayloadJson, WaipIpcJsonContext.Default.SyncSecret);
                            await _server._controller.SaveSyncSecretAsync(secret, connCt).ConfigureAwait(false);
                            await SendOkEmptyAsync(req.RequestId, connCt).ConfigureAwait(false);
                        }
                        break;

                    case IDaemonIpcContract.SyncTrigger:
                        await SendOkAsync(
                            req.RequestId,
                            await _server._controller.TriggerSyncAsync(connCt).ConfigureAwait(false),
                            WaipIpcJsonContext.Default.SyncOperationResult,
                            connCt).ConfigureAwait(false);
                        break;

                    case IDaemonIpcContract.SyncTest:
                        {
                            TestSyncTargetRequest testReq = DeserializeRequired(req.PayloadJson, WaipIpcJsonContext.Default.TestSyncTargetRequest);
                            SyncOperationResult res = await _server._controller.TestSyncTargetAsync(testReq.Target, testReq.AuthSecret, connCt).ConfigureAwait(false);
                            await SendOkAsync(req.RequestId, res, WaipIpcJsonContext.Default.SyncOperationResult, connCt).ConfigureAwait(false);
                        }
                        break;

                    case IDaemonIpcContract.ConfigExport:
                        await SendOkAsync(
                            req.RequestId,
                            await _server._controller.ExportConfigJsonAsync(connCt).ConfigureAwait(false),
                            WaipIpcJsonContext.Default.String,
                            connCt).ConfigureAwait(false);
                        break;

                    case IDaemonIpcContract.ConfigImport:
                        {
                            ImportConfigJsonRequest importReq = DeserializeRequired(req.PayloadJson, WaipIpcJsonContext.Default.ImportConfigJsonRequest);
                            SyncOperationResult res = await _server._controller.ImportConfigJsonAsync(importReq.Json, connCt).ConfigureAwait(false);
                            await SendOkAsync(req.RequestId, res, WaipIpcJsonContext.Default.SyncOperationResult, connCt).ConfigureAwait(false);
                        }
                        break;

                    case IDaemonIpcContract.DiagnosticsRecent:
                        await SendOkAsync(
                            req.RequestId,
                            await _server._controller.GetRecentDiagnosticsAsync(connCt).ConfigureAwait(false),
                            WaipIpcJsonContext.Default.IReadOnlyListDiagnosticEvent,
                            connCt).ConfigureAwait(false);
                        break;

                    case IDaemonIpcContract.DiagnosticsReport:
                        await SendOkAsync(
                            req.RequestId,
                            await _server._controller.BuildSanitizedDiagnosticReportAsync(connCt).ConfigureAwait(false),
                            WaipIpcJsonContext.Default.String,
                            connCt).ConfigureAwait(false);
                        break;

                    case IDaemonIpcContract.DaemonShutdown:
                        await SendOkEmptyAsync(req.RequestId, connCt).ConfigureAwait(false);
                        await _server._controller.RequestDaemonShutdownAsync(CancellationToken.None).ConfigureAwait(false);
                        break;

                    case IDaemonIpcContract.UiRequestFocus:
                        {
                            string? route = null;
                            if (!string.IsNullOrWhiteSpace(req.PayloadJson))
                            {
                                UiFocusRequestDto? dto = JsonSerializer.Deserialize(
                                    req.PayloadJson,
                                    WaipWindowsJsonContext.Default.UiFocusRequestDto);
                                route = dto?.Route;
                            }

                            bool focused = await _server.TryNotifyUiFocusAsync(route, connCt).ConfigureAwait(false);
                            await SendOkAsync(req.RequestId, focused, WaipIpcJsonContext.Default.Boolean, connCt).ConfigureAwait(false);
                        }
                        break;

                    case StreamCancelMethod:
                        {
                            string? targetStreamId = string.IsNullOrWhiteSpace(req.PayloadJson)
                                ? null
                                : JsonSerializer.Deserialize(req.PayloadJson, WaipIpcJsonContext.Default.String);

                            if (!string.IsNullOrWhiteSpace(targetStreamId)
                                && _activeStreams.TryGetValue(targetStreamId, out CancellationTokenSource? streamCts))
                            {
                                await streamCts.CancelAsync().ConfigureAwait(false);
                            }

                            await SendOkEmptyAsync(req.RequestId, connCt).ConfigureAwait(false);
                        }
                        break;

                    default:
                        await SendErrorAsync(req.RequestId, $"UNKNOWN_METHOD:{req.Method}", isStreamEnd: false, connCt).ConfigureAwait(false);
                        break;
                }
            }
            catch (OperationCanceledException) when (connCt.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _server._diagnostics.Record(DiagnosticLevel.Warning, "IPC", "IPC_HANDLER_ERROR",
                    $"IPC method '{req.Method}' failed with {ex.GetType().Name}.");
                try
                {
                    await SendErrorAsync(req.RequestId, ex.GetType().Name, isStreamEnd: false, connCt).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        private async Task HandleCredentialLoginStreamAsync(IpcRequestEnvelope req, CancellationToken connCt)
        {
            IpcCredentialLoginPayload? credPayload = null;
            try
            {
                credPayload = DeserializeRequired(req.PayloadJson, WaipIpcJsonContext.Default.IpcCredentialLoginPayload);
                string username = credPayload.Username;
                char[] passwordBuf = credPayload.Password ?? [];

                await RunStreamAsync(req.RequestId, connCt, async streamCt =>
                {
                    var responder = new PipeAuthChallengeResponder(this, req.RequestId);
                    try
                    {
                        await foreach (UiAuthProgress progress in _server._controller
                            .StartCredentialLoginAsync(username, passwordBuf, responder, streamCt)
                            .ConfigureAwait(false))
                        {
                            // PipeAuthChallengeResponder emits WaitingForChallenge with server-tracked ChallengeId;
                            // skip LocalAppController's untrackable WaitingForChallenge duplicate.
                            if (progress is UiAuthProgress.WaitingForChallenge)
                                continue;

                            await SendStreamChunkAsync(req.RequestId, progress, WaipIpcJsonContext.Default.UiAuthProgress, streamCt).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        Array.Clear(passwordBuf, 0, passwordBuf.Length);
                    }
                }).ConfigureAwait(false);
            }
            finally
            {
                credPayload?.ClearPassword();
            }
        }

        private async Task RunStreamAsync(
            string requestId,
            CancellationToken connCt,
            Func<CancellationToken, Task> streamBody)
        {
            using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(connCt);
            _activeStreams[requestId] = streamCts;

            try
            {
                await streamBody(streamCts.Token).ConfigureAwait(false);
                await SendAsync(
                    new IpcResponseEnvelope(requestId, IsStreamChunk: false, IsStreamEnd: true, Ok: true, ErrorCode: null, PayloadJson: null),
                    connCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (streamCts.IsCancellationRequested)
            {
                if (!connCt.IsCancellationRequested)
                {
                    await SendAsync(
                        new IpcResponseEnvelope(requestId, IsStreamChunk: false, IsStreamEnd: true, Ok: true, ErrorCode: "CANCELLED", PayloadJson: null),
                        connCt).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _server._diagnostics.Record(DiagnosticLevel.Warning, "IPC", "IPC_STREAM_ERROR",
                    $"IPC stream {requestId} failed with {ex.GetType().Name}.");
                if (!connCt.IsCancellationRequested)
                    await SendErrorAsync(requestId, ex.GetType().Name, isStreamEnd: true, connCt).ConfigureAwait(false);
            }
            finally
            {
                _activeStreams.TryRemove(requestId, out _);
            }
        }

        private Task SendOkEmptyAsync(string requestId, CancellationToken ct)
            => SendAsync(
                new IpcResponseEnvelope(requestId, IsStreamChunk: false, IsStreamEnd: false, Ok: true, ErrorCode: null, PayloadJson: null),
                ct);

        private Task SendOkAsync<T>(string requestId, T payload, JsonTypeInfo<T> typeInfo, CancellationToken ct)
        {
            string json = JsonSerializer.Serialize(payload, typeInfo);
            return SendAsync(
                new IpcResponseEnvelope(requestId, IsStreamChunk: false, IsStreamEnd: false, Ok: true, ErrorCode: null, PayloadJson: json),
                ct);
        }

        private Task SendStreamChunkAsync<T>(string requestId, T payload, JsonTypeInfo<T> typeInfo, CancellationToken ct)
        {
            string json = JsonSerializer.Serialize(payload, typeInfo);
            return SendAsync(
                new IpcResponseEnvelope(requestId, IsStreamChunk: true, IsStreamEnd: false, Ok: true, ErrorCode: null, PayloadJson: json),
                ct);
        }

        private Task SendErrorAsync(string requestId, string errorCode, bool isStreamEnd, CancellationToken ct)
            => SendAsync(
                new IpcResponseEnvelope(requestId, IsStreamChunk: false, IsStreamEnd: isStreamEnd, Ok: false, ErrorCode: errorCode, PayloadJson: null),
                ct);

        public async Task SendAsync(IpcResponseEnvelope envelope, CancellationToken ct)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, WaipIpcJsonContext.Default.IpcResponseEnvelope);
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_disposed || !_pipe.IsConnected)
                    return;

                await NamedPipeFrameIo.WriteFrameAsync(_pipe, bytes, ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private static T DeserializeRequired<T>(string? json, JsonTypeInfo<T> typeInfo)
        {
            if (string.IsNullOrWhiteSpace(json))
                throw new InvalidDataException("Missing required IPC payload.");

            T? value = JsonSerializer.Deserialize(json, typeInfo);
            if (value is null)
                throw new InvalidDataException("IPC payload deserialized to null.");

            return value;
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;
            _disposed = true;

            await _connCts.CancelAsync().ConfigureAwait(false);

            foreach (CancellationTokenSource streamCts in _activeStreams.Values)
            {
                try { await streamCts.CancelAsync().ConfigureAwait(false); } catch { }
            }
            _activeStreams.Clear();

            foreach (TaskCompletionSource<string?> tcs in _pendingChallenges.Values)
                tcs.TrySetResult(null);
            _pendingChallenges.Clear();

            try { await _pipe.DisposeAsync().ConfigureAwait(false); } catch { }

            Task[] pending = _backgroundTasks.ToArray();
            if (pending.Length > 0)
            {
                try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
            }

            _writeLock.Dispose();
            _connCts.Dispose();
        }

        private sealed class PipeAuthChallengeResponder : IAuthChallengeResponder
        {
            private readonly ClientConnection _conn;
            private readonly string _requestId;

            public PipeAuthChallengeResponder(ClientConnection conn, string requestId)
            {
                _conn = conn;
                _requestId = requestId;
            }

            public async Task<string?> RequestCodeAsync(
                AuthChallengeKind kind,
                string? maskedHint,
                bool previousIncorrect,
                CancellationToken ct)
            {
                string challengeId = Guid.NewGuid().ToString("N");
                var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                _conn._pendingChallenges[challengeId] = tcs;

                try
                {
                    var progress = new UiAuthProgress.WaitingForChallenge(
                        ChallengeId: challengeId,
                        Kind: kind,
                        MaskedTargetHint: maskedHint,
                        PreviousCodeWasIncorrect: previousIncorrect);

                    await _conn.SendStreamChunkAsync(
                        _requestId,
                        progress,
                        WaipIpcJsonContext.Default.UiAuthProgress,
                        ct).ConfigureAwait(false);

                    using CancellationTokenRegistration reg = ct.Register(
                        static state => ((TaskCompletionSource<string?>)state!).TrySetResult(null),
                        tcs);

                    return await tcs.Task.ConfigureAwait(false);
                }
                finally
                {
                    _conn._pendingChallenges.TryRemove(challengeId, out _);
                }
            }

            public Task NotifyPushConfirmationRequiredAsync(CancellationToken ct)
            {
                var progress = new UiAuthProgress.WaitingForChallenge(
                    ChallengeId: Guid.NewGuid().ToString("N"),
                    Kind: AuthChallengeKind.DeviceConfirmationPush,
                    MaskedTargetHint: null,
                    PreviousCodeWasIncorrect: false);

                return _conn.SendStreamChunkAsync(
                    _requestId,
                    progress,
                    WaipIpcJsonContext.Default.UiAuthProgress,
                    ct);
            }
        }
    }
}
