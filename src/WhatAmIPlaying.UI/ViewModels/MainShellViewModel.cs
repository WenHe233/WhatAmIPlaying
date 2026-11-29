namespace WhatAmIPlaying.UI.ViewModels;

using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Irihi.Avalonia.Shared.Contracts;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.UI.Localization;
using WhatAmIPlaying.UI.Services;
using WhatAmIPlaying.UI.Views;

/// <summary>
/// Shared root shell ViewModel coordinating responsive desktop/mobile navigation, live dashboard streaming,
/// onboarding gate, and child page ViewModels with zero reflection.
/// </summary>
public sealed partial class MainShellViewModel : ObservableObject, IDisposable
{
    private readonly IAppController _controller;
    private readonly IPlatformUiHost _platformHost;
    private readonly UiToastService _toastService;
    private readonly UiDialogService _dialogService;
    private readonly Func<Action, Task> _dispatchToUi;
    private readonly PropertyChangedEventHandler _locChangedHandler;
    private CancellationTokenSource? _streamCts;
    private bool _started;
    private bool _appResumedSubscribed;
    private bool _locSubscribed;

    private bool _onboardingConfigLoaded;
    private bool _onboardingCompleted;
    private bool _onboardingOpenedExplicitly;
    private bool _onboardingSkippedInSession;
    private bool _autoShowedOnboardingForColdStart;
    private bool _hasExplicitNavigation;

    private bool _isDaemonRunning;
    private bool _isStandbySleeping;

    public MainShellViewModel(
        IAppController controller,
        IPlatformUiHost platformHost,
        UiToastService toastService,
        UiDialogService dialogService,
        Func<Action, Task>? dispatchToUi = null)
    {
        _controller = controller;
        _platformHost = platformHost;
        _toastService = toastService;
        _dialogService = dialogService;
        _dispatchToUi = dispatchToUi ?? (static action => Dispatcher.UIThread.InvokeAsync(action).GetTask());

        NavItems =
        [
            new NavItemModel(NavPageId.Dashboard, "Nav.Dashboard", "SemiIconHome"),
            new NavItemModel(NavPageId.LiveInspector, "Nav.Inspector", "WaipIconInspector"),
            new NavItemModel(NavPageId.Rules, "Nav.Rules", "WaipIconGamepad"),
            new NavItemModel(NavPageId.Presets, "Nav.Presets", "SemiIconApps"),
            new NavItemModel(NavPageId.MusicSync, "Nav.Music", "WaipIconAudioWave"),
            new NavItemModel(NavPageId.SyncBackup, "Nav.Sync", "WaipIconCloudSync"),
            new NavItemModel(NavPageId.SettingsDiagnostics, "Nav.Settings", "SemiIconSetting")
        ];

        SelectedNavItem = NavItems[0];

        Dashboard = new DashboardViewModel(controller, platformHost, toastService, NavigateTo, OpenOnboardingForAuth);
        LiveInspector = new LiveInspectorViewModel(controller, toastService, OpenQuickAddRuleFromInspectorAsync);
        Rules = new RulesViewModel(controller, platformHost, toastService, dialogService, () => IsCompactLayout);
        Presets = new PresetsViewModel(controller, toastService, dialogService, () => IsCompactLayout);
        MusicSync = new MusicSyncViewModel(controller, platformHost, toastService);
        SyncBackup = new SyncBackupViewModel(controller, platformHost, toastService, dialogService);
        SettingsDiagnostics = new SettingsDiagnosticsViewModel(controller, platformHost, toastService, OpenOnboardingWizard);
        Onboarding = new OnboardingViewModel(controller, platformHost, toastService, OnOnboardingCompletedAsync, dispatchToUi: _dispatchToUi);

        _locChangedHandler = (_, _) =>
        {
            OnPropertyChanged(nameof(CurrentStateTitle));
            OnPropertyChanged(nameof(AccountStatusLabel));
        };
        AttachAllLocalization();
    }

