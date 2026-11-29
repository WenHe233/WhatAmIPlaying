namespace WhatAmIPlaying.UI.ViewModels;

using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Rules;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.UI.Localization;
using WhatAmIPlaying.UI.Services;

public sealed partial class MusicSyncViewModel : ObservableObject, IDisposable
{
    private readonly IAppController _controller;
    private readonly IPlatformUiHost _platformHost;
    private readonly UiToastService _toastService;
    private readonly PropertyChangedEventHandler _locChangedHandler;

    private AppConfig? _appConfig;
    private LocalDeviceConfig? _localConfig;
    private bool _isLoadingState;
    private bool _locSubscribed;

    public MusicSyncViewModel(
        IAppController controller,
        IPlatformUiHost platformHost,
        UiToastService toastService)
    {
        _controller = controller;
        _platformHost = platformHost;
        _toastService = toastService;

        DisplayModeOptions =
        [
            new LocalizedOption<MusicDisplayMode>(MusicDisplayMode.LiveTrack, "MusicMode.LiveTrack"),
            new LocalizedOption<MusicDisplayMode>(MusicDisplayMode.StaticApp, "MusicMode.StaticApp")
        ];
        _selectedDisplayModeOption = DisplayModeOptions[0];

        CuratedPlayersSample = CuratedMediaPlayers.Set
            .Where(p => platformHost.PlatformKind switch
            {
                PlatformKind.Windows => p.EndsWith(".exe", StringComparison.Ordinal),
                PlatformKind.Android => !p.EndsWith(".exe", StringComparison.Ordinal),
                _ => true
            })
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        AllowedMediaSources.CollectionChanged += OnAllowedMediaSourcesChanged;
        _locChangedHandler = (_, _) =>
        {
            OnPropertyChanged(nameof(AndroidNotifAccessBadgeText));
            OnPropertyChanged(nameof(AndroidBatteryBadgeText));
        };
        AttachLocalization();

        RecomputePreview();
    }

    public void AttachLocalization()
    {
        if (!_locSubscribed)
        {
            LocalizationService.Current.PropertyChanged += _locChangedHandler;
            _locSubscribed = true;
        }

        foreach (LocalizedOption<MusicDisplayMode> option in DisplayModeOptions)
            option.AttachLocalization();
    }

    public void DetachLocalization()
    {
        if (_locSubscribed)
        {
            LocalizationService.Current.PropertyChanged -= _locChangedHandler;
            _locSubscribed = false;
        }

        foreach (LocalizedOption<MusicDisplayMode> option in DisplayModeOptions)
            option.DetachLocalization();
    }

    public void Dispose()
    {
        DetachLocalization();
        AllowedMediaSources.CollectionChanged -= OnAllowedMediaSourcesChanged;
    }

    public LocalizationService Loc => LocalizationService.Current;
    public bool IsWindows => _platformHost.PlatformKind != PlatformKind.Android;
    public bool IsAndroid => _platformHost.PlatformKind == PlatformKind.Android;
    public IReadOnlyList<string> CuratedPlayersSample { get; }
    public IReadOnlyList<LocalizedOption<MusicDisplayMode>> DisplayModeOptions { get; }

    public ObservableCollection<string> AllowedMediaSources { get; } = [];

    [ObservableProperty] private bool _isDirty;
    [ObservableProperty] private bool _mediaSyncEnabled;
    [ObservableProperty] private MusicDisplayMode _musicDisplayMode = MusicDisplayMode.LiveTrack;
    [ObservableProperty] private LocalizedOption<MusicDisplayMode> _selectedDisplayModeOption;
    [ObservableProperty] private string _musicTemplate = "🎵 {title} - {artist}";
    [ObservableProperty] private string _musicStaticTemplate = "🎵 Listening on {source}";
    [ObservableProperty] private int _mediaTrackDebounceSeconds = 7;
    [ObservableProperty] private int _mediaPauseGraceSeconds = 60;

    // Windows fallbacks
    [ObservableProperty] private bool _enableNetEaseFallback;
    [ObservableProperty] private bool _enableFoobar2000Fallback;
    [ObservableProperty] private bool _enableLxMusicFallback;

    // Android opt-in screen-off music continuity
    [ObservableProperty] private bool _screenOffMusicContinuity;
    [ObservableProperty] private bool _androidHasNotificationAccess;
    [ObservableProperty] private bool _androidBatteryExempt;

    [ObservableProperty] private string _formattedPreview = string.Empty;
    [ObservableProperty] private string _previewDisplayBody = string.Empty;
    [ObservableProperty] private int _previewUtf8Bytes;

