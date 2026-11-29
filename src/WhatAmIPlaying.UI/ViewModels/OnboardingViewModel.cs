namespace WhatAmIPlaying.UI.ViewModels;

using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ursa.Controls;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Rules;
using WhatAmIPlaying.UI.Localization;
using WhatAmIPlaying.UI.Services;

public sealed partial class DetectedPresetItemViewModel : ObservableObject, IDisposable
{
    private readonly PropertyChangedEventHandler _locChangedHandler;
    private bool _locSubscribed;

    public DetectedPresetItemViewModel(PresetRule preset, string localizedName, bool isSelected)
    {
        Preset = preset;
        LocalizedName = localizedName;
        _isSelected = isSelected;
        _locChangedHandler = (_, _) => OnPropertyChanged(nameof(CategoryLabel));
        AttachLocalization();
    }

    public PresetRule Preset { get; }
    public string LocalizedName { get; }
    public string TargetPlatformId => Preset.TargetPlatformId;
    public string Category => Preset.Category;
    public string CategoryLabel => LocalizationService.Current.GetCategoryLabel(Preset.Category);
    public bool IsAnimeGameCategory => string.Equals(Preset.Category, PresetCategories.AnimeGame, StringComparison.OrdinalIgnoreCase);

    [ObservableProperty]
    private bool _isSelected;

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
}

/// <summary>
/// 3-Step Progressive Onboarding ViewModel:
/// Step 1: Platform-adaptive Steam Auth (Android -> Push + 5-char PinCode; Windows -> Vector QR with >=16px quiet zone)
/// Step 2: Auto-detected presets with DisplayNameI18n
/// Step 3: Minimum viable activation (Windows Auto-Start; Android Usage/Notifications + 4-step Restricted Settings helper)
/// </summary>
public sealed partial class OnboardingViewModel : ObservableObject, IDisposable
{
    private static readonly SolidColorBrush StepCompletedBrush = new(Color.Parse("#10B981"));
    private static readonly SolidColorBrush StepActiveBrush = new(Color.Parse("#2563EB"));
    private static readonly SolidColorBrush StepPendingFillBrush = new(Color.Parse("#1A64748B"));
    private static readonly SolidColorBrush StepPendingBorderBrush = new(Color.Parse("#5564748B"));
    private static readonly SolidColorBrush StepPendingTextBrush = new(Color.Parse("#64748B"));
    private static readonly SolidColorBrush StepConnectorInactiveBrush = new(Color.Parse("#4064748B"));
    private static readonly SolidColorBrush StepWhiteBrush = new(Color.Parse("#FFFFFF"));

    private readonly IAppController _controller;
    private readonly IPlatformUiHost _platformHost;
    private readonly UiToastService _toastService;
    private readonly Func<Task> _onCompleted;
    private readonly Func<string, Geometry?> _qrGeometryBuilder;
    private readonly Func<Action, Task> _dispatchToUi;
    private readonly PropertyChangedEventHandler _locChangedHandler;

    private CancellationTokenSource? _authCts;
    private UiAuthChallengeResponder? _challengeResponder;
    private LocalDeviceConfig? _localConfig;
    private AppConfig? _appConfig;
    private string? _lastSubmittedGuardCode;
    private bool _awaitingRetryClear;
    private bool _locSubscribed;

    public OnboardingViewModel(
        IAppController controller,
        IPlatformUiHost platformHost,
        UiToastService toastService,
        Func<Task> onCompleted,
        Func<string, Geometry?>? qrGeometryBuilder = null,
        Func<Action, Task>? dispatchToUi = null)
    {
        _controller = controller;
        _platformHost = platformHost;
        _toastService = toastService;
        _onCompleted = onCompleted;
        _qrGeometryBuilder = qrGeometryBuilder ?? QrCodeVectorBuilder.BuildGeometry;
        _dispatchToUi = dispatchToUi ?? (static action => Dispatcher.UIThread.InvokeAsync(action).GetTask());

        // Platform-adaptive default: Android defaults to Steam Guard Push/Code, Windows defaults to QR scan
        _useQrAuth = platformHost.PlatformKind != PlatformKind.Android;

        _locChangedHandler = (_, _) =>
        {
            OnPropertyChanged(nameof(DetectedSummaryText));
            OnPropertyChanged(nameof(SignedInSummaryText));
            OnPropertyChanged(nameof(AndroidUsageBadgeText));
            OnPropertyChanged(nameof(AndroidNotifBadgeText));
            OnPropertyChanged(nameof(QrStatusCaption));
            OnPropertyChanged(nameof(QrActionButtonText));
        };
        AttachLocalization();
    }

