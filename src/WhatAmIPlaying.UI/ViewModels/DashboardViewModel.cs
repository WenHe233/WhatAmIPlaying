namespace WhatAmIPlaying.UI.ViewModels;

using System.ComponentModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.UI.Localization;
using WhatAmIPlaying.UI.Services;

public sealed partial class DashboardViewModel : ObservableObject, IDisposable
{
    private readonly IAppController _controller;
    private readonly IPlatformUiHost _platformHost;
    private readonly UiToastService _toastService;
    private readonly Action<NavPageId> _navigateTo;
    private readonly Action _openAuthOnboarding;
    private readonly PropertyChangedEventHandler _locChangedHandler;

    private PrivacyPauseState _privacyPause = PrivacyPauseState.Inactive;
    private bool _locSubscribed;

    public DashboardViewModel(
        IAppController controller,
        IPlatformUiHost platformHost,
        UiToastService toastService,
        Action<NavPageId> navigateTo,
        Action openAuthOnboarding)
    {
        _controller = controller;
        _platformHost = platformHost;
        _toastService = toastService;
        _navigateTo = navigateTo;
        _openAuthOnboarding = openAuthOnboarding;

        _locChangedHandler = (_, _) => RaiseLocalizedComputedProperties();
        AttachLocalization();
    }

    public void AttachLocalization()
    {
        if (_locSubscribed)
            return;

        LocalizationService.Current.PropertyChanged += _locChangedHandler;
        _locSubscribed = true;
    }

    public void DetachLocalization()
    {
        if (!_locSubscribed)
            return;

        LocalizationService.Current.PropertyChanged -= _locChangedHandler;
        _locSubscribed = false;
    }

    public void Dispose() => DetachLocalization();

    public LocalizationService Loc => LocalizationService.Current;
    public bool IsAndroid => _platformHost.PlatformKind == PlatformKind.Android;

    [ObservableProperty]
    private bool _isLoadingSnapshot = true;

    [ObservableProperty]
    private PresenceVisualState _visualState = PresenceVisualState.Disconnected;

    [ObservableProperty]
    private bool _isDaemonRunning = true;

    [ObservableProperty]
    private bool _isSteamConnected;

    [ObservableProperty]
    private bool _isStandbySleeping;

    [ObservableProperty]
    private string? _activeBroadcastText;

    [ObservableProperty]
    private PriorityTier _activeBroadcastTier = PriorityTier.Idle;

    [ObservableProperty]
    private string? _signedInPersonaName;

    [ObservableProperty]
    private bool _isSignedIn;

    [ObservableProperty]
    private bool _isPrivacyPaused;

    [ObservableProperty]
    private bool _isInvisiblePersona;

    [ObservableProperty]
    private bool _showPassiveOfflineWarning;

    [ObservableProperty]
    private bool _isReconnecting;

    [ObservableProperty]
    private int _reconnectAttempts;

    [ObservableProperty]
    private bool _isAuthExpired;

    [ObservableProperty]
    private bool _showAndroidOemHealthBanner;

    [ObservableProperty]
    private string _appVersion = "0.1.0";

    public string StateTitle => VisualStatePresentation.GetTitle(VisualState, IsDaemonRunning, IsSignedIn, IsStandbySleeping, Loc);
    public string StateDescription => VisualStatePresentation.GetDescription(VisualState, IsDaemonRunning, IsSignedIn, IsStandbySleeping, Loc);
    public IBrush StateAccentBrush => VisualStatePresentation.GetAccentBrush(VisualState);
    public IBrush StateSoftBackground => VisualStatePresentation.GetSoftBackgroundBrush(VisualState);
    public string StateIconKey => VisualStatePresentation.GetIconKey(VisualState);
    public string ActiveBroadcastTierLabel => Loc.GetPriorityTierLabel(ActiveBroadcastTier);

    public string BroadcastDisplayText => string.IsNullOrWhiteSpace(ActiveBroadcastText)
        ? Loc["Dashboard.NothingBroadcasting"]
        : ActiveBroadcastText;

    public string AccountDisplayText => string.IsNullOrWhiteSpace(SignedInPersonaName)
        ? Loc["Dashboard.NotSignedIn"]
        : SignedInPersonaName;

    public string TuesdayBannerBody => Loc.Format("Dashboard.TuesdayBannerBody", Math.Max(1, ReconnectAttempts));

    public string? PrivacyPauseStatusText
    {
        get
        {
            if (!IsPrivacyPaused)
                return null;

            if (_privacyPause.IsIndefinite || _privacyPause.PersistedUntilUtc is null)
                return Loc["Dashboard.PausedIndefinitely"];

            DateTimeOffset untilLocal = _privacyPause.PersistedUntilUtc.Value.ToLocalTime();
            int remainingMin = Math.Max(1, (int)Math.Ceiling((_privacyPause.PersistedUntilUtc.Value - DateTimeOffset.UtcNow).TotalMinutes));
            return Loc.Format("Dashboard.PausedUntil", untilLocal.ToString("HH:mm"), remainingMin);
        }
    }

    public bool HasPrivacyPauseStatusText => !string.IsNullOrWhiteSpace(PrivacyPauseStatusText);

