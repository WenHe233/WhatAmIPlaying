using SteamKit2;
using SteamKit2.Internal;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;

namespace WhatAmIPlaying.Steam;

/// <summary>
/// NativeAOT-safe custom <see cref="ClientMsgHandler"/> that decodes raw <see cref="EMsg.ClientPersonaState"/>
/// and <see cref="EMsg.ClientPlayingSessionState"/> packets using compile-time <see cref="SteamKitProtobuf.Model"/>.
/// Guarantees lossless access to full 64-bit <c>gameid</c>, <c>game_name</c>, <c>game_played_app_id</c>,
/// <c>persona_state</c>, and <c>online_session_instances</c>.
/// </summary>
internal sealed class PresencePacketHandler : ClientMsgHandler
{
    private const uint PresenceFieldsMask =
        (uint)(EClientPersonaStateFlag.Presence | EClientPersonaStateFlag.GameExtraInfo);

    private readonly Action<SteamSessionEvent> _emitEvent;
    private readonly Func<ulong>? _ownSteamIdOverride;
    private readonly DiagnosticRingBuffer? _diagnostics;

    private readonly Lock _cacheLock = new();
    private bool _hasObservedPersona;
    private int _lastRawPersonaState;
    private uint _lastOnlineSessionInstances;
    private uint _lastGamePlayedAppId;
    private ulong _lastGameId;
    private string _lastGameName = string.Empty;
    private bool _hasLoggedPersonaChange;
    private ObservedPersonaKind _lastLoggedPersonaKind;
    private uint _lastLoggedOnlineInstances;
    private ulong _lastLoggedGameId;

    public PresencePacketHandler(
        Action<SteamSessionEvent> emitEvent,
        Func<ulong>? ownSteamIdOverride = null,
        DiagnosticRingBuffer? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(emitEvent);
        _emitEvent = emitEvent;
        _ownSteamIdOverride = ownSteamIdOverride;
        _diagnostics = diagnostics;
    }

    /// <summary>
    /// Clears cached per-session persona state when starting or resetting a CM connection.
    /// </summary>
    public void ResetSessionCache()
    {
        lock (_cacheLock)
        {
            _hasObservedPersona = false;
            _lastRawPersonaState = 0;
            _lastOnlineSessionInstances = 0;
            _lastGamePlayedAppId = 0;
            _lastGameId = 0;
            _lastGameName = string.Empty;
            _hasLoggedPersonaChange = false;
            _lastLoggedPersonaKind = ObservedPersonaKind.Unknown;
            _lastLoggedOnlineInstances = 0;
            _lastLoggedGameId = 0;
        }
    }

    public override void HandleMsg(IPacketMsg packetMsg)
    {
        if (packetMsg is null || !packetMsg.IsProto)
            return;

        switch (packetMsg.MsgType)
        {
            case EMsg.ClientPersonaState:
                HandlePersonaState(packetMsg);
                break;

            case EMsg.ClientPlayingSessionState:
                HandlePlayingSessionState(packetMsg);
                break;
        }
    }

