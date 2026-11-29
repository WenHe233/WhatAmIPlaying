namespace WhatAmIPlaying.UI.Views;

using Avalonia;
using Avalonia.Controls;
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
}
