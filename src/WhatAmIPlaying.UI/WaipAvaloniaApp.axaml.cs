namespace WhatAmIPlaying.UI;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.UI.Localization;
using WhatAmIPlaying.UI.Services;
using WhatAmIPlaying.UI.Styles;
using WhatAmIPlaying.UI.ViewModels;
using WhatAmIPlaying.UI.Views;

/// <summary>
/// Shared Avalonia 11.3.22 Application supporting both Windows Desktop Window and Android ISingleViewApplicationLifetime.
/// </summary>
public partial class WaipAvaloniaApp : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    /// <summary>
    /// Creates a fresh detach-safe root UserControl (MainShellView) bound to the given IAppController.
    /// Compatible with Windows Desktop Window.Content and Android MainActivity.OnCreate singleView.MainView.
    /// </summary>
    public static Control CreateRootView(IAppController controller, IPlatformUiHost? platformHost = null)
    {
        ArgumentNullException.ThrowIfNull(controller);

        IPlatformUiHost host = platformHost ?? NullPlatformUiHost.Instance;
        var toastService = new UiToastService();
        var dialogService = new UiDialogService();
        var shellVm = new MainShellViewModel(controller, host, toastService, dialogService);
        var shellView = new MainShellView
        {
            DataContext = shellVm
        };

        if (host.PlatformKind == PlatformKind.Android)
        {
            shellView.Styles.Add(AndroidTouchOverrides.Create());
        }

        return shellView;
    }

    public static void ApplyLanguage(string? languageCode)
        => LocalizationService.Current.SetLanguage(languageCode);

    public static void ApplyTheme(string? themeName)
    {
        ThemeVariant variant = LocalDeviceConfig.NormalizeUiTheme(themeName) switch
        {
            "Light" => ThemeVariant.Light,
            "Dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
        ApplyThemeVariant(variant);
    }

    public static void ApplyThemeVariant(ThemeVariant variant)
    {
        if (Current is { } app)
            app.RequestedThemeVariant = variant;
    }
}
