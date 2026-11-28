namespace WhatAmIPlaying.UI.ViewModels;

using System.Collections.ObjectModel;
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

public sealed partial class RuleListItemViewModel : ObservableObject
{
    private readonly Func<RuleListItemViewModel, bool, Task> _onToggle;
    private readonly Func<RuleListItemViewModel, Task> _onEdit;
    private readonly Func<RuleListItemViewModel, Task> _onDelete;

    public RuleListItemViewModel(
        Rule rule,
        Func<RuleListItemViewModel, bool, Task> onToggle,
        Func<RuleListItemViewModel, Task> onEdit,
        Func<RuleListItemViewModel, Task> onDelete)
    {
        Rule = rule;
        _isEnabled = rule.Enabled;
        _onToggle = onToggle;
        _onEdit = onEdit;
        _onDelete = onDelete;
    }

    public LocalizationService Loc => LocalizationService.Current;
    public Rule Rule { get; }
    public string RuleId => Rule.RuleId;
    public string TargetPlatformId => Rule.TargetPlatformId;
    public string DisplayTemplate => Rule.DisplayTemplate;
    public PlatformKind Platform => Rule.Platform;
    public PriorityTier Tier => Rule.Tier;
    public TrackingMode TrackingMode => Rule.TrackingMode;
    public bool HasRegex => !string.IsNullOrWhiteSpace(Rule.WindowTitleRegex) || !string.IsNullOrWhiteSpace(Rule.JvmMainTargetRegex);

    [ObservableProperty]
    private bool _isEnabled;

    partial void OnIsEnabledChanged(bool value)
    {
        if (value != Rule.Enabled)
            _ = _onToggle(this, value);
    }

    [RelayCommand]
    private Task EditAsync() => _onEdit(this);

    [RelayCommand]
    private Task DeleteAsync() => _onDelete(this);
}

public sealed partial class SelectableAppItemViewModel : ObservableObject
{
    private readonly Func<SelectableAppItemViewModel, Task> _onAdd;

    public SelectableAppItemViewModel(SelectableApp app, Func<SelectableAppItemViewModel, Task> onAdd)
    {
        App = app;
        _onAdd = onAdd;
    }

    public LocalizationService Loc => LocalizationService.Current;
    public SelectableApp App { get; }
    public string PlatformId => App.PlatformId;
    public string DisplayName => string.IsNullOrWhiteSpace(App.DisplayName) ? App.PlatformId : App.DisplayName;
    public bool IsCurrentlyRunning => App.IsCurrentlyRunning;
    public bool IsBlockedByHardDenylist => App.IsBlockedByHardDenylist || HardSensitiveDenylist.IsBlockedApp(App.Platform, App.PlatformId);
    public bool CanAdd => !IsBlockedByHardDenylist;
    public string DeniedTooltip => Loc["Rules.HardDeniedTooltip"];

    [RelayCommand]
    private Task AddAsync() => CanAdd ? _onAdd(this) : Task.CompletedTask;
}

/// <summary>
/// Drawer editor ViewModel for creating/editing a Rule with live SafeRegexCompiler tester,
/// 128 B UTF-8 / 64 grapheme meter, and Steam Friends Preview card.
/// </summary>
public sealed partial class RuleEditorViewModel : ObservableObject, IDialogContext
{
    private static readonly SafeRegexCompiler RegexCompiler = new();

    private readonly string _ruleId;

    public RuleEditorViewModel(Rule? existing, PlatformKind defaultPlatform, string? prefillPlatformId = null, string? prefillDisplay = null)
    {
        _ruleId = existing?.RuleId ?? Guid.NewGuid().ToString("D");
        _platform = existing?.Platform ?? (defaultPlatform == PlatformKind.Unknown ? PlatformKind.Windows : defaultPlatform);
        _targetPlatformId = (existing?.TargetPlatformId ?? prefillPlatformId ?? string.Empty).ToLowerInvariant();
        _isNonSteamGameTier = (existing?.Tier ?? PriorityTier.NonSteamGame) == PriorityTier.NonSteamGame;
        _trackingMode = existing?.TrackingMode ?? (_platform == PlatformKind.Android ? TrackingMode.ForegroundOnly : TrackingMode.ProcessLifetime);
        _displayTemplate = existing?.DisplayTemplate ?? (string.IsNullOrWhiteSpace(prefillDisplay) ? "{app}" : prefillDisplay);
        _pathContains = existing?.PathContains ?? string.Empty;
        _windowTitleRegex = existing?.WindowTitleRegex ?? string.Empty;
        _jvmMainTargetRegex = existing?.JvmMainTargetRegex ?? string.Empty;
        _allowRawWindowTitle = existing?.AllowRawWindowTitle ?? false;
        _enabled = existing?.Enabled ?? true;

        RecomputePreviewAndValidation();
    }

