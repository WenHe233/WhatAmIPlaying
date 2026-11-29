namespace WhatAmIPlaying.UI.ViewModels;

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Irihi.Avalonia.Shared.Contracts;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Rules;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.UI.Localization;
using WhatAmIPlaying.UI.Services;
using WhatAmIPlaying.UI.Views;

public sealed partial class RuleListItemViewModel : ObservableObject, IDisposable
{
    private readonly Func<RuleListItemViewModel, bool, Task> _onToggle;
    private readonly Func<RuleListItemViewModel, Task> _onEdit;
    private readonly Func<RuleListItemViewModel, Task> _onDelete;
    private readonly PropertyChangedEventHandler _locChangedHandler;

    private Rule _rule;
    private bool _suppressToggleCallback;
    private bool _locSubscribed;

    public RuleListItemViewModel(
        Rule rule,
        Func<RuleListItemViewModel, bool, Task> onToggle,
        Func<RuleListItemViewModel, Task> onEdit,
        Func<RuleListItemViewModel, Task> onDelete)
    {
        _rule = rule;
        _isEnabled = rule.Enabled;
        _onToggle = onToggle;
        _onEdit = onEdit;
        _onDelete = onDelete;

        _locChangedHandler = (_, _) =>
        {
            OnPropertyChanged(nameof(TierLabel));
            OnPropertyChanged(nameof(PlatformLabel));
        };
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
    public Rule Rule => _rule;
    public string RuleId => _rule.RuleId;
    public string TargetPlatformId => _rule.TargetPlatformId;
    public string DisplayTemplate => _rule.DisplayTemplate;
    public PlatformKind Platform => _rule.Platform;
    public PriorityTier Tier => _rule.Tier;
    public TrackingMode TrackingMode => _rule.TrackingMode;
    public bool HasRegex => !string.IsNullOrWhiteSpace(_rule.WindowTitleRegex) || !string.IsNullOrWhiteSpace(_rule.JvmMainTargetRegex);
    public string TierLabel => Loc.GetPriorityTierLabel(_rule.Tier);
    public string PlatformLabel => _rule.Platform switch
    {
        PlatformKind.Windows => Loc["Common.Windows"],
        PlatformKind.Android => Loc["Common.Android"],
        _ => Loc["Common.All"]
    };

    [ObservableProperty]
    private bool _isEnabled;

    partial void OnIsEnabledChanged(bool value)
    {
        if (_suppressToggleCallback)
            return;

        if (value != _rule.Enabled)
            _ = _onToggle(this, value);
    }

    public void AcceptSavedRule(Rule savedRule)
    {
        _rule = savedRule;
        _suppressToggleCallback = true;
        try
        {
            IsEnabled = savedRule.Enabled;
        }
        finally
        {
            _suppressToggleCallback = false;
        }
        OnPropertyChanged(nameof(Rule));
        OnPropertyChanged(nameof(TargetPlatformId));
        OnPropertyChanged(nameof(DisplayTemplate));
        OnPropertyChanged(nameof(Platform));
        OnPropertyChanged(nameof(Tier));
        OnPropertyChanged(nameof(TrackingMode));
        OnPropertyChanged(nameof(TierLabel));
        OnPropertyChanged(nameof(PlatformLabel));
        OnPropertyChanged(nameof(HasRegex));
    }

    public void RevertEnabled(bool previousEnabled)
    {
        _suppressToggleCallback = true;
        try
        {
            IsEnabled = previousEnabled;
        }
        finally
        {
            _suppressToggleCallback = false;
        }
    }

    [RelayCommand]
    private Task EditAsync() => _onEdit(this);

    [RelayCommand]
    private Task DeleteAsync() => _onDelete(this);
}

public sealed partial class SelectableAppItemViewModel : ObservableObject
{
    private readonly Func<SelectableAppItemViewModel, Task> _onAdd;

    public SelectableAppItemViewModel(SelectableApp app, bool hasCustomRule, Func<SelectableAppItemViewModel, Task> onAdd)
    {
        App = app;
        HasCustomRule = hasCustomRule;
        _onAdd = onAdd;
    }

