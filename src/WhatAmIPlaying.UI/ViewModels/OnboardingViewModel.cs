namespace WhatAmIPlaying.UI.ViewModels;

using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Net.Codecrete.QrCodeGenerator;
using Ursa.Controls;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.UI.Localization;
using WhatAmIPlaying.UI.Services;

public sealed partial class DetectedPresetItemViewModel : ObservableObject
{
    public DetectedPresetItemViewModel(PresetRule preset, string localizedName, bool isSelected)
    {
        Preset = preset;
        LocalizedName = localizedName;
        _isSelected = isSelected;
    }

    public PresetRule Preset { get; }
    public string LocalizedName { get; }
    public string TargetPlatformId => Preset.TargetPlatformId;
    public string Category => Preset.Category;

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>
/// 3-Step Progressive Onboarding ViewModel:
/// Step 1: Platform-adaptive Steam Auth (Android -> Push + 5-char PinCode; Windows -> Vector QR with >=16px quiet zone)
/// Step 2: Auto-detected presets with DisplayNameI18n
/// Step 3: Minimum viable activation (Windows Auto-Start; Android Usage/Notifications + 4-step Restricted Settings helper)
/// </summary>
public sealed partial class OnboardingViewModel : ObservableObject
{
    private readonly IAppController _controller;
    private readonly IPlatformUiHost _platformHost;
    private readonly UiToastService _toastService;
    private readonly Func<Task> _onCompleted;

    private CancellationTokenSource? _authCts;
    private UiAuthChallengeResponder? _challengeResponder;
    private LocalDeviceConfig? _localConfig;
    private AppConfig? _appConfig;

