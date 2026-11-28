namespace WhatAmIPlaying.UI.ViewModels;

using CommunityToolkit.Mvvm.ComponentModel;
using WhatAmIPlaying.UI.Localization;

public enum NavPageId
{
    Dashboard = 0,
    LiveInspector = 1,
    Rules = 2,
    Presets = 3,
    MusicSync = 4,
    SyncBackup = 5,
    SettingsDiagnostics = 6
}

public sealed partial class NavItemModel : ObservableObject
{
    public NavItemModel(NavPageId id, string labelKey, string iconKey)
    {
        Id = id;
        LabelKey = labelKey;
        IconKey = iconKey;
        LocalizationService.Current.PropertyChanged += (_, _) => OnPropertyChanged(nameof(Label));
    }

    public NavPageId Id { get; }
    public string LabelKey { get; }
    public string IconKey { get; }
    public string Label => LocalizationService.Current[LabelKey];
}
