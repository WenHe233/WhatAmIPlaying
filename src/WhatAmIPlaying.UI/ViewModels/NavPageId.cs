namespace WhatAmIPlaying.UI.ViewModels;

using System.ComponentModel;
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

public sealed partial class NavItemModel : ObservableObject, IDisposable
{
    private readonly PropertyChangedEventHandler _locChangedHandler;
    private bool _locSubscribed;

    public NavItemModel(NavPageId id, string labelKey, string iconKey)
    {
        Id = id;
        LabelKey = labelKey;
        IconKey = iconKey;
        _locChangedHandler = (_, _) => OnPropertyChanged(nameof(Label));
        AttachLocalization();
    }

    public NavPageId Id { get; }
    public string LabelKey { get; }
    public string IconKey { get; }
    public string Label => LocalizationService.Current[LabelKey];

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