    public OnboardingViewModel(
        IAppController controller,
        IPlatformUiHost platformHost,
        UiToastService toastService,
        Func<Task> onCompleted)
    {
        _controller = controller;
        _platformHost = platformHost;
        _toastService = toastService;
        _onCompleted = onCompleted;

        // Platform-adaptive default: Android defaults to Steam Guard Push/Code, Windows defaults to QR scan
        _useQrAuth = platformHost.PlatformKind != PlatformKind.Android;

        LocalizationService.Current.PropertyChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(DetectedSummaryText));
            OnPropertyChanged(nameof(SignedInSummaryText));
            OnPropertyChanged(nameof(AndroidUsageBadgeText));
            OnPropertyChanged(nameof(AndroidNotifBadgeText));
        };
    }

    public LocalizationService Loc => LocalizationService.Current;
    public bool IsAndroid => _platformHost.PlatformKind == PlatformKind.Android;
    public bool IsWindows => _platformHost.PlatformKind != PlatformKind.Android;

    [ObservableProperty]
    private int _currentStep = 1;

    public bool IsStep1 => CurrentStep == 1;
    public bool IsStep2 => CurrentStep == 2;
    public bool IsStep3 => CurrentStep == 3;

    public TimelineItemType Step1TimelineType => CurrentStep > 1 ? TimelineItemType.Success : TimelineItemType.Ongoing;
    public TimelineItemType Step2TimelineType => CurrentStep > 2 ? TimelineItemType.Success : CurrentStep == 2 ? TimelineItemType.Ongoing : TimelineItemType.Default;
    public TimelineItemType Step3TimelineType => CurrentStep == 3 ? TimelineItemType.Ongoing : TimelineItemType.Default;

    // Step 1: Auth state
    [ObservableProperty]
    private bool _useQrAuth;

    [ObservableProperty]
    private bool _isAuthBusy;

    [ObservableProperty]
    private bool _isSignedIn;

    [ObservableProperty]
    private string? _signedInAccountName;

    [ObservableProperty]
    private Geometry? _qrGeometry;

    [ObservableProperty]
    private bool _isQrExpired;

    [ObservableProperty]
    private string? _authErrorMessage;

    [ObservableProperty]
    private string _usernameInput = string.Empty;

    [ObservableProperty]
    private string _passwordInput = string.Empty;

    [ObservableProperty]
    private bool _isWaitingForPush;

    [ObservableProperty]
    private bool _isWaitingForCode;

    [ObservableProperty]
    private string _codePromptText = string.Empty;

    [ObservableProperty]
    private bool _previousCodeIncorrect;

    [ObservableProperty]
    private string _manualCodeFallback = string.Empty;

    // Step 2: Detected presets
    public ObservableCollection<DetectedPresetItemViewModel> DetectedPresets { get; } = [];

    [ObservableProperty]
    private bool _isScanningPresets;

    // Step 3: Activation
    [ObservableProperty]
    private bool _windowsAutoStartEnabled = true;

    public string? WindowsTaskManagerNote => _platformHost.OpenAutoStartTaskManagerNote;
    public bool HasWindowsTaskManagerNote => !string.IsNullOrWhiteSpace(WindowsTaskManagerNote);

    [ObservableProperty]
    private bool _androidHasUsageAccess;

    [ObservableProperty]
    private bool _androidHasNotificationPermission;

    public string DetectedSummaryText => DetectedPresets.Count > 0
        ? Loc.Format("Onboarding.Step2.DetectedCount", DetectedPresets.Count)
        : Loc["Onboarding.Step2.Empty"];

    public string SignedInSummaryText => string.IsNullOrWhiteSpace(SignedInAccountName)
        ? string.Empty
        : Loc.Format("Onboarding.Auth.SignedInAs", SignedInAccountName);

    public string AndroidUsageBadgeText => AndroidHasUsageAccess
        ? Loc["Onboarding.Step3.Granted"]
        : Loc["Onboarding.Step3.Pending"];

    public string AndroidNotifBadgeText => AndroidHasNotificationPermission
        ? Loc["Onboarding.Step3.Granted"]
        : Loc["Onboarding.Step3.Pending"];

    partial void OnCurrentStepChanged(int value)
    {
        OnPropertyChanged(nameof(IsStep1));
        OnPropertyChanged(nameof(IsStep2));
        OnPropertyChanged(nameof(IsStep3));
        OnPropertyChanged(nameof(Step1TimelineType));
        OnPropertyChanged(nameof(Step2TimelineType));
        OnPropertyChanged(nameof(Step3TimelineType));
    }

    partial void OnSignedInAccountNameChanged(string? value)
        => OnPropertyChanged(nameof(SignedInSummaryText));

    partial void OnAndroidHasUsageAccessChanged(bool value)
        => OnPropertyChanged(nameof(AndroidUsageBadgeText));

    partial void OnAndroidHasNotificationPermissionChanged(bool value)
        => OnPropertyChanged(nameof(AndroidNotifBadgeText));

    public async Task InitializeAsync(int startAtStep = 1, CancellationToken ct = default)
    {
        CurrentStep = Math.Clamp(startAtStep, 1, 3);
        AuthErrorMessage = null;
        IsQrExpired = false;

        try
        {
            _localConfig = await _controller.GetLocalDeviceConfigAsync(ct);
            _appConfig = await _controller.GetAppConfigAsync(ct);
            WindowsAutoStartEnabled = _localConfig.AutoStartEnabled;

            DashboardSnapshot snap = await _controller.GetDashboardSnapshotAsync(ct);
            if (snap.SignedInAccount is { } acc)
            {
                IsSignedIn = true;
                SignedInAccountName = acc.DisplayPersonaName;
            }

            if (IsAndroid)
                await RefreshAndroidPermissionsAsync(ct);

            if (CurrentStep == 1 && !IsSignedIn && UseQrAuth)
                await StartQrLoginAsync();
            else if (CurrentStep == 2)
                await ScanDetectedPresetsAsync(ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AuthErrorMessage = ex.Message;
        }
    }

    public void CancelActiveAuth()
    {
        _challengeResponder?.CancelPending();
        _challengeResponder = null;

        CancellationTokenSource? cts = _authCts;
        _authCts = null;
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }

        IsAuthBusy = false;
        IsWaitingForPush = false;
        IsWaitingForCode = false;
    }

    [RelayCommand]
    private void SelectQrAuthMode()
    {
        CancelActiveAuth();
        UseQrAuth = true;
        AuthErrorMessage = null;
        IsQrExpired = false;
        _ = StartQrLoginAsync();
    }

    [RelayCommand]
    private void SelectCredentialAuthMode()
    {
        CancelActiveAuth();
        UseQrAuth = false;
        AuthErrorMessage = null;
        IsQrExpired = false;
    }

    [RelayCommand]
    private async Task StartQrLoginAsync()
    {
        CancelActiveAuth();
        IsQrExpired = false;
        AuthErrorMessage = null;
        QrGeometry = null;
        IsAuthBusy = true;

        _authCts = new CancellationTokenSource();
        CancellationToken ct = _authCts.Token;

        try
        {
            await foreach (UiAuthProgress progress in _controller.StartQrLoginAsync(ct))
            {
                await Dispatcher.UIThread.InvokeAsync(() => HandleAuthProgress(progress));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AuthErrorMessage = ex.Message;
        }
        finally
        {
            IsAuthBusy = false;
        }
    }

    [RelayCommand]
    private async Task StartCredentialLoginAsync()
    {
        if (string.IsNullOrWhiteSpace(UsernameInput) || string.IsNullOrEmpty(PasswordInput))
            return;

        CancelActiveAuth();
        AuthErrorMessage = null;
        IsWaitingForPush = false;
        IsWaitingForCode = false;
        PreviousCodeIncorrect = false;
        IsAuthBusy = true;

        // Copy password to mutable char[] and clear bound UI string immediately; zero buffer in finally.
        char[] passwordBuffer = PasswordInput.ToCharArray();
        PasswordInput = string.Empty;
        string username = UsernameInput.Trim();

        _authCts = new CancellationTokenSource();
        CancellationToken ct = _authCts.Token;

        _challengeResponder = new UiAuthChallengeResponder(
            onCodeRequested: (kind, maskedHint, prevIncorrect) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    IsWaitingForPush = false;
                    IsWaitingForCode = true;
                    PreviousCodeIncorrect = prevIncorrect;
                    CodePromptText = kind == AuthChallengeKind.EmailCode
                        ? Loc.Format("Onboarding.Auth.CodePromptEmail", maskedHint ?? "Steam Email")
                        : Loc["Onboarding.Auth.CodePromptTotp"];
                });
            },
            onPushRequired: () =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    IsWaitingForCode = false;
                    IsWaitingForPush = true;
                });
            });

        try
        {
            await foreach (UiAuthProgress progress in _controller.StartCredentialLoginAsync(
                username, passwordBuffer, _challengeResponder, ct))
            {
                await Dispatcher.UIThread.InvokeAsync(() => HandleAuthProgress(progress));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AuthErrorMessage = ex.Message;
        }
        finally
        {
            Array.Clear(passwordBuffer, 0, passwordBuffer.Length);
            IsAuthBusy = false;
            IsWaitingForPush = false;
            IsWaitingForCode = false;
        }
    }

    public void SubmitPinCodeDigits(IList<string> digits)
    {
        if (digits.Count == 0)
            return;

        string code = string.Concat(digits).Trim();
        if (code.Length > 0)
        {
            ManualCodeFallback = string.Empty;
            _challengeResponder?.SubmitCode(code);
        }
    }

    [RelayCommand]
    private void SubmitManualCode()
    {
        if (string.IsNullOrWhiteSpace(ManualCodeFallback))
            return;

        string code = ManualCodeFallback.Trim();
        ManualCodeFallback = string.Empty;
        _challengeResponder?.SubmitCode(code);
    }

    [RelayCommand]
    private async Task GoToStep2Async()
    {
        CancelActiveAuth();
        CurrentStep = 2;
        await ScanDetectedPresetsAsync();
    }

    [RelayCommand]
    private void GoBackToStep1()
    {
        CurrentStep = 1;
    }

    [RelayCommand]
    private async Task GoToStep3Async()
    {
        await SaveStep2PresetSelectionsAsync();
        CurrentStep = 3;
        if (IsAndroid)
            await RefreshAndroidPermissionsAsync();
    }

    [RelayCommand]
    private void GoBackToStep2()
    {
        CurrentStep = 2;
    }

    [RelayCommand]
    private async Task RequestAndroidUsageAccessAsync()
    {
        await _platformHost.RequestAndroidUsageAccessAsync();
        await RefreshAndroidPermissionsAsync();
    }

    [RelayCommand]
    private async Task RequestAndroidNotificationsAsync()
    {
        await _platformHost.RequestAndroidNotificationAccessAsync();
        await RefreshAndroidPermissionsAsync();
    }

    [RelayCommand]
    private async Task OpenAndroidAppDetailsAsync()
    {
        await _platformHost.OpenAndroidAppDetailsAsync();
    }

    [RelayCommand]
    private async Task FinishOnboardingAsync()
    {
        try
        {
            LocalDeviceConfig local = _localConfig ?? await _controller.GetLocalDeviceConfigAsync(CancellationToken.None);
            LocalDeviceConfig updated = local with
            {
                AutoStartEnabled = IsWindows ? WindowsAutoStartEnabled : local.AutoStartEnabled,
                OnboardingCompleted = true
            };
            await _controller.SaveLocalDeviceConfigAsync(updated, CancellationToken.None);
            _localConfig = updated;
            CancelActiveAuth();
            await _onCompleted();
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    [RelayCommand]
    private async Task SkipOnboardingAsync()
    {
        CancelActiveAuth();
        await _onCompleted();
    }

    private void HandleAuthProgress(UiAuthProgress progress)
    {
        switch (progress)
        {
            case UiAuthProgress.Connecting:
                IsAuthBusy = true;
                IsQrExpired = false;
                AuthErrorMessage = null;
                break;

            case UiAuthProgress.QrCodeReady qr:
                IsAuthBusy = false;
                IsQrExpired = false;
                try
                {
                    // [P1-6] Vector QR code via Net.Codecrete.QrCodeGenerator -> Geometry.Parse(qr.ToGraphicsPath(0))
                    QrCode code = QrCode.EncodeText(qr.ChallengeUrl, QrCode.Ecc.Medium);
                    string pathData = code.ToGraphicsPath(border: 0);
                    QrGeometry = Geometry.Parse(pathData);
                }
                catch (Exception ex)
                {
                    AuthErrorMessage = ex.Message;
                }
                break;

            case UiAuthProgress.WaitingForChallenge challenge:
                IsAuthBusy = false;
                if (challenge.Kind == AuthChallengeKind.DeviceConfirmationPush)
                {
                    IsWaitingForPush = true;
                    IsWaitingForCode = false;
                }
                else
                {
                    IsWaitingForPush = false;
                    IsWaitingForCode = true;
                    PreviousCodeIncorrect = challenge.PreviousCodeWasIncorrect;
                    CodePromptText = challenge.Kind == AuthChallengeKind.EmailCode
                        ? Loc.Format("Onboarding.Auth.CodePromptEmail", challenge.MaskedTargetHint ?? "Steam Email")
                        : Loc["Onboarding.Auth.CodePromptTotp"];
                }
                break;

            case UiAuthProgress.Confirmed confirmed:
                IsAuthBusy = false;
                IsWaitingForPush = false;
                IsWaitingForCode = false;
                IsSignedIn = true;
                SignedInAccountName = confirmed.Profile.DisplayPersonaName;
                _toastService.ShowSuccess(SignedInSummaryText);
                _ = GoToStep2Async();
                break;

            case UiAuthProgress.Failed failed:
                IsAuthBusy = false;
                IsWaitingForPush = false;
                IsWaitingForCode = false;
                if (UseQrAuth && failed.IsExpiredOrCancelled)
                    IsQrExpired = true;
                else
                    AuthErrorMessage = failed.ErrorCode;
                break;
        }
    }

    private async Task ScanDetectedPresetsAsync(CancellationToken ct = default)
    {
        IsScanningPresets = true;
        try
        {
            _appConfig = await _controller.GetAppConfigAsync(ct);
            IReadOnlyList<SelectableApp> apps = await _controller.ListSelectableAppsAsync(ct);
            IReadOnlyList<PresetRule> presets = await _controller.ListBuiltInPresetsAsync(ct);

            var appIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (SelectableApp app in apps)
                appIds.Add(app.PlatformId);

            var overrideDisabled = new HashSet<string>(StringComparer.Ordinal);
            foreach (RuleOverride ov in _appConfig.PresetOverrides)
            {
                if (ov.Enabled == false)
                    overrideDisabled.Add(ov.PresetId);
            }

            DetectedPresets.Clear();
            string lang = _appConfig.BroadcastLanguage;
            foreach (PresetRule preset in presets)
            {
                if (_platformHost.PlatformKind != PlatformKind.Unknown && preset.Platform != _platformHost.PlatformKind)
                    continue;

                if (appIds.Contains(preset.TargetPlatformId))
                {
                    bool enabled = !overrideDisabled.Contains(preset.PresetId);
                    DetectedPresets.Add(new DetectedPresetItemViewModel(
                        preset,
                        preset.ResolveLocalizedName(lang),
                        enabled));
                }
            }

            OnPropertyChanged(nameof(DetectedSummaryText));
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsScanningPresets = false;
        }
    }

    private async Task SaveStep2PresetSelectionsAsync()
    {
        if (DetectedPresets.Count == 0)
            return;

        try
        {
            AppConfig config = _appConfig ?? await _controller.GetAppConfigAsync(CancellationToken.None);
            var map = new Dictionary<string, RuleOverride>(StringComparer.Ordinal);
            foreach (RuleOverride ov in config.PresetOverrides)
                map[ov.PresetId] = ov;

            DateTimeOffset now = DateTimeOffset.UtcNow;
            foreach (DetectedPresetItemViewModel item in DetectedPresets)
            {
                if (map.TryGetValue(item.Preset.PresetId, out RuleOverride? existing))
                {
                    map[item.Preset.PresetId] = existing with { Enabled = item.IsSelected, UpdatedAtUtc = now };
                }
                else if (!item.IsSelected)
                {
                    map[item.Preset.PresetId] = new RuleOverride(item.Preset.PresetId, false, null, null, now);
                }
            }

            AppConfig updated = config with
            {
                PresetOverrides = map.Values.ToList(),
                LastModifiedUtc = now
            };
            await _controller.SaveAppConfigAsync(updated, CancellationToken.None);
            _appConfig = updated;
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    private async Task RefreshAndroidPermissionsAsync(CancellationToken ct = default)
    {
        AndroidHealthSnapshot? health = await _platformHost.GetAndroidHealthSnapshotAsync(ct);
        if (health is not null)
        {
            AndroidHasUsageAccess = health.HasUsageAccess;
            AndroidHasNotificationPermission = health.HasPostNotificationsPermission;
        }
    }
}