    public void AttachLocalization()
    {
        if (!_locSubscribed)
        {
            LocalizationService.Current.PropertyChanged += _locChangedHandler;
            _locSubscribed = true;
        }

        foreach (DetectedPresetItemViewModel item in DetectedPresets)
            item.AttachLocalization();
    }

    public void DetachLocalization()
    {
        if (_locSubscribed)
        {
            LocalizationService.Current.PropertyChanged -= _locChangedHandler;
            _locSubscribed = false;
        }

        foreach (DetectedPresetItemViewModel item in DetectedPresets)
            item.DetachLocalization();
    }

    public void Dispose()
    {
        CancelActiveAuth();
        DetachLocalization();
        ClearDetectedPresets();
    }

    public event Action? ClearPinCodeRequested;

    public LocalizationService Loc => LocalizationService.Current;
    public bool IsAndroid => _platformHost.PlatformKind == PlatformKind.Android;
    public bool IsWindows => _platformHost.PlatformKind != PlatformKind.Android;

    [ObservableProperty]
    private int _currentStep = 1;

    public bool IsStep1 => CurrentStep == 1;
    public bool IsStep2 => CurrentStep == 2;
    public bool IsStep3 => CurrentStep == 3;

    // Purpose-built horizontal 3-step progress indicator bindings (zero u:Timeline / zero 0001-01-01 timestamps)
    public bool IsStep1Completed => CurrentStep > 1;
    public bool IsStep2Completed => CurrentStep > 2;
    public IBrush Step1BadgeBackground => CurrentStep > 1 ? StepCompletedBrush : StepActiveBrush;
    public IBrush Step1BadgeBorder => CurrentStep > 1 ? StepCompletedBrush : StepActiveBrush;
    public IBrush Step1BadgeForeground => StepWhiteBrush;

    public IBrush Step2BadgeBackground => CurrentStep > 2 ? StepCompletedBrush : CurrentStep == 2 ? StepActiveBrush : StepPendingFillBrush;
    public IBrush Step2BadgeBorder => CurrentStep > 2 ? StepCompletedBrush : CurrentStep == 2 ? StepActiveBrush : StepPendingBorderBrush;
    public IBrush Step2BadgeForeground => CurrentStep >= 2 ? StepWhiteBrush : StepPendingTextBrush;

    public IBrush Step3BadgeBackground => CurrentStep == 3 ? StepActiveBrush : StepPendingFillBrush;
    public IBrush Step3BadgeBorder => CurrentStep == 3 ? StepActiveBrush : StepPendingBorderBrush;
    public IBrush Step3BadgeForeground => CurrentStep == 3 ? StepWhiteBrush : StepPendingTextBrush;

    public IBrush Connector1To2Brush => CurrentStep >= 2 ? StepCompletedBrush : StepConnectorInactiveBrush;
    public IBrush Connector2To3Brush => CurrentStep >= 3 ? StepCompletedBrush : StepConnectorInactiveBrush;

    public TimelineItemType Step1TimelineType => CurrentStep > 1 ? TimelineItemType.Success : TimelineItemType.Ongoing;
    public TimelineItemType Step2TimelineType => CurrentStep > 2 ? TimelineItemType.Success : CurrentStep == 2 ? TimelineItemType.Ongoing : TimelineItemType.Default;
    public TimelineItemType Step3TimelineType => CurrentStep == 3 ? TimelineItemType.Ongoing : TimelineItemType.Default;

    // Step 1: Auth state
    [ObservableProperty]
    private bool _useQrAuth;

    public int SelectedAuthModeIndex
    {
        get => UseQrAuth ? 0 : 1;
        set
        {
            if (value == 0)
                SelectQrAuthMode();
            else if (value == 1)
                SelectCredentialAuthMode();
        }
    }

    [ObservableProperty]
    private bool _isAuthBusy;

    [ObservableProperty]
    private bool _isSignedIn;

    [ObservableProperty]
    private string? _signedInAccountName;

    [ObservableProperty]
    private Geometry? _qrGeometry;

