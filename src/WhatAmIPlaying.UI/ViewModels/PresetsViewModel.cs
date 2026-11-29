namespace WhatAmIPlaying.UI.ViewModels;

using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Irihi.Avalonia.Shared.Contracts;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Rules;
using WhatAmIPlaying.UI.Localization;
using WhatAmIPlaying.UI.Services;
using WhatAmIPlaying.UI.Views;

public sealed partial class PresetOverrideViewModel : ObservableObject, IDialogContext, IDisposable
{
    public PresetOverrideViewModel(PresetRule preset, RuleOverride? existingOverride, string localizedDefaultName)
    {
        Preset = preset;
        LocalizedDefaultName = localizedDefaultName;
        TrackingModeOptions =
        [
            new LocalizedOption<TrackingMode>(TrackingMode.ProcessLifetime, "Tracking.ProcessLifetime"),
            new LocalizedOption<TrackingMode>(TrackingMode.ForegroundOnly, "Tracking.ForegroundOnly")
        ];

        _displayTemplateOverride = existingOverride?.DisplayTemplateOverride ?? string.Empty;
        _trackingMode = existingOverride?.TrackingModeOverride ?? preset.TrackingMode;
        _selectedTrackingModeOption = TrackingModeOptions.First(o => o.Value == _trackingMode);
        _enabled = existingOverride?.Enabled ?? true;
    }

    public void Dispose()
    {
        foreach (LocalizedOption<TrackingMode> option in TrackingModeOptions)
            option.Dispose();
    }

    public LocalizationService Loc => LocalizationService.Current;
    public PresetRule Preset { get; }
    public string LocalizedDefaultName { get; }
    public IReadOnlyList<LocalizedOption<TrackingMode>> TrackingModeOptions { get; }

    public event EventHandler<object?>? RequestClose;
    public void Close() => RequestClose?.Invoke(this, null);

    [ObservableProperty] private string _displayTemplateOverride;
    [ObservableProperty] private TrackingMode _trackingMode;
    [ObservableProperty] private LocalizedOption<TrackingMode> _selectedTrackingModeOption;
    [ObservableProperty] private bool _enabled;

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

    [RelayCommand]
    private void SaveOverride()
    {
        string? customTemplate = string.IsNullOrWhiteSpace(DisplayTemplateOverride) ? null : DisplayTemplateOverride.Trim();
        TrackingMode? trackingOverride = TrackingMode == Preset.TrackingMode ? null : TrackingMode;

        var ov = new RuleOverride(
            PresetId: Preset.PresetId,
            Enabled: Enabled,
            DisplayTemplateOverride: customTemplate,
            TrackingModeOverride: trackingOverride,
            UpdatedAtUtc: DateTimeOffset.UtcNow);

        RequestClose?.Invoke(this, ov);
    }

    [RelayCommand]
    private void Cancel() => Close();
}

public sealed partial class PresetCategorySwitchViewModel : ObservableObject, IDisposable
{
    private readonly Func<PresetCategorySwitchViewModel, bool, Task> _onToggle;
    private readonly Action<string> _onSelectCategory;
    private readonly PropertyChangedEventHandler _locChangedHandler;

    private bool _committedEnabled;
    private bool _suppressToggleCallback;
    private bool _locSubscribed;

