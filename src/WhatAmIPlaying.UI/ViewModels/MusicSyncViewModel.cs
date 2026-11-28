namespace WhatAmIPlaying.UI.ViewModels;

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Rules;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.UI.Localization;
using WhatAmIPlaying.UI.Services;

public sealed partial class MusicSyncViewModel : ObservableObject
{
    private readonly IAppController _controller;
    private readonly IPlatformUiHost _platformHost;
    private readonly UiToastService _toastService;

    private AppConfig? _appConfig;
    private LocalDeviceConfig? _localConfig;

    public MusicSyncViewModel(
        IAppController controller,
        IPlatformUiHost platformHost,
        UiToastService toastService)
    {
        _controller = controller;
        _platformHost = platformHost;
        _toastService = toastService;

        CuratedPlayersSample = CuratedMediaPlayers.Set
            .Where(p => platformHost.PlatformKind switch
            {
                PlatformKind.Windows => p.EndsWith(".exe", StringComparison.Ordinal),
                PlatformKind.Android => !p.EndsWith(".exe", StringComparison.Ordinal),
                _ => true
            })
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        RecomputePreview();
    }

    public LocalizationService Loc => LocalizationService.Current;
    public bool IsWindows => _platformHost.PlatformKind != PlatformKind.Android;
    public bool IsAndroid => _platformHost.PlatformKind == PlatformKind.Android;
    public IReadOnlyList<string> CuratedPlayersSample { get; }

    public ObservableCollection<string> AllowedMediaSources { get; } = [];

    [ObservableProperty] private bool _mediaSyncEnabled;
    [ObservableProperty] private MusicDisplayMode _musicDisplayMode = MusicDisplayMode.LiveTrack;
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
    [ObservableProperty] private int _previewUtf8Bytes;

    partial void OnMusicDisplayModeChanged(MusicDisplayMode value) => RecomputePreview();
    partial void OnMusicTemplateChanged(string value) => RecomputePreview();
    partial void OnMusicStaticTemplateChanged(string value) => RecomputePreview();

    public async Task LoadAsync(CancellationToken ct = default)
    {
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
            {
                AndroidHealthSnapshot? health = await _platformHost.GetAndroidHealthSnapshotAsync(ct);
                if (health is not null)
                {
                    AndroidHasNotificationAccess = health.HasNotificationAccess;
                    AndroidBatteryExempt = health.IsIgnoringBatteryOptimizations;
                }
            }

            RecomputePreview();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        try
        {
            AppConfig appCfg = _appConfig ?? await _controller.GetAppConfigAsync(CancellationToken.None);
            LocalDeviceConfig localCfg = _localConfig ?? await _controller.GetLocalDeviceConfigAsync(CancellationToken.None);

            var cleanSources = AllowedMediaSources
                .Select(s => s.Trim().ToLowerInvariant())
                .Where(s => s.Length > 0 && !HardSensitiveDenylist.IsBlockedApp(_platformHost.PlatformKind, s))
                .Distinct(StringComparer.Ordinal)
                .ToList();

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
    }
}
