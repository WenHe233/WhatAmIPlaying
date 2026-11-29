using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.Discovery;
using SteamKit2.Internal;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;

namespace WhatAmIPlaying.Steam;

/// <summary>
/// NativeAOT-compatible <see cref="ISteamPresencePort"/> adapter isolating SteamKit2 v4.0 behind pure domain events.
/// Uses compile-time <see cref="SteamKitProtobuf.Model"/> on every <see cref="ClientMsgProtobuf{T}"/>,
/// WebSocket-first CM transport, deterministic <see cref="WaipMachineInfoProvider"/>, and zero reflection.
/// </summary>
internal sealed class SteamKit2Adapter : ISteamPresencePort
{
    private static readonly TimeSpan AuthConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan QrExpiryTimeout = TimeSpan.FromSeconds(180);
    private static readonly TimeSpan QrRotationHintInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CredentialAuthTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FallbackRefreshTokenLifetime = TimeSpan.FromDays(180);
    internal static readonly TimeSpan PersonaOnlineSettleDelay = TimeSpan.FromMilliseconds(500);

    static SteamKit2Adapter()
    {
#if !DEBUG
        SteamKit2.DebugLog.Enabled = false;
#endif
    }

    private readonly TimeProvider _time;
    private readonly DiagnosticRingBuffer? _diagnostics;
    private readonly Func<IWebProxy?>? _systemProxyProvider;
    private readonly Func<HttpClientPurpose, SteamConnectionAttemptContext?, HttpClient>? _httpClientFactoryOverride;
    private readonly WaipServerListProvider _serverListProvider;
    private readonly SemaphoreSlim _sessionLock = new(1, 1);
    private readonly Channel<SteamSessionEvent> _eventChannel = Channel.CreateUnbounded<SteamSessionEvent>(
        new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });

    private SessionRuntime? _activeSession;
    private bool _disposed;

    public SteamKit2Adapter(
        TimeProvider timeProvider,
        DiagnosticRingBuffer? diagnostics = null,
        Func<IWebProxy?>? systemProxyProvider = null)
        : this(timeProvider, diagnostics, systemProxyProvider, serverListProvider: null, httpClientFactoryOverride: null)
    {
    }

    internal SteamKit2Adapter(
        TimeProvider timeProvider,
        DiagnosticRingBuffer? diagnostics,
        Func<IWebProxy?>? systemProxyProvider,
        WaipServerListProvider? serverListProvider,
        Func<HttpClientPurpose, SteamConnectionAttemptContext?, HttpClient>? httpClientFactoryOverride = null)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _time = timeProvider;
        _diagnostics = diagnostics;
        _systemProxyProvider = systemProxyProvider;
        _httpClientFactoryOverride = httpClientFactoryOverride;
        _serverListProvider = serverListProvider ?? new WaipServerListProvider(
            _time,
            _diagnostics,
            CreateDirectoryFetchConfiguration);
    }

    internal WaipServerListProvider ServerListProvider => _serverListProvider;

    public IAsyncEnumerable<SteamSessionEvent> Events => _eventChannel.Reader.ReadAllAsync();

    public async IAsyncEnumerable<AuthProgress> BeginQrAuthAsync(
        string deviceFriendlyName,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        yield return new AuthProgress.Connecting();

        var progressChannel = Channel.CreateUnbounded<AuthProgress>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });

        using var authClientHost = CreateEphemeralAuthClient();
        Task? pollTask = null;
        CancellationTokenSource? expiryCts = null;
        CancellationTokenSource? linkedPollCts = null;

        try
        {
            EphemeralConnectResult connectResult = await authClientHost.ConnectAsync(AuthConnectTimeout, ct).ConfigureAwait(false);
            if (!connectResult.Connected)
            {
                _diagnostics?.Record(DiagnosticLevel.Warning, "Auth", "QR_AUTH_CONNECT_FAILED",
                    $"Failed to connect to Steam CM for QR authentication (code={connectResult.ErrorCode}, attempts={connectResult.AttemptsMade}, tcpFallback={connectResult.UsedTcpFallback}).");
                yield return new AuthProgress.Failed(connectResult.ErrorCode, IsExpiredOrCancelled: false);
                yield break;
            }

            QrAuthSession? qrSession = null;
            AuthProgress.Failed? startFailure = null;
            try
            {
                qrSession = await authClientHost.Client.Authentication.BeginAuthSessionViaQRAsync(
                    new AuthSessionDetails
                    {
                        DeviceFriendlyName = NormalizeFriendlyName(deviceFriendlyName),
                        IsPersistentSession = true,
                        PlatformType = EAuthTokenPlatformType.k_EAuthTokenPlatformType_SteamClient
                    }).WaitAsync(ct).ConfigureAwait(false);
            }
            catch (AuthenticationException authEx)
            {
                _diagnostics?.Record(DiagnosticLevel.Warning, "Auth", "QR_AUTH_BEGIN_REJECTED",
                    $"Steam rejected QR auth session start (EResult={(int)authEx.Result}).");
                startFailure = MapAuthenticationFailure(authEx.Result, isQr: true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _diagnostics?.Record(DiagnosticLevel.Warning, "Auth", "QR_AUTH_BEGIN_ERROR",
                    $"QR auth session start failed: {ex.GetType().Name}.");
                startFailure = new AuthProgress.Failed("QR_AUTH_START_FAILED", IsExpiredOrCancelled: false);
            }

            if (startFailure is not null || qrSession is null)
            {
                yield return startFailure ?? new AuthProgress.Failed("QR_AUTH_START_FAILED", IsExpiredOrCancelled: false);
                yield break;
            }

            qrSession.ChallengeURLChanged = () =>
            {
                string? rotatedUrl = qrSession.ChallengeURL;
                if (!string.IsNullOrEmpty(rotatedUrl))
                {
                    progressChannel.Writer.TryWrite(
                        new AuthProgress.QrCodeReady(rotatedUrl, _time.GetUtcNow() + QrRotationHintInterval));
                }
            };

            if (!string.IsNullOrEmpty(qrSession.ChallengeURL))
            {
                progressChannel.Writer.TryWrite(
                    new AuthProgress.QrCodeReady(qrSession.ChallengeURL, _time.GetUtcNow() + QrRotationHintInterval));
            }

            expiryCts = new CancellationTokenSource(QrExpiryTimeout, _time);
            linkedPollCts = CancellationTokenSource.CreateLinkedTokenSource(ct, expiryCts.Token);

            CancellationToken pollToken = linkedPollCts.Token;
            CancellationToken expiryToken = expiryCts.Token;

            pollTask = Task.Run(async () =>
            {
                try
                {
                    AuthPollResult result = await qrSession.PollingWaitForResultAsync(pollToken).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(result.RefreshToken))
                    {
                        progressChannel.Writer.TryWrite(new AuthProgress.Failed("EMPTY_REFRESH_TOKEN", IsExpiredOrCancelled: false));
                    }
                    else
                    {
                        SteamCredentials credentials = BuildCredentialsFromPollResult(result, knownSteamId64: 0UL);
                        progressChannel.Writer.TryWrite(new AuthProgress.Confirmed(credentials));
                    }
                }
                catch (OperationCanceledException) when (expiryToken.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    _diagnostics?.Record(DiagnosticLevel.Info, "Auth", "QR_AUTH_EXPIRED",
                        "QR authentication session expired after 180s.");
                    progressChannel.Writer.TryWrite(new AuthProgress.Failed("QR_EXPIRED", IsExpiredOrCancelled: true));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Caller cancelled enumeration; ReadAllAsync(ct) propagates cancellation.
                }
                catch (Exception) when (ct.IsCancellationRequested)
                {
                    // Ephemeral CM disconnect during caller cancellation can fault in-flight AsyncJob; suppress noise.
                }
                catch (Exception) when (expiryToken.IsCancellationRequested)
                {
                    _diagnostics?.Record(DiagnosticLevel.Info, "Auth", "QR_AUTH_EXPIRED",
                        "QR authentication session expired after 180s.");
                    progressChannel.Writer.TryWrite(new AuthProgress.Failed("QR_EXPIRED", IsExpiredOrCancelled: true));
                }
                catch (AuthenticationException authEx)
                {
                    _diagnostics?.Record(DiagnosticLevel.Warning, "Auth", "QR_AUTH_POLL_REJECTED",
                        $"QR authentication polling rejected (EResult={(int)authEx.Result}).");
                    progressChannel.Writer.TryWrite(MapAuthenticationFailure(authEx.Result, isQr: true));
                }
                catch (Exception ex)
                {
                    _diagnostics?.Record(DiagnosticLevel.Warning, "Auth", "QR_AUTH_POLL_ERROR",
                        $"QR authentication polling failed: {ex.GetType().Name}.");
                    progressChannel.Writer.TryWrite(new AuthProgress.Failed("AUTH_POLL_ERROR", IsExpiredOrCancelled: false));
                }
                finally
                {
                    progressChannel.Writer.TryComplete();
                }
            }, CancellationToken.None);

            await foreach (AuthProgress progress in progressChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return progress;
            }
        }
        finally
        {
            if (linkedPollCts is not null)
            {
                await linkedPollCts.CancelAsync().ConfigureAwait(false);
            }

            await authClientHost.StopAsync().ConfigureAwait(false);

            if (pollTask is not null)
            {
                try { await pollTask.ConfigureAwait(false); } catch { }
            }

            linkedPollCts?.Dispose();
            expiryCts?.Dispose();
        }
    }

    public async IAsyncEnumerable<AuthProgress> BeginCredentialAuthAsync(
        string username,
        char[] passwordBuffer,
        string deviceFriendlyName,
        IAuthChallengeResponder responder,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(passwordBuffer);
        ArgumentNullException.ThrowIfNull(responder);

        Task? pollTask = null;
        CancellationTokenSource? timeoutCts = null;
        CancellationTokenSource? linkedPollCts = null;
        EphemeralAuthClientHost? authClientHost = null;

        try
        {
            if (string.IsNullOrWhiteSpace(username) || passwordBuffer.Length == 0)
            {
                yield return new AuthProgress.Failed("INVALID_CREDENTIALS_INPUT", IsExpiredOrCancelled: false);
                yield break;
            }

            yield return new AuthProgress.Connecting();

            var progressChannel = Channel.CreateUnbounded<AuthProgress>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });

            authClientHost = CreateEphemeralAuthClient();
            EphemeralConnectResult connectResult = await authClientHost.ConnectAsync(AuthConnectTimeout, ct).ConfigureAwait(false);
            if (!connectResult.Connected)
            {
                _diagnostics?.Record(DiagnosticLevel.Warning, "Auth", "CRED_AUTH_CONNECT_FAILED",
                    $"Failed to connect to Steam CM for credential authentication (code={connectResult.ErrorCode}, attempts={connectResult.AttemptsMade}, tcpFallback={connectResult.UsedTcpFallback}).");
                yield return new AuthProgress.Failed(connectResult.ErrorCode, IsExpiredOrCancelled: false);
                yield break;
            }

            timeoutCts = new CancellationTokenSource(CredentialAuthTimeout, _time);
            linkedPollCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            var authenticator = new WaipSteamAuthenticator(
                responder,
                progressChannel.Writer,
                linkedPollCts.Token);

            CredentialsAuthSession? credSession = null;
            AuthProgress.Failed? startFailure = null;
            try
            {
                try
                {
                    credSession = await authClientHost.Client.Authentication.BeginAuthSessionViaCredentialsAsync(
                        new AuthSessionDetails
                        {
                            Username = username.Trim(),
                            Password = new string(passwordBuffer),
                            DeviceFriendlyName = NormalizeFriendlyName(deviceFriendlyName),
                            IsPersistentSession = true,
                            PlatformType = EAuthTokenPlatformType.k_EAuthTokenPlatformType_SteamClient,
                            Authenticator = authenticator
                        }).WaitAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    // [P1-8] Immediately zero caller password buffer as soon as BeginAuthSessionViaCredentialsAsync returns.
                    Array.Clear(passwordBuffer, 0, passwordBuffer.Length);
                }
            }
            catch (AuthenticationException authEx)
            {
                _diagnostics?.Record(DiagnosticLevel.Warning, "Auth", "CRED_AUTH_BEGIN_REJECTED",
                    $"Steam rejected credential auth start (EResult={(int)authEx.Result}).");
                startFailure = MapAuthenticationFailure(authEx.Result, isQr: false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _diagnostics?.Record(DiagnosticLevel.Warning, "Auth", "CRED_AUTH_BEGIN_ERROR",
                    $"Credential auth start failed: {ex.GetType().Name}.");
                startFailure = new AuthProgress.Failed("CRED_AUTH_START_FAILED", IsExpiredOrCancelled: false);
            }

            if (startFailure is not null || credSession is null)
            {
                yield return startFailure ?? new AuthProgress.Failed("CRED_AUTH_START_FAILED", IsExpiredOrCancelled: false);
                yield break;
            }

            CancellationToken pollToken = linkedPollCts.Token;
            CancellationToken timeoutToken = timeoutCts.Token;

            pollTask = Task.Run(async () =>
            {
                try
                {
                    AuthPollResult result = await credSession.PollingWaitForResultAsync(pollToken).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(result.RefreshToken))
                    {
                        progressChannel.Writer.TryWrite(new AuthProgress.Failed("EMPTY_REFRESH_TOKEN", IsExpiredOrCancelled: false));
                    }
                    else
                    {
                        ulong knownSteamId64 = credSession.SteamID?.ConvertToUInt64() ?? 0UL;
                        SteamCredentials credentials = BuildCredentialsFromPollResult(result, knownSteamId64);
                        progressChannel.Writer.TryWrite(new AuthProgress.Confirmed(credentials));
                    }
                }
                catch (OperationCanceledException) when (authenticator.UserCancelledChallenge && !ct.IsCancellationRequested)
                {
                    progressChannel.Writer.TryWrite(new AuthProgress.Failed("AUTH_CANCELLED", IsExpiredOrCancelled: true));
                }
                catch (OperationCanceledException) when (timeoutToken.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    _diagnostics?.Record(DiagnosticLevel.Info, "Auth", "CRED_AUTH_EXPIRED",
                        "Credential authentication challenge timed out.");
                    progressChannel.Writer.TryWrite(new AuthProgress.Failed("AUTH_EXPIRED", IsExpiredOrCancelled: true));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Caller cancelled enumeration; ReadAllAsync(ct) propagates cancellation.
                }
                catch (Exception) when (ct.IsCancellationRequested)
                {
                    // Ephemeral CM disconnect during caller cancellation can fault in-flight AsyncJob; suppress noise.
                }
                catch (AuthenticationException authEx)
                {
                    _diagnostics?.Record(DiagnosticLevel.Warning, "Auth", "CRED_AUTH_POLL_REJECTED",
                        $"Credential authentication polling rejected (EResult={(int)authEx.Result}).");
                    progressChannel.Writer.TryWrite(MapAuthenticationFailure(authEx.Result, isQr: false));
                }
                catch (Exception ex)
                {
                    _diagnostics?.Record(DiagnosticLevel.Warning, "Auth", "CRED_AUTH_POLL_ERROR",
                        $"Credential authentication polling failed: {ex.GetType().Name}.");
                    progressChannel.Writer.TryWrite(new AuthProgress.Failed("AUTH_POLL_ERROR", IsExpiredOrCancelled: false));
                }
                finally
                {
                    progressChannel.Writer.TryComplete();
                }
            }, CancellationToken.None);

            await foreach (AuthProgress progress in progressChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return progress;
            }
        }
        finally
        {
            // Defense-in-depth: guarantee passwordBuffer is always zeroed even on early exit or connect error.
            Array.Clear(passwordBuffer, 0, passwordBuffer.Length);

            if (linkedPollCts is not null)
            {
                await linkedPollCts.CancelAsync().ConfigureAwait(false);
            }

            if (authClientHost is not null)
            {
                await authClientHost.StopAsync().ConfigureAwait(false);
                authClientHost.Dispose();
            }

            if (pollTask is not null)
            {
                try { await pollTask.ConfigureAwait(false); } catch { }
            }

            linkedPollCts?.Dispose();
            timeoutCts?.Dispose();
        }
    }

    public async Task ConnectAsync(SteamConnectOptions options, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Credentials);
        ArgumentNullException.ThrowIfNull(options.Identity);

        await _sessionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_activeSession is not null)
            {
                await TeardownSessionLockedAsync(_activeSession, emitGracefulDisconnect: false).ConfigureAwait(false);
                _activeSession = null;
            }

            var attemptContext = new SteamConnectionAttemptContext();
            SteamConfiguration config = CreateSteamConfiguration(
                new WaipMachineInfoProvider(options.Identity.MachineId),
                ProtocolTypes.WebSocket | ProtocolTypes.Tcp,
                attemptContext);

            ServerRecord? candidate = await _serverListProvider
                .SelectNextCandidateAsync(ProtocolTypes.WebSocket | ProtocolTypes.Tcp, excludeKeys: null, ct)
                .ConfigureAwait(false);

            var client = new SteamClient(config);
            var session = new SessionRuntime(client, options, EmitEvent, _diagnostics, attemptContext, candidate);
            client.AddHandler(session.PacketHandler);

            session.RegisterCallbacks(
                onConnected: () => HandleConnected(session),
                onDisconnected: cb => HandleDisconnected(session, cb),
                onLoggedOn: cb => HandleLoggedOn(session, cb),
                onLoggedOff: cb => HandleLoggedOff(session, cb));

            _activeSession = session;
            session.StartPump();
            try
            {
                client.Connect(candidate);
            }
            catch
            {
                _activeSession = null;
                session.IsSuppressed = true;
                session.AttemptContext.IsUserCancellationRequested = true;
                await session.StopAndDisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    public async Task SetGamesPlayedAsync(ulong shortcutGameId, string sanitizedExtraInfo, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        SessionRuntime? session = Volatile.Read(ref _activeSession);
        if (session is null || !session.Client.IsConnected || !session.IsLoggedOn)
            return;

        if (session.TryGetPersonaRaisedOnlineTimestamp(out long raisedTs))
        {
            TimeSpan elapsed = _time.GetElapsedTime(raisedTs);
            TimeSpan remaining = PersonaOnlineSettleDelay - elapsed;
            if (remaining > TimeSpan.Zero)
            {
                if (remaining > PersonaOnlineSettleDelay)
                    remaining = PersonaOnlineSettleDelay;
                await Task.Delay(remaining, _time, ct).ConfigureAwait(false);
            }

            session.ClearPersonaRaisedOnline();
        }

        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!ReferenceEquals(Volatile.Read(ref _activeSession), session)
            || !session.Client.IsConnected
            || !session.IsLoggedOn)
        {
            return;
        }

        string extraInfo = sanitizedExtraInfo ?? string.Empty;
        var msg = new ClientMsgProtobuf<CMsgClientGamesPlayed>(
            EMsg.ClientGamesPlayedWithDataBlob,
            SteamKitProtobuf.Model);

        msg.Body.client_os_type = ResolveClientOsTypeWireValue(session.Options.Platform);
        msg.Body.games_played.Add(new CMsgClientGamesPlayed.GamePlayed
        {
            game_id = shortcutGameId,
            game_extra_info = extraInfo
        });

        session.Client.Send(msg);
        _diagnostics?.Record(
            DiagnosticLevel.Info,
            "Steam",
            "STEAM_GAMES_PLAYED_SENT",
            $"Sent ClientGamesPlayedWithDataBlob (gameId=0x{shortcutGameId:X16}, textLen={extraInfo.Length}).");
    }

    public Task ClearGamesPlayedAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        SessionRuntime? session = Volatile.Read(ref _activeSession);
        if (session is null || !session.Client.IsConnected || !session.IsLoggedOn)
            return Task.CompletedTask;

        // Strictly empty games_played list via ClientGamesPlayedWithDataBlob — NEVER send ClientKickPlayingSession!
        var msg = new ClientMsgProtobuf<CMsgClientGamesPlayed>(
            EMsg.ClientGamesPlayedWithDataBlob,
            SteamKitProtobuf.Model);

        msg.Body.client_os_type = ResolveClientOsTypeWireValue(session.Options.Platform);
        session.Client.Send(msg);
        _diagnostics?.Record(
            DiagnosticLevel.Info,
            "Steam",
            "STEAM_GAMES_PLAYED_CLEARED",
            "Cleared ClientGamesPlayedWithDataBlob (empty games_played).");
        return Task.CompletedTask;
    }

    public Task SetPersonaStateAsync(bool online, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        SessionRuntime? session = Volatile.Read(ref _activeSession);
        if (session is null || !session.Client.IsConnected || !session.IsLoggedOn)
            return Task.CompletedTask;

        // Directly send CMsgClientChangeStatus with persona_set_by_user = false so user desktop choices always win.
        var msg = new ClientMsgProtobuf<CMsgClientChangeStatus>(
            EMsg.ClientChangeStatus,
            SteamKitProtobuf.Model);

        msg.Body.persona_state = (uint)(online ? EPersonaState.Online : EPersonaState.Offline);
        msg.Body.persona_set_by_user = false;
        session.Client.Send(msg);

        if (online)
        {
            session.MarkPersonaRaisedOnline(_time.GetTimestamp());
            ulong ownSteamId = session.GetOwnSteamId();
            if (ownSteamId != 0)
            {
                session.SteamFriends.RequestFriendInfo(
                    new SteamID(ownSteamId),
                    EClientPersonaStateFlag.Status
                    | EClientPersonaStateFlag.PlayerName
                    | EClientPersonaStateFlag.Presence
                    | EClientPersonaStateFlag.GameExtraInfo);
            }
        }
        else
        {
            session.ClearPersonaRaisedOnline();
        }

        _diagnostics?.Record(
            DiagnosticLevel.Info,
            "Steam",
            "STEAM_PERSONA_STATE_SENT",
            $"Sent Steam session persona state change (online={online}).");
        return Task.CompletedTask;
    }

    public async Task<bool> TryRotateRefreshTokenAsync(SteamCredentials current, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(current);

        SessionRuntime? session = Volatile.Read(ref _activeSession);
        if (session is null || !session.Client.IsConnected || !session.IsLoggedOn || current.SteamId64 == 0)
            return false;

        try
        {
            AccessTokenGenerateResult result = await session.Client.Authentication
                .GenerateAccessTokenForAppAsync(
                    new SteamID(current.SteamId64),
                    current.RefreshToken,
                    allowRenewal: true)
                .WaitAsync(ct)
                .ConfigureAwait(false);

            if (string.IsNullOrEmpty(result.RefreshToken))
                return false;

            long newExp = ResolveExpiryUnixSec(result.RefreshToken);
            EmitEvent(new SteamSessionEvent.RefreshTokenRotated(result.RefreshToken, newExp));
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (AuthenticationException authEx)
        {
            _diagnostics?.Record(DiagnosticLevel.Warning, "Auth", "TOKEN_ROTATION_REJECTED",
                $"Refresh token renewal rejected by Steam (EResult={(int)authEx.Result}).");
            return false;
        }
        catch (Exception ex)
        {
            _diagnostics?.Record(DiagnosticLevel.Warning, "Auth", "TOKEN_ROTATION_ERROR",
                $"Refresh token renewal failed: {ex.GetType().Name}.");
            return false;
        }
    }

    public async Task DisconnectAsync(CancellationToken ct)
    {
        if (_disposed)
            return;

        await _sessionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_activeSession is not null)
            {
                await TeardownSessionLockedAsync(_activeSession, emitGracefulDisconnect: true).ConfigureAwait(false);
                _activeSession = null;
            }
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        await _sessionLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;
            _disposed = true;

            if (_activeSession is not null)
            {
                await TeardownSessionLockedAsync(_activeSession, emitGracefulDisconnect: false).ConfigureAwait(false);
                _activeSession = null;
            }
        }
        finally
        {
            _sessionLock.Release();
        }

        _eventChannel.Writer.TryComplete();
        _sessionLock.Dispose();
    }

    private void HandleConnected(SessionRuntime session)
    {
        if (session.IsSuppressed || !ReferenceEquals(Volatile.Read(ref _activeSession), session))
            return;

        _serverListProvider.MarkGood(session.ActiveServerRecord);
        session.AttemptContext.Reset();

        SteamConnectOptions options = session.Options;
        session.SteamUser.LogOn(new SteamUser.LogOnDetails
        {
            Username = options.Credentials.AccountName,
            AccessToken = options.Credentials.RefreshToken,
            ShouldRememberPassword = true,
            LoginID = options.Identity.LoginId,
            MachineName = options.Identity.MachineName,
            ChatMode = SteamUser.ChatMode.NewSteamChat,
            ClientOSType = ResolveClientOsType(options.Platform)
        });
    }

    private void HandleLoggedOn(SessionRuntime session, SteamUser.LoggedOnCallback callback)
    {
        if (session.IsSuppressed || !ReferenceEquals(Volatile.Read(ref _activeSession), session))
            return;

        if (callback.Result == EResult.OK)
        {
            session.IsLoggedOn = true;
            session.PacketHandler.ResetSessionCache();

            ulong steamId64 = callback.ClientSteamID?.ConvertToUInt64() ?? session.Options.Credentials.SteamId64;
            session.SetOwnSteamId(steamId64);

            SteamID targetSteamId = callback.ClientSteamID ?? new SteamID(steamId64);
            session.SteamFriends.RequestFriendInfo(
                targetSteamId,
                EClientPersonaStateFlag.Status
                | EClientPersonaStateFlag.PlayerName
                | EClientPersonaStateFlag.Presence
                | EClientPersonaStateFlag.GameExtraInfo);

            int heartbeatSeconds = callback.OutOfGameSecsPerHeartbeat > 0
                ? callback.OutOfGameSecsPerHeartbeat
                : 30;

            _diagnostics?.Record(DiagnosticLevel.Info, "Steam", "STEAM_LOGGED_ON",
                $"Logged onto Steam CM (heartbeat={heartbeatSeconds}s).");
            EmitEvent(new SteamSessionEvent.Connected(steamId64, heartbeatSeconds));
            return;
        }

        session.IsLoggedOn = false;
        session.ClearPersonaRaisedOnline();
        session.PendingDisconnectResult = callback.Result;
        if (callback.Result is EResult.ServiceUnavailable or EResult.TryAnotherCM)
            _serverListProvider.MarkBad(session.ActiveServerRecord);
        SteamDisconnectReason reason = ClassifyDisconnectReason(callback.Result, userInitiated: false);

        _diagnostics?.Record(DiagnosticLevel.Warning, "Steam", "STEAM_LOGON_FAILED",
            $"Steam logon failed (EResult={(int)callback.Result}, Classified={reason}).");

        session.TryEmitDisconnectedOnce(reason, (int)callback.Result);
        session.Client.Disconnect();
    }

    private void HandleLoggedOff(SessionRuntime session, SteamUser.LoggedOffCallback callback)
    {
        if (session.IsSuppressed || !ReferenceEquals(Volatile.Read(ref _activeSession), session))
            return;

        session.IsLoggedOn = false;
        session.ClearPersonaRaisedOnline();
        session.PendingDisconnectResult = callback.Result;
        if (callback.Result is EResult.ServiceUnavailable or EResult.TryAnotherCM)
            _serverListProvider.MarkBad(session.ActiveServerRecord);

        SteamDisconnectReason reason = ClassifyDisconnectReason(callback.Result, userInitiated: false);
        _diagnostics?.Record(DiagnosticLevel.Warning, "Steam", "STEAM_LOGGED_OFF",
            $"Steam logged off session (EResult={(int)callback.Result}, Classified={reason}).");

        session.TryEmitDisconnectedOnce(reason, (int)callback.Result);
        if (session.Client.IsConnected)
            session.Client.Disconnect();
    }

    private void HandleDisconnected(SessionRuntime session, SteamClient.DisconnectedCallback callback)
    {
        session.IsLoggedOn = false;
        session.ClearPersonaRaisedOnline();
        if (session.IsSuppressed || !ReferenceEquals(Volatile.Read(ref _activeSession), session))
            return;

        EResult? pendingResult = session.PendingDisconnectResult;
        bool userInitiated = callback.UserInitiated || session.IsLocalGracefulDisconnect;
        if (!userInitiated)
            _serverListProvider.MarkBad(session.ActiveServerRecord);

        SteamDisconnectReason reason = ClassifyDisconnectReason(pendingResult, userInitiated);
        int? rawResult = pendingResult is { } r ? (int)r : null;
        string? transportCode = session.AttemptContext.BestErrorCode;

        _diagnostics?.Record(DiagnosticLevel.Info, "Steam", "STEAM_DISCONNECTED",
            $"Steam CM disconnected (Reason={reason}, UserInitiated={userInitiated}, RawEResult={rawResult?.ToString() ?? "none"}, Transport={transportCode ?? "none"}).");

        session.TryEmitDisconnectedOnce(reason, rawResult);
    }

    private async Task TeardownSessionLockedAsync(SessionRuntime session, bool emitGracefulDisconnect)
    {
        session.IsLocalGracefulDisconnect = true;
        session.AttemptContext.IsUserCancellationRequested = true;
        if (!emitGracefulDisconnect)
            session.IsSuppressed = true;

        try
        {
            if (session.IsLoggedOn && session.Client.IsConnected)
                session.SteamUser.LogOff();
        }
        catch
        {
            // Best-effort logoff before disconnecting transport.
        }

        try
        {
            session.Client.Disconnect();
        }
        catch
        {
            // Best-effort disconnect.
        }

        if (emitGracefulDisconnect)
            session.TryEmitDisconnectedOnce(SteamDisconnectReason.GracefulLocal, null);

        await session.StopAndDisposeAsync().ConfigureAwait(false);
    }

    private void EmitEvent(SteamSessionEvent ev)
    {
        if (!_disposed)
            _eventChannel.Writer.TryWrite(ev);
    }

    private SteamCredentials BuildCredentialsFromPollResult(AuthPollResult result, ulong knownSteamId64)
    {
        ulong steamId64 = knownSteamId64;
        if (steamId64 == 0)
            JwtExpiryParser.TryParseSubjectSteamId64(result.RefreshToken, out steamId64);

        long expUnixSec = ResolveExpiryUnixSec(result.RefreshToken);
        string accountName = result.AccountName ?? string.Empty;
        string accountId = steamId64 != 0 ? $"steam:{steamId64}" : $"steam:{accountName}";

        return new SteamCredentials(
            AccountId: accountId,
            AccountName: accountName,
            SteamId64: steamId64,
            RefreshToken: result.RefreshToken,
            ExpiresAtUnixSec: expUnixSec);
    }

    private long ResolveExpiryUnixSec(string? refreshToken)
    {
        long exp = JwtExpiryParser.ParseExpUnixSec(refreshToken);
        return exp > 0
            ? exp
            : (_time.GetUtcNow() + FallbackRefreshTokenLifetime).ToUnixTimeSeconds();
    }

    internal SteamConfiguration CreateDirectoryFetchConfiguration()
    {
        return SteamConfiguration.Create(b => b
            .WithProtocolTypes(ProtocolTypes.WebSocket | ProtocolTypes.Tcp)
            .WithDirectoryFetch(false)
            .WithConnectionTimeout(SteamHttpClientFactory.DefaultConnectTimeout)
            .WithHttpClientFactory(purpose => _httpClientFactoryOverride is not null
                ? _httpClientFactoryOverride(purpose, null)
                : SteamHttpClientFactory.Create(
                    purpose,
                    _time,
                    _diagnostics,
                    _systemProxyProvider,
                    attemptContext: null)));
    }

    internal SteamConfiguration CreateSteamConfiguration(
        IMachineInfoProvider machineInfoProvider,
        ProtocolTypes protocolTypes,
        SteamConnectionAttemptContext? attemptContext = null)
    {
        return SteamConfiguration.Create(b => b
            .WithProtocolTypes(protocolTypes)
            .WithDirectoryFetch(false)
            .WithServerListProvider(_serverListProvider)
            .WithConnectionTimeout(SteamHttpClientFactory.DefaultConnectTimeout)
            .WithMachineInfoProvider(machineInfoProvider)
            .WithHttpClientFactory(purpose => _httpClientFactoryOverride is not null
                ? _httpClientFactoryOverride(purpose, attemptContext)
                : SteamHttpClientFactory.Create(
                    purpose,
                    _time,
                    _diagnostics,
                    _systemProxyProvider,
                    attemptContext)));
    }

    private EphemeralAuthClientHost CreateEphemeralAuthClient()
    {
        byte[] ephemeralSeed = new byte[20];
        RandomNumberGenerator.Fill(ephemeralSeed);
        var attemptContext = new SteamConnectionAttemptContext();
        SteamConfiguration config = CreateSteamConfiguration(
            new WaipMachineInfoProvider(ephemeralSeed),
            ProtocolTypes.WebSocket | ProtocolTypes.Tcp,
            attemptContext);
        return new EphemeralAuthClientHost(config, _serverListProvider, attemptContext, _time, _diagnostics);
    }

    private static string NormalizeFriendlyName(string? deviceFriendlyName)
        => string.IsNullOrWhiteSpace(deviceFriendlyName) ? "WhatAmIPlaying" : deviceFriendlyName.Trim();

    internal static EOSType ResolveClientOsType(PlatformKind platform)
        => platform == PlatformKind.Windows ? EOSType.Win11 : EOSType.AndroidUnknown;

    internal static uint ResolveClientOsTypeWireValue(PlatformKind platform)
        => unchecked((uint)(platform == PlatformKind.Windows ? EOSType.Win11 : EOSType.AndroidUnknown));

    internal static SteamDisconnectReason ClassifyDisconnectReason(EResult? result, bool userInitiated)
    {
        if (result is { } code)
        {
            return code switch
            {
                EResult.InvalidPassword
                    or EResult.AccessDenied
                    or EResult.Revoked
                    or EResult.Expired
                    or EResult.AccountDisabled
                    or EResult.AccountLockedDown
                    or EResult.AccountLogonDenied
                    or EResult.AccountLoginDeniedNeedTwoFactor
                    or EResult.RequirePasswordReEntry
                    or EResult.CachedCredentialInvalid => SteamDisconnectReason.AuthRevoked,

                EResult.LogonSessionReplaced
                    or EResult.LoggedInElsewhere
                    or EResult.AlreadyLoggedInElsewhere => SteamDisconnectReason.LogonSessionReplaced,

                EResult.RateLimitExceeded
                    or EResult.AccountLoginDeniedThrottle => SteamDisconnectReason.RateLimited,

                EResult.ServiceUnavailable
                    or EResult.TryAnotherCM
                    or EResult.Busy
                    or EResult.TryLater
                    or EResult.Timeout => SteamDisconnectReason.ServerUnavailable,

                _ => userInitiated ? SteamDisconnectReason.GracefulLocal : SteamDisconnectReason.NetworkLost
            };
        }

        return userInitiated ? SteamDisconnectReason.GracefulLocal : SteamDisconnectReason.NetworkLost;
    }

    private static AuthProgress.Failed MapAuthenticationFailure(EResult result, bool isQr)
    {
        return result switch
        {
            EResult.Expired => new AuthProgress.Failed(isQr ? "QR_EXPIRED" : "AUTH_EXPIRED", IsExpiredOrCancelled: true),
            EResult.Cancelled => new AuthProgress.Failed("AUTH_CANCELLED", IsExpiredOrCancelled: true),
            EResult.InvalidPassword => new AuthProgress.Failed("INVALID_PASSWORD", IsExpiredOrCancelled: false),
            EResult.RateLimitExceeded or EResult.AccountLoginDeniedThrottle =>
                new AuthProgress.Failed("RATE_LIMITED", IsExpiredOrCancelled: false),
            EResult.AccountLogonDenied or EResult.AccountLoginDeniedNeedTwoFactor =>
                new AuthProgress.Failed("GUARD_REQUIRED", IsExpiredOrCancelled: false),
            _ => new AuthProgress.Failed($"STEAM_AUTH_{(int)result}", IsExpiredOrCancelled: false)
        };
    }

    private sealed class WaipSteamAuthenticator : IAuthenticator
    {
        private readonly IAuthChallengeResponder _responder;
        private readonly ChannelWriter<AuthProgress> _progressWriter;
        private readonly CancellationToken _ct;

        private int _userCancelled;

        public WaipSteamAuthenticator(
            IAuthChallengeResponder responder,
            ChannelWriter<AuthProgress> progressWriter,
            CancellationToken ct)
        {
            _responder = responder;
            _progressWriter = progressWriter;
            _ct = ct;
        }

        public bool UserCancelledChallenge => Volatile.Read(ref _userCancelled) != 0;

        public async Task<bool> AcceptDeviceConfirmationAsync()
        {
            _progressWriter.TryWrite(new AuthProgress.WaitingForChallenge(
                AuthChallengeKind.DeviceConfirmationPush,
                MaskedTargetHint: null,
                PreviousCodeWasIncorrect: false));

            await _responder.NotifyPushConfirmationRequiredAsync(_ct).ConfigureAwait(false);
            return true;
        }

        public async Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect)
        {
            _progressWriter.TryWrite(new AuthProgress.WaitingForChallenge(
                AuthChallengeKind.DeviceTotpCode,
                MaskedTargetHint: null,
                PreviousCodeWasIncorrect: previousCodeWasIncorrect));

            string? code = await _responder.RequestCodeAsync(
                AuthChallengeKind.DeviceTotpCode,
                maskedHint: null,
                previousIncorrect: previousCodeWasIncorrect,
                _ct).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(code))
            {
                Volatile.Write(ref _userCancelled, 1);
                throw new OperationCanceledException("User cancelled device code challenge.");
            }

            return code.Trim();
        }

        public async Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect)
        {
            _progressWriter.TryWrite(new AuthProgress.WaitingForChallenge(
                AuthChallengeKind.EmailCode,
                MaskedTargetHint: email,
                PreviousCodeWasIncorrect: previousCodeWasIncorrect));

            string? code = await _responder.RequestCodeAsync(
                AuthChallengeKind.EmailCode,
                maskedHint: email,
                previousIncorrect: previousCodeWasIncorrect,
                _ct).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(code))
            {
                Volatile.Write(ref _userCancelled, 1);
                throw new OperationCanceledException("User cancelled email code challenge.");
            }

            return code.Trim();
        }
    }

    private sealed class SessionRuntime
    {
        private readonly Action<SteamSessionEvent> _emitEvent;
        private readonly DiagnosticRingBuffer? _diagnostics;
        private readonly CallbackManager _callbackManager;
        private readonly CancellationTokenSource _pumpCts = new();
        private readonly List<IDisposable> _subscriptions = new(4);

        private long _ownSteamId64;
        private long _personaRaisedOnlineTs;
        private int _hasPersonaRaisedOnline;
        private int _disconnectEmitted;
        private Task? _pumpTask;

        public SessionRuntime(
            SteamClient client,
            SteamConnectOptions options,
            Action<SteamSessionEvent> emitEvent,
            DiagnosticRingBuffer? diagnostics,
            SteamConnectionAttemptContext attemptContext,
            ServerRecord? activeServerRecord)
        {
            Client = client;
            Options = options;
            AttemptContext = attemptContext;
            ActiveServerRecord = activeServerRecord;
            _emitEvent = emitEvent;
            _diagnostics = diagnostics;
            _callbackManager = new CallbackManager(client);
            SteamUser = client.GetRequiredHandler<SteamUser>();
            SteamFriends = client.GetRequiredHandler<SteamFriends>();
            PacketHandler = new PresencePacketHandler(emitEvent, GetOwnSteamId, diagnostics);
            SetOwnSteamId(options.Credentials.SteamId64);
        }

        public SteamClient Client { get; }
        public SteamConnectOptions Options { get; }
        public SteamConnectionAttemptContext AttemptContext { get; }
        public ServerRecord? ActiveServerRecord { get; }
        public SteamUser SteamUser { get; }
        public SteamFriends SteamFriends { get; }
        public PresencePacketHandler PacketHandler { get; }

        public volatile bool IsLoggedOn;
        public volatile bool IsSuppressed;
        public volatile bool IsLocalGracefulDisconnect;
        public EResult? PendingDisconnectResult { get; set; }

        public ulong GetOwnSteamId() => unchecked((ulong)Volatile.Read(ref _ownSteamId64));
        public void SetOwnSteamId(ulong steamId64) => Volatile.Write(ref _ownSteamId64, unchecked((long)steamId64));

        public void MarkPersonaRaisedOnline(long timestamp)
        {
            Volatile.Write(ref _personaRaisedOnlineTs, timestamp);
            Volatile.Write(ref _hasPersonaRaisedOnline, 1);
        }

        public void ClearPersonaRaisedOnline()
            => Volatile.Write(ref _hasPersonaRaisedOnline, 0);

        public bool TryGetPersonaRaisedOnlineTimestamp(out long timestamp)
        {
            if (Volatile.Read(ref _hasPersonaRaisedOnline) != 0)
            {
                timestamp = Volatile.Read(ref _personaRaisedOnlineTs);
                return true;
            }

            timestamp = 0;
            return false;
        }

        public void RegisterCallbacks(
            Action onConnected,
            Action<SteamClient.DisconnectedCallback> onDisconnected,
            Action<SteamUser.LoggedOnCallback> onLoggedOn,
            Action<SteamUser.LoggedOffCallback> onLoggedOff)
        {
            _subscriptions.Add(_callbackManager.Subscribe<SteamClient.ConnectedCallback>(_ => onConnected()));
            _subscriptions.Add(_callbackManager.Subscribe(onDisconnected));
            _subscriptions.Add(_callbackManager.Subscribe(onLoggedOn));
            _subscriptions.Add(_callbackManager.Subscribe(onLoggedOff));
        }

        public void StartPump()
        {
            _pumpTask = Task.Run(PumpLoopAsync, CancellationToken.None);
        }

        public void TryEmitDisconnectedOnce(SteamDisconnectReason reason, int? rawEResult)
        {
            if (Interlocked.Exchange(ref _disconnectEmitted, 1) == 0)
                _emitEvent(new SteamSessionEvent.Disconnected(reason, rawEResult));
        }

        public async Task StopAndDisposeAsync()
        {
            await _pumpCts.CancelAsync().ConfigureAwait(false);

            if (_pumpTask is not null)
            {
                try { await _pumpTask.ConfigureAwait(false); } catch { }
            }

            foreach (IDisposable sub in _subscriptions)
                sub.Dispose();
            _subscriptions.Clear();

            _pumpCts.Dispose();
        }

        private async Task PumpLoopAsync()
        {
            CancellationToken ct = _pumpCts.Token;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await _callbackManager.RunWaitCallbackAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _diagnostics?.Record(DiagnosticLevel.Warning, "Steam", "CALLBACK_PUMP_ERROR",
                        $"Steam callback pump caught exception: {ex.GetType().Name}.");
                }
            }
        }
    }

    internal readonly record struct EphemeralConnectResult(
        bool Connected,
        string ErrorCode,
        int AttemptsMade,
        bool UsedTcpFallback);

    internal static class AuthConnectRetryCoordinator
    {
        internal const int MaxAttempts = 4;
        internal const int MaxWebSocketAttempts = 3;

        public static async Task<EphemeralConnectResult> ConnectWithRetriesAsync(
            WaipServerListProvider serverListProvider,
            SteamConnectionAttemptContext attemptContext,
            TimeProvider time,
            DiagnosticRingBuffer? diagnostics,
            TimeSpan totalTimeout,
            Func<ServerRecord, CancellationToken, Task<bool>> attemptConnector,
            CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(serverListProvider);
            ArgumentNullException.ThrowIfNull(attemptContext);
            ArgumentNullException.ThrowIfNull(time);
            ArgumentNullException.ThrowIfNull(attemptConnector);

            using var timeoutCts = new CancellationTokenSource(totalTimeout, time);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            using CancellationTokenRegistration userCancelReg = ct.Register(
                static state => ((SteamConnectionAttemptContext)state!).IsUserCancellationRequested = true,
                attemptContext);

            var attemptedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int attemptsMade = 0;
            bool usedTcpFallback = false;

            try
            {
                for (int attempt = 1; attempt <= MaxAttempts; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (timeoutCts.IsCancellationRequested)
                        break;

                    bool isTcpAttempt = attempt > MaxWebSocketAttempts;
                    ProtocolTypes desiredProtocol = isTcpAttempt ? ProtocolTypes.Tcp : ProtocolTypes.WebSocket;
                    ServerRecord? candidate = await serverListProvider
                        .SelectNextCandidateAsync(desiredProtocol, attemptedKeys, linkedCts.Token)
                        .ConfigureAwait(false);

                    if (candidate is null && !isTcpAttempt)
                    {
                        isTcpAttempt = true;
                        candidate = await serverListProvider
                            .SelectNextCandidateAsync(ProtocolTypes.Tcp, attemptedKeys, linkedCts.Token)
                            .ConfigureAwait(false);
                    }

                    if (candidate is null)
                        break;

                    attemptedKeys.Add(WaipServerListProvider.BuildServerKey(candidate));
                    attemptsMade++;

                    if (isTcpAttempt)
                    {
                        usedTcpFallback = true;
                        diagnostics?.Record(
                            DiagnosticLevel.Info,
                            "Auth",
                            "STEAM_TCP_FALLBACK_ATTEMPT",
                            $"All WebSocket CM attempts failed; falling back to TCP CM (attempt {attempt}/{MaxAttempts}).");
                    }

                    bool connected = await attemptConnector(candidate, linkedCts.Token).ConfigureAwait(false);
                    if (connected)
                    {
                        serverListProvider.MarkGood(candidate);
                        return new EphemeralConnectResult(true, string.Empty, attemptsMade, usedTcpFallback);
                    }

                    serverListProvider.MarkBad(candidate);
                    string attemptError = attemptContext.BestErrorCode ?? SteamConnectErrorCodes.ConnectFailed;
                    diagnostics?.Record(
                        DiagnosticLevel.Warning,
                        "Auth",
                        isTcpAttempt ? "STEAM_TCP_CONNECT_FAILED" : "STEAM_WS_CONNECT_FAILED",
                        $"Steam CM {(isTcpAttempt ? "TCP" : "WebSocket")} connect attempt {attempt}/{MaxAttempts} failed (code={attemptError}).");
                }
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // Overall auth connect budget exhausted; resolve best classified error code below.
            }

            ct.ThrowIfCancellationRequested();

            string finalError = attemptContext.ResolveFinalErrorCode(overallTimedOut: timeoutCts.IsCancellationRequested);
            return new EphemeralConnectResult(false, finalError, attemptsMade, usedTcpFallback);
        }
    }

    private sealed class EphemeralAuthClientHost : IDisposable
    {
        private readonly WaipServerListProvider _serverListProvider;
        private readonly SteamConnectionAttemptContext _attemptContext;
        private readonly TimeProvider _time;
        private readonly DiagnosticRingBuffer? _diagnostics;
        private readonly CallbackManager _callbackManager;
        private readonly CancellationTokenSource _pumpCts = new();
        private readonly Lock _attemptLock = new();
        private readonly List<IDisposable> _subscriptions = new(2);
        private TaskCompletionSource<bool>? _activeAttemptTcs;
        private Task? _pumpTask;

        public EphemeralAuthClientHost(
            SteamConfiguration config,
            WaipServerListProvider serverListProvider,
            SteamConnectionAttemptContext attemptContext,
            TimeProvider time,
            DiagnosticRingBuffer? diagnostics)
        {
            _serverListProvider = serverListProvider;
            _attemptContext = attemptContext;
            _time = time;
            _diagnostics = diagnostics;
            Client = new SteamClient(config);
            _callbackManager = new CallbackManager(Client);
            _subscriptions.Add(_callbackManager.Subscribe<SteamClient.ConnectedCallback>(_ => CompleteActiveAttempt(true)));
            _subscriptions.Add(_callbackManager.Subscribe<SteamClient.DisconnectedCallback>(cb =>
            {
                // Ignore local/user-initiated disconnects triggered during retry cleanup or teardown.
                if (!cb.UserInitiated)
                    CompleteActiveAttempt(false);
            }));
        }

        public SteamClient Client { get; }

        public Task<EphemeralConnectResult> ConnectAsync(TimeSpan timeout, CancellationToken ct)
        {
            _pumpTask = Task.Run(PumpLoopAsync, CancellationToken.None);

            return AuthConnectRetryCoordinator.ConnectWithRetriesAsync(
                _serverListProvider,
                _attemptContext,
                _time,
                _diagnostics,
                timeout,
                TryConnectSingleAsync,
                ct);
        }

        private async Task<bool> TryConnectSingleAsync(ServerRecord candidate, CancellationToken attemptCt)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_attemptLock)
            {
                _activeAttemptTcs = tcs;
            }

            Client.Connect(candidate);

            try
            {
                return await tcs.Task.WaitAsync(attemptCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                lock (_attemptLock)
                {
                    if (ReferenceEquals(_activeAttemptTcs, tcs))
                        _activeAttemptTcs = null;
                }

                try
                {
                    Client.Disconnect();
                }
                catch
                {
                    // Best-effort abort of in-flight connect attempt.
                }

                throw;
            }
        }

        private void CompleteActiveAttempt(bool connected)
        {
            TaskCompletionSource<bool>? tcs;
            lock (_attemptLock)
            {
                tcs = _activeAttemptTcs;
                _activeAttemptTcs = null;
            }

            tcs?.TrySetResult(connected);
        }

        public async Task StopAsync()
        {
            _attemptContext.IsUserCancellationRequested = true;
            CompleteActiveAttempt(false);

            try
            {
                Client.Disconnect();
            }
            catch
            {
                // Best-effort auth transport cleanup.
            }

            await _pumpCts.CancelAsync().ConfigureAwait(false);
            if (_pumpTask is not null)
            {
                try { await _pumpTask.ConfigureAwait(false); } catch { }
            }
        }

        public void Dispose()
        {
            foreach (IDisposable sub in _subscriptions)
                sub.Dispose();
            _subscriptions.Clear();
            _pumpCts.Dispose();
        }

        private async Task PumpLoopAsync()
        {
            CancellationToken ct = _pumpCts.Token;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await _callbackManager.RunWaitCallbackAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // Ignore transient callback errors during ephemeral auth teardown.
                }
            }
        }
    }
}
