namespace WhatAmIPlaying.UI.ViewModels;

using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using WhatAmIPlaying.UI.Localization;

/// <summary>
/// NativeAOT-safe localized dropdown / segmented choice item that refreshes live on UiLanguage changes.
/// Replaces reflection-based u:EnumSelector across all forms and drawers.
/// </summary>
public abstract class LocalizedOption : ObservableObject, IDisposable
{
    private readonly string _labelKey;
    private readonly PropertyChangedEventHandler _locChangedHandler;
    private bool _locSubscribed;

    protected LocalizedOption(string labelKey)
    {
        _labelKey = labelKey;
        _locChangedHandler = (_, _) => OnPropertyChanged(nameof(Label));
        AttachLocalization();
    }

    public string Label => LocalizationService.Current[_labelKey];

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

    public override string ToString() => Label;
}

public sealed class LocalizedOption<TValue> : LocalizedOption
{
    public LocalizedOption(TValue value, string labelKey)
        : base(labelKey)
    {
        Value = value;
    }

    public TValue Value { get; }
}