    public LocalizationService Loc => LocalizationService.Current;
    public SelectableApp App { get; }
    public string PlatformId => App.PlatformId;
    public string DisplayName => string.IsNullOrWhiteSpace(App.DisplayName) ? App.PlatformId : App.DisplayName;
    public bool IsCurrentlyRunning => App.IsCurrentlyRunning;
    public bool HasMatchedPreset => !string.IsNullOrWhiteSpace(App.MatchedPresetId);
    public bool HasCustomRule { get; }
    public bool IsBlockedByHardDenylist => App.IsBlockedByHardDenylist || HardSensitiveDenylist.IsBlockedApp(App.Platform, App.PlatformId);
    public bool CanAdd => !IsBlockedByHardDenylist;
    public string DeniedTooltip => Loc["Rules.HardDeniedTooltip"];

    [RelayCommand]
    private Task AddAsync() => CanAdd ? _onAdd(this) : Task.CompletedTask;
}

/// <summary>
/// Drawer editor ViewModel for creating/editing a Rule with live SafeRegexCompiler tester,
/// 128 B UTF-8 / 64 grapheme meter, localized ComboBox options (zero EnumSelector / zero PlatformKind.Unknown),
/// and Steam Friends Preview card.
/// </summary>
public sealed partial class RuleEditorViewModel : ObservableObject, IDialogContext, IDisposable
{
    private static readonly SafeRegexCompiler RegexCompiler = new();

    private readonly string _ruleId;
    private readonly PropertyChangedEventHandler _locChangedHandler;
    private bool _hasInteractedWithTarget;
    private bool _hasAttemptedSave;
    private bool _isInitializing;
    private bool _locSubscribed;

    public RuleEditorViewModel(Rule? existing, PlatformKind defaultPlatform, string? prefillPlatformId = null, string? prefillDisplay = null)
    {
        _isInitializing = true;
        _ruleId = existing?.RuleId ?? Guid.NewGuid().ToString("D");

        PlatformOptions =
        [
            new LocalizedOption<PlatformKind>(PlatformKind.Windows, "Common.Windows"),
            new LocalizedOption<PlatformKind>(PlatformKind.Android, "Common.Android")
        ];

        TrackingModeOptions =
        [
            new LocalizedOption<TrackingMode>(TrackingMode.ProcessLifetime, "Tracking.ProcessLifetime"),
            new LocalizedOption<TrackingMode>(TrackingMode.ForegroundOnly, "Tracking.ForegroundOnly")
        ];

        PlatformKind resolvedPlatform = existing?.Platform ?? (defaultPlatform == PlatformKind.Android ? PlatformKind.Android : PlatformKind.Windows);
        if (resolvedPlatform == PlatformKind.Unknown)
            resolvedPlatform = PlatformKind.Windows;

        _platform = resolvedPlatform;
        _selectedPlatformOption = PlatformOptions.First(o => o.Value == resolvedPlatform);

        _targetPlatformId = (existing?.TargetPlatformId ?? prefillPlatformId ?? string.Empty).ToLowerInvariant();
        _isNonSteamGameTier = (existing?.Tier ?? PriorityTier.NonSteamGame) == PriorityTier.NonSteamGame;

        TrackingMode resolvedTracking = existing?.TrackingMode ?? (resolvedPlatform == PlatformKind.Android ? TrackingMode.ForegroundOnly : TrackingMode.ProcessLifetime);
        _trackingMode = resolvedTracking;
        _selectedTrackingModeOption = TrackingModeOptions.First(o => o.Value == resolvedTracking);

        _displayTemplate = existing?.DisplayTemplate ?? (string.IsNullOrWhiteSpace(prefillDisplay) ? "{app}" : prefillDisplay);
        _pathContains = existing?.PathContains ?? string.Empty;
        _windowTitleRegex = existing?.WindowTitleRegex ?? string.Empty;
        _jvmMainTargetRegex = existing?.JvmMainTargetRegex ?? string.Empty;
        _allowRawWindowTitle = existing?.AllowRawWindowTitle ?? false;
        _enabled = existing?.Enabled ?? true;

        _isInitializing = false;

        _locChangedHandler = (_, _) => RecomputePreviewAndValidation();
        LocalizationService.Current.PropertyChanged += _locChangedHandler;
        _locSubscribed = true;
        RecomputePreviewAndValidation();
    }

