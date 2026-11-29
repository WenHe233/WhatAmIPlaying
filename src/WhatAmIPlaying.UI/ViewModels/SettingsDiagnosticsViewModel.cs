namespace WhatAmIPlaying.UI.ViewModels;

using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.UI.Localization;
using WhatAmIPlaying.UI.Services;

public sealed record DiagnosticItemDisplay(
    DateTimeOffset TimestampUtc,
    DiagnosticLevel Level,
    string Category,
    string EventCode,
    string Message)
{
    public string TimeText => TimestampUtc.ToLocalTime().ToString("HH:mm:ss");
    public string HeaderText => $"[{Category}] {EventCode}";
}

public sealed partial class SettingsDiagnosticsViewModel : ObservableObject, IDisposable
{
    private readonly IAppController _controller;
    private readonly IPlatformUiHost _platformHost;
    private readonly UiToastService _toastService;
    private readonly Action _openOnboarding;
    private readonly PropertyChangedEventHandler _locChangedHandler;

    private AppConfig? _appConfig;
    private LocalDeviceConfig? _localConfig;
    private List<DiagnosticEvent> _allEvents = [];
    private AccountProfile? _lastSignedInAccount;
    private AndroidHealthSnapshot? _lastAndroidHealth;
    private bool _oemExpanderInitialized;
    private bool _isLoadingState;
    private bool _locSubscribed;

    public SettingsDiagnosticsViewModel(
        IAppController controller,
        IPlatformUiHost platformHost,
        UiToastService toastService,
        Action openOnboarding)
    {
        _controller = controller;
        _platformHost = platformHost;
        _toastService = toastService;
        _openOnboarding = openOnboarding;

        UiLanguageChoices =
        [
            new LocalizedOption<string>("auto", "Settings.UiLanguage.Auto"),
            new LocalizedOption<string>("zh-CN", "Settings.UiLanguage.ZhCn"),
            new LocalizedOption<string>("en-US", "Settings.UiLanguage.EnUs")
        ];
        BroadcastLanguageChoices =
        [
            new LocalizedOption<string>("zh-CN", "Settings.BroadcastLanguage.ZhCn"),
            new LocalizedOption<string>("en-US", "Settings.BroadcastLanguage.EnUs"),
            new LocalizedOption<string>("ja-JP", "Settings.BroadcastLanguage.JaJp")
        ];
        ThemeChoices =
        [
            new LocalizedOption<string>("Default", "Settings.Theme.Default"),
            new LocalizedOption<string>("Light", "Settings.Theme.Light"),
            new LocalizedOption<string>("Dark", "Settings.Theme.Dark")
        ];

        _selectedUiLanguageChoice = UiLanguageChoices[0];
        _selectedBroadcastLanguageChoice = BroadcastLanguageChoices[0];
        _selectedThemeChoice = ThemeChoices[0];

        _locChangedHandler = (_, _) => RefreshLocalizedSummaries();
        AttachLocalization();
    }

    public void AttachLocalization()
    {
        if (!_locSubscribed)
        {
            LocalizationService.Current.PropertyChanged += _locChangedHandler;
            _locSubscribed = true;
        }

        foreach (LocalizedOption<string> option in UiLanguageChoices)
            option.AttachLocalization();
        foreach (LocalizedOption<string> option in BroadcastLanguageChoices)
            option.AttachLocalization();
        foreach (LocalizedOption<string> option in ThemeChoices)
            option.AttachLocalization();
    }

    public void DetachLocalization()
    {
        if (_locSubscribed)
        {
            LocalizationService.Current.PropertyChanged -= _locChangedHandler;
            _locSubscribed = false;
        }

        foreach (LocalizedOption<string> option in UiLanguageChoices)
            option.DetachLocalization();
        foreach (LocalizedOption<string> option in BroadcastLanguageChoices)
            option.DetachLocalization();
        foreach (LocalizedOption<string> option in ThemeChoices)
            option.DetachLocalization();
    }

    public void Dispose() => DetachLocalization();

    public LocalizationService Loc => LocalizationService.Current;
    public bool IsWindows => _platformHost.PlatformKind != PlatformKind.Android;
    public bool IsAndroid => _platformHost.PlatformKind == PlatformKind.Android;

    public IReadOnlyList<LocalizedOption<string>> UiLanguageChoices { get; }
    public IReadOnlyList<LocalizedOption<string>> BroadcastLanguageChoices { get; }
    public IReadOnlyList<LocalizedOption<string>> ThemeChoices { get; }