    public LocalizationService Loc => LocalizationService.Current;
    public UiToastService ToastService => _toastService;
    public UiDialogService DialogService => _dialogService;
    public IPlatformUiHost PlatformHost => _platformHost;

    public ObservableCollection<NavItemModel> NavItems { get; }

    public DashboardViewModel Dashboard { get; }
    public LiveInspectorViewModel LiveInspector { get; }
    public RulesViewModel Rules { get; }
    public PresetsViewModel Presets { get; }
    public MusicSyncViewModel MusicSync { get; }
    public SyncBackupViewModel SyncBackup { get; }
    public SettingsDiagnosticsViewModel SettingsDiagnostics { get; }
    public OnboardingViewModel Onboarding { get; }

    [ObservableProperty]
    private NavPageId _activePage = NavPageId.Dashboard;

    [ObservableProperty]
    private NavItemModel? _selectedNavItem;

    [ObservableProperty]
    private bool _showOnboarding;

    [ObservableProperty]
    private bool _isCompactLayout;

    [ObservableProperty]
    private bool _isNavCollapsed;

    [ObservableProperty]
    private Thickness _safeAreaPadding = new(0);

    [ObservableProperty]
    private PresenceVisualState _currentVisualState = PresenceVisualState.Disconnected;

    [ObservableProperty]
    private string _appVersion = "0.1.0";

    [ObservableProperty]
    private string? _signedInAccountName;

    public string CurrentStateTitle => VisualStatePresentation.GetTitle(
        CurrentVisualState,
        _isDaemonRunning,
        !string.IsNullOrWhiteSpace(SignedInAccountName),
        _isStandbySleeping,
        Loc);

    public string AccountStatusLabel => string.IsNullOrWhiteSpace(SignedInAccountName)
        ? Loc["Dashboard.NotSignedIn"]
        : SignedInAccountName;

    public bool IsDashboardTabActive => ActivePage == NavPageId.Dashboard;
    public bool IsInspectorTabActive => ActivePage == NavPageId.LiveInspector;
    public bool IsRulesTabActive => ActivePage == NavPageId.Rules;
    public bool IsMoreTabActive => ActivePage is NavPageId.Presets or NavPageId.MusicSync or NavPageId.SyncBackup or NavPageId.SettingsDiagnostics;

    partial void OnSelectedNavItemChanged(NavItemModel? value)
    {
        if (value is not null && ActivePage != value.Id)
            ActivePage = value.Id;
    }

    partial void OnActivePageChanged(NavPageId value)
    {
        NavItemModel? matching = null;
        foreach (NavItemModel item in NavItems)
        {
            if (item.Id == value)
            {
                matching = item;
                break;
            }
        }

        if (matching is not null && !ReferenceEquals(SelectedNavItem, matching))
            SelectedNavItem = matching;

        OnPropertyChanged(nameof(IsDashboardTabActive));
        OnPropertyChanged(nameof(IsInspectorTabActive));
        OnPropertyChanged(nameof(IsRulesTabActive));
        OnPropertyChanged(nameof(IsMoreTabActive));

        _ = RefreshActivePageAsync(value);
    }

    partial void OnCurrentVisualStateChanged(PresenceVisualState value)
        => OnPropertyChanged(nameof(CurrentStateTitle));

    partial void OnSignedInAccountNameChanged(string? value)
        => OnPropertyChanged(nameof(AccountStatusLabel));

    public void Start()
    {
        if (_started)
            return;

        _started = true;
        AttachAllLocalization();
        if (!_appResumedSubscribed)
        {
            _platformHost.AppResumed += OnHostAppResumed;
            _appResumedSubscribed = true;
        }

        _streamCts?.Cancel();
        _streamCts?.Dispose();
        _streamCts = new CancellationTokenSource();
        CancellationToken ct = _streamCts.Token;

        _ = InitializeAndStreamAsync(ct);
    }