    public void Dispose()
    {
        if (_locSubscribed)
        {
            LocalizationService.Current.PropertyChanged -= _locChangedHandler;
            _locSubscribed = false;
        }

        foreach (LocalizedOption<PlatformKind> option in PlatformOptions)
            option.Dispose();
        foreach (LocalizedOption<TrackingMode> option in TrackingModeOptions)
            option.Dispose();
    }

    public LocalizationService Loc => LocalizationService.Current;
    public event EventHandler<object?>? RequestClose;
    public void Close() => RequestClose?.Invoke(this, null);

    public IReadOnlyList<LocalizedOption<PlatformKind>> PlatformOptions { get; }
    public IReadOnlyList<LocalizedOption<TrackingMode>> TrackingModeOptions { get; }

    [ObservableProperty] private LocalizedOption<PlatformKind> _selectedPlatformOption;
    [ObservableProperty] private LocalizedOption<TrackingMode> _selectedTrackingModeOption;

    [ObservableProperty] private PlatformKind _platform;
    [ObservableProperty] private string _targetPlatformId;
    [ObservableProperty] private bool _isNonSteamGameTier;
    [ObservableProperty] private TrackingMode _trackingMode;
    [ObservableProperty] private string _displayTemplate;
    [ObservableProperty] private string _pathContains;
    [ObservableProperty] private string _windowTitleRegex;
    [ObservableProperty] private string _jvmMainTargetRegex;
    [ObservableProperty] private bool _allowRawWindowTitle;
    [ObservableProperty] private bool _enabled;

    [ObservableProperty] private string _sampleWindowTitle = "Ranked Match - Chapter 4";
    [ObservableProperty] private string? _validationError;
    [ObservableProperty] private string? _visibleValidationError;
    [ObservableProperty] private string? _regexTestStatus;
    [ObservableProperty] private bool _regexTestSucceeded;
    [ObservableProperty] private bool _isKnownBrowser;

    [ObservableProperty] private string _steamPreviewText = string.Empty;
    [ObservableProperty] private int _utf8ByteCount;
    [ObservableProperty] private int _graphemeCount;
    [ObservableProperty] private double _utf8Percent;
    [ObservableProperty] private bool _isOverByteLimit;
    [ObservableProperty] private bool _canSave;

    public int SelectedTierIndex
    {
        get => IsNonSteamGameTier ? 0 : 1;
        set => IsNonSteamGameTier = value == 0;
    }

    public string Utf8MeterLabel => Loc.Format("Rules.Utf8Meter", Utf8ByteCount, GraphemeCount);

    partial void OnSelectedPlatformOptionChanged(LocalizedOption<PlatformKind> value)
    {
        if (value is not null && Platform != value.Value)
            Platform = value.Value;
    }

    partial void OnPlatformChanged(PlatformKind value)
    {
        if (value == PlatformKind.Unknown)
        {
            Platform = PlatformKind.Windows;
            return;
        }

        LocalizedOption<PlatformKind>? matching = PlatformOptions.FirstOrDefault(o => o.Value == value);
        if (matching is not null && !ReferenceEquals(SelectedPlatformOption, matching))
            SelectedPlatformOption = matching;

        if (!_isInitializing)
            RecomputePreviewAndValidation();
    }

    partial void OnSelectedTrackingModeOptionChanged(LocalizedOption<TrackingMode> value)
    {
        if (value is not null && TrackingMode != value.Value)
            TrackingMode = value.Value;
    }

    partial void OnTrackingModeChanged(TrackingMode value)
    {
        LocalizedOption<TrackingMode>? matching = TrackingModeOptions.FirstOrDefault(o => o.Value == value);
        if (matching is not null && !ReferenceEquals(SelectedTrackingModeOption, matching))
            SelectedTrackingModeOption = matching;
    }

    partial void OnIsNonSteamGameTierChanged(bool value)
        => OnPropertyChanged(nameof(SelectedTierIndex));

    partial void OnTargetPlatformIdChanged(string value)
    {
        if (!_isInitializing)
        {
            _hasInteractedWithTarget = true;
            RecomputePreviewAndValidation();
        }
    }

