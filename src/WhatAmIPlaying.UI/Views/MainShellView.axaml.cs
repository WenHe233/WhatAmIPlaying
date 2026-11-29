namespace WhatAmIPlaying.UI.Views;

using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Ursa.Controls.OverlayShared;
using WhatAmIPlaying.UI.ViewModels;

public partial class MainShellView : UserControl
{
    private const double CompactBreakpointWidth = 720.0;

    private TopLevel? _topLevel;
    private IInsetsManager? _insetsManager;
    private IInputPane? _inputPane;
    private MainShellViewModel? _boundVm;
    private IDisposable? _themeSyncSubscription;

    private Thickness _insetsSafeArea;
    private Thickness _extraSystemInsets;
    private Rect _imeOccludedRect;
    private bool _isImeOpen;

    // Cached strongly-typed views resolved via explicit switch (zero Activator.CreateInstance / reflection)
    private DashboardView? _dashboardView;
    private LiveInspectorView? _liveInspectorView;
    private RulesView? _rulesView;
    private PresetsView? _presetsView;
    private MusicSyncView? _musicSyncView;
    private SyncBackupView? _syncBackupView;
    private SettingsDiagnosticsView? _settingsDiagnosticsView;

    public MainShellView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Unified Android back navigation handler ([P1-3]):
    /// 1. Closes topmost open Ursa OverlayDialogHost modal/drawer.
    /// 2. Steps back inside Onboarding (Step 3 -> Step 2 -> Step 1).
    /// 3. Navigates back to Dashboard from any other main shell page.
    /// Returns false when on Onboarding Step 1 or Dashboard with no overlays so Android can background the app.
    /// </summary>
    public bool TryHandleBackNavigation()
    {
        if (TryCloseTopOverlayInHost())
            return true;

        return _boundVm?.TryHandleBackNavigation() ?? false;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _topLevel = TopLevel.GetTopLevel(this);
        ActualThemeVariantChanged += OnActualThemeVariantChanged;

        if (DataContext is MainShellViewModel vm)
        {
            _boundVm = vm;
            vm.ToastService.Attach(_topLevel);
            vm.PropertyChanged += OnViewModelPropertyChanged;
            vm.PlatformHost.ExtraSystemInsetsChanged += OnExtraSystemInsetsChanged;
            _extraSystemInsets = vm.PlatformHost.ExtraSystemInsets;
            UpdateCompactState(Bounds.Width);
            UpdateActivePageControl(vm);
            vm.Start();
        }

        if (_topLevel?.InsetsManager is { } insetsManager)
        {
            _insetsManager = insetsManager;
            insetsManager.SafeAreaChanged += OnSafeAreaChanged;
            _insetsSafeArea = insetsManager.SafeAreaPadding;
        }

        if (_topLevel is not null && Application.Current is { } app)
        {
            _themeSyncSubscription = BindApplicationThemeToTopLevel(app, _topLevel, SyncSystemBarTheme);
        }
        else
        {
            SyncSystemBarTheme();
        }

        if (_topLevel?.InputPane is { } inputPane)
        {
            _inputPane = inputPane;
            inputPane.StateChanged += OnInputPaneStateChanged;
            _isImeOpen = inputPane.State == InputPaneState.Open;
            _imeOccludedRect = _isImeOpen ? inputPane.OccludedRect : default;
        }

        ApplyEffectiveSafeArea();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnActualThemeVariantChanged;

        _themeSyncSubscription?.Dispose();
        _themeSyncSubscription = null;

        if (_inputPane is not null)
        {
            _inputPane.StateChanged -= OnInputPaneStateChanged;
            _inputPane = null;
        }

        if (_insetsManager is not null)
        {
            _insetsManager.SafeAreaChanged -= OnSafeAreaChanged;
            _insetsManager = null;
        }

        if (_boundVm is not null)
        {
            _boundVm.PlatformHost.ExtraSystemInsetsChanged -= OnExtraSystemInsetsChanged;
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
            _boundVm.ToastService.Detach();
            _boundVm.Stop();
            _boundVm = null;
        }

        _topLevel = null;
        _insetsSafeArea = default;
        _extraSystemInsets = default;
        _imeOccludedRect = default;
        _isImeOpen = false;

        ActivePagePresenter.Content = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty)
        {
            UpdateCompactState(Bounds.Width);
            ApplyEffectiveSafeArea();
        }
    }

    private void OnSafeAreaChanged(object? sender, SafeAreaChangedArgs e)
    {
        _insetsSafeArea = e.SafeAreaPadding;
        ApplyEffectiveSafeArea();
    }

    private void OnExtraSystemInsetsChanged(Thickness extraInsets)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            _extraSystemInsets = extraInsets;
            ApplyEffectiveSafeArea();
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                _extraSystemInsets = extraInsets;
                ApplyEffectiveSafeArea();
            });
        }
    }

    private void OnInputPaneStateChanged(object? sender, InputPaneStateEventArgs e)
    {
        _isImeOpen = e.NewState == InputPaneState.Open;
        if (_isImeOpen)
        {
            _imeOccludedRect = e.EndRect.Height > 0
                ? e.EndRect
                : (_inputPane?.OccludedRect ?? default);
        }
        else
        {
            _imeOccludedRect = default;
        }

        ApplyEffectiveSafeArea();
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e)
        => SyncSystemBarTheme();

    /// <summary>
    /// Propagates <see cref="Application.RequestedThemeVariantProperty"/> changes to <see cref="TopLevel"/>
    /// without pinning <see cref="TopLevel.RequestedThemeVariant"/> inside <see cref="OnActualThemeVariantChanged"/>
    /// (which previously deadlocked Dark -&gt; Light / Default theme switches) ([#138 P1]).
    /// </summary>
    internal static IDisposable BindApplicationThemeToTopLevel(
        AvaloniaObject appThemeSource,
        AvaloniaObject topLevelTarget,
        Action? onThemeSynced = null)
    {
        ArgumentNullException.ThrowIfNull(appThemeSource);
        ArgumentNullException.ThrowIfNull(topLevelTarget);

        void ApplyRequested(ThemeVariant? requested)
        {
            topLevelTarget.SetValue(
                ThemeVariantScope.RequestedThemeVariantProperty,
                requested ?? ThemeVariant.Default);
            onThemeSynced?.Invoke();
        }

        void OnAppPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == Application.RequestedThemeVariantProperty)
            {
                ApplyRequested(e.GetNewValue<ThemeVariant?>());
            }
        }

        appThemeSource.PropertyChanged += OnAppPropertyChanged;
        ApplyRequested(appThemeSource.GetValue(Application.RequestedThemeVariantProperty));

        return new ThemeSyncSubscription(appThemeSource, OnAppPropertyChanged);
    }

    private void SyncSystemBarTheme()
    {
        bool isDark = ActualThemeVariant == ThemeVariant.Dark;

        if (_insetsManager is not null)
        {
            _insetsManager.SystemBarColor = _insetsManager.DisplaysEdgeToEdge
                ? Colors.Transparent
                : (isDark ? Color.Parse("#16161A") : Color.Parse("#FFFFFF"));
        }

        _boundVm?.PlatformHost.SyncSystemBarTheme(isDark);
    }

    private sealed class ThemeSyncSubscription(
        AvaloniaObject source,
        EventHandler<AvaloniaPropertyChangedEventArgs> handler) : IDisposable
    {
        private AvaloniaObject? _source = source;

        public void Dispose()
        {
            AvaloniaObject? s = Interlocked.Exchange(ref _source, null);
            if (s is not null)
                s.PropertyChanged -= handler;
        }
    }

    private void ApplyEffectiveSafeArea()
    {
        if (_boundVm is null)
            return;

        double clientHeight = _topLevel?.ClientSize.Height ?? Bounds.Height;
        _boundVm.SafeAreaPadding = ComputeEffectiveSafeArea(
            _insetsSafeArea,
            _extraSystemInsets,
            _imeOccludedRect,
            _isImeOpen,
            clientHeight);
    }

    internal static Thickness ComputeEffectiveSafeArea(
        Thickness baseInsets,
        Thickness extraInsets,
        Rect imeOccludedRect,
        bool isImeOpen,
        double clientHeight)
    {
        double left = Math.Max(0.0, Math.Max(baseInsets.Left, extraInsets.Left));
        double top = Math.Max(0.0, Math.Max(baseInsets.Top, extraInsets.Top));
        double right = Math.Max(0.0, Math.Max(baseInsets.Right, extraInsets.Right));
        double baseBottom = Math.Max(0.0, Math.Max(baseInsets.Bottom, extraInsets.Bottom));

        double bottom = baseBottom;
        if (isImeOpen && imeOccludedRect.Height > 0.0)
        {
            double imeRequiredBottom = imeOccludedRect.Height;
            if (clientHeight > 0.0 && imeOccludedRect.Y > 0.0 && imeOccludedRect.Y < clientHeight)
            {
                imeRequiredBottom = Math.Max(imeRequiredBottom, clientHeight - imeOccludedRect.Y);
            }

            bottom = Math.Max(baseBottom, imeRequiredBottom);
        }

        return new Thickness(left, top, right, bottom);
    }

    private bool TryCloseTopOverlayInHost()
    {
        if (MainOverlayHost is null)
            return false;

        for (int i = MainOverlayHost.Children.Count - 1; i >= 0; i--)
        {
            if (MainOverlayHost.Children[i] is OverlayFeedbackElement { IsClosed: false } overlay)
            {
                overlay.Close();
                return true;
            }
        }

        return false;
    }

    private void UpdateCompactState(double width)
    {
        if (_boundVm is null || double.IsNaN(width) || width <= 0)
            return;

        bool compact = width < CompactBreakpointWidth;
        if (_boundVm.IsCompactLayout != compact)
            _boundVm.IsCompactLayout = compact;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainShellViewModel.ActivePage) && _boundVm is not null)
        {
            UpdateActivePageControl(_boundVm);
        }
    }

    private void UpdateActivePageControl(MainShellViewModel vm)
    {
        ActivePagePresenter.Content = vm.ActivePage switch
        {
            NavPageId.Dashboard => _dashboardView ??= new DashboardView { DataContext = vm.Dashboard },
            NavPageId.LiveInspector => _liveInspectorView ??= new LiveInspectorView { DataContext = vm.LiveInspector },
            NavPageId.Rules => _rulesView ??= new RulesView { DataContext = vm.Rules },
            NavPageId.Presets => _presetsView ??= new PresetsView { DataContext = vm.Presets },
            NavPageId.MusicSync => _musicSyncView ??= new MusicSyncView { DataContext = vm.MusicSync },
            NavPageId.SyncBackup => _syncBackupView ??= new SyncBackupView { DataContext = vm.SyncBackup },
            NavPageId.SettingsDiagnostics => _settingsDiagnosticsView ??= new SettingsDiagnosticsView { DataContext = vm.SettingsDiagnostics },
            _ => _dashboardView ??= new DashboardView { DataContext = vm.Dashboard }
        };
    }
}