    public LocalizationService Loc => LocalizationService.Current;
    public event EventHandler<object?>? RequestClose;
    public void Close() => RequestClose?.Invoke(this, null);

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
    [ObservableProperty] private string? _regexTestStatus;
    [ObservableProperty] private bool _regexTestSucceeded;
    [ObservableProperty] private bool _isKnownBrowser;

    [ObservableProperty] private string _steamPreviewText = string.Empty;
    [ObservableProperty] private int _utf8ByteCount;
    [ObservableProperty] private int _graphemeCount;
    [ObservableProperty] private double _utf8Percent;
    [ObservableProperty] private bool _isOverByteLimit;
    [ObservableProperty] private bool _canSave;

    public string Utf8MeterLabel => Loc.Format("Rules.Utf8Meter", Utf8ByteCount, GraphemeCount);

    partial void OnPlatformChanged(PlatformKind value) => RecomputePreviewAndValidation();
    partial void OnTargetPlatformIdChanged(string value) => RecomputePreviewAndValidation();
    partial void OnDisplayTemplateChanged(string value) => RecomputePreviewAndValidation();
    partial void OnWindowTitleRegexChanged(string value) => RecomputePreviewAndValidation();
    partial void OnJvmMainTargetRegexChanged(string value) => RecomputePreviewAndValidation();
    partial void OnAllowRawWindowTitleChanged(bool value) => RecomputePreviewAndValidation();
    partial void OnSampleWindowTitleChanged(string value) => RecomputePreviewAndValidation();

    [RelayCommand]
    private void SelectGameTier() => IsNonSteamGameTier = true;

    [RelayCommand]
    private void SelectAppTier() => IsNonSteamGameTier = false;

    [RelayCommand]
    private void SaveRule()
    {
        RecomputePreviewAndValidation();
        if (!CanSave)
            return;

        string normalizedId = TargetPlatformId.Trim().ToLowerInvariant();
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
            DisplayTemplate: DisplayTemplate.Trim(),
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
        RegexTestStatus = null;
        RegexTestSucceeded = false;

        string normalizedId = TargetPlatformId.Trim().ToLowerInvariant();
        IsKnownBrowser = KnownBrowserExecutables.Contains(normalizedId);

        if (string.IsNullOrWhiteSpace(normalizedId))
        {
            ValidationError = Loc["Rules.Field.TargetId"];
        }
        else if (HardSensitiveDenylist.IsBlockedApp(Platform, normalizedId))
        {
            ValidationError = Loc["Rules.HardDeniedTooltip"];
        }

        string[]? captures = null;
        if (!string.IsNullOrWhiteSpace(WindowTitleRegex))
        {
            var (compiled, err, msg) = RegexCompiler.TryCompile(WindowTitleRegex.Trim());
            if (compiled is null)
            {
                ValidationError ??= $"WindowTitleRegex: {err} — {msg}";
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
                        ? $"Timed out ({SafeRegexCompiler.MatchTimeout.TotalMilliseconds:F0}ms limit)"
                        : Loc["Rules.RegexNotMatched"];
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(JvmMainTargetRegex))
        {
            var (compiledJvm, jvmErr, jvmMsg) = RegexCompiler.TryCompile(JvmMainTargetRegex.Trim());
            if (compiledJvm is null)
                ValidationError ??= $"JvmMainTargetRegex: {jvmErr} — {jvmMsg}";
        }

        string template = string.IsNullOrWhiteSpace(DisplayTemplate) ? normalizedId : DisplayTemplate.Trim();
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

public sealed partial class RulesViewModel : ObservableObject
{
    private readonly IAppController _controller;
    private readonly IPlatformUiHost _platformHost;
    private readonly UiToastService _toastService;
    private readonly UiDialogService _dialogService;
    private readonly Func<bool> _isCompactViewport;

    private AppConfig? _appConfig;
    private List<Rule> _allRules = [];
    private List<SelectableApp> _allApps = [];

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

        LocalizationService.Current.PropertyChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(LauncherFilteredSummary));
        };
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
        var editorVm = new RuleEditorViewModel(existing, _platformHost.PlatformKind, prefillPlatformId, prefillDisplay);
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
            _toastService.ShowSuccess(Loc["Common.Saved"]);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    private async Task ToggleRuleEnabledAsync(RuleListItemViewModel item, bool enabled)
    {
        await UpsertRuleAsync(item.Rule with { Enabled = enabled, UpdatedAtUtc = DateTimeOffset.UtcNow });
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
            _toastService.ShowInfo(Loc["Common.Delete"]);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    private void RebuildRuleList()
    {
        FilteredRules.Clear();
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
                selected => OpenRuleEditorAsync(null, selected.PlatformId, selected.DisplayName)));
        }

        FilteredLauncherCount = ignoredLaunchers;
    }
}
