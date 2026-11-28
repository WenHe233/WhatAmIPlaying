namespace WhatAmIPlaying.UI.Styles;

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Styling;
using Ursa.Controls;

/// <summary>
/// Pure C# AOT/trim-safe Android touch ergonomics overrides (zero StyleInclude/AvaloniaXamlLoader reflection, zero IL2026).
/// Raises interactive touch targets from Semi desktop defaults (32dp) to &gt;= 44–48dp per Android guidelines.
/// </summary>
public static class AndroidTouchOverrides
{
    public static Styles Create()
    {
        var styles = new Styles
        {
            MinHeightStyle<Button>(44.0),
            MinHeightStyle<ToggleButton>(44.0),
            MinHeightStyle<RadioButton>(44.0),
            MinHeightStyle<CheckBox>(44.0),
            MinHeightStyle<ToggleSwitch>(44.0),
            MinHeightStyle<TextBox>(44.0),
            MinHeightStyle<ComboBox>(44.0),
            MinHeightStyle<ListBoxItem>(48.0),
            MinHeightStyle<SelectionListItem>(48.0),
            MinHeightStyle<NumericIntUpDown>(44.0),
            MinHeightStyle<EnumSelector>(44.0)
        };
        return styles;
    }

    private static Style MinHeightStyle<TControl>(double minHeight) where TControl : Layoutable
    {
        var style = new Style(static x => x.OfType<TControl>());
        style.Setters.Add(new Setter(Layoutable.MinHeightProperty, minHeight));
        return style;
    }
}