    public ObservableCollection<DiagnosticItemDisplay> FilteredDiagnostics { get; } = [];

    [ObservableProperty] private bool _isDirty;
    [ObservableProperty] private string _uiLanguage = "auto";
    [ObservableProperty] private string _broadcastLanguage = "zh-CN";
    [ObservableProperty] private string _selectedTheme = "Default";

    [ObservableProperty] private LocalizedOption<string> _selectedUiLanguageChoice;
    [ObservableProperty] private LocalizedOption<string> _selectedBroadcastLanguageChoice;
    [ObservableProperty] private LocalizedOption<string> _selectedThemeChoice;

    [ObservableProperty] private PersonaOnlineMode _personaOnlineMode = PersonaOnlineMode.AutoOnlineWhenReporting;
    [ObservableProperty] private int _entryDebounceSeconds = 12;
    [ObservableProperty] private int _exitGraceSeconds = 4;
    [ObservableProperty] private int _windowsAfkMinutes = 5;
    [ObservableProperty] private int _windowsFullscreenAfkMinutes = 15;

    // Windows options
    [ObservableProperty] private bool _autoStartEnabled;
    [ObservableProperty] private bool _enableRawInputHid;
    [ObservableProperty] private string? _updateCheckStatus;

    public string? WindowsTaskManagerNote => _platformHost.OpenAutoStartTaskManagerNote;
    public bool HasWindowsTaskManagerNote => !string.IsNullOrWhiteSpace(WindowsTaskManagerNote);

    // Android OEM health & auto-expand flags
    [ObservableProperty] private string _androidDeviceSummary = "-";
    [ObservableProperty] private string _androidUsageStatus = "-";
    [ObservableProperty] private string _androidPostNotificationsStatus = "-";
    [ObservableProperty] private string _androidBatteryStatus = "-";
    [ObservableProperty] private string _androidHibernationStatus = "-";
    [ObservableProperty] private bool _isHarmonyOsNextDetected;

    public string TimingsSectionTitle => IsWindows
        ? Loc["Settings.TimingsSection"]
        : Loc["Settings.TimingsSectionAndroid"];

    public string ShutdownButtonText => IsAndroid
        ? Loc["Settings.AndroidShutdownService"]
        : Loc["Settings.ShutdownDaemon"];

    public string ShutdownConfirmHeader => IsAndroid
        ? Loc["Settings.AndroidShutdownConfirmHeader"]
        : Loc["Settings.ShutdownConfirmHeader"];

    public string ShutdownConfirmBody => IsAndroid
        ? Loc["Settings.AndroidShutdownConfirmBody"]
        : Loc["Settings.ShutdownConfirmBody"];

    [ObservableProperty] private bool _isHyperOsExpanded;
    [ObservableProperty] private bool _isColorOsExpanded;
    [ObservableProperty] private bool _isOriginOsExpanded;
    [ObservableProperty] private bool _isHarmonyOsExpanded;
    [ObservableProperty] private bool _isOneUiExpanded;

    // Diagnostics filter
    [ObservableProperty] private bool _showOnlyWarningsAndErrors;

    // Account summary
    [ObservableProperty] private string _signedInAccountSummary = "-";
    [ObservableProperty] private string _appVersion = "0.1.0";

    public bool HasDiagnostics => FilteredDiagnostics.Count > 0;
    public bool IsAutoOnlineMode => PersonaOnlineMode == PersonaOnlineMode.AutoOnlineWhenReporting;
    public bool IsPassiveOnlyMode => PersonaOnlineMode == PersonaOnlineMode.PassiveOnly;

    partial void OnSelectedUiLanguageChoiceChanged(LocalizedOption<string> value)
    {
        if (value is not null && !string.Equals(UiLanguage, value.Value, StringComparison.OrdinalIgnoreCase))
            UiLanguage = value.Value;
    }

    partial void OnUiLanguageChanged(string value)
    {
        LocalizedOption<string>? matching = UiLanguageChoices.FirstOrDefault(
            o => string.Equals(o.Value, value, StringComparison.OrdinalIgnoreCase));
        if (matching is not null && !ReferenceEquals(SelectedUiLanguageChoice, matching))
            SelectedUiLanguageChoice = matching;

        WaipAvaloniaApp.ApplyLanguage(value);

        if (!_isLoadingState)
        {
            _ = PersistAppearancePreferenceAsync(uiLanguage: value, uiTheme: null);
        }
    }

    partial void OnSelectedBroadcastLanguageChoiceChanged(LocalizedOption<string> value)
    {
        if (value is not null && !string.Equals(BroadcastLanguage, value.Value, StringComparison.OrdinalIgnoreCase))
            BroadcastLanguage = value.Value;
    }