    public string AndroidNotifAccessBadgeText => AndroidHasNotificationAccess
        ? Loc["Onboarding.Step3.Granted"]
        : Loc["Onboarding.Step3.Pending"];

    public string AndroidBatteryBadgeText => AndroidBatteryExempt
        ? Loc["Onboarding.Step3.Granted"]
        : Loc["Onboarding.Step3.Pending"];

    partial void OnMediaSyncEnabledChanged(bool value) => MarkDirtyIfInteractive();

    partial void OnSelectedDisplayModeOptionChanged(LocalizedOption<MusicDisplayMode> value)
    {
        if (value is not null && MusicDisplayMode != value.Value)
            MusicDisplayMode = value.Value;
    }

    partial void OnMusicDisplayModeChanged(MusicDisplayMode value)
    {
        LocalizedOption<MusicDisplayMode>? matching = DisplayModeOptions.FirstOrDefault(o => o.Value == value);
        if (matching is not null && !ReferenceEquals(SelectedDisplayModeOption, matching))
            SelectedDisplayModeOption = matching;
        RecomputePreview();
        MarkDirtyIfInteractive();
    }

    partial void OnMusicTemplateChanged(string value)
    {
        RecomputePreview();
        MarkDirtyIfInteractive();
    }

    partial void OnMusicStaticTemplateChanged(string value)
    {
        RecomputePreview();
        MarkDirtyIfInteractive();
    }

    partial void OnMediaTrackDebounceSecondsChanged(int value) => MarkDirtyIfInteractive();
    partial void OnMediaPauseGraceSecondsChanged(int value) => MarkDirtyIfInteractive();
    partial void OnEnableNetEaseFallbackChanged(bool value) => MarkDirtyIfInteractive();
    partial void OnEnableFoobar2000FallbackChanged(bool value) => MarkDirtyIfInteractive();
    partial void OnEnableLxMusicFallbackChanged(bool value) => MarkDirtyIfInteractive();
    partial void OnScreenOffMusicContinuityChanged(bool value) => MarkDirtyIfInteractive();

    partial void OnAndroidHasNotificationAccessChanged(bool value)
        => OnPropertyChanged(nameof(AndroidNotifAccessBadgeText));

    partial void OnAndroidBatteryExemptChanged(bool value)
        => OnPropertyChanged(nameof(AndroidBatteryBadgeText));

    private void OnAllowedMediaSourcesChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => MarkDirtyIfInteractive();

