namespace WhatAmIPlaying.UI.ViewModels;

using System.Collections.ObjectModel;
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
public sealed partial class MainShellViewModel : ObservableObject
{
    private readonly IAppController _controller;
    private readonly IPlatformUiHost _platformHost;
    private readonly UiToastService _toastService;
    private readonly UiDialogService _dialogService;
    private CancellationTokenSource? _streamCts;
    private bool _started;

    public MainShellViewModel(
        IAppController controller,
        IPlatformUiHost platformHost,
        UiToastService toastService,
        UiDialogService dialogService)
    {
        _controller = controller;
        _platformHost = platformHost;
        _toastService = toastService;
        _dialogService = dialogService;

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
        Onboarding = new OnboardingViewModel(controller, platformHost, toastService, OnOnboardingCompletedAsync);

        LocalizationService.Current.PropertyChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(CurrentStateTitle));
            OnPropertyChanged(nameof(AccountStatusLabel));
        };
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
    private PresenceVisualState _currentVisualState = PresenceVisualState.ConnectedIdle;

    [ObservableProperty]
    private string _appVersion = "0.1.0";

    [ObservableProperty]
    private string? _signedInAccountName;

    public string CurrentStateTitle => VisualStatePresentation.GetTitle(CurrentVisualState, Loc);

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
        _streamCts?.Cancel();
        _streamCts?.Dispose();
        _streamCts = new CancellationTokenSource();
        CancellationToken ct = _streamCts.Token;

        _ = InitializeAndStreamAsync(ct);
    }

    public void Stop()
    {
        _started = false;
        Onboarding.CancelActiveAuth();

        CancellationTokenSource? cts = _streamCts;
        _streamCts = null;
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    public void NavigateTo(NavPageId page)
    {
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
        ShowOnboarding = true;
        _ = Onboarding.InitializeAsync(startAtStep: 1);
    }

    private void OpenOnboardingWizard()
    {
        ShowOnboarding = true;
        _ = Onboarding.InitializeAsync(startAtStep: 1);
    }

    private async Task OnOnboardingCompletedAsync()
    {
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

    private async Task InitializeAndStreamAsync(CancellationToken ct)
    {
        try
        {
            LocalDeviceConfig local = await _controller.GetLocalDeviceConfigAsync(ct);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                LocalizationService.Current.SetLanguage(local.UiLanguage);
                WaipAvaloniaApp.ApplyTheme(local.UiTheme);
            });

            DashboardSnapshot initial = await _controller.GetDashboardSnapshotAsync(ct);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ApplySnapshot(initial);
                if (!local.OnboardingCompleted || initial.SignedInAccount is null)
                {
                    bool alreadyShowingOnboarding = ShowOnboarding;
                    ShowOnboarding = true;
                    if (!alreadyShowingOnboarding)
                        _ = Onboarding.InitializeAsync(startAtStep: initial.SignedInAccount is null ? 1 : 2);
                }
            });

            await RefreshActivePageAsync(ActivePage, ct);

            await foreach (DashboardSnapshot snapshot in _controller.SubscribeDashboardAsync(ct))
            {
                await Dispatcher.UIThread.InvokeAsync(() => ApplySnapshot(snapshot));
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

    private void ApplySnapshot(DashboardSnapshot snapshot)
    {
        CurrentVisualState = snapshot.VisualState;
        AppVersion = snapshot.AppVersion;
        SignedInAccountName = snapshot.SignedInAccount?.DisplayPersonaName ?? snapshot.SignedInAccount?.AccountName;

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