    public void ApplySnapshot(DashboardSnapshot snapshot)
    {
        IsLoadingSnapshot = false;
        IsDaemonRunning = snapshot.IsDaemonRunning;
        IsSteamConnected = snapshot.IsSteamConnected;
        IsStandbySleeping = snapshot.LiveMatch.IsStandbySleeping;
        VisualState = snapshot.VisualState;
        ActiveBroadcastText = snapshot.ActiveBroadcastText;
        ActiveBroadcastTier = snapshot.ActiveBroadcastTier;
        IsSignedIn = snapshot.SignedInAccount is not null;
        SignedInPersonaName = snapshot.SignedInAccount?.DisplayPersonaName ?? snapshot.SignedInAccount?.AccountName;
        _privacyPause = snapshot.PrivacyPause;
        IsPrivacyPaused = snapshot.PrivacyPause.IsPaused || snapshot.VisualState == PresenceVisualState.PrivacyPaused;
        IsInvisiblePersona = snapshot.LiveMatch.ObservedPersona == ObservedPersonaKind.Invisible;
        ShowPassiveOfflineWarning = snapshot.LiveMatch.IsSteamConnected
            && snapshot.LiveMatch.ConfiguredPersonaMode == PersonaOnlineMode.PassiveOnly
            && snapshot.LiveMatch.ObservedPersona == ObservedPersonaKind.Offline;
        IsReconnecting = snapshot.VisualState == PresenceVisualState.Reconnecting;
        ReconnectAttempts = snapshot.LiveMatch.ConsecutiveReconnectAttempts;
        IsAuthExpired = snapshot.VisualState == PresenceVisualState.AuthExpired;
        AppVersion = snapshot.AppVersion;

        RaiseLocalizedComputedProperties();
    }

    public async Task RefreshHostHealthAsync(CancellationToken ct = default)
    {
        if (!IsAndroid)
        {
            ShowAndroidOemHealthBanner = false;
            return;
        }

        try
        {
            AndroidHealthSnapshot? health = await _platformHost.GetAndroidHealthSnapshotAsync(ct);
            ShowAndroidOemHealthBanner = health is { NeedsAttention: true };
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private async Task Pause15MinutesAsync()
    {
        await SetPauseCoreAsync(TimeSpan.FromMinutes(15), pause: true);
    }

    [RelayCommand]
    private async Task Pause1HourAsync()
    {
        await SetPauseCoreAsync(TimeSpan.FromHours(1), pause: true);
    }

    [RelayCommand]
    private async Task PauseIndefinitelyAsync()
    {
        await SetPauseCoreAsync(null, pause: true);
    }

    [RelayCommand]
    private async Task ResumeFromPauseAsync()
    {
        await SetPauseCoreAsync(null, pause: false);
    }

    [RelayCommand]
    private async Task ForceClearPresenceAsync()
    {
        try
        {
            await _controller.ForceClearPresenceAsync(CancellationToken.None);
            _toastService.ShowSuccess(Loc["Dashboard.PresenceCleared"]);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    [RelayCommand]
    private void OpenLiveInspector() => _navigateTo(NavPageId.LiveInspector);

    [RelayCommand]
    private void OpenOemHealthSettings() => _navigateTo(NavPageId.SettingsDiagnostics);

    [RelayCommand]
    private void OpenSignIn() => _openAuthOnboarding();

    [RelayCommand]
    private async Task EnableAutoOnlineAsync()
    {
        try
        {
            AppConfig current = await _controller.GetAppConfigAsync(CancellationToken.None);
            AppConfig updated = (current with
            {
                PersonaOnlineMode = PersonaOnlineMode.AutoOnlineWhenReporting,
                LastModifiedUtc = DateTimeOffset.UtcNow
            }).WithClampedTimings();

            await _controller.SaveAppConfigAsync(updated, CancellationToken.None);
            ShowPassiveOfflineWarning = false;
            _toastService.ShowSuccess(Loc["Persona.AutoOnlineEnabledToast"]);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    private async Task SetPauseCoreAsync(TimeSpan? duration, bool pause)
    {
        try
        {
            await _controller.SetPrivacyPauseAsync(duration, pause, CancellationToken.None);
            _toastService.ShowInfo(pause ? Loc["State.PrivacyPaused"] : Loc["Dashboard.ResumeSync"]);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    private void RaiseLocalizedComputedProperties()
    {
        OnPropertyChanged(nameof(StateTitle));
        OnPropertyChanged(nameof(StateDescription));
        OnPropertyChanged(nameof(StateAccentBrush));
        OnPropertyChanged(nameof(StateSoftBackground));
        OnPropertyChanged(nameof(StateIconKey));
        OnPropertyChanged(nameof(ActiveBroadcastTierLabel));
        OnPropertyChanged(nameof(BroadcastDisplayText));
        OnPropertyChanged(nameof(AccountDisplayText));
        OnPropertyChanged(nameof(TuesdayBannerBody));
        OnPropertyChanged(nameof(PrivacyPauseStatusText));
        OnPropertyChanged(nameof(HasPrivacyPauseStatusText));
    }
}
