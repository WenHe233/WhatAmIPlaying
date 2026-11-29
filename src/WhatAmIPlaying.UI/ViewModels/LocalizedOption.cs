namespace WhatAmIPlaying.UI.ViewModels;

using CommunityToolkit.Mvvm.ComponentModel;
using WhatAmIPlaying.UI.Localization;

/// <summary>
/// NativeAOT-safe localized dropdown / segmented choice item that refreshes live on UiLanguage changes.
/// Replaces reflection-based u:EnumSelector across all forms and drawers.
/// </summary>
public abstract class LocalizedOption : ObservableObject
{
    private readonly string _labelKey;

    protected LocalizedOption(string labelKey)
    {
        _labelKey = labelKey;
        LocalizationService.Current.PropertyChanged += (_, _) => OnPropertyChanged(nameof(Label));
    }

    public string Label => LocalizationService.Current[_labelKey];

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