    public PresetCategorySwitchViewModel(
        string categoryKey,
        int totalCount,
        int activeCount,
        bool isEnabled,
        Func<PresetCategorySwitchViewModel, bool, Task> onToggle,
        Action<string> onSelectCategory)
    {
        CategoryKey = PresetCategories.Normalize(categoryKey);
        _totalCount = totalCount;
        _activeCount = activeCount;
        _isEnabled = isEnabled;
        _committedEnabled = isEnabled;
        _onToggle = onToggle;
        _onSelectCategory = onSelectCategory;

        _locChangedHandler = (_, _) => OnPropertyChanged(nameof(CategoryLabel));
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
    public string CategoryKey { get; }
    public string CategoryLabel => Loc.GetCategoryLabel(CategoryKey);
    public bool IsAnimeGameCategory => string.Equals(CategoryKey, PresetCategories.AnimeGame, StringComparison.OrdinalIgnoreCase);
    internal bool CommittedEnabled => _committedEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountBadgeText))]
    private int _totalCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountBadgeText))]
    private int _activeCount;

    public string CountBadgeText => $"{ActiveCount} / {TotalCount}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDisabled))]
    private bool _isEnabled;

    public bool IsDisabled => !IsEnabled;

    partial void OnIsEnabledChanged(bool value)
    {
        if (_suppressToggleCallback)
            return;

        if (value != _committedEnabled)
            _ = _onToggle(this, value);
    }

    public void ApplyStateInPlace(bool isEnabled, int activeCount, int totalCount)
    {
        _committedEnabled = isEnabled;
        TotalCount = totalCount;
        ActiveCount = activeCount;

        _suppressToggleCallback = true;
        try
        {
            IsEnabled = isEnabled;
        }
        finally
        {
            _suppressToggleCallback = false;
        }
    }

    public void RevertEnabled(bool previousEnabled)
    {
        _committedEnabled = previousEnabled;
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
    private void SelectCategory() => _onSelectCategory(CategoryKey);
}

public sealed partial class PresetItemViewModel : ObservableObject, IDisposable
{
    private readonly Func<PresetItemViewModel, bool, Task> _onToggle;
    private readonly Func<PresetItemViewModel, Task> _onCustomize;
    private readonly Func<PresetItemViewModel, Task> _onReset;
    private readonly PropertyChangedEventHandler _locChangedHandler;

    private RuleOverride? _override;
    private bool _suppressToggleCallback;
    private bool _locSubscribed;

    public PresetItemViewModel(
        PresetRule preset,
        RuleOverride? currentOverride,
        string broadcastLanguage,
        bool isDetectedOnDevice,
        bool isCategoryEnabled,
        Func<PresetItemViewModel, bool, Task> onToggle,
        Func<PresetItemViewModel, Task> onCustomize,
        Func<PresetItemViewModel, Task> onReset)
    {
        Preset = preset;
        _override = currentOverride;
        LocalizedDefaultName = preset.ResolveLocalizedName(broadcastLanguage);
        IsDetectedOnDevice = isDetectedOnDevice;
        _isCategoryEnabled = isCategoryEnabled;
        _isEnabled = currentOverride?.Enabled ?? true;
        _onToggle = onToggle;
        _onCustomize = onCustomize;
        _onReset = onReset;

        _locChangedHandler = (_, _) =>
        {
            OnPropertyChanged(nameof(CategoryLabel));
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
    public PresetRule Preset { get; }
    public RuleOverride? Override => _override;
    public string LocalizedDefaultName { get; }
    public string EffectiveDisplayName => !string.IsNullOrWhiteSpace(_override?.DisplayTemplateOverride)
        ? _override.DisplayTemplateOverride
        : LocalizedDefaultName;
    public string TargetPlatformId => Preset.TargetPlatformId;
    public PlatformKind Platform => Preset.Platform;
    public string PlatformLabel => Preset.Platform switch
    {
        PlatformKind.Windows => Loc["Common.Windows"],
        PlatformKind.Android => Loc["Common.Android"],
        _ => Loc["Common.All"]
    };
    public string Category => Preset.Category;
    public string CategoryLabel => Loc.GetCategoryLabel(Preset.Category);
    public bool IsAnimeGameCategory => string.Equals(Preset.Category, PresetCategories.AnimeGame, StringComparison.OrdinalIgnoreCase);
    public bool IsDetectedOnDevice { get; }
    public bool HasOverride => _override is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCategoryDisabled))]
    [NotifyPropertyChangedFor(nameof(CardOpacity))]
    private bool _isCategoryEnabled;

    public bool IsCategoryDisabled => !IsCategoryEnabled;
    public double CardOpacity => IsCategoryEnabled ? 1.0 : 0.62;

    [ObservableProperty]
    private bool _isEnabled;

    partial void OnIsEnabledChanged(bool value)
    {
        if (_suppressToggleCallback)
            return;

        bool previous = _override?.Enabled ?? true;
        if (value != previous)
            _ = _onToggle(this, value);
    }

    public void ApplyCategoryEnabledInPlace(bool isCategoryEnabled)
    {
        if (IsCategoryEnabled == isCategoryEnabled)
            return;

        IsCategoryEnabled = isCategoryEnabled;
    }

    public void ApplyOverrideInPlace(RuleOverride? nextOverride)
    {
        _override = nextOverride;
        _suppressToggleCallback = true;
        try
        {
            IsEnabled = nextOverride?.Enabled ?? true;
        }
        finally
        {
            _suppressToggleCallback = false;
        }

        OnPropertyChanged(nameof(Override));
        OnPropertyChanged(nameof(EffectiveDisplayName));
        OnPropertyChanged(nameof(HasOverride));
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
    private Task CustomizeAsync() => _onCustomize(this);

    [RelayCommand]
    private Task ResetAsync() => _onReset(this);
}

