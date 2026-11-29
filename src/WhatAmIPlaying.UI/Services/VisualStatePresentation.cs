namespace WhatAmIPlaying.UI.Services;

using Avalonia.Media;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.UI.Localization;

/// <summary>
/// Canonical 8-state visual grammar shared across Dashboard, Live Inspector, and Navigation badges.
/// </summary>
public static class VisualStatePresentation
{
    private static readonly SolidColorBrush PlayingBrush = new(Color.Parse("#10B981"));          // Emerald
    private static readonly SolidColorBrush PlayingBgBrush = new(Color.Parse("#1F10B981"));
    private static readonly SolidColorBrush ListeningBrush = new(Color.Parse("#06B6D4"));        // Cyan
    private static readonly SolidColorBrush ListeningBgBrush = new(Color.Parse("#1F06B6D4"));
    private static readonly SolidColorBrush IdleBrush = new(Color.Parse("#64748B"));             // Slate
    private static readonly SolidColorBrush IdleBgBrush = new(Color.Parse("#1F64748B"));
    private static readonly SolidColorBrush YieldRealBrush = new(Color.Parse("#3B82F6"));        // Steam Blue
    private static readonly SolidColorBrush YieldRealBgBrush = new(Color.Parse("#1F3B82F6"));
    private static readonly SolidColorBrush YieldPeerBrush = new(Color.Parse("#8B5CF6"));        // Violet
    private static readonly SolidColorBrush YieldPeerBgBrush = new(Color.Parse("#1F8B5CF6"));
    private static readonly SolidColorBrush PausedBrush = new(Color.Parse("#F59E0B"));           // Amber
    private static readonly SolidColorBrush PausedBgBrush = new(Color.Parse("#1FF59E0B"));
    private static readonly SolidColorBrush ReconnectingBrush = new(Color.Parse("#F97316"));     // Orange
    private static readonly SolidColorBrush ReconnectingBgBrush = new(Color.Parse("#1FF97316"));
    private static readonly SolidColorBrush ExpiredBrush = new(Color.Parse("#EF4444"));          // Red
    private static readonly SolidColorBrush ExpiredBgBrush = new(Color.Parse("#1FEF4444"));

    public static IBrush GetAccentBrush(PresenceVisualState state) => state switch
    {
        PresenceVisualState.Playing => PlayingBrush,
        PresenceVisualState.Listening => ListeningBrush,
        PresenceVisualState.ConnectedIdle => IdleBrush,
        PresenceVisualState.YieldedRealGame => YieldRealBrush,
        PresenceVisualState.YieldedToPeer => YieldPeerBrush,
        PresenceVisualState.PrivacyPaused => PausedBrush,
        PresenceVisualState.Reconnecting => ReconnectingBrush,
        PresenceVisualState.AuthExpired => ExpiredBrush,
        PresenceVisualState.Disconnected => IdleBrush,
        _ => IdleBrush
    };

    public static IBrush GetSoftBackgroundBrush(PresenceVisualState state) => state switch
    {
        PresenceVisualState.Playing => PlayingBgBrush,
        PresenceVisualState.Listening => ListeningBgBrush,
        PresenceVisualState.ConnectedIdle => IdleBgBrush,
        PresenceVisualState.YieldedRealGame => YieldRealBgBrush,
        PresenceVisualState.YieldedToPeer => YieldPeerBgBrush,
        PresenceVisualState.PrivacyPaused => PausedBgBrush,
        PresenceVisualState.Reconnecting => ReconnectingBgBrush,
        PresenceVisualState.AuthExpired => ExpiredBgBrush,
        PresenceVisualState.Disconnected => IdleBgBrush,
        _ => IdleBgBrush
    };

    public static string GetIconKey(PresenceVisualState state) => state switch
    {
        PresenceVisualState.Playing => "WaipIconGamepad",
        PresenceVisualState.Listening => "WaipIconAudioWave",
        PresenceVisualState.ConnectedIdle => "WaipIconRadar",
        PresenceVisualState.YieldedRealGame => "SemiIconPlayCircle",
        PresenceVisualState.YieldedToPeer => "SemiIconSync",
        PresenceVisualState.PrivacyPaused => "WaipIconShieldLock",
        PresenceVisualState.Reconnecting => "SemiIconRefresh",
        PresenceVisualState.AuthExpired => "SemiIconAlertTriangle",
        PresenceVisualState.Disconnected => "WaipIconRadar",
        _ => "WaipIconRadar"
    };

    public static string GetTitle(PresenceVisualState state, LocalizationService loc) => state switch
    {
        PresenceVisualState.Playing => loc["State.Playing"],
        PresenceVisualState.Listening => loc["State.Listening"],
        PresenceVisualState.ConnectedIdle => loc["State.ConnectedIdle"],
        PresenceVisualState.YieldedRealGame => loc["State.YieldedRealGame"],
        PresenceVisualState.YieldedToPeer => loc["State.YieldedToPeer"],
        PresenceVisualState.PrivacyPaused => loc["State.PrivacyPaused"],
        PresenceVisualState.Reconnecting => loc["State.Reconnecting"],
        PresenceVisualState.AuthExpired => loc["State.AuthExpired"],
        PresenceVisualState.Disconnected => loc["State.Disconnected"],
        _ => loc["State.Disconnected"]
    };

    public static string GetTitle(
        PresenceVisualState state,
        bool isDaemonRunning,
        bool isSignedIn,
        bool isStandbySleeping,
        LocalizationService loc)
    {
        if (state == PresenceVisualState.Disconnected)
        {
            if (!isDaemonRunning)
                return loc["State.Stopped"];
            if (!isSignedIn)
                return loc["State.NotSignedIn"];
            if (isStandbySleeping)
                return loc["State.StandbySleeping"];
            return loc["State.Disconnected"];
        }

        return GetTitle(state, loc);
    }

    public static string GetDescription(PresenceVisualState state, LocalizationService loc) => state switch
    {
        PresenceVisualState.Playing => loc["State.Desc.Playing"],
        PresenceVisualState.Listening => loc["State.Desc.Listening"],
        PresenceVisualState.ConnectedIdle => loc["State.Desc.ConnectedIdle"],
        PresenceVisualState.YieldedRealGame => loc["State.Desc.YieldedRealGame"],
        PresenceVisualState.YieldedToPeer => loc["State.Desc.YieldedToPeer"],
        PresenceVisualState.PrivacyPaused => loc["State.Desc.PrivacyPaused"],
        PresenceVisualState.Reconnecting => loc["State.Desc.Reconnecting"],
        PresenceVisualState.AuthExpired => loc["State.Desc.AuthExpired"],
        PresenceVisualState.Disconnected => loc["State.Desc.Disconnected"],
        _ => loc["State.Desc.Disconnected"]
    };

    public static string GetDescription(
        PresenceVisualState state,
        bool isDaemonRunning,
        bool isSignedIn,
        bool isStandbySleeping,
        LocalizationService loc)
    {
        if (state == PresenceVisualState.Disconnected)
        {
            if (!isDaemonRunning)
                return loc["State.Desc.Stopped"];
            if (!isSignedIn)
                return loc["State.Desc.NotSignedIn"];
            if (isStandbySleeping)
                return loc["State.Desc.StandbySleeping"];
            return loc["State.Desc.Disconnected"];
        }

        return GetDescription(state, loc);
    }
}
