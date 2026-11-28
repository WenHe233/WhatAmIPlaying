namespace WhatAmIPlaying.UI.ViewModels;

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Irihi.Avalonia.Shared.Contracts;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.UI.Localization;
using WhatAmIPlaying.UI.Services;
using WhatAmIPlaying.UI.Views;

public sealed partial class PresetOverrideViewModel : ObservableObject, IDialogContext
{
    public PresetOverrideViewModel(PresetRule preset, RuleOverride? existingOverride, string localizedDefaultName)
    {
        Preset = preset;
        LocalizedDefaultName = localizedDefaultName;
        _displayTemplateOverride = existingOverride?.DisplayTemplateOverride ?? string.Empty;
        _trackingMode = existingOverride?.TrackingModeOverride ?? preset.TrackingMode;
        _enabled = existingOverride?.Enabled ?? true;
    }

    public LocalizationService Loc => LocalizationService.Current;
    public PresetRule Preset { get; }
    public string LocalizedDefaultName { get; }

    public event EventHandler<object?>? RequestClose;
    public void Close() => RequestClose?.Invoke(this, null);

    [ObservableProperty] private string _displayTemplateOverride;
    [ObservableProperty] private TrackingMode _trackingMode;
    [ObservableProperty] private bool _enabled;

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

public sealed partial class PresetItemViewModel : ObservableObject
{
    private readonly Func<PresetItemViewModel, bool, Task> _onToggle;
    private readonly Func<PresetItemViewModel, Task> _onCustomize;
    private readonly Func<PresetItemViewModel, Task> _onReset;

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
        Override = currentOverride;
        LocalizedDefaultName = preset.ResolveLocalizedName(broadcastLanguage);
        EffectiveDisplayName = !string.IsNullOrWhiteSpace(currentOverride?.DisplayTemplateOverride)
            ? currentOverride.DisplayTemplateOverride
            : LocalizedDefaultName;
        IsDetectedOnDevice = isDetectedOnDevice;
        HasOverride = currentOverride is not null;
        _isEnabled = currentOverride?.Enabled ?? true;
        _onToggle = onToggle;
        _onCustomize = onCustomize;
        _onReset = onReset;
    }

    public LocalizationService Loc => LocalizationService.Current;
    public PresetRule Preset { get; }
    public RuleOverride? Override { get; }
    public string LocalizedDefaultName { get; }
    public string EffectiveDisplayName { get; }
    public string TargetPlatformId => Preset.TargetPlatformId;
    public PlatformKind Platform => Preset.Platform;
    public string Category => Preset.Category;
    public bool IsDetectedOnDevice { get; }
    public bool HasOverride { get; }

    [ObservableProperty]
    private bool _isEnabled;

    partial void OnIsEnabledChanged(bool value)
    {
        bool previous = Override?.Enabled ?? true;
        if (value != previous)
            _ = _onToggle(this, value);
    }

    [RelayCommand]
    private Task CustomizeAsync() => _onCustomize(this);

    [RelayCommand]
    private Task ResetAsync() => _onReset(this);
}

public sealed partial class PresetsViewModel : ObservableObject
{
    private readonly IAppController _controller;
    private readonly UiToastService _toastService;
    private readonly UiDialogService _dialogService;
    private readonly Func<bool> _isCompactViewport;

    private AppConfig? _appConfig;
    private List<PresetRule> _allPresets = [];
    private HashSet<string> _detectedAppIds = new(StringComparer.OrdinalIgnoreCase);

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

    partial void OnSearchTextChanged(string value) => RebuildList();

    partial void OnSelectedCategoryChanged(string value)
    {
        OnPropertyChanged(nameof(IsCategoryAll));
        OnPropertyChanged(nameof(IsCategoryGame));
        OnPropertyChanged(nameof(IsCategoryEmulator));
        OnPropertyChanged(nameof(IsCategoryCreative));
        OnPropertyChanged(nameof(IsCategoryDev));
        OnPropertyChanged(nameof(HasActiveCategoryFilter));
        RebuildList();
    }

    partial void OnSelectedPlatformFilterChanged(string value)
    {
        OnPropertyChanged(nameof(IsPlatformAll));
        OnPropertyChanged(nameof(IsPlatformWindows));
        OnPropertyChanged(nameof(IsPlatformAndroid));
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
        RuleOverride updated = item.Override is not null
            ? item.Override with { Enabled = enabled, UpdatedAtUtc = DateTimeOffset.UtcNow }
            : new RuleOverride(item.Preset.PresetId, enabled, null, null, DateTimeOffset.UtcNow);

        await SaveOverrideAsync(updated);
    }

    private async Task CustomizePresetAsync(PresetItemViewModel item)
    {
        var vm = new PresetOverrideViewModel(item.Preset, item.Override, item.LocalizedDefaultName);
        RuleOverride? result = await _dialogService.ShowDrawerAsync<RuleOverride?>(
            new PresetOverrideDrawerView(),
            vm,
            title: Loc["Presets.OverrideDrawerTitle"],
            isCompactViewport: _isCompactViewport());

        if (result is not null)
            await SaveOverrideAsync(result);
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
            RebuildList();
            _toastService.ShowInfo(Loc["Presets.ResetOverride"]);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    private async Task SaveOverrideAsync(RuleOverride ov)
    {
        try
        {
            AppConfig config = _appConfig ?? await _controller.GetAppConfigAsync(CancellationToken.None);
            var list = config.PresetOverrides.Where(o => o.PresetId != ov.PresetId).ToList();
            list.Add(ov);

            AppConfig updated = config with
            {
                PresetOverrides = list,
                LastModifiedUtc = DateTimeOffset.UtcNow
            };
            await _controller.SaveAppConfigAsync(updated, CancellationToken.None);
            _appConfig = updated;
            RebuildList();
            _toastService.ShowSuccess(Loc["Common.Saved"]);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    private void RebuildList()
    {
        FilteredPresets.Clear();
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
