namespace WhatAmIPlaying.UI.ViewModels;

using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Irihi.Avalonia.Shared.Contracts;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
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
        Func<PresetItemViewModel, bool, Task> onToggle,
        Func<PresetItemViewModel, Task> onCustomize,
        Func<PresetItemViewModel, Task> onReset)
    {
        Preset = preset;
        _override = currentOverride;
        LocalizedDefaultName = preset.ResolveLocalizedName(broadcastLanguage);
        IsDetectedOnDevice = isDetectedOnDevice;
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
    public bool IsDetectedOnDevice { get; }
    public bool HasOverride => _override is not null;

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

        _locChangedHandler = (_, _) => OnPropertyChanged(nameof(SelectedCategoryLabel));
        AttachLocalization();
    }

    public void AttachLocalization()
    {
        if (!_locSubscribed)
        {
            LocalizationService.Current.PropertyChanged += _locChangedHandler;
            _locSubscribed = true;
        }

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

        foreach (PresetItemViewModel item in FilteredPresets)
            item.DetachLocalization();
    }

    public void Dispose()
    {
        DetachLocalization();
        ClearFilteredPresets();
    }

    public LocalizationService Loc => LocalizationService.Current;

    public ObservableCollection<PresetItemViewModel> FilteredPresets { get; } = [];

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _selectedCategory = "all";
    [ObservableProperty] private string _selectedPlatformFilter = "all";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private int _totalPresetCount;
    [ObservableProperty] private int _visiblePresetCount;

    public bool IsCategoryAll => SelectedCategory == "all";
    public bool IsCategoryGame => SelectedCategory == "game";
    public bool IsCategoryEmulator => SelectedCategory == "emulator";
    public bool IsCategoryCreative => SelectedCategory == "creative";
    public bool IsCategoryDev => SelectedCategory == "dev";

    public bool IsPlatformAll => SelectedPlatformFilter == "all";
    public bool IsPlatformWindows => SelectedPlatformFilter == "windows";
    public bool IsPlatformAndroid => SelectedPlatformFilter == "android";
    public bool HasActiveCategoryFilter => SelectedCategory != "all";
    public string SelectedCategoryLabel => Loc.GetCategoryLabel(SelectedCategory);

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
        OnPropertyChanged(nameof(IsCategoryGame));
        OnPropertyChanged(nameof(IsCategoryEmulator));
        OnPropertyChanged(nameof(IsCategoryCreative));
        OnPropertyChanged(nameof(IsCategoryDev));
        OnPropertyChanged(nameof(HasActiveCategoryFilter));
        OnPropertyChanged(nameof(SelectedCategoryLabel));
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
    [RelayCommand] private void FilterCategoryGame() => SelectedCategory = "game";
    [RelayCommand] private void FilterCategoryEmulator() => SelectedCategory = "emulator";
    [RelayCommand] private void FilterCategoryCreative() => SelectedCategory = "creative";
    [RelayCommand] private void FilterCategoryDev() => SelectedCategory = "dev";

    [RelayCommand] private void FilterPlatformAll() => SelectedPlatformFilter = "all";
    [RelayCommand] private void FilterPlatformWindows() => SelectedPlatformFilter = "windows";
    [RelayCommand] private void FilterPlatformAndroid() => SelectedPlatformFilter = "android";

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

            _toastService.ShowSuccess(Loc["Common.Saved"]);
            return true;
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
            return false;
        }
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

            FilteredPresets.Add(new PresetItemViewModel(
                preset,
                ov,
                lang,
                _detectedAppIds.Contains(preset.TargetPlatformId),
                TogglePresetAsync,
                CustomizePresetAsync,
                ResetPresetOverrideAsync));
        }

        VisiblePresetCount = FilteredPresets.Count;
    }
}