    partial void OnDisplayTemplateChanged(string value)
    {
        if (!_isInitializing)
            RecomputePreviewAndValidation();
    }

    partial void OnWindowTitleRegexChanged(string value)
    {
        if (!_isInitializing)
            RecomputePreviewAndValidation();
    }

    partial void OnJvmMainTargetRegexChanged(string value)
    {
        if (!_isInitializing)
            RecomputePreviewAndValidation();
    }

    partial void OnAllowRawWindowTitleChanged(bool value)
    {
        if (!_isInitializing)
            RecomputePreviewAndValidation();
    }

    partial void OnSampleWindowTitleChanged(string value)
    {
        if (!_isInitializing)
            RecomputePreviewAndValidation();
    }

    [RelayCommand]
    private void SelectGameTier() => IsNonSteamGameTier = true;

    [RelayCommand]
    private void SelectAppTier() => IsNonSteamGameTier = false;

    [RelayCommand]
    private void SaveRule()
    {
        _hasAttemptedSave = true;
        RecomputePreviewAndValidation();
        if (!CanSave)
            return;

        string normalizedId = TargetPlatformId.Trim().ToLowerInvariant();
        string trimmedTemplate = DisplayTemplate.Trim();
        string? pathContains = string.IsNullOrWhiteSpace(PathContains) ? null : PathContains.Trim().ToLowerInvariant();
        string? titleRegex = string.IsNullOrWhiteSpace(WindowTitleRegex) ? null : WindowTitleRegex.Trim();
        string? jvmRegex = string.IsNullOrWhiteSpace(JvmMainTargetRegex) ? null : JvmMainTargetRegex.Trim();

        bool effectiveAllowRawTitle = !IsKnownBrowser && AllowRawWindowTitle;
        TrackingMode effectiveTracking = IsKnownBrowser ? TrackingMode.ForegroundOnly : TrackingMode;

        var rule = new Rule(
            RuleId: _ruleId,
            Platform: Platform,
            TargetPlatformId: normalizedId,
            Tier: IsNonSteamGameTier ? PriorityTier.NonSteamGame : PriorityTier.WhitelistedApp,
            TrackingMode: effectiveTracking,
            DisplayTemplate: trimmedTemplate,
            PathContains: pathContains,
            WindowTitleRegex: titleRegex,
            JvmMainTargetRegex: jvmRegex,
            AllowRawWindowTitle: effectiveAllowRawTitle,
            Enabled: Enabled,
            UpdatedAtUtc: DateTimeOffset.UtcNow);

        RequestClose?.Invoke(this, rule);
    }

    [RelayCommand]
    private void CancelEdit() => Close();

