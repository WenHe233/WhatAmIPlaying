namespace WhatAmIPlaying.UI.Views;

using Avalonia.Controls;
using Ursa.Controls;
using WhatAmIPlaying.UI.ViewModels;

public partial class OnboardingView : UserControl
{
    public OnboardingView()
    {
        InitializeComponent();
    }

    private void OnPinCodeCompleted(object? sender, PinCodeCompleteEventArgs e)
    {
        if (DataContext is OnboardingViewModel vm && e.Code is { Count: > 0 })
        {
            vm.SubmitPinCodeDigits(e.Code);
        }
    }
}