    [ObservableProperty]
    private string? _activeQrChallengeUrl;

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
    private string _androidGuardCodeInput = string.Empty;

    public bool CanSubmitAndroidGuardCode => IsWaitingForCode && NormalizeGuardCode(AndroidGuardCodeInput).Length == 5;

    // QR viewport explicit visual state flags (replaces broken <u:Loading> content wrapper)
    public bool HasQrCode => QrGeometry is not null;
    public bool ShowQrLoadingState => IsAuthBusy && !HasQrCode && !IsQrExpired;
    public bool ShowQrErrorState => !IsAuthBusy && !HasQrCode && !IsQrExpired && !string.IsNullOrWhiteSpace(AuthErrorMessage);
    public bool ShowQrPlaceholderState => !IsAuthBusy && !HasQrCode && !IsQrExpired && string.IsNullOrWhiteSpace(AuthErrorMessage);
    public bool ShowRefreshQrButton => HasQrCode && !IsQrExpired;
    public bool ShowTopErrorBanner => !string.IsNullOrWhiteSpace(AuthErrorMessage) && !(UseQrAuth && ShowQrErrorState);

    public string QrStatusCaption => IsQrExpired
        ? Loc["Onboarding.Auth.QrExpiredTitle"]
        : ShowQrLoadingState
            ? Loc["Onboarding.Auth.QrLoading"]
            : HasQrCode
                ? Loc["Onboarding.Auth.QrReadyStatus"]
                : Loc["Onboarding.Auth.QrRotating"];

    public string QrActionButtonText => HasQrCode
        ? Loc["Onboarding.Auth.RefreshQr"]
        : !string.IsNullOrWhiteSpace(AuthErrorMessage)
            ? Loc["Onboarding.Auth.RetryQr"]
            : Loc["Onboarding.Auth.StartQr"];

    // Step 2: Detected presets
    public ObservableCollection<DetectedPresetItemViewModel> DetectedPresets { get; } = [];

    [ObservableProperty]
    private bool _isScanningPresets;

    // Step 3: Activation
    [ObservableProperty]
    private bool _windowsAutoStartEnabled = true;

    [ObservableProperty]
    private bool _androidAutoStartEnabled;

    public string? WindowsTaskManagerNote => _platformHost.OpenAutoStartTaskManagerNote;
    public bool HasWindowsTaskManagerNote => !string.IsNullOrWhiteSpace(WindowsTaskManagerNote);

    [ObservableProperty]
    private bool _androidHasUsageAccess;

    [ObservableProperty]
    private bool _androidHasNotificationPermission;