public sealed partial class PresetsViewModel : ObservableObject, IDisposable
{
    private readonly IAppController _controller;
    private readonly UiToastService _toastService;
    private readonly UiDialogService _dialogService;
    private readonly Func<bool> _isCompactViewport;
    private readonly PropertyChangedEventHandler _locChangedHandler;

    private AppConfig? _appConfig;
    private List<PresetRule> _allPresets = [];
    private HashSet<string> _detectedAppIds = new(StringComparer.OrdinalIgnoreCase);
    private bool _locSubscribed;

    public PresetsViewModel(
        IAppController controller,
        UiToastService toastService,
        UiDialogService dialogService,
        Func<bool> isCompactViewport)
    {
        _controller = controller;
        _toastService = toastService;
        _dialogService = dialogService;
        _isCompactViewport = isCompactViewport;

        foreach (string category in PresetCategories.OrderedAll)
        {
            CategorySwitches.Add(new PresetCategorySwitchViewModel(
                categoryKey: category,
                totalCount: 0,
                activeCount: 0,
                isEnabled: true,
                onToggle: ToggleCategoryAsync,
                onSelectCategory: SelectCategory));
        }

        _locChangedHandler = (_, _) =>
        {
            OnPropertyChanged(nameof(SelectedCategoryLabel));
            OnPropertyChanged(nameof(CategorySwitchesSummaryText));
            OnPropertyChanged(nameof(SelectedCategoryMasterToggleText));
            OnPropertyChanged(nameof(SelectedCategoryDisabledBannerText));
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

        foreach (PresetCategorySwitchViewModel sw in CategorySwitches)
            sw.AttachLocalization();

        foreach (PresetItemViewModel item in FilteredPresets)
            item.AttachLocalization();
    }

    public void DetachLocalization()
    {
        if (_locSubscribed)
        {
            LocalizationService.Current.PropertyChanged -= _locChangedHandler;
            _locSubscribed = false;
        }

        foreach (PresetCategorySwitchViewModel sw in CategorySwitches)
            sw.DetachLocalization();

        foreach (PresetItemViewModel item in FilteredPresets)
            item.DetachLocalization();
    }

    public void Dispose()
    {
        DetachLocalization();
        ClearFilteredPresets();
        ClearCategorySwitches();
    }

    public LocalizationService Loc => LocalizationService.Current;

    public ObservableCollection<PresetCategorySwitchViewModel> CategorySwitches { get; } = [];
    public ObservableCollection<PresetItemViewModel> FilteredPresets { get; } = [];

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _selectedCategory = "all";
    [ObservableProperty] private string _selectedPlatformFilter = "all";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private int _totalPresetCount;
    [ObservableProperty] private int _visiblePresetCount;

    public bool IsCategoryAll => SelectedCategory == "all";
    public bool IsCategoryAnimeGame => SelectedCategory == PresetCategories.AnimeGame;
    public bool IsCategoryGame => SelectedCategory == PresetCategories.Game;
    public bool IsCategoryEmulator => SelectedCategory == PresetCategories.Emulator;
    public bool IsCategoryCreative => SelectedCategory == PresetCategories.Creative;
    public bool IsCategoryDev => SelectedCategory == PresetCategories.Dev;

    public bool IsPlatformAll => SelectedPlatformFilter == "all";
    public bool IsPlatformWindows => SelectedPlatformFilter == "windows";
    public bool IsPlatformAndroid => SelectedPlatformFilter == "android";
    public bool HasActiveCategoryFilter => SelectedCategory != "all";
    public string SelectedCategoryLabel => Loc.GetCategoryLabel(SelectedCategory);

    public int TotalCategoryCount => CategorySwitches.Count;
    public int EnabledCategoryCount => CategorySwitches.Count(sw => sw.IsEnabled);
    public bool HasDisabledCategories => EnabledCategoryCount < TotalCategoryCount;
    public string CategorySwitchesSummaryText => Loc.Format("Presets.CategorySwitchesSummary", EnabledCategoryCount, TotalCategoryCount);

    public PresetCategorySwitchViewModel? SelectedCategorySwitch => HasActiveCategoryFilter
        ? CategorySwitches.FirstOrDefault(sw => string.Equals(sw.CategoryKey, SelectedCategory, StringComparison.OrdinalIgnoreCase))
        : null;

    public string SelectedCategoryCountBadgeText => SelectedCategorySwitch?.CountBadgeText ?? string.Empty;

    public bool SelectedCategoryIsEnabled
    {
        get => SelectedCategorySwitch?.IsEnabled ?? false;
        set
        {
            if (SelectedCategorySwitch is { } sw && sw.IsEnabled != value)
                sw.IsEnabled = value;
        }
    }

    public bool IsSelectedCategoryDisabled => SelectedCategorySwitch is { IsEnabled: false };

    public string SelectedCategoryMasterToggleText => HasActiveCategoryFilter
        ? Loc.Format("Presets.CategoryMasterToggle", SelectedCategoryLabel)
        : string.Empty;

    public string SelectedCategoryDisabledBannerText => HasActiveCategoryFilter
        ? Loc.Format("Presets.CategoryDisabledBanner", SelectedCategoryLabel)
        : string.Empty;

    public int SelectedPlatformIndex
    {
        get => SelectedPlatformFilter switch
        {
            "windows" => 1,
            "android" => 2,
            _ => 0
        };
        set => SelectedPlatformFilter = value switch
        {
            1 => "windows",
            2 => "android",
            _ => "all"
        };
    }

    partial void OnSearchTextChanged(string value) => RebuildList();

    partial void OnSelectedCategoryChanged(string value)
    {
        OnPropertyChanged(nameof(IsCategoryAll));
        OnPropertyChanged(nameof(IsCategoryAnimeGame));
        OnPropertyChanged(nameof(IsCategoryGame));
        OnPropertyChanged(nameof(IsCategoryEmulator));
        OnPropertyChanged(nameof(IsCategoryCreative));
        OnPropertyChanged(nameof(IsCategoryDev));
        OnPropertyChanged(nameof(HasActiveCategoryFilter));
        OnPropertyChanged(nameof(SelectedCategoryLabel));
        RaiseSelectedCategorySwitchChanged();
        RebuildList();
    }

    partial void OnSelectedPlatformFilterChanged(string value)
    {
        OnPropertyChanged(nameof(IsPlatformAll));
        OnPropertyChanged(nameof(IsPlatformWindows));
        OnPropertyChanged(nameof(IsPlatformAndroid));
        OnPropertyChanged(nameof(SelectedPlatformIndex));
        RebuildList();
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        IsLoading = true;
        try
        {
            _appConfig = await _controller.GetAppConfigAsync(ct);
            IReadOnlyList<PresetRule> presets = await _controller.ListBuiltInPresetsAsync(ct);
            _allPresets = presets.ToList();
            TotalPresetCount = _allPresets.Count;

            IReadOnlyList<SelectableApp> apps = await _controller.ListSelectableAppsAsync(ct);
            _detectedAppIds = new HashSet<string>(apps.Select(a => a.PlatformId), StringComparer.OrdinalIgnoreCase);

            RefreshCategorySwitchesInPlace();
            RebuildList();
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

    [RelayCommand] private void FilterCategoryAll() => SelectedCategory = "all";
    [RelayCommand] private void FilterCategoryAnimeGame() => SelectedCategory = PresetCategories.AnimeGame;
    [RelayCommand] private void FilterCategoryGame() => SelectedCategory = PresetCategories.Game;
    [RelayCommand] private void FilterCategoryEmulator() => SelectedCategory = PresetCategories.Emulator;
    [RelayCommand] private void FilterCategoryCreative() => SelectedCategory = PresetCategories.Creative;
    [RelayCommand] private void FilterCategoryDev() => SelectedCategory = PresetCategories.Dev;

    [RelayCommand] private void FilterPlatformAll() => SelectedPlatformFilter = "all";
    [RelayCommand] private void FilterPlatformWindows() => SelectedPlatformFilter = "windows";
    [RelayCommand] private void FilterPlatformAndroid() => SelectedPlatformFilter = "android";

    public async Task ToggleCategoryAsync(PresetCategorySwitchViewModel switchVm, bool enabled)
    {
        bool previousEnabled = switchVm.CommittedEnabled;
        string normalizedCategory = PresetCategories.Normalize(switchVm.CategoryKey);
        if (normalizedCategory.Length == 0)
            return;

        try
        {
            AppConfig config = _appConfig ?? await _controller.GetAppConfigAsync(CancellationToken.None);
            var disabledSet = new HashSet<string>(
                PresetCategories.NormalizeCategoryList(config.DisabledPresetCategories),
                StringComparer.Ordinal);

            if (enabled)
                disabledSet.Remove(normalizedCategory);
            else
                disabledSet.Add(normalizedCategory);

            IReadOnlyList<string> nextDisabled = PresetCategories.NormalizeCategoryList(disabledSet.ToList());
            AppConfig updated = config with
            {
                DisabledPresetCategories = nextDisabled,
                LastModifiedUtc = DateTimeOffset.UtcNow
            };

            await _controller.SaveAppConfigAsync(updated, CancellationToken.None);
            _appConfig = updated;

            RefreshCategorySwitchesInPlace();
            foreach (PresetItemViewModel item in FilteredPresets)
            {
                if (string.Equals(PresetCategories.Normalize(item.Category), normalizedCategory, StringComparison.Ordinal))
                    item.ApplyCategoryEnabledInPlace(enabled);
            }

            string label = switchVm.CategoryLabel;
            if (enabled)
                _toastService.ShowSuccess(Loc.Format("Presets.CategoryToggledOn", label));
            else
                _toastService.ShowInfo(Loc.Format("Presets.CategoryToggledOff", label));
        }
        catch (Exception ex)
        {
            switchVm.RevertEnabled(previousEnabled);
            RaiseCategorySwitchSummaryChanged();
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    private void SelectCategory(string categoryKey)
    {
        string normalized = PresetCategories.Normalize(categoryKey);
        SelectedCategory = PresetCategories.IsKnown(normalized) ? normalized : "all";
    }

    private async Task TogglePresetAsync(PresetItemViewModel item, bool enabled)
    {
        bool previousEnabled = item.Override?.Enabled ?? true;
        RuleOverride candidate = item.Override is not null
            ? item.Override with { Enabled = enabled, UpdatedAtUtc = DateTimeOffset.UtcNow }
            : new RuleOverride(item.Preset.PresetId, enabled, null, null, DateTimeOffset.UtcNow);

        bool saved = await SaveOverrideCoreAsync(candidate, item);
        if (!saved)
            item.RevertEnabled(previousEnabled);
    }

    private async Task CustomizePresetAsync(PresetItemViewModel item)
    {
        using var vm = new PresetOverrideViewModel(item.Preset, item.Override, item.LocalizedDefaultName);
        RuleOverride? result = await _dialogService.ShowDrawerAsync<RuleOverride?>(
            new PresetOverrideDrawerView(),
            vm,
            title: Loc["Presets.OverrideDrawerTitle"],
            isCompactViewport: _isCompactViewport());

        if (result is not null)
            await SaveOverrideCoreAsync(result, item);
    }

    private async Task ResetPresetOverrideAsync(PresetItemViewModel item)
    {
        try
        {
            AppConfig config = _appConfig ?? await _controller.GetAppConfigAsync(CancellationToken.None);
            var list = config.PresetOverrides.Where(o => o.PresetId != item.Preset.PresetId).ToList();
            AppConfig updated = config with
            {
                PresetOverrides = list,
                LastModifiedUtc = DateTimeOffset.UtcNow
            };
            await _controller.SaveAppConfigAsync(updated, CancellationToken.None);
            _appConfig = updated;
            item.ApplyOverrideInPlace(null);
            RefreshCategorySwitchesInPlace();
            _toastService.ShowInfo(Loc["Presets.ResetOverride"]);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    private static bool IsNoOpOverride(RuleOverride ov)
        => ov.Enabled != false
           && string.IsNullOrWhiteSpace(ov.DisplayTemplateOverride)
           && ov.TrackingModeOverride is null;

    private async Task<bool> SaveOverrideCoreAsync(RuleOverride ov, PresetItemViewModel? itemToUpdateInPlace)
    {
        try
        {
            AppConfig config = _appConfig ?? await _controller.GetAppConfigAsync(CancellationToken.None);
            var list = config.PresetOverrides.Where(o => o.PresetId != ov.PresetId).ToList();
            RuleOverride? storedOverride = null;

            // Remove empty no-op overrides when preset returns to default enabled state with no template/tracking override
            if (!IsNoOpOverride(ov))
            {
                list.Add(ov);
                storedOverride = ov;
            }

            AppConfig updated = config with
            {
                PresetOverrides = list,
                LastModifiedUtc = DateTimeOffset.UtcNow
            };
            await _controller.SaveAppConfigAsync(updated, CancellationToken.None);
            _appConfig = updated;

            if (itemToUpdateInPlace is not null)
                itemToUpdateInPlace.ApplyOverrideInPlace(storedOverride);
            else
                RebuildList();

            RefreshCategorySwitchesInPlace();
            _toastService.ShowSuccess(Loc["Common.Saved"]);
            return true;
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
            return false;
        }
    }

    private void RefreshCategorySwitchesInPlace()
    {
        var overrideEnabled = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (_appConfig is not null)
        {
            foreach (RuleOverride ov in _appConfig.PresetOverrides)
                overrideEnabled[ov.PresetId] = ov.Enabled ?? true;
        }

        var totals = new Dictionary<string, int>(StringComparer.Ordinal);
        var enabledCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (PresetRule preset in _allPresets)
        {
            string cat = PresetCategories.Normalize(preset.Category);
            if (cat.Length == 0)
                continue;

            totals[cat] = totals.GetValueOrDefault(cat, 0) + 1;
            bool isPresetEnabled = !overrideEnabled.TryGetValue(preset.PresetId, out bool ovEnabled) || ovEnabled;
            if (isPresetEnabled)
                enabledCounts[cat] = enabledCounts.GetValueOrDefault(cat, 0) + 1;
        }

        foreach (PresetCategorySwitchViewModel sw in CategorySwitches)
        {
            bool categoryEnabled = _appConfig is null || !_appConfig.IsPresetCategoryDisabled(sw.CategoryKey);
            int total = totals.GetValueOrDefault(sw.CategoryKey, 0);
            int active = categoryEnabled ? enabledCounts.GetValueOrDefault(sw.CategoryKey, 0) : 0;
            sw.ApplyStateInPlace(categoryEnabled, active, total);
        }

        RaiseCategorySwitchSummaryChanged();
    }

    private void RaiseCategorySwitchSummaryChanged()
    {
        OnPropertyChanged(nameof(EnabledCategoryCount));
        OnPropertyChanged(nameof(TotalCategoryCount));
        OnPropertyChanged(nameof(CategorySwitchesSummaryText));
        OnPropertyChanged(nameof(HasDisabledCategories));
        RaiseSelectedCategorySwitchChanged();
    }

    private void RaiseSelectedCategorySwitchChanged()
    {
        OnPropertyChanged(nameof(SelectedCategorySwitch));
        OnPropertyChanged(nameof(SelectedCategoryCountBadgeText));
        OnPropertyChanged(nameof(SelectedCategoryIsEnabled));
        OnPropertyChanged(nameof(IsSelectedCategoryDisabled));
        OnPropertyChanged(nameof(SelectedCategoryMasterToggleText));
        OnPropertyChanged(nameof(SelectedCategoryDisabledBannerText));
    }

    private void ClearCategorySwitches()
    {
        foreach (PresetCategorySwitchViewModel sw in CategorySwitches)
            sw.Dispose();
        CategorySwitches.Clear();
    }

    private void ClearFilteredPresets()
    {
        foreach (PresetItemViewModel item in FilteredPresets)
            item.Dispose();
        FilteredPresets.Clear();
    }

    private void RebuildList()
    {
        ClearFilteredPresets();
        if (_allPresets.Count == 0)
        {
            VisiblePresetCount = 0;
            return;
        }

        string lang = _appConfig?.BroadcastLanguage ?? Loc.CurrentLanguage;
        var overrideMap = new Dictionary<string, RuleOverride>(StringComparer.Ordinal);
        if (_appConfig is not null)
        {
            foreach (RuleOverride ov in _appConfig.PresetOverrides)
                overrideMap[ov.PresetId] = ov;
        }

        string query = SearchText.Trim();
        foreach (PresetRule preset in _allPresets)
        {
            if (SelectedCategory != "all" && !string.Equals(preset.Category, SelectedCategory, StringComparison.OrdinalIgnoreCase))
                continue;

            if (SelectedPlatformFilter == "windows" && preset.Platform != PlatformKind.Windows)
                continue;
            if (SelectedPlatformFilter == "android" && preset.Platform != PlatformKind.Android)
                continue;

            string localized = preset.ResolveLocalizedName(lang);
            overrideMap.TryGetValue(preset.PresetId, out RuleOverride? ov);

            if (query.Length > 0)
            {
                bool matches = localized.Contains(query, StringComparison.OrdinalIgnoreCase)
                               || preset.TargetPlatformId.Contains(query, StringComparison.OrdinalIgnoreCase)
                               || preset.PresetId.Contains(query, StringComparison.OrdinalIgnoreCase)
                               || preset.DisplayNameI18n.Values.Any(v => v.Contains(query, StringComparison.OrdinalIgnoreCase))
                               || (ov?.DisplayTemplateOverride?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
                if (!matches)
                    continue;
            }

            bool isCategoryEnabled = _appConfig is null || !_appConfig.IsPresetCategoryDisabled(preset.Category);
            var itemVm = new PresetItemViewModel(
                preset,
                ov,
                lang,
                _detectedAppIds.Contains(preset.TargetPlatformId),
                isCategoryEnabled,
                TogglePresetAsync,
                CustomizePresetAsync,
                ResetPresetOverrideAsync);

            if (!_locSubscribed)
                itemVm.DetachLocalization();

            FilteredPresets.Add(itemVm);
        }

        VisiblePresetCount = FilteredPresets.Count;
    }
}
