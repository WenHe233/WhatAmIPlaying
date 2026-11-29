namespace WhatAmIPlaying.UI.Views;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Ursa.Controls;
using WhatAmIPlaying.UI.ViewModels;

public partial class OnboardingView : UserControl
{
    private OnboardingViewModel? _boundVm;

    public OnboardingView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_boundVm is not null)
            _boundVm.ClearPinCodeRequested -= OnClearPinCodeRequested;

        _boundVm = DataContext as OnboardingViewModel;

        if (_boundVm is not null)
            _boundVm.ClearPinCodeRequested += OnClearPinCodeRequested;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_boundVm is not null)
        {
            _boundVm.ClearPinCodeRequested -= OnClearPinCodeRequested;
            _boundVm = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    private void OnClearPinCodeRequested()
    {
        if (_boundVm?.IsAndroid == true)
        {
            AndroidGuardCodeBox?.Focus();
            return;
        }

        // Replacing the PinCode instance guarantees Digits, visual PinCodeItem text, and internal _currentIndex all reset to 0.
        var freshPin = new PinCode
        {
            Count = 5,
            Mode = PinCodeMode.Letter | PinCodeMode.Digit,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        freshPin.Complete += OnPinCodeCompleted;
        PinCodeHost.Content = freshPin;
    }

    private void OnPinCodeCompleted(object? sender, PinCodeCompleteEventArgs e)
    {
        if (DataContext is OnboardingViewModel vm && e.Code is { Count: > 0 })
        {
            vm.SubmitPinCodeDigits(e.Code);
        }
    }

    private void OnAndroidGuardCodeKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is OnboardingViewModel vm && vm.CanSubmitAndroidGuardCode)
        {
            e.Handled = true;
            vm.SubmitAndroidGuardCodeCommand.Execute(null);
        }
    }

    private async void OnPasteAndroidGuardCodeClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not OnboardingViewModel vm)
            return;

        try
        {
            IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                vm.ApplyPastedGuardCode(null);
                return;
            }

            string? text = await clipboard.TryGetTextAsync();
            vm.ApplyPastedGuardCode(text);
        }
        catch
        {
            vm.ApplyPastedGuardCode(null);
        }
    }
}