    [ObservableProperty]
    private bool _androidRestrictedSettingsLikely;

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
        OnPropertyChanged(nameof(IsStep1Completed));
        OnPropertyChanged(nameof(IsStep2Completed));
        OnPropertyChanged(nameof(Step1BadgeBackground));
        OnPropertyChanged(nameof(Step1BadgeBorder));
        OnPropertyChanged(nameof(Step1BadgeForeground));
        OnPropertyChanged(nameof(Step2BadgeBackground));
        OnPropertyChanged(nameof(Step2BadgeBorder));
        OnPropertyChanged(nameof(Step2BadgeForeground));
        OnPropertyChanged(nameof(Step3BadgeBackground));
        OnPropertyChanged(nameof(Step3BadgeBorder));
        OnPropertyChanged(nameof(Step3BadgeForeground));
        OnPropertyChanged(nameof(Connector1To2Brush));
        OnPropertyChanged(nameof(Connector2To3Brush));
        OnPropertyChanged(nameof(Step1TimelineType));
        OnPropertyChanged(nameof(Step2TimelineType));
        OnPropertyChanged(nameof(Step3TimelineType));
    }

    partial void OnUseQrAuthChanged(bool value)
    {
        OnPropertyChanged(nameof(SelectedAuthModeIndex));
        RaiseQrVisualStateChanged();
    }

    partial void OnIsAuthBusyChanged(bool value) => RaiseQrVisualStateChanged();
    partial void OnQrGeometryChanged(Geometry? value) => RaiseQrVisualStateChanged();
    partial void OnIsQrExpiredChanged(bool value) => RaiseQrVisualStateChanged();
    partial void OnAuthErrorMessageChanged(string? value) => RaiseQrVisualStateChanged();

    partial void OnSignedInAccountNameChanged(string? value)
        => OnPropertyChanged(nameof(SignedInSummaryText));

    partial void OnAndroidHasUsageAccessChanged(bool value)
        => OnPropertyChanged(nameof(AndroidUsageBadgeText));

    partial void OnAndroidHasNotificationPermissionChanged(bool value)
        => OnPropertyChanged(nameof(AndroidNotifBadgeText));

    partial void OnIsWaitingForCodeChanged(bool value)
    {
        if (!value)
        {
            _lastSubmittedGuardCode = null;
            _awaitingRetryClear = false;
        }
        OnPropertyChanged(nameof(CanSubmitAndroidGuardCode));
    }

    partial void OnAndroidGuardCodeInputChanged(string value)
    {
        // Do NOT synchronously write back to AndroidGuardCodeInput during typing — mutating Text inside
        // TextChanged breaks Android IME composition/cursor state. Normalize uppercase on validation & submission.
        string normalized = NormalizeGuardCode(value);
        OnPropertyChanged(nameof(CanSubmitAndroidGuardCode));

        if (IsWaitingForCode
            && normalized.Length == 5
            && !string.Equals(_lastSubmittedGuardCode, normalized, StringComparison.Ordinal))
        {
            _lastSubmittedGuardCode = normalized;
            _awaitingRetryClear = true;
            _challengeResponder?.SubmitCode(normalized);
        }
    }

    public async Task InitializeAsync(int startAtStep = 1, CancellationToken ct = default)
    {
        int clampedStep = Math.Clamp(startAtStep, 1, 3);
        bool keepExistingQrFlow = clampedStep == 1 && CurrentStep == 1 && UseQrAuth && !IsSignedIn && (_authCts is not null || HasQrCode);

        CurrentStep = clampedStep;
        if (!keepExistingQrFlow)
        {
            AuthErrorMessage = null;
            IsQrExpired = false;
        }

        try
        {
            _localConfig = await _controller.GetLocalDeviceConfigAsync(ct);
            _appConfig = await _controller.GetAppConfigAsync(ct);
            WindowsAutoStartEnabled = _localConfig.AutoStartEnabled;
            AndroidAutoStartEnabled = _localConfig.AutoStartEnabled;

            DashboardSnapshot snap = await _controller.GetDashboardSnapshotAsync(ct);
            if (snap.SignedInAccount is { } acc)
            {
                IsSignedIn = true;
                SignedInAccountName = acc.DisplayPersonaName;
            }
            else
            {
                IsSignedIn = false;
                SignedInAccountName = null;
            }

            if (IsAndroid)
                await RefreshAndroidPermissionsAsync(ct);

            if (CurrentStep == 1 && !IsSignedIn && UseQrAuth)
            {
                if (!keepExistingQrFlow)
                    await StartQrLoginAsync();
            }
            else if (CurrentStep == 2)
            {
                await ScanDetectedPresetsAsync(ct);
            }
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
        AndroidGuardCodeInput = string.Empty;
        _lastSubmittedGuardCode = null;
        _awaitingRetryClear = false;
    }

    [RelayCommand]
    private void SelectQrAuthMode()
    {
        if (UseQrAuth && (HasQrCode || IsAuthBusy))
            return;

        CancelActiveAuth();
        UseQrAuth = true;
        AuthErrorMessage = null;
        IsQrExpired = false;
        if (!IsSignedIn)
            _ = StartQrLoginAsync();
    }

    [RelayCommand]
    private void SelectCredentialAuthMode()
    {
        if (!UseQrAuth)
            return;

        CancelActiveAuth();
        UseQrAuth = false;
        AuthErrorMessage = null;
        IsQrExpired = false;
    }

    // AllowConcurrentExecutions = true so "刷新二维码" stays clickable while the active 180s QR stream is polling!
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task StartQrLoginAsync()
    {
        CancelActiveAuth();
        IsQrExpired = false;
        AuthErrorMessage = null;
        ActiveQrChallengeUrl = null;
        QrGeometry = null;
        IsAuthBusy = true;

        var currentCts = new CancellationTokenSource();
        _authCts = currentCts;
        CancellationToken ct = currentCts.Token;

        try
        {
            await foreach (UiAuthProgress progress in _controller.StartQrLoginAsync(ct))
            {
                if (ct.IsCancellationRequested || !ReferenceEquals(_authCts, currentCts))
                    break;

                await _dispatchToUi(() =>
                {
                    if (ReferenceEquals(_authCts, currentCts))
                        HandleAuthProgress(progress);
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_authCts, currentCts))
            {
                await _dispatchToUi(() =>
                {
                    if (ReferenceEquals(_authCts, currentCts))
                        AuthErrorMessage = FormatAuthError(ex.Message);
                });
            }
        }
        finally
        {
            // Only clear shared state if no newer auth invocation has replaced _authCts!
            if (ReferenceEquals(_authCts, currentCts))
            {
                _authCts = null;
                currentCts.Dispose();
                IsAuthBusy = false;
            }
        }
    }

    [RelayCommand]
    private async Task StartCredentialLoginAsync()
    {
        if (string.IsNullOrWhiteSpace(UsernameInput) || string.IsNullOrEmpty(PasswordInput))
        {
            AuthErrorMessage = Loc["Onboarding.Auth.EmptyCredentials"];
            return;
        }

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

        var currentCts = new CancellationTokenSource();
        _authCts = currentCts;
        CancellationToken ct = currentCts.Token;

        _challengeResponder = new UiAuthChallengeResponder(
            onCodeRequested: (kind, maskedHint, prevIncorrect) =>
            {
                _ = _dispatchToUi(() =>
                {
                    if (!ReferenceEquals(_authCts, currentCts))
                        return;

                    HandleCodeChallengeRequested(kind, maskedHint, prevIncorrect);
                });
            },
            onPushRequired: () =>
            {
                _ = _dispatchToUi(() =>
                {
                    if (!ReferenceEquals(_authCts, currentCts))
                        return;

                    IsWaitingForCode = false;
                    IsWaitingForPush = true;
                });
            });

        try
        {
            await foreach (UiAuthProgress progress in _controller.StartCredentialLoginAsync(
                username, passwordBuffer, _challengeResponder, ct))
            {
                if (ct.IsCancellationRequested || !ReferenceEquals(_authCts, currentCts))
                    break;

                await _dispatchToUi(() =>
                {
                    if (ReferenceEquals(_authCts, currentCts))
                        HandleAuthProgress(progress);
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_authCts, currentCts))
            {
                await _dispatchToUi(() =>
                {
                    if (ReferenceEquals(_authCts, currentCts))
                        AuthErrorMessage = FormatAuthError(ex.Message);
                });
            }
        }
        finally
        {
            Array.Clear(passwordBuffer, 0, passwordBuffer.Length);
            if (ReferenceEquals(_authCts, currentCts))
            {
                _authCts = null;
                currentCts.Dispose();
                IsAuthBusy = false;
                IsWaitingForPush = false;
                IsWaitingForCode = false;
            }
        }
    }

    public void SubmitPinCodeDigits(IList<string> digits)
    {
        if (digits.Count == 0)
            return;

        string code = NormalizeGuardCode(string.Concat(digits));
        if (code.Length > 0)
        {
            _lastSubmittedGuardCode = code;
            _awaitingRetryClear = true;
            _challengeResponder?.SubmitCode(code);
        }
    }

    [RelayCommand]
    private void SubmitAndroidGuardCode()
    {
        string code = NormalizeGuardCode(AndroidGuardCodeInput);
        if (!IsWaitingForCode || code.Length != 5)
            return;

        _lastSubmittedGuardCode = code;
        _awaitingRetryClear = true;
        if (!string.Equals(AndroidGuardCodeInput, code, StringComparison.Ordinal))
            AndroidGuardCodeInput = code;
        _challengeResponder?.SubmitCode(code);
    }

    public void ApplyPastedGuardCode(string? rawClipboardText)
    {
        string normalized = NormalizeGuardCode(rawClipboardText);
        if (normalized.Length == 0)
        {
            _toastService.ShowWarning(Loc["Onboarding.Auth.PasteEmpty"]);
            return;
        }

        _lastSubmittedGuardCode = null;
        AndroidGuardCodeInput = normalized;
    }

    internal static string NormalizeGuardCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        Span<char> buffer = stackalloc char[5];
        int written = 0;
        foreach (char ch in raw)
        {
            if (char.IsWhiteSpace(ch))
                continue;
            if (!char.IsAsciiLetterOrDigit(ch))
                continue;
            buffer[written++] = char.ToUpperInvariant(ch);
            if (written == 5)
                break;
        }

        return written == 0 ? string.Empty : new string(buffer[..written]);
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
        if (!IsSignedIn && UseQrAuth && !HasQrCode && !IsAuthBusy)
            _ = StartQrLoginAsync();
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
        if (AndroidHasUsageAccess)
            return;

        await _platformHost.RequestAndroidUsageAccessAsync();
        await RefreshAndroidPermissionsAsync();
    }

    [RelayCommand]
    private async Task RequestAndroidNotificationsAsync()
    {
        if (AndroidHasNotificationPermission)
            return;

        await _platformHost.RequestAndroidPostNotificationsAsync();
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
                AutoStartEnabled = IsWindows ? WindowsAutoStartEnabled : AndroidAutoStartEnabled,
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
                AuthErrorMessage = null;
                try
                {
                    ActiveQrChallengeUrl = qr.ChallengeUrl;
                    QrGeometry = _qrGeometryBuilder(qr.ChallengeUrl);
                    if (QrGeometry is null)
                        AuthErrorMessage = FormatAuthError("QR_RENDER_EMPTY");
                }
                catch (Exception ex)
                {
                    QrGeometry = null;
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
                    HandleCodeChallengeRequested(challenge.Kind, challenge.MaskedTargetHint, challenge.PreviousCodeWasIncorrect);
                }
                break;

            case UiAuthProgress.Confirmed confirmed:
                IsAuthBusy = false;
                IsWaitingForPush = false;
                IsWaitingForCode = false;
                AndroidGuardCodeInput = string.Empty;
                _lastSubmittedGuardCode = null;
                IsSignedIn = true;
                SignedInAccountName = confirmed.Profile.DisplayPersonaName;
                _toastService.ShowSuccess(SignedInSummaryText);
                _ = GoToStep2Async();
                break;

            case UiAuthProgress.Failed failed:
                IsAuthBusy = false;
                IsWaitingForPush = false;
                IsWaitingForCode = false;
                AndroidGuardCodeInput = string.Empty;
                _lastSubmittedGuardCode = null;
                if (UseQrAuth && failed.IsExpiredOrCancelled)
                {
                    IsQrExpired = true;
                }
                else
                {
                    if (UseQrAuth)
                        QrGeometry = null;
                    AuthErrorMessage = FormatAuthError(failed.ErrorCode);
                }
                break;
        }
    }

    private void HandleCodeChallengeRequested(AuthChallengeKind kind, string? maskedHint, bool prevIncorrect)
    {
        IsWaitingForPush = false;
        IsWaitingForCode = true;
        PreviousCodeIncorrect = prevIncorrect;
        CodePromptText = kind == AuthChallengeKind.EmailCode
            ? Loc.Format("Onboarding.Auth.CodePromptEmail", maskedHint ?? "Steam Email")
            : Loc["Onboarding.Auth.CodePromptTotp"];

        // Deduplicate retry clearing across WaitingForChallenge stream event & IAuthChallengeResponder.RequestCodeAsync.
        if (prevIncorrect && (_awaitingRetryClear || !string.IsNullOrEmpty(AndroidGuardCodeInput)))
        {
            _awaitingRetryClear = false;
            _lastSubmittedGuardCode = null;
            AndroidGuardCodeInput = string.Empty;
            ClearPinCodeRequested?.Invoke();
        }
    }

    private void ClearDetectedPresets()
    {
        foreach (DetectedPresetItemViewModel item in DetectedPresets)
            item.Dispose();
        DetectedPresets.Clear();
    }

    private string FormatAuthError(string? errorCode)
    {
        if (string.IsNullOrWhiteSpace(errorCode))
            return Loc["Onboarding.Auth.Error.StartFailed"];

        return errorCode switch
        {
            "STEAM_CONNECT_FAILED" => Loc["Onboarding.Auth.Error.ConnectFailed"],
            "STEAM_CONNECT_TIMEOUT" => Loc["Onboarding.Auth.Error.ConnectTimeout"],
            "STEAM_TLS_FAILED" => Loc["Onboarding.Auth.Error.TlsFailed"],
            "STEAM_PROXY_FAILED" => Loc["Onboarding.Auth.Error.ProxyFailed"],
            "STEAM_DNS_FAILED" => Loc["Onboarding.Auth.Error.DnsFailed"],
            "QR_AUTH_START_FAILED" or "CRED_AUTH_START_FAILED" => Loc["Onboarding.Auth.Error.StartFailed"],
            "AUTH_POLL_ERROR" => Loc["Onboarding.Auth.Error.PollFailed"],
            "RATE_LIMITED" => Loc["Onboarding.Auth.Error.RateLimited"],
            "INVALID_PASSWORD" or "INVALID_CREDENTIALS_INPUT" => Loc["Onboarding.Auth.Error.InvalidPassword"],
            _ => Loc.Format("Onboarding.Auth.Error.Generic", errorCode)
        };
    }

    private void RaiseQrVisualStateChanged()
    {
        OnPropertyChanged(nameof(HasQrCode));
        OnPropertyChanged(nameof(ShowQrLoadingState));
        OnPropertyChanged(nameof(ShowQrErrorState));
        OnPropertyChanged(nameof(ShowQrPlaceholderState));
        OnPropertyChanged(nameof(ShowRefreshQrButton));
        OnPropertyChanged(nameof(ShowTopErrorBanner));
        OnPropertyChanged(nameof(QrStatusCaption));
        OnPropertyChanged(nameof(QrActionButtonText));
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

            ClearDetectedPresets();
            string lang = _appConfig.BroadcastLanguage;
            foreach (PresetRule preset in presets)
            {
                if (_platformHost.PlatformKind != PlatformKind.Unknown && preset.Platform != _platformHost.PlatformKind)
                    continue;

                if (appIds.Contains(preset.TargetPlatformId))
                {
                    bool enabled = !_appConfig.IsPresetCategoryDisabled(preset.Category)
                                   && !overrideDisabled.Contains(preset.PresetId);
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

            var disabledCategories = new HashSet<string>(
                PresetCategories.NormalizeCategoryList(config.DisabledPresetCategories),
                StringComparer.Ordinal);

            // If user explicitly checked an installed game belonging to a disabled category, re-enable that category
            // so their selection actually takes effect instead of being silently ignored.
            foreach (DetectedPresetItemViewModel item in DetectedPresets)
            {
                if (item.IsSelected)
                {
                    string cat = PresetCategories.Normalize(item.Preset.Category);
                    if (cat.Length > 0)
                        disabledCategories.Remove(cat);
                }
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            foreach (DetectedPresetItemViewModel item in DetectedPresets)
            {
                string cat = PresetCategories.Normalize(item.Preset.Category);
                bool categoryRemainsDisabled = cat.Length > 0 && disabledCategories.Contains(cat);

                if (item.IsSelected)
                {
                    if (map.TryGetValue(item.Preset.PresetId, out RuleOverride? existing))
                    {
                        RuleOverride next = existing with { Enabled = true, UpdatedAtUtc = now };
                        if (string.IsNullOrWhiteSpace(next.DisplayTemplateOverride) && next.TrackingModeOverride is null)
                            map.Remove(item.Preset.PresetId);
                        else
                            map[item.Preset.PresetId] = next;
                    }
                }
                else if (!categoryRemainsDisabled)
                {
                    if (map.TryGetValue(item.Preset.PresetId, out RuleOverride? existing))
                    {
                        map[item.Preset.PresetId] = existing with { Enabled = false, UpdatedAtUtc = now };
                    }
                    else
                    {
                        map[item.Preset.PresetId] = new RuleOverride(item.Preset.PresetId, false, null, null, now);
                    }
                }
            }

            AppConfig updated = config with
            {
                PresetOverrides = map.Values.ToList(),
                DisabledPresetCategories = PresetCategories.NormalizeCategoryList(disabledCategories.ToList()),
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

    public async Task RefreshAndroidPermissionsAsync(CancellationToken ct = default)
    {
        if (!IsAndroid)
            return;

        try
        {
            AndroidHealthSnapshot? health = await _platformHost.GetAndroidHealthSnapshotAsync(ct);
            if (health is not null)
            {
                AndroidHasUsageAccess = health.HasUsageAccess;
                AndroidHasNotificationPermission = health.HasPostNotificationsPermission;
                AndroidRestrictedSettingsLikely = health.IsRestrictedSettingsLikelyActive;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