    partial void OnBroadcastLanguageChanged(string value)
    {
        LocalizedOption<string>? matching = BroadcastLanguageChoices.FirstOrDefault(
            o => string.Equals(o.Value, value, StringComparison.OrdinalIgnoreCase));
        if (matching is not null && !ReferenceEquals(SelectedBroadcastLanguageChoice, matching))
            SelectedBroadcastLanguageChoice = matching;

        MarkDirtyIfInteractive();
    }

    partial void OnSelectedThemeChoiceChanged(LocalizedOption<string> value)
    {
        if (value is not null && !string.Equals(SelectedTheme, value.Value, StringComparison.OrdinalIgnoreCase))
            SelectedTheme = value.Value;
    }

    partial void OnSelectedThemeChanged(string value)
    {
        string normalized = LocalDeviceConfig.NormalizeUiTheme(value);
        LocalizedOption<string>? matching = ThemeChoices.FirstOrDefault(
            o => string.Equals(o.Value, normalized, StringComparison.OrdinalIgnoreCase));
        if (matching is not null && !ReferenceEquals(SelectedThemeChoice, matching))
            SelectedThemeChoice = matching;

        WaipAvaloniaApp.ApplyTheme(normalized);

        if (!_isLoadingState)
        {
            _ = PersistAppearancePreferenceAsync(uiLanguage: null, uiTheme: normalized);
        }
    }

    partial void OnPersonaOnlineModeChanged(PersonaOnlineMode value)
    {
        OnPropertyChanged(nameof(IsAutoOnlineMode));
        OnPropertyChanged(nameof(IsPassiveOnlyMode));
        MarkDirtyIfInteractive();
    }

    partial void OnEntryDebounceSecondsChanged(int value) => MarkDirtyIfInteractive();
    partial void OnExitGraceSecondsChanged(int value) => MarkDirtyIfInteractive();
    partial void OnWindowsAfkMinutesChanged(int value) => MarkDirtyIfInteractive();
    partial void OnWindowsFullscreenAfkMinutesChanged(int value) => MarkDirtyIfInteractive();
    partial void OnAutoStartEnabledChanged(bool value) => MarkDirtyIfInteractive();
    partial void OnEnableRawInputHidChanged(bool value) => MarkDirtyIfInteractive();

    private void MarkDirtyIfInteractive()
    {
        if (!_isLoadingState)
            IsDirty = true;
    }

    [RelayCommand]
    private void SelectAutoOnlineMode() => PersonaOnlineMode = PersonaOnlineMode.AutoOnlineWhenReporting;

    [RelayCommand]
    private void SelectPassiveOnlyMode() => PersonaOnlineMode = PersonaOnlineMode.PassiveOnly;

    partial void OnShowOnlyWarningsAndErrorsChanged(bool value)
        => RebuildDiagnosticList();