    private void MarkDirtyIfInteractive()
    {
        if (!_isLoadingState)
            IsDirty = true;
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        _isLoadingState = true;
        try
        {
            _appConfig = await _controller.GetAppConfigAsync(ct);
            _localConfig = await _controller.GetLocalDeviceConfigAsync(ct);

            MediaSyncEnabled = _localConfig.MediaSyncEnabled;
            MusicDisplayMode = _appConfig.MusicDisplayMode;
            MusicTemplate = _appConfig.MusicTemplate;
            MusicStaticTemplate = _appConfig.MusicStaticTemplate;
            MediaTrackDebounceSeconds = _appConfig.MediaTrackDebounceSeconds;
            MediaPauseGraceSeconds = Math.Clamp(_localConfig.MediaPauseGraceMs / 1000, 15, 180);

            EnableNetEaseFallback = _localConfig.EnableNetEaseFallback;
            EnableFoobar2000Fallback = _localConfig.EnableFoobar2000Fallback;
            EnableLxMusicFallback = _localConfig.EnableLxMusicFallback;
            ScreenOffMusicContinuity = _localConfig.ScreenOffMusicContinuity;

            AllowedMediaSources.Clear();
            foreach (string src in _appConfig.AllowedMediaSources)
                AllowedMediaSources.Add(src);

            if (IsAndroid)
                await RefreshAndroidHealthAsync(ct);

            RecomputePreview();
            IsDirty = false;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
        finally
        {
            _isLoadingState = false;
        }
    }

    /// <summary>
    /// Refreshes Android notification-listener and battery-exemption badges without clobbering unsaved form edits ([P0-6]).
    /// </summary>
    public async Task RefreshAndroidHealthAsync(CancellationToken ct = default)
    {
        if (!IsAndroid)
            return;

        try
        {
            AndroidHealthSnapshot? health = await _platformHost.GetAndroidHealthSnapshotAsync(ct);
            if (health is not null)
            {
                AndroidHasNotificationAccess = health.HasNotificationAccess;
                AndroidBatteryExempt = health.IsIgnoringBatteryOptimizations;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        try
        {
            AppConfig appCfg = _appConfig ?? await _controller.GetAppConfigAsync(CancellationToken.None);
            LocalDeviceConfig localCfg = _localConfig ?? await _controller.GetLocalDeviceConfigAsync(CancellationToken.None);

            var cleanSources = new List<string>();
            var blockedEntries = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (string raw in AllowedMediaSources)
            {
                string normalized = raw.Trim().ToLowerInvariant();
                if (normalized.Length == 0)
                    continue;

                if (HardSensitiveDenylist.IsBlockedApp(_platformHost.PlatformKind, normalized))
                {
                    if (!blockedEntries.Contains(normalized, StringComparer.Ordinal))
                        blockedEntries.Add(normalized);
                    continue;
                }

                if (seen.Add(normalized))
                    cleanSources.Add(normalized);
            }

            // Sync cleaned/normalized collection back to UI so blocked entries vanish immediately
            _isLoadingState = true;
            try
            {
                AllowedMediaSources.Clear();
                foreach (string src in cleanSources)
                    AllowedMediaSources.Add(src);
            }
            finally
            {
                _isLoadingState = false;
            }

            AppConfig nextApp = (appCfg with
            {
                MusicDisplayMode = MusicDisplayMode,
                MusicTemplate = string.IsNullOrWhiteSpace(MusicTemplate) ? "🎵 {title} - {artist}" : MusicTemplate.Trim(),
                MusicStaticTemplate = string.IsNullOrWhiteSpace(MusicStaticTemplate) ? "🎵 Listening on {source}" : MusicStaticTemplate.Trim(),
                AllowedMediaSources = cleanSources,
                MediaTrackDebounceSeconds = MediaTrackDebounceSeconds,
                LastModifiedUtc = DateTimeOffset.UtcNow
            }).WithClampedTimings();

            LocalDeviceConfig nextLocal = (localCfg with
            {
                MediaSyncEnabled = MediaSyncEnabled,
                MediaPauseGraceMs = MediaPauseGraceSeconds * 1000,
                EnableNetEaseFallback = EnableNetEaseFallback,
                EnableFoobar2000Fallback = EnableFoobar2000Fallback,
                EnableLxMusicFallback = EnableLxMusicFallback,
                ScreenOffMusicContinuity = ScreenOffMusicContinuity
            }).WithClampedTimings();

            await _controller.SaveAppConfigAsync(nextApp, CancellationToken.None);
            await _controller.SaveLocalDeviceConfigAsync(nextLocal, CancellationToken.None);

            _appConfig = nextApp;
            _localConfig = nextLocal;
            IsDirty = false;

            if (blockedEntries.Count > 0)
                _toastService.ShowWarning(Loc.Format("Music.HardDeniedRemovedToast", string.Join(", ", blockedEntries)));
            else
                _toastService.ShowSuccess(Loc["Common.Saved"]);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    [RelayCommand]
    private async Task RequestAndroidNotificationAccessAsync()
    {
        await _platformHost.RequestAndroidNotificationAccessAsync();
        AndroidHealthSnapshot? health = await _platformHost.GetAndroidHealthSnapshotAsync();
        if (health is not null)
            AndroidHasNotificationAccess = health.HasNotificationAccess;
    }

    [RelayCommand]
    private async Task RequestAndroidBatteryExemptionAsync()
    {
        await _platformHost.RequestAndroidBatteryExemptionAsync();
        AndroidHealthSnapshot? health = await _platformHost.GetAndroidHealthSnapshotAsync();
        if (health is not null)
            AndroidBatteryExempt = health.IsIgnoringBatteryOptimizations;
    }

    private void RecomputePreview()
    {
        string sample = MusicDisplayMode == MusicDisplayMode.StaticApp
            ? (MusicStaticTemplate ?? string.Empty).Replace("{source}", "Spotify", StringComparison.Ordinal)
            : (MusicTemplate ?? string.Empty)
                .Replace("{title}", "Weight of the World", StringComparison.Ordinal)
                .Replace("{artist}", "Keiichi Okabe", StringComparison.Ordinal)
                .Replace("{album}", "NieR:Automata OST", StringComparison.Ordinal)
                .Replace("{source}", "Spotify", StringComparison.Ordinal);

        FormattedPreview = TextSanitizer.SanitizeForSteam(sample);
        PreviewUtf8Bytes = TextSanitizer.GetUtf8ByteCount(FormattedPreview);

        // Strip leading dark-on-dark music emoji visually for the Steam preview card (replaced by crisp colored PathIcon)
        string body = FormattedPreview;
        if (body.StartsWith("🎵", StringComparison.Ordinal))
            body = body["🎵".Length..].TrimStart();
        PreviewDisplayBody = body;
    }
}
