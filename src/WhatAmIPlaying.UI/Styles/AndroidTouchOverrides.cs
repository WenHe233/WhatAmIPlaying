namespace WhatAmIPlaying.UI.Styles;

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Styling;
using Ursa.Controls;

/// <summary>
/// Pure C# AOT/trim-safe Android touch ergonomics overrides (zero StyleInclude/AvaloniaXamlLoader reflection, zero IL2026).
/// Raises top-level interactive touch targets from Semi desktop defaults (32dp) to &gt;= 44dp per Android guidelines
/// while strictly excluding composite template-internal buttons (NumericIntUpDown RepeatButtons, TextBox Clear/RevealPassword,
/// ClosableTag close button), compact diagnostic log rows (WaipLogList), bottom tabs (52dp), and fixed compact icon buttons ([P1-10]).
/// </summary>
public static class AndroidTouchOverrides
{
    public const string CompactIconClass = "WaipCompactIcon";
    public const string BottomTabClass = "WaipBottomTab";
    public const string LogListClass = "WaipLogList";

    public static Styles Create()
    {
        var styles = new Styles
        {
            // Exact-type selectors (Is<T> rather than OfType<T>) so RepeatButton / ToggleButton subclasses are never hit
            BuildStyle(static x => x.Is<Button>()
                .Not(static n => n.Class(BottomTabClass))
                .Not(static n => n.Class(CompactIconClass)), 44.0),
            BuildStyle(static x => x.Is<IconButton>()
                .Not(static n => n.Class(CompactIconClass)), 44.0),
            BuildStyle(static x => x.Is<RadioButton>(), 44.0),
            BuildStyle(static x => x.Is<CheckBox>(), 44.0),
            BuildStyle(static x => x.Is<ToggleSwitch>(), 44.0),
            BuildStyle(static x => x.Is<TextBox>(), 44.0),
            BuildStyle(static x => x.Is<ComboBox>(), 44.0),
            BuildStyle(static x => x.Is<ComboBoxItem>(), 44.0),
            // Ursa NumericIntUpDown sets StyleKeyOverride => typeof(Ursa.Controls.NumericUpDown),
            // so Is<Ursa.Controls.NumericUpDown>() is required to match its StyleKey ([P1-5]).
            BuildStyle(static x => x.Is<Ursa.Controls.NumericUpDown>(), 44.0),

            // Explicit template-internal & compact-surface protections (ordered AFTER base rules so they always win)
            BuildStyle(static x => x.OfType<TextBox>().Template().OfType<Button>(), 0.0),
            BuildStyle(static x => x.OfType<TextBox>().Template().OfType<ToggleButton>(), 0.0),
            BuildStyle(static x => x.OfType<ClosableTag>().Template().OfType<Button>(), 0.0),
            BuildStyle(static x => x.OfType<Ursa.Controls.NumericUpDown>().Template().OfType<TextBox>(), 0.0),
            BuildStyle(static x => x.OfType<Ursa.Controls.NumericUpDown>().Template().OfType<ButtonSpinner>().Template().OfType<RepeatButton>(), 0.0),
            BuildStyle(static x => x.OfType<TagInput>().Template().OfType<TextBox>(), 0.0),
            BuildStyle(static x => x.OfType<ListBox>().Class(LogListClass).Descendant().OfType<ListBoxItem>(), 0.0)
        };
        return styles;
    }

    private static Style BuildStyle(Func<Selector?, Selector> selector, double minHeight)
    {
        var style = new Style(selector);
        style.Setters.Add(new Setter(Layoutable.MinHeightProperty, minHeight));
        return style;
    }
}
