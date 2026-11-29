namespace WhatAmIPlaying.UI.ViewModels;

using System.Collections.ObjectModel;
using Avalonia.Styling;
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

public sealed partial class SettingsDiagnosticsViewModel : ObservableObject
{
    private readonly IAppController _controller;
    private readonly IPlatformUiHost _platformHost;
    private readonly UiToastService _toastService;
    private readonly Action _openOnboarding;

    private AppConfig? _appConfig;
    private LocalDeviceConfig? _localConfig;
    private List<DiagnosticEvent> _allEvents = [];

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
    }

    public LocalizationService Loc => LocalizationService.Current;
    public bool IsWindows => _platformHost.PlatformKind != PlatformKind.Android;
    public bool IsAndroid => _platformHost.PlatformKind == PlatformKind.Android;

    public IReadOnlyList<string> UiLanguageOptions { get; } = ["auto", "zh-CN", "en-US"];
    public IReadOnlyList<string> BroadcastLanguageOptions { get; } = ["zh-CN", "en-US", "ja-JP"];
    public IReadOnlyList<string> ThemeOptions { get; } = ["Default", "Light", "Dark"];

    public ObservableCollection<DiagnosticItemDisplay> FilteredDiagnostics { get; } = [];

    [ObservableProperty] private string _uiLanguage = "auto";
    [ObservableProperty] private string _broadcastLanguage = "zh-CN";
    [ObservableProperty] private string _selectedTheme = "Default";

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

    // Android OEM health
    [ObservableProperty] private string _androidDeviceSummary = "-";
    [ObservableProperty] private string _androidUsageStatus = "-";
    [ObservableProperty] private string _androidBatteryStatus = "-";
    [ObservableProperty] private string _androidHibernationStatus = "-";
    [ObservableProperty] private bool _isHarmonyOsNextDetected;

    // Diagnostics filter
    [ObservableProperty] private bool _showOnlyWarningsAndErrors;

    // Account summary
    [ObservableProperty] private string _signedInAccountSummary = "-";
    [ObservableProperty] private string _appVersion = "0.1.0";

    public bool IsAutoOnlineMode => PersonaOnlineMode == PersonaOnlineMode.AutoOnlineWhenReporting;
    public bool IsPassiveOnlyMode => PersonaOnlineMode == PersonaOnlineMode.PassiveOnly;

    partial void OnPersonaOnlineModeChanged(PersonaOnlineMode value)
    {
        OnPropertyChanged(nameof(IsAutoOnlineMode));
        OnPropertyChanged(nameof(IsPassiveOnlyMode));
    }

    [RelayCommand]
    private void SelectAutoOnlineMode() => PersonaOnlineMode = PersonaOnlineMode.AutoOnlineWhenReporting;

    [RelayCommand]
    private void SelectPassiveOnlyMode() => PersonaOnlineMode = PersonaOnlineMode.PassiveOnly;

    partial void OnSelectedThemeChanged(string value)
    {
        ThemeVariant variant = value switch
        {
            "Light" => ThemeVariant.Light,
            "Dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
        WaipAvaloniaApp.ApplyThemeVariant(variant);
    }

    partial void OnUiLanguageChanged(string value)
    {
        WaipAvaloniaApp.ApplyLanguage(value);
    }

    partial void OnShowOnlyWarningsAndErrorsChanged(bool value)
        => RebuildDiagnosticList();

    public void ApplySnapshot(DashboardSnapshot snapshot)
    {
        AppVersion = snapshot.AppVersion;
        SignedInAccountSummary = snapshot.SignedInAccount is { } acc
            ? $"{acc.DisplayPersonaName} ({acc.AccountName})"
            : Loc["Dashboard.NotSignedIn"];
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        try
        {
            _appConfig = await _controller.GetAppConfigAsync(ct);
            _localConfig = await _controller.GetLocalDeviceConfigAsync(ct);

            UiLanguage = _localConfig.UiLanguage;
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
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        try
        {
            AppConfig appCfg = _appConfig ?? await _controller.GetAppConfigAsync(CancellationToken.None);
            LocalDeviceConfig localCfg = _localConfig ?? await _controller.GetLocalDeviceConfigAsync(CancellationToken.None);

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
                AutoStartEnabled = AutoStartEnabled,
                EnableRawInputHid = EnableRawInputHid
            }).WithClampedTimings();

            await _controller.SaveAppConfigAsync(nextApp, CancellationToken.None);
            await _controller.SaveLocalDeviceConfigAsync(nextLocal, CancellationToken.None);

            _appConfig = nextApp;
            _localConfig = nextLocal;
            WaipAvaloniaApp.ApplyLanguage(UiLanguage);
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
                UpdateCheckStatus = "Update check unavailable on this host.";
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
    private async Task RequestAndroidBatteryExemptionAsync()
    {
        await _platformHost.RequestAndroidBatteryExemptionAsync();
        await RefreshAndroidHealthAsync();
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
            _toastService.ShowSuccess(copied ? Loc["Settings.ReportCopied"] : Loc["Common.Copied"]);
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
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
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
    }

    private async Task RefreshAndroidHealthAsync(CancellationToken ct = default)
    {
        AndroidHealthSnapshot? health = await _platformHost.GetAndroidHealthSnapshotAsync(ct);
        if (health is null)
            return;

        AndroidDeviceSummary = $"{health.OemBrand} {health.OemModel} (API {health.AndroidApiLevel})";
        AndroidUsageStatus = health.HasUsageAccess ? Loc["Onboarding.Step3.Granted"] : Loc["Onboarding.Step3.Pending"];
        AndroidBatteryStatus = health.IsIgnoringBatteryOptimizations ? Loc["Onboarding.Step3.Granted"] : Loc["Onboarding.Step3.Pending"];
        AndroidHibernationStatus = health.IsAppHibernationExempt ? Loc["Onboarding.Step3.Granted"] : Loc["Onboarding.Step3.Pending"];
        IsHarmonyOsNextDetected = health.IsHarmonyOsNextUnsupported;
    }
}