    public void ApplySnapshot(DashboardSnapshot snapshot)
    {
        AppVersion = snapshot.AppVersion;
        _lastSignedInAccount = snapshot.SignedInAccount;
        RefreshLocalizedSummaries();
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        _isLoadingState = true;
        try
        {
            _appConfig = await _controller.GetAppConfigAsync(ct);
            _localConfig = await _controller.GetLocalDeviceConfigAsync(ct);

            UiLanguage = _localConfig.UiLanguage;
            SelectedTheme = LocalDeviceConfig.NormalizeUiTheme(_localConfig.UiTheme);
            BroadcastLanguage = _appConfig.BroadcastLanguage;
            PersonaOnlineMode = _appConfig.PersonaOnlineMode;
            EntryDebounceSeconds = _appConfig.EntryDebounceSeconds;
            ExitGraceSeconds = _appConfig.ExitGraceSeconds;
            WindowsAfkMinutes = _appConfig.WindowsAfkMinutes;
            WindowsFullscreenAfkMinutes = _appConfig.WindowsFullscreenAfkMinutes;

            AutoStartEnabled = _localConfig.AutoStartEnabled;
            EnableRawInputHid = _localConfig.EnableRawInputHid;

            if (IsAndroid)
                await RefreshAndroidHealthAsync(ct);

            await RefreshDiagnosticsAsync(ct);
            IsDirty = false;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
        finally
        {
            _isLoadingState = false;
        }
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        try
        {
            AppConfig appCfg = _appConfig ?? await _controller.GetAppConfigAsync(CancellationToken.None);
            LocalDeviceConfig localCfg = _localConfig ?? await _controller.GetLocalDeviceConfigAsync(CancellationToken.None);

            string normalizedTheme = LocalDeviceConfig.NormalizeUiTheme(SelectedTheme);

            AppConfig nextApp = (appCfg with
            {
                BroadcastLanguage = BroadcastLanguage,
                PersonaOnlineMode = PersonaOnlineMode,
                EntryDebounceSeconds = EntryDebounceSeconds,
                ExitGraceSeconds = ExitGraceSeconds,
                WindowsAfkMinutes = WindowsAfkMinutes,
                WindowsFullscreenAfkMinutes = WindowsFullscreenAfkMinutes,
                LastModifiedUtc = DateTimeOffset.UtcNow
            }).WithClampedTimings();

            LocalDeviceConfig nextLocal = (localCfg with
            {
                UiLanguage = UiLanguage,
                UiTheme = normalizedTheme,
                AutoStartEnabled = AutoStartEnabled,
                EnableRawInputHid = EnableRawInputHid
            }).WithClampedTimings();

            await _controller.SaveAppConfigAsync(nextApp, CancellationToken.None);
            await _controller.SaveLocalDeviceConfigAsync(nextLocal, CancellationToken.None);

            _appConfig = nextApp;
            _localConfig = nextLocal;
            WaipAvaloniaApp.ApplyLanguage(UiLanguage);
            WaipAvaloniaApp.ApplyTheme(normalizedTheme);
            IsDirty = false;
            _toastService.ShowSuccess(Loc["Common.Saved"]);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    [RelayCommand]
    private async Task CheckWindowsUpdatesAsync()
    {
        try
        {
            WindowsUpdateCheckResult? result = await _platformHost.CheckForWindowsUpdatesAsync();
            if (result is null)
            {
                UpdateCheckStatus = Loc["Settings.UpdateUnavailable"];
                return;
            }

            UpdateCheckStatus = result.Message;
            _toastService.ShowInfo(result.Message);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    [RelayCommand]
    private async Task RequestAndroidUsageAccessAsync()
    {
        await _platformHost.RequestAndroidUsageAccessAsync();
        await RefreshAndroidHealthAsync();
    }

    [RelayCommand]
    private async Task RequestAndroidPostNotificationsAsync()
    {
        await _platformHost.RequestAndroidPostNotificationsAsync();
        await RefreshAndroidHealthAsync();
    }

    [RelayCommand]
    private async Task RequestAndroidBatteryExemptionAsync()
    {
        await _platformHost.RequestAndroidBatteryExemptionAsync();
        await RefreshAndroidHealthAsync();
    }

    [RelayCommand]
    private async Task OpenAndroidOemKeepAliveSettingsAsync()
    {
        await _platformHost.OpenAndroidOemKeepAliveSettingsAsync();
    }

    [RelayCommand]
    private async Task OpenAndroidAppDetailsAsync()
    {
        await _platformHost.OpenAndroidAppDetailsAsync();
    }

    [RelayCommand]
    private async Task ReloadDiagnosticsAsync()
    {
        await RefreshDiagnosticsAsync();
    }

    [RelayCommand]
    private async Task CopySanitizedIssueReportAsync()
    {
        try
        {
            string report = await _controller.BuildSanitizedDiagnosticReportAsync(CancellationToken.None);
            bool copied = await _platformHost.CopyTextAsync(report);
            if (copied)
                _toastService.ShowSuccess(Loc["Settings.ReportCopied"]);
            else
                _toastService.ShowError(Loc["Common.CopyFailed"]);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    [RelayCommand]
    private void RerunOnboarding() => _openOnboarding();

    [RelayCommand]
    private async Task SignOutAsync()
    {
        try
        {
            await _controller.SignOutAsync(CancellationToken.None);
            _lastSignedInAccount = null;
            SignedInAccountSummary = Loc["Dashboard.NotSignedIn"];
            _toastService.ShowInfo(Loc["Settings.SignOut"]);
            _openOnboarding();
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    [RelayCommand]
    private async Task ShutdownDaemonAsync()
    {
        try
        {
            await _controller.RequestDaemonShutdownAsync(CancellationToken.None);
            if (IsAndroid)
                _toastService.ShowInfo(Loc["Settings.AndroidServiceStoppedToast"]);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    private async Task PersistAppearancePreferenceAsync(string? uiLanguage, string? uiTheme)
    {
        try
        {
            LocalDeviceConfig local = _localConfig ?? await _controller.GetLocalDeviceConfigAsync(CancellationToken.None);
            LocalDeviceConfig updated = (local with
            {
                UiLanguage = uiLanguage ?? local.UiLanguage,
                UiTheme = uiTheme ?? local.UiTheme
            }).WithClampedTimings();

            await _controller.SaveLocalDeviceConfigAsync(updated, CancellationToken.None);
            _localConfig = updated;
        }
        catch
        {
            // Keep dirty indicator lit if immediate persistence fails so user can retry via Save
            IsDirty = true;
        }
    }

    private void RefreshLocalizedSummaries()
    {
        OnPropertyChanged(nameof(TimingsSectionTitle));
        OnPropertyChanged(nameof(ShutdownButtonText));
        OnPropertyChanged(nameof(ShutdownConfirmHeader));
        OnPropertyChanged(nameof(ShutdownConfirmBody));

        SignedInAccountSummary = _lastSignedInAccount is { } acc
            ? $"{acc.DisplayPersonaName} ({acc.AccountName})"
            : Loc["Dashboard.NotSignedIn"];

        if (_lastAndroidHealth is { } health)
        {
            AndroidUsageStatus = health.HasUsageAccess ? Loc["Onboarding.Step3.Granted"] : Loc["Onboarding.Step3.Pending"];
            AndroidPostNotificationsStatus = health.HasPostNotificationsPermission ? Loc["Onboarding.Step3.Granted"] : Loc["Onboarding.Step3.Pending"];
            AndroidBatteryStatus = health.IsIgnoringBatteryOptimizations ? Loc["Onboarding.Step3.Granted"] : Loc["Onboarding.Step3.Pending"];
            AndroidHibernationStatus = health.IsAppHibernationExempt ? Loc["Onboarding.Step3.Granted"] : Loc["Onboarding.Step3.Pending"];
        }
    }

    private async Task RefreshDiagnosticsAsync(CancellationToken ct = default)
    {
        IReadOnlyList<DiagnosticEvent> events = await _controller.GetRecentDiagnosticsAsync(ct);
        _allEvents = events.ToList();
        RebuildDiagnosticList();
    }

    private void RebuildDiagnosticList()
    {
        FilteredDiagnostics.Clear();
        for (int i = _allEvents.Count - 1; i >= 0; i--)
        {
            DiagnosticEvent ev = _allEvents[i];
            if (ShowOnlyWarningsAndErrors && ev.Level == DiagnosticLevel.Info)
                continue;

            string msg = string.IsNullOrEmpty(ev.RedactedTextSummary)
                ? ev.SanitizedMessage
                : $"{ev.SanitizedMessage} {ev.RedactedTextSummary}";

            FilteredDiagnostics.Add(new DiagnosticItemDisplay(
                ev.TimestampUtc,
                ev.Level,
                ev.Category,
                ev.EventCode,
                msg));
        }

        OnPropertyChanged(nameof(HasDiagnostics));
    }

    public async Task RefreshAndroidHealthAsync(CancellationToken ct = default)
    {
        if (!IsAndroid)
            return;

        try
        {
            AndroidHealthSnapshot? health = await _platformHost.GetAndroidHealthSnapshotAsync(ct);
            if (health is null)
                return;

            _lastAndroidHealth = health;
            AndroidDeviceSummary = $"{health.OemBrand} {health.OemModel} (API {health.AndroidApiLevel})";
            IsHarmonyOsNextDetected = health.IsHarmonyOsNextUnsupported;
            RefreshLocalizedSummaries();

            if (!_oemExpanderInitialized)
            {
                _oemExpanderInitialized = true;
                string brand = (health.OemBrand ?? string.Empty).Trim().ToLowerInvariant();
                IsHyperOsExpanded = brand.Contains("xiaomi", StringComparison.Ordinal)
                    || brand.Contains("redmi", StringComparison.Ordinal)
                    || brand.Contains("poco", StringComparison.Ordinal);
                IsColorOsExpanded = brand.Contains("oppo", StringComparison.Ordinal)
                    || brand.Contains("oneplus", StringComparison.Ordinal)
                    || brand.Contains("realme", StringComparison.Ordinal);
                IsOriginOsExpanded = brand.Contains("vivo", StringComparison.Ordinal)
                    || brand.Contains("iqoo", StringComparison.Ordinal);
                IsHarmonyOsExpanded = brand.Contains("huawei", StringComparison.Ordinal)
                    || brand.Contains("honor", StringComparison.Ordinal)
                    || health.IsHarmonyOsNextUnsupported;
                IsOneUiExpanded = brand.Contains("samsung", StringComparison.Ordinal);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
