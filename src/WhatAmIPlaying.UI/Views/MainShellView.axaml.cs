namespace WhatAmIPlaying.UI.Views;

using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using WhatAmIPlaying.UI.ViewModels;

public partial class MainShellView : UserControl
{
    private const double CompactBreakpointWidth = 720.0;

    private IInsetsManager? _insetsManager;
    private MainShellViewModel? _boundVm;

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

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        if (DataContext is MainShellViewModel vm)
        {
            _boundVm = vm;
            vm.ToastService.Attach(topLevel);
            vm.PropertyChanged += OnViewModelPropertyChanged;
            UpdateCompactState(Bounds.Width);
            UpdateActivePageControl(vm);
            vm.Start();
        }

        if (topLevel?.InsetsManager is { } insetsManager)
        {
            _insetsManager = insetsManager;
            insetsManager.SafeAreaChanged += OnSafeAreaChanged;
            ApplySafeArea(insetsManager.SafeAreaPadding);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_insetsManager is not null)
        {
            _insetsManager.SafeAreaChanged -= OnSafeAreaChanged;
            _insetsManager = null;
        }

        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
            _boundVm.ToastService.Detach();
            _boundVm.Stop();
            _boundVm = null;
        }

        ActivePagePresenter.Content = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty)
        {
            UpdateCompactState(Bounds.Width);
        }
    }

    private void OnSafeAreaChanged(object? sender, SafeAreaChangedArgs e)
    {
        ApplySafeArea(e.SafeAreaPadding);
    }

    private void ApplySafeArea(Thickness safeArea)
    {
        if (_boundVm is not null)
            _boundVm.SafeAreaPadding = safeArea;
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