    private void HandlePersonaState(IPacketMsg packetMsg)
    {
        try
        {
            var msg = new ClientMsgProtobuf<CMsgClientPersonaState>(packetMsg, SteamKitProtobuf.Model);
            ulong ownSteamId = ResolveOwnSteamId();
            if (ownSteamId == 0 || msg.Body.friends.Count == 0)
                return;

            uint statusFlags = msg.Body.status_flags;
            bool statusFlagSet = statusFlags == 0
                || (statusFlags & (uint)EClientPersonaStateFlag.Status) != 0;
            bool presenceFlagSet = statusFlags == 0
                || (statusFlags & PresenceFieldsMask) != 0;

            foreach (CMsgClientPersonaState.Friend friend in msg.Body.friends)
            {
                if (friend.friendid != ownSteamId)
                    continue;

                bool hasPersonaField = friend.ShouldSerializepersona_state() || statusFlagSet;
                bool hasInstancesField = friend.ShouldSerializeonline_session_instances();
                bool hasGameField = presenceFlagSet
                    || friend.ShouldSerializegameid()
                    || friend.ShouldSerializegame_played_app_id()
                    || friend.ShouldSerializegame_name();

                if (!hasPersonaField && !hasInstancesField && !hasGameField)
                    continue;

                SteamSessionEvent.OwnPersonaObserved observed;
                bool shouldLogChange = false;
                lock (_cacheLock)
                {
                    if (hasPersonaField)
                    {
                        _hasObservedPersona = true;
                        _lastRawPersonaState = unchecked((int)friend.persona_state);
                    }

                    if (hasInstancesField)
                    {
                        _lastOnlineSessionInstances = friend.online_session_instances;
                    }
                    else if (hasPersonaField && friend.persona_state == (uint)EPersonaState.Offline)
                    {
                        _lastOnlineSessionInstances = 0;
                    }

                    if (hasGameField)
                    {
                        _lastGamePlayedAppId = friend.game_played_app_id;
                        _lastGameId = friend.gameid;
                        _lastGameName = friend.game_name ?? string.Empty;
                    }

                    ObservedPersonaKind personaKind = _hasObservedPersona
                        ? MapPersonaKind(_lastRawPersonaState)
                        : ObservedPersonaKind.Unknown;

                    observed = new SteamSessionEvent.OwnPersonaObserved(
                        PersonaKind: personaKind,
                        RawPersonaState: _lastRawPersonaState,
                        OnlineSessionInstances: _lastOnlineSessionInstances,
                        GamePlayedAppId: _lastGamePlayedAppId,
                        GameId: _lastGameId,
                        GameName: _lastGameName);

                    if (!_hasLoggedPersonaChange
                        || observed.PersonaKind != _lastLoggedPersonaKind
                        || observed.OnlineSessionInstances != _lastLoggedOnlineInstances
                        || observed.GameId != _lastLoggedGameId)
                    {
                        _hasLoggedPersonaChange = true;
                        _lastLoggedPersonaKind = observed.PersonaKind;
                        _lastLoggedOnlineInstances = observed.OnlineSessionInstances;
                        _lastLoggedGameId = observed.GameId;
                        shouldLogChange = true;
                    }
                }

                if (shouldLogChange)
                {
                    _diagnostics?.Record(
                        DiagnosticLevel.Info,
                        "Steam",
                        "STEAM_OWN_PERSONA_OBSERVED",
                        $"Observed own persona={observed.PersonaKind} (raw={observed.RawPersonaState}, instances={observed.OnlineSessionInstances}, gameId=0x{observed.GameId:X16}, appId={observed.GamePlayedAppId}, hasName={!string.IsNullOrEmpty(observed.GameName)}).");
                }

                _emitEvent(observed);
            }
        }
        catch (Exception ex)
        {
            _diagnostics?.Record(
                DiagnosticLevel.Warning,
                "Steam",
                "PERSONA_PACKET_DECODE_FAILED",
                $"Failed to decode ClientPersonaState packet: {ex.GetType().Name}.");
        }
    }

    private void HandlePlayingSessionState(IPacketMsg packetMsg)
    {
        try
        {
            var msg = new ClientMsgProtobuf<CMsgClientPlayingSessionState>(packetMsg, SteamKitProtobuf.Model);
            _emitEvent(new SteamSessionEvent.PlayingSessionChanged(
                PlayingBlocked: msg.Body.playing_blocked,
                PlayingAppId: msg.Body.playing_app));
        }
        catch (Exception ex)
        {
            _diagnostics?.Record(
                DiagnosticLevel.Warning,
                "Steam",
                "PLAYING_SESSION_DECODE_FAILED",
                $"Failed to decode ClientPlayingSessionState packet: {ex.GetType().Name}.");
        }
    }

    private ulong ResolveOwnSteamId()
    {
        if (_ownSteamIdOverride is not null)
        {
            ulong overridden = _ownSteamIdOverride();
            if (overridden != 0)
                return overridden;
        }

        return Client?.SteamID?.ConvertToUInt64() ?? 0UL;
    }

    internal static ObservedPersonaKind MapPersonaKind(int rawPersonaState)
    {
        return rawPersonaState switch
        {
            (int)EPersonaState.Offline => ObservedPersonaKind.Offline,
            (int)EPersonaState.Invisible => ObservedPersonaKind.Invisible,
            (int)EPersonaState.Online
                or (int)EPersonaState.Busy
                or (int)EPersonaState.Away
                or (int)EPersonaState.Snooze
                or (int)EPersonaState.LookingToTrade
                or (int)EPersonaState.LookingToPlay => ObservedPersonaKind.Online,
            _ => ObservedPersonaKind.Unknown
        };
    }
}
