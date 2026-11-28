namespace WhatAmIPlaying.UI.Converters;

using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Ursa.Controls;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.UI.Localization;
using WhatAmIPlaying.UI.Services;

/// <summary>
/// Static compiled-binding friendly value converters (zero reflection, NativeAOT-safe).
/// </summary>
public static class WaipConverters
{
    private static readonly SolidColorBrush DiagInfoBrush = new(Color.Parse("#3B82F6"));
    private static readonly SolidColorBrush DiagWarnBrush = new(Color.Parse("#F59E0B"));
    private static readonly SolidColorBrush DiagErrBrush = new(Color.Parse("#EF4444"));
    private static readonly SolidColorBrush StageSuccessBrush = new(Color.Parse("#10B981"));
    private static readonly SolidColorBrush StageSuccessBgBrush = new(Color.Parse("#1F10B981"));
    private static readonly SolidColorBrush StageOngoingBrush = new(Color.Parse("#3B82F6"));
    private static readonly SolidColorBrush StageOngoingBgBrush = new(Color.Parse("#1F3B82F6"));
    private static readonly SolidColorBrush StageWarningBrush = new(Color.Parse("#F59E0B"));
    private static readonly SolidColorBrush StageWarningBgBrush = new(Color.Parse("#1FF59E0B"));
    private static readonly SolidColorBrush StageErrorBrush = new(Color.Parse("#EF4444"));
    private static readonly SolidColorBrush StageErrorBgBrush = new(Color.Parse("#1FEF4444"));
    private static readonly SolidColorBrush StageDefaultBrush = new(Color.Parse("#64748B"));
    private static readonly SolidColorBrush StageDefaultBgBrush = new(Color.Parse("#1F64748B"));

    public static IValueConverter StringNotEmpty { get; } =
        new FuncValueConverter<string?, bool>(s => !string.IsNullOrWhiteSpace(s));

    public static IValueConverter StringEmpty { get; } =
        new FuncValueConverter<string?, bool>(string.IsNullOrWhiteSpace);

    public static IValueConverter BoolNegation { get; } =
        new FuncValueConverter<bool, bool>(b => !b);

    public static IValueConverter IntGreaterThanZero { get; } =
        new FuncValueConverter<int, bool>(n => n > 0);

    public static IValueConverter PresenceStateToBrush { get; } =
        new FuncValueConverter<PresenceVisualState, IBrush>(VisualStatePresentation.GetAccentBrush);

    public static IValueConverter PresenceStateToSoftBackground { get; } =
        new FuncValueConverter<PresenceVisualState, IBrush>(VisualStatePresentation.GetSoftBackgroundBrush);

    public static IValueConverter PresenceStateToTitle { get; } =
        new FuncValueConverter<PresenceVisualState, string>(s =>
            VisualStatePresentation.GetTitle(s, LocalizationService.Current));

    public static IValueConverter DiagnosticLevelToBrush { get; } =
        new FuncValueConverter<DiagnosticLevel, IBrush>(level => level switch
        {
            DiagnosticLevel.Warning => DiagWarnBrush,
            DiagnosticLevel.Error => DiagErrBrush,
            _ => DiagInfoBrush
        });

    public static IValueConverter PriorityTierToLabel { get; } =
        new FuncValueConverter<PriorityTier, string>(tier => tier switch
        {
            PriorityTier.Media => LocalizationService.Current["Tier.Media"],
            PriorityTier.WhitelistedApp => LocalizationService.Current["Tier.WhitelistedApp"],
            PriorityTier.NonSteamGame => LocalizationService.Current["Tier.NonSteamGame"],
            PriorityTier.RealSteamGame => LocalizationService.Current["Tier.RealSteamGame"],
            _ => LocalizationService.Current["Tier.Idle"]
        });

    public static IValueConverter TrackingModeToLabel { get; } =
        new FuncValueConverter<TrackingMode, string>(mode => mode switch
        {
            TrackingMode.ProcessLifetime => LocalizationService.Current["Tracking.ProcessLifetime"],
            _ => LocalizationService.Current["Tracking.ForegroundOnly"]
        });

    public static IValueConverter PlatformKindToLabel { get; } =
        new FuncValueConverter<PlatformKind, string>(p => p switch
        {
            PlatformKind.Windows => "Windows",
            PlatformKind.Android => "Android",
            _ => "All"
        });

    /// <summary>
    /// Resolves a SemiIcon* or WaipIcon* StreamGeometry from Application resources without reflection.
    /// </summary>
    public static IValueConverter IconKeyToGeometry { get; } =
        new FuncValueConverter<string?, StreamGeometry?>(key =>
        {
            if (string.IsNullOrWhiteSpace(key) || Application.Current is null)
                return null;

            return Application.Current.TryGetResource(key, Application.Current.ActualThemeVariant, out object? res)
                ? res as StreamGeometry
                : null;
        });

    public static IValueConverter TimelineItemTypeToBrush { get; } =
        new FuncValueConverter<TimelineItemType, IBrush>(t => t switch
        {
            TimelineItemType.Success => StageSuccessBrush,
            TimelineItemType.Ongoing => StageOngoingBrush,
            TimelineItemType.Warning => StageWarningBrush,
            TimelineItemType.Error => StageErrorBrush,
            _ => StageDefaultBrush
        });

    public static IValueConverter TimelineItemTypeToSoftBackground { get; } =
        new FuncValueConverter<TimelineItemType, IBrush>(t => t switch
        {
            TimelineItemType.Success => StageSuccessBgBrush,
            TimelineItemType.Ongoing => StageOngoingBgBrush,
            TimelineItemType.Warning => StageWarningBgBrush,
            TimelineItemType.Error => StageErrorBgBrush,
            _ => StageDefaultBgBrush
        });

    public static IValueConverter StepIndexToTimelineType(int stepNumber) =>
        new FuncValueConverter<int, TimelineItemType>(currentStep =>
        {
            if (currentStep > stepNumber)
                return TimelineItemType.Success;
            if (currentStep == stepNumber)
                return TimelineItemType.Ongoing;
            return TimelineItemType.Default;
        });
}