    public void Stop()
    {
        _started = false;
        DetachAllLocalization();
        if (_appResumedSubscribed)
        {
            _platformHost.AppResumed -= OnHostAppResumed;
            _appResumedSubscribed = false;
        }

        Onboarding.CancelActiveAuth();

        CancellationTokenSource? cts = _streamCts;
        _streamCts = null;
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    public void Dispose()
    {
        Stop();
        Dashboard.Dispose();
        LiveInspector.Dispose();
        Rules.Dispose();
        Presets.Dispose();
        MusicSync.Dispose();
        SyncBackup.Dispose();
        SettingsDiagnostics.Dispose();
        Onboarding.Dispose();
        foreach (NavItemModel nav in NavItems)
            nav.Dispose();
    }

    private void AttachAllLocalization()
    {
        if (!_locSubscribed)
        {
            LocalizationService.Current.PropertyChanged += _locChangedHandler;
            _locSubscribed = true;
        }

        foreach (NavItemModel nav in NavItems)
            nav.AttachLocalization();

        Dashboard.AttachLocalization();
        LiveInspector.AttachLocalization();
        Rules.AttachLocalization();
        Presets.AttachLocalization();
        MusicSync.AttachLocalization();
        SyncBackup.AttachLocalization();
        SettingsDiagnostics.AttachLocalization();
        Onboarding.AttachLocalization();
    }

    private void DetachAllLocalization()
    {
        if (_locSubscribed)
        {
            LocalizationService.Current.PropertyChanged -= _locChangedHandler;
            _locSubscribed = false;
        }

        foreach (NavItemModel nav in NavItems)
            nav.DetachLocalization();

        Dashboard.DetachLocalization();
        LiveInspector.DetachLocalization();
        Rules.DetachLocalization();
        Presets.DetachLocalization();
        MusicSync.DetachLocalization();
        SyncBackup.DetachLocalization();
        SettingsDiagnostics.DetachLocalization();
        Onboarding.DetachLocalization();
    }

    /// <summary>
    /// Unified Android back navigation dispatch ([P1-3]):
    /// 1. Closes topmost open dialog/drawer tracked by <see cref="UiDialogService"/>.
    /// 2. Steps back inside Onboarding (Step 3 -> Step 2 -> Step 1).
    /// 3. Navigates back to Dashboard from any other main shell page.
    /// Returns false so Android can background the app from Onboarding Step 1 or Dashboard.
    /// </summary>
    public bool TryHandleBackNavigation()
    {
        if (_dialogService.TryCloseTopMost())
            return true;

        if (ShowOnboarding)
        {
            if (Onboarding.CurrentStep == 3)
            {
                Onboarding.GoBackToStep2Command.Execute(null);
                return true;
            }

            if (Onboarding.CurrentStep == 2)
            {
                Onboarding.GoBackToStep1Command.Execute(null);
                return true;
            }

            return false;
        }

        if (ActivePage != NavPageId.Dashboard)
        {
            NavigateTo(NavPageId.Dashboard);
            return true;
        }

        return false;
    }

    public void NavigateTo(NavPageId page)
    {
        _hasExplicitNavigation = true;
        _onboardingOpenedExplicitly = false;
        ShowOnboarding = false;
        ActivePage = page;
    }

    [RelayCommand]
    private void SelectDashboardTab() => NavigateTo(NavPageId.Dashboard);

    [RelayCommand]
    private void SelectInspectorTab() => NavigateTo(NavPageId.LiveInspector);

    [RelayCommand]
    private void SelectRulesTab() => NavigateTo(NavPageId.Rules);

    [RelayCommand]
    private void ToggleSidebar() => IsNavCollapsed = !IsNavCollapsed;

    [RelayCommand]
    private async Task OpenMobileMoreDrawerAsync()
    {
        var drawerVm = new MobileNavDrawerViewModel(ActivePage);
        NavPageId? chosen = await _dialogService.ShowDrawerAsync<NavPageId?>(
            new MobileNavDrawerView(),
            drawerVm,
            title: Loc["Nav.More"],
            isCompactViewport: true);

        if (chosen is { } target)
        {
            NavigateTo(target);
        }
        else
        {
            OnPropertyChanged(nameof(IsDashboardTabActive));
            OnPropertyChanged(nameof(IsInspectorTabActive));
            OnPropertyChanged(nameof(IsRulesTabActive));
            OnPropertyChanged(nameof(IsMoreTabActive));
        }
    }

    private void OpenOnboardingForAuth()
    {
        _onboardingOpenedExplicitly = true;
        _autoShowedOnboardingForColdStart = false;
        ShowOnboarding = true;
        _ = Onboarding.InitializeAsync(startAtStep: 1);
    }

    private void OpenOnboardingWizard()
    {
        _onboardingOpenedExplicitly = true;
        _autoShowedOnboardingForColdStart = false;
        ShowOnboarding = true;
        _ = Onboarding.InitializeAsync(startAtStep: 1);
    }

    private async Task OnOnboardingCompletedAsync()
    {
        _onboardingOpenedExplicitly = false;
        _autoShowedOnboardingForColdStart = false;
        _onboardingSkippedInSession = true;
        ShowOnboarding = false;
        ActivePage = NavPageId.Dashboard;
        await RefreshActivePageAsync(NavPageId.Dashboard);
    }

    private async Task OpenQuickAddRuleFromInspectorAsync(string platformId, string? displayLabel)
    {
        NavigateTo(NavPageId.Rules);
        await Rules.LoadAsync();
        await Rules.OpenEditorForPlatformIdAsync(platformId, displayLabel);
    }

    private void OnHostAppResumed()
    {
        if (!_started)
            return;

        CancellationToken ct = _streamCts?.Token ?? CancellationToken.None;
        _ = RefreshOnAppResumedAsync(ct);
    }

    /// <summary>
    /// Automatically refreshes Android permissions, OEM health snapshots, and dashboard state
    /// when the host Activity returns from system settings ([P0-6]).
    /// </summary>
    public async Task RefreshOnAppResumedAsync(CancellationToken ct = default)
    {
        try
        {
            if (ct.IsCancellationRequested)
                return;

            DashboardSnapshot? latest = null;
            try
            {
                latest = await _controller.GetDashboardSnapshotAsync(ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
            }

            await _dispatchToUi(() =>
            {
                if (latest is not null)
                    ApplySnapshot(latest);
            });

            if (ShowOnboarding)
                await Onboarding.RefreshAndroidPermissionsAsync(ct);

            await Dashboard.RefreshHostHealthAsync(ct);
            await MusicSync.RefreshAndroidHealthAsync(ct);
            await SettingsDiagnostics.RefreshAndroidHealthAsync(ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private async Task InitializeAndStreamAsync(CancellationToken ct)
    {
        try
        {
            LocalDeviceConfig local = await _controller.GetLocalDeviceConfigAsync(ct);
            await _dispatchToUi(() =>
            {
                _onboardingCompleted = local.OnboardingCompleted;
                _onboardingConfigLoaded = true;
                LocalizationService.Current.SetLanguage(local.UiLanguage);
                WaipAvaloniaApp.ApplyTheme(local.UiTheme);
            });

            DashboardSnapshot initial = await _controller.GetDashboardSnapshotAsync(ct);
            await _dispatchToUi(() =>
            {
                ApplySnapshot(initial);
                EvaluateOnboardingGate(initial);
            });

            await RefreshActivePageAsync(ActivePage, ct);

            await foreach (DashboardSnapshot snapshot in _controller.SubscribeDashboardAsync(ct))
            {
                await _dispatchToUi(() =>
                {
                    ApplySnapshot(snapshot);
                    EvaluateOnboardingGate(snapshot);
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Normal on detach/shutdown
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    /// <summary>
    /// Converges onboarding visibility smoothly without frame-0 flashes when credentials finish loading
    /// asynchronously during cold start ([P1-5]).
    /// </summary>
    private void EvaluateOnboardingGate(DashboardSnapshot snapshot)
    {
        if (!_onboardingConfigLoaded || _onboardingOpenedExplicitly || _onboardingSkippedInSession)
            return;

        if (!_onboardingCompleted)
        {
            if (!ShowOnboarding && !_hasExplicitNavigation)
            {
                ShowOnboarding = true;
                _autoShowedOnboardingForColdStart = true;
                _ = Onboarding.InitializeAsync(startAtStep: snapshot.SignedInAccount is null ? 1 : 2);
            }
            return;
        }

        // OnboardingCompleted == true:
        // If credentials finish arriving after an automatic cold-start gate opened, smoothly dismiss Onboarding.
        if (snapshot.SignedInAccount is not null)
        {
            if (ShowOnboarding && _autoShowedOnboardingForColdStart)
            {
                _autoShowedOnboardingForColdStart = false;
                Onboarding.CancelActiveAuth();
                ShowOnboarding = false;
            }
            return;
        }

        // SignedInAccount == null: wait until daemon/supervisor reports running before auto-opening Onboarding
        // so cold-start Keystore reads never cause a spurious frame-0 Onboarding flash!
        if (snapshot.IsDaemonRunning && !ShowOnboarding)
        {
            ShowOnboarding = true;
            _autoShowedOnboardingForColdStart = true;
            _ = Onboarding.InitializeAsync(startAtStep: 1);
        }
    }

    private void ApplySnapshot(DashboardSnapshot snapshot)
    {
        _isDaemonRunning = snapshot.IsDaemonRunning;
        _isStandbySleeping = snapshot.LiveMatch.IsStandbySleeping;
        CurrentVisualState = snapshot.VisualState;
        AppVersion = snapshot.AppVersion;
        SignedInAccountName = snapshot.SignedInAccount?.DisplayPersonaName ?? snapshot.SignedInAccount?.AccountName;
        OnPropertyChanged(nameof(CurrentStateTitle));

        Dashboard.ApplySnapshot(snapshot);
        LiveInspector.ApplySnapshot(snapshot);
        SettingsDiagnostics.ApplySnapshot(snapshot);
    }

    private async Task RefreshActivePageAsync(NavPageId page, CancellationToken ct = default)
    {
        try
        {
            switch (page)
            {
                case NavPageId.Dashboard:
                    await Dashboard.RefreshHostHealthAsync(ct);
                    break;
                case NavPageId.Rules:
                    await Rules.LoadAsync(ct);
                    break;
                case NavPageId.Presets:
                    await Presets.LoadAsync(ct);
                    break;
                case NavPageId.MusicSync:
                    await MusicSync.LoadAsync(ct);
                    break;
                case NavPageId.SyncBackup:
                    await SyncBackup.LoadAsync(ct);
                    break;
                case NavPageId.SettingsDiagnostics:
                    await SettingsDiagnostics.LoadAsync(ct);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }
}

public sealed partial class MobileNavDrawerViewModel : ObservableObject, IDialogContext
{
    public MobileNavDrawerViewModel(NavPageId currentPage)
    {
        CurrentPage = currentPage;
    }

    public LocalizationService Loc => LocalizationService.Current;
    public NavPageId CurrentPage { get; }
    public bool IsPresetsActive => CurrentPage == NavPageId.Presets;
    public bool IsMusicActive => CurrentPage == NavPageId.MusicSync;
    public bool IsSyncActive => CurrentPage == NavPageId.SyncBackup;
    public bool IsSettingsActive => CurrentPage == NavPageId.SettingsDiagnostics;

    public event EventHandler<object?>? RequestClose;

    public void Close() => RequestClose?.Invoke(this, null);

    [RelayCommand]
    private void CloseDrawer() => Close();

    [RelayCommand]
    private void SelectPresets() => RequestClose?.Invoke(this, NavPageId.Presets);

    [RelayCommand]
    private void SelectMusic() => RequestClose?.Invoke(this, NavPageId.MusicSync);

    [RelayCommand]
    private void SelectSync() => RequestClose?.Invoke(this, NavPageId.SyncBackup);

    [RelayCommand]
    private void SelectSettings() => RequestClose?.Invoke(this, NavPageId.SettingsDiagnostics);
}