    private void RecomputePreviewAndValidation()
    {
        ValidationError = null;
        VisibleValidationError = null;
        RegexTestStatus = null;
        RegexTestSucceeded = false;

        string normalizedId = TargetPlatformId.Trim().ToLowerInvariant();
        bool knownBrowser = KnownBrowserExecutables.Contains(normalizedId);
        IsKnownBrowser = knownBrowser;
        if (knownBrowser)
        {
            if (TrackingMode != TrackingMode.ForegroundOnly)
                TrackingMode = TrackingMode.ForegroundOnly;
            if (AllowRawWindowTitle)
                AllowRawWindowTitle = false;
        }

        bool isEmptyTargetOnly = false;
        if (string.IsNullOrWhiteSpace(normalizedId))
        {
            ValidationError = Loc["Rules.Validation.TargetIdRequired"];
            isEmptyTargetOnly = true;
        }
        else if (HardSensitiveDenylist.IsBlockedApp(Platform, normalizedId))
        {
            ValidationError = Loc["Rules.HardDeniedTooltip"];
        }

        if (string.IsNullOrWhiteSpace(DisplayTemplate))
        {
            ValidationError = Loc["Rules.Validation.TemplateRequired"];
            isEmptyTargetOnly = false;
        }

        string[]? captures = null;
        if (!string.IsNullOrWhiteSpace(WindowTitleRegex))
        {
            var (compiled, err, msg) = RegexCompiler.TryCompile(WindowTitleRegex.Trim());
            if (compiled is null)
            {
                ValidationError ??= $"WindowTitleRegex: {err} — {msg}";
                isEmptyTargetOnly = false;
                RegexTestStatus = msg ?? err.ToString();
            }
            else if (!string.IsNullOrEmpty(SampleWindowTitle))
            {
                if (SafeRegexCompiler.TryMatchSafe(compiled, SampleWindowTitle, out Match? match, out bool timedOut) && match is not null)
                {
                    RegexTestSucceeded = true;
                    int count = Math.Min(SafeRegexCompiler.MaxCaptureGroups, match.Groups.Count - 1);
                    if (count > 0)
                    {
                        captures = new string[count];
                        for (int i = 1; i <= count; i++)
                            captures[i - 1] = match.Groups[i].Value;
                        RegexTestStatus = $"{Loc["Rules.RegexMatched"]} ({string.Join(", ", captures.Select((c, idx) => $"{{{idx + 1}}}={c}"))})";
                    }
                    else
                    {
                        RegexTestStatus = Loc["Rules.RegexMatched"];
                    }
                }
                else
                {
                    RegexTestStatus = timedOut
                        ? Loc.Format("Rules.RegexTimeout", SafeRegexCompiler.MatchTimeout.TotalMilliseconds)
                        : Loc["Rules.RegexNotMatched"];
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(JvmMainTargetRegex))
        {
            var (compiledJvm, jvmErr, jvmMsg) = RegexCompiler.TryCompile(JvmMainTargetRegex.Trim());
            if (compiledJvm is null)
            {
                ValidationError ??= $"JvmMainTargetRegex: {jvmErr} — {jvmMsg}";
                isEmptyTargetOnly = false;
            }
        }

        // Only hide the empty-target error on initial blank creation before the user types or attempts to save.
        VisibleValidationError = ValidationError is not null && (!isEmptyTargetOnly || _hasInteractedWithTarget || _hasAttemptedSave)
            ? ValidationError
            : null;

        string template = string.IsNullOrWhiteSpace(DisplayTemplate) ? string.Empty : DisplayTemplate.Trim();
        string appFallback = string.IsNullOrWhiteSpace(normalizedId) ? "MyGame" : normalizedId;
        string expanded = template.Replace("{app}", appFallback, StringComparison.Ordinal);
        expanded = expanded.Replace(
            "{title}",
            (!IsKnownBrowser && AllowRawWindowTitle) ? SampleWindowTitle : string.Empty,
            StringComparison.Ordinal);

        for (int i = 1; i <= SafeRegexCompiler.MaxCaptureGroups; i++)
        {
            string val = captures is not null && i - 1 < captures.Length ? captures[i - 1] : string.Empty;
            expanded = expanded.Replace($"{{{i}}}", val, StringComparison.Ordinal);
        }

        int rawBytes = TextSanitizer.GetUtf8ByteCount(expanded);
        int rawGraphemes = CountGraphemes(expanded);

        Utf8ByteCount = rawBytes;
        GraphemeCount = rawGraphemes;
        Utf8Percent = Math.Clamp(rawBytes / (double)TextSanitizer.MaxUtf8Bytes * 100.0, 0, 100);
        IsOverByteLimit = rawBytes > TextSanitizer.MaxUtf8Bytes || rawGraphemes > TextSanitizer.MaxGraphemeClusters;
        SteamPreviewText = TextSanitizer.SanitizeForSteam(expanded);
        CanSave = ValidationError is null && !string.IsNullOrWhiteSpace(template);

        OnPropertyChanged(nameof(Utf8MeterLabel));
    }

    private static int CountGraphemes(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        int count = 0;
        TextElementEnumerator en = StringInfo.GetTextElementEnumerator(text);
        while (en.MoveNext())
            count++;
        return count;
    }
}

public sealed partial class RulesViewModel : ObservableObject, IDisposable
{
    private readonly IAppController _controller;
    private readonly IPlatformUiHost _platformHost;
    private readonly UiToastService _toastService;
    private readonly UiDialogService _dialogService;
    private readonly Func<bool> _isCompactViewport;
    private readonly PropertyChangedEventHandler _locChangedHandler;

    private AppConfig? _appConfig;
    private List<Rule> _allRules = [];
    private List<SelectableApp> _allApps = [];
    private bool _locSubscribed;

    public RulesViewModel(
        IAppController controller,
        IPlatformUiHost platformHost,
        UiToastService toastService,
        UiDialogService dialogService,
        Func<bool> isCompactViewport)
    {
        _controller = controller;
        _platformHost = platformHost;
        _toastService = toastService;
        _dialogService = dialogService;
        _isCompactViewport = isCompactViewport;

        _locChangedHandler = (_, _) => OnPropertyChanged(nameof(LauncherFilteredSummary));
        AttachLocalization();
    }

    public void AttachLocalization()
    {
        if (!_locSubscribed)
        {
            LocalizationService.Current.PropertyChanged += _locChangedHandler;
            _locSubscribed = true;
        }

        foreach (RuleListItemViewModel item in FilteredRules)
            item.AttachLocalization();
    }

    public void DetachLocalization()
    {
        if (_locSubscribed)
        {
            LocalizationService.Current.PropertyChanged -= _locChangedHandler;
            _locSubscribed = false;
        }

        foreach (RuleListItemViewModel item in FilteredRules)
            item.DetachLocalization();
    }

    public void Dispose()
    {
        DetachLocalization();
        ClearFilteredRules();
    }

    public LocalizationService Loc => LocalizationService.Current;

    public ObservableCollection<RuleListItemViewModel> FilteredRules { get; } = [];
    public ObservableCollection<SelectableAppItemViewModel> FilteredApps { get; } = [];

    [ObservableProperty] private string _ruleSearchText = string.Empty;
    [ObservableProperty] private string _appSearchText = string.Empty;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private int _filteredLauncherCount;

    public bool HasNoRules => FilteredRules.Count == 0;

    public string LauncherFilteredSummary => Loc.Format("Rules.LauncherFilteredHint", FilteredLauncherCount);

    partial void OnRuleSearchTextChanged(string value) => RebuildRuleList();
    partial void OnAppSearchTextChanged(string value) => RebuildAppPicker();
    partial void OnFilteredLauncherCountChanged(int value) => OnPropertyChanged(nameof(LauncherFilteredSummary));

    public async Task LoadAsync(CancellationToken ct = default)
    {
        IsLoading = true;
        try
        {
            _appConfig = await _controller.GetAppConfigAsync(ct);
            _allRules = _appConfig.CustomRules.ToList();
            RebuildRuleList();

            IReadOnlyList<SelectableApp> apps = await _controller.ListSelectableAppsAsync(ct);
            _allApps = apps.ToList();
            RebuildAppPicker();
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
            IsLoading = false;
        }
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync();

    [RelayCommand]
    private async Task CreateNewRuleAsync()
    {
        await OpenRuleEditorAsync(existing: null, prefillPlatformId: null, prefillDisplay: null);
    }

    public async Task OpenEditorForPlatformIdAsync(string platformId, string? displayLabel)
    {
        await OpenRuleEditorAsync(existing: null, prefillPlatformId: platformId, prefillDisplay: displayLabel);
    }

    private async Task OpenRuleEditorAsync(Rule? existing, string? prefillPlatformId, string? prefillDisplay)
    {
        using var editorVm = new RuleEditorViewModel(existing, _platformHost.PlatformKind, prefillPlatformId, prefillDisplay);
        Rule? result = await _dialogService.ShowDrawerAsync<Rule?>(
            new RuleEditorDrawerView(),
            editorVm,
            title: Loc["Rules.EditorTitle"],
            isCompactViewport: _isCompactViewport());

        if (result is null)
            return;

        await UpsertRuleAsync(result);
    }

    private async Task UpsertRuleAsync(Rule rule)
    {
        try
        {
            AppConfig config = _appConfig ?? await _controller.GetAppConfigAsync(CancellationToken.None);
            var list = config.CustomRules.Where(r => r.RuleId != rule.RuleId).ToList();
            list.Add(rule);

            // Remove any stale tombstone if same RuleId re-added
            var tombstones = config.Tombstones.Where(t => t.RuleId != rule.RuleId).ToList();

            AppConfig updated = config with
            {
                CustomRules = list,
                Tombstones = tombstones,
                LastModifiedUtc = DateTimeOffset.UtcNow
            };

            await _controller.SaveAppConfigAsync(updated, CancellationToken.None);
            _appConfig = updated;
            _allRules = list;
            RebuildRuleList();
            RebuildAppPicker();
            _toastService.ShowSuccess(Loc["Common.Saved"]);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    private async Task ToggleRuleEnabledAsync(RuleListItemViewModel item, bool enabled)
    {
        bool previousEnabled = item.Rule.Enabled;
        Rule nextRule = item.Rule with { Enabled = enabled, UpdatedAtUtc = DateTimeOffset.UtcNow };
        try
        {
            AppConfig config = _appConfig ?? await _controller.GetAppConfigAsync(CancellationToken.None);
            var list = config.CustomRules.Where(r => r.RuleId != nextRule.RuleId).ToList();
            list.Add(nextRule);

            AppConfig updated = config with
            {
                CustomRules = list,
                LastModifiedUtc = nextRule.UpdatedAtUtc
            };

            await _controller.SaveAppConfigAsync(updated, CancellationToken.None);
            _appConfig = updated;
            _allRules = list;
            item.AcceptSavedRule(nextRule);
            _toastService.ShowSuccess(Loc["Common.Saved"]);
        }
        catch (Exception ex)
        {
            item.RevertEnabled(previousEnabled);
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    private async Task DeleteRuleAsync(RuleListItemViewModel item)
    {
        try
        {
            AppConfig config = _appConfig ?? await _controller.GetAppConfigAsync(CancellationToken.None);
            var list = config.CustomRules.Where(r => r.RuleId != item.RuleId).ToList();
            DateTimeOffset now = DateTimeOffset.UtcNow;

            var tombstones = config.Tombstones.Where(t => t.RuleId != item.RuleId).ToList();
            tombstones.Add(new DeletionTombstone(item.RuleId, now));

            AppConfig updated = config with
            {
                CustomRules = list,
                Tombstones = tombstones,
                LastModifiedUtc = now
            };

            await _controller.SaveAppConfigAsync(updated, CancellationToken.None);
            _appConfig = updated;
            _allRules = list;
            RebuildRuleList();
            RebuildAppPicker();
            _toastService.ShowInfo(Loc["Rules.DeletedToast"]);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    private void ClearFilteredRules()
    {
        foreach (RuleListItemViewModel item in FilteredRules)
            item.Dispose();
        FilteredRules.Clear();
    }

    private void RebuildRuleList()
    {
        ClearFilteredRules();
        string query = RuleSearchText.Trim();

        foreach (Rule rule in _allRules.OrderByDescending(r => r.Tier).ThenBy(r => r.DisplayTemplate, StringComparer.OrdinalIgnoreCase))
        {
            if (query.Length > 0
                && !rule.DisplayTemplate.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !rule.TargetPlatformId.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FilteredRules.Add(new RuleListItemViewModel(
                rule,
                ToggleRuleEnabledAsync,
                item => OpenRuleEditorAsync(item.Rule, null, null),
                DeleteRuleAsync));
        }

        OnPropertyChanged(nameof(HasNoRules));
    }

    private void RebuildAppPicker()
    {
        FilteredApps.Clear();
        string query = AppSearchText.Trim();
        int ignoredLaunchers = 0;

        var customRuleTargets = new HashSet<string>(_allRules.Select(r => r.TargetPlatformId), StringComparer.OrdinalIgnoreCase);

        foreach (SelectableApp app in _allApps.OrderByDescending(a => a.IsCurrentlyRunning).ThenBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            if (LauncherIgnoreList.Contains(app.PlatformId))
            {
                ignoredLaunchers++;
                continue;
            }

            if (query.Length > 0
                && !app.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !app.PlatformId.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FilteredApps.Add(new SelectableAppItemViewModel(
                app,
                customRuleTargets.Contains(app.PlatformId),
                selected => OpenRuleEditorAsync(null, selected.PlatformId, selected.DisplayName)));
        }

        FilteredLauncherCount = ignoredLaunchers;
    }
}
