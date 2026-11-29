namespace WhatAmIPlaying.Windows.Monitors;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Rules;
using global::Windows.Media.Control;
using global::Windows.Win32;
using global::Windows.Win32.Foundation;

/// <summary>
/// Windows media monitor implementing <see cref="IMediaSessionMonitor"/>:
/// - Primary: Native CsWinRT GlobalSystemMediaTransportControlsSessionManager (GetSessions() + exe-basename WASAPI audibility gate).
/// - Deterministic priority: (1) Curated dedicated music players, (2) user-allowed browser tabs, (3) most recently playing session.
/// - Opt-in Fallbacks (LocalDeviceConfig):
///   1. NetEase Cloud Music 3.x (OrpheusBrowserHost WITHOUT IsWindowVisible filter — works minimized to tray! [P1-7]).
///   2. Foobar2000 window title + WASAPI gate.
///   3. LX Music Desktop (http://127.0.0.1:23330/status, AllowAutoRedirect=false, 5s timeout, 64 KB cap, STJ source-gen [P2-3]).
/// </summary>
internal sealed class WindowsMediaSessionMonitor : IMediaSessionMonitor, IDisposable
{
    private const int MaxLxMusicResponseBytes = 65_536;
    private static readonly Uri LxMusicStatusUri = new("http://127.0.0.1:23330/status");

    private readonly TimeProvider _time;
    private readonly WindowsWasapiAudioTracker _wasapi;
    private readonly Func<uint, string?> _pidToExeNameLower;
    private readonly Func<AppConfig> _appConfigProvider;
    private readonly Func<LocalDeviceConfig> _localConfigProvider;

    private readonly Channel<MediaSnapshot?> _channel = Channel.CreateBounded<MediaSnapshot?>(
        new BoundedChannelOptions(8)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private readonly SemaphoreSlim _evalSignal = new(0, 1);
    private readonly Lock _sessionOrderLock = new();
    private readonly Dictionary<string, long> _playingSinceByApp = new(StringComparer.Ordinal);
    private readonly HttpClient _lxHttpClient;

    private GlobalSystemMediaTransportControlsSessionManager? _smtcManager;
    private readonly List<GlobalSystemMediaTransportControlsSession> _subscribedSessions = [];
    private int _disposed;

    public WindowsMediaSessionMonitor(
        TimeProvider time,
        WindowsWasapiAudioTracker wasapi,
        Func<uint, string?> pidToExeNameLower,
        Func<AppConfig> appConfigProvider,
        Func<LocalDeviceConfig> localConfigProvider)
    {
        _time = time;
        _wasapi = wasapi;
        _pidToExeNameLower = pidToExeNameLower;
        _appConfigProvider = appConfigProvider;
        _localConfigProvider = localConfigProvider;

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(2),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        _lxHttpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
    }

    public void RefreshBinding()
        => TriggerEvaluation();

    public async IAsyncEnumerable<MediaSnapshot?> WatchAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await TryInitializeSmtcAsync(ct).ConfigureAwait(false);

        Task loopTask = Task.Run(() => RunEvaluationLoopAsync(ct), CancellationToken.None);
        try
        {
            await foreach (MediaSnapshot? snap in _channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return snap;
            }
        }
        finally
        {
            DetachSmtc();
            try { await loopTask.ConfigureAwait(false); } catch { }
        }
    }

    private async Task TryInitializeSmtcAsync(CancellationToken ct)
    {
        try
        {
            _smtcManager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(ct).ConfigureAwait(false);
            if (_smtcManager is not null)
            {
                _smtcManager.SessionsChanged += OnSmtcSessionsChanged;
                ResubscribeSmtcSessions();
                TriggerEvaluation();
            }
        }
        catch
        {
            // SMTC may be unavailable in non-interactive / headless CI environments; fallback loop still runs cleanly.
            _smtcManager = null;
        }
    }

    private void ResubscribeSmtcSessions()
    {
        GlobalSystemMediaTransportControlsSessionManager? mgr = _smtcManager;
        if (mgr is null)
            return;

        lock (_sessionOrderLock)
        {
            foreach (var old in _subscribedSessions)
            {
                try
                {
                    old.PlaybackInfoChanged -= OnSmtcSessionUpdated;
                    old.MediaPropertiesChanged -= OnSmtcSessionUpdated;
                }
                catch { }
            }
            _subscribedSessions.Clear();

            try
            {
                foreach (GlobalSystemMediaTransportControlsSession session in mgr.GetSessions())
                {
                    session.PlaybackInfoChanged += OnSmtcSessionUpdated;
                    session.MediaPropertiesChanged += OnSmtcSessionUpdated;
                    _subscribedSessions.Add(session);
                }
            }
            catch
            {
            }
        }
    }

    private void OnSmtcSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
    {
        ResubscribeSmtcSessions();
        TriggerEvaluation();
    }

    private void OnSmtcSessionUpdated(GlobalSystemMediaTransportControlsSession sender, object args)
        => TriggerEvaluation();

    private void TriggerEvaluation()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        try { _evalSignal.Release(); } catch (SemaphoreFullException) { }
    }

    private async Task RunEvaluationLoopAsync(CancellationToken ct)
    {
        MediaSnapshot? lastEmitted = null;
        bool hasEmittedOnce = false;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                MediaSnapshot? next = await EvaluateBestMediaAsync(ct).ConfigureAwait(false);
                if (!hasEmittedOnce || !AreEquivalent(lastEmitted, next))
                {
                    hasEmittedOnce = true;
                    lastEmitted = next;
                    _channel.Writer.TryWrite(next);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
            }

            try
            {
                // Re-evaluate immediately on SMTC change or every 2.0s for WASAPI audibility & opt-in fallbacks
                await _evalSignal.WaitAsync(2000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<MediaSnapshot?> EvaluateBestMediaAsync(CancellationToken ct)
    {
        LocalDeviceConfig local = _localConfigProvider();
        if (!local.MediaSyncEnabled)
            return null;

        AppConfig appConfig = _appConfigProvider();

        // 1. Primary path: Native CsWinRT SMTC enumerating ALL sessions (never GetCurrentSession alone)
        MediaSnapshot? smtcCandidate = await EvaluateSmtcSessionsAsync(appConfig, ct).ConfigureAwait(false);
        if (smtcCandidate is not null)
            return smtcCandidate;

        // 2. Opt-in Fallback: NetEase Cloud Music 3.x (works minimized to tray!)
        if (local.EnableNetEaseFallback)
        {
            MediaSnapshot? netease = TryReadNetEaseFallback();
            if (netease is not null)
                return netease;
        }

        // 3. Opt-in Fallback: Foobar2000
        if (local.EnableFoobar2000Fallback)
        {
            MediaSnapshot? foobar = TryReadFoobar2000Fallback();
            if (foobar is not null)
                return foobar;
        }

        // 4. Opt-in Fallback: LX Music local HTTP API (127.0.0.1:23330/status)
        if (local.EnableLxMusicFallback)
        {
            MediaSnapshot? lx = await TryReadLxMusicFallbackAsync(ct).ConfigureAwait(false);
            if (lx is not null)
                return lx;
        }

        return null;
    }

    private async Task<MediaSnapshot?> EvaluateSmtcSessionsAsync(AppConfig appConfig, CancellationToken ct)
    {
        GlobalSystemMediaTransportControlsSessionManager? mgr = _smtcManager;
        if (mgr is null)
            return null;

        IReadOnlyList<GlobalSystemMediaTransportControlsSession> sessions;
        try
        {
            sessions = mgr.GetSessions();
        }
        catch
        {
            return null;
        }

        if (sessions.Count == 0)
            return null;

        long nowTs = _time.GetTimestamp();
        DateTimeOffset nowUtc = _time.GetUtcNow();

        ScoredMediaCandidate? best = null;
        var stillPlayingKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (GlobalSystemMediaTransportControlsSession session in sessions)
        {
            try
            {
                GlobalSystemMediaTransportControlsSessionPlaybackInfo? playback = session.GetPlaybackInfo();
                if (playback is null || playback.PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                    continue;

                string rawAumid = session.SourceAppUserModelId ?? string.Empty;
                (string sourceExeLower, string friendlySource) = NormalizeSmtcSourceApp(rawAumid);
                if (string.IsNullOrEmpty(sourceExeLower))
                    continue;

                if (HardSensitiveDenylist.IsBlockedApp(PlatformKind.Windows, sourceExeLower))
                    continue;

                // Cross-check exe-basename-aggregated WASAPI audibility ([P1-7]) to reject muted/silent browser tabs
                if (_wasapi.IsAvailable && !_wasapi.IsExeAudioActive(sourceExeLower))
                    continue;

                // Priority classification:
                // 1: Curated dedicated music player
                // 2: User-explicitly-allowed browser/other media source (OFF by default)
                // 3: Other explicitly allowed source
                bool isDedicated = CuratedMediaPlayers.Set.Contains(sourceExeLower);
                bool isBrowser = KnownBrowserExecutables.Contains(sourceExeLower);
                bool isExplicitlyAllowed = IsInConfiguredAllowlist(sourceExeLower, appConfig.AllowedMediaSources);

                if (isBrowser && !isExplicitlyAllowed)
                    continue;
                if (!isDedicated && !isExplicitlyAllowed)
                    continue;

                int priorityRank = isDedicated ? 3 : isBrowser ? 2 : 1;

                stillPlayingKeys.Add(sourceExeLower);
                long playingSinceTs;
                lock (_sessionOrderLock)
                {
                    if (!_playingSinceByApp.TryGetValue(sourceExeLower, out playingSinceTs))
                    {
                        playingSinceTs = nowTs;
                        _playingSinceByApp[sourceExeLower] = nowTs;
                    }
                }

                GlobalSystemMediaTransportControlsSessionMediaProperties? props =
                    await session.TryGetMediaPropertiesAsync().AsTask(ct).ConfigureAwait(false);

                string title = props?.Title?.Trim() ?? string.Empty;
                string? artist = string.IsNullOrWhiteSpace(props?.Artist) ? null : props.Artist.Trim();
                string? album = string.IsNullOrWhiteSpace(props?.AlbumTitle) ? null : props.AlbumTitle.Trim();

                var snap = new MediaSnapshot(
                    ObservedAtUtc: nowUtc,
                    MonotonicTimestamp: nowTs,
                    SourceAppId: sourceExeLower,
                    SourceDisplayName: friendlySource,
                    Title: title,
                    Artist: artist,
                    Album: album,
                    IsPlaying: true,
                    IsTransientGap: false);

                var candidate = new ScoredMediaCandidate(snap, priorityRank, playingSinceTs);
                if (best is null
                    || candidate.PriorityRank > best.Value.PriorityRank
                    || (candidate.PriorityRank == best.Value.PriorityRank && candidate.PlayingSinceTs > best.Value.PlayingSinceTs))
                {
                    best = candidate;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Skip individual broken SMTC session cleanly
            }
        }

        lock (_sessionOrderLock)
        {
            List<string>? stopped = null;
            foreach (string key in _playingSinceByApp.Keys)
            {
                if (!stillPlayingKeys.Contains(key))
                {
                    stopped ??= [];
                    stopped.Add(key);
                }
            }
            if (stopped is not null)
            {
                foreach (string k in stopped)
                    _playingSinceByApp.Remove(k);
            }
        }

        return best?.Snapshot;
    }

    // =========================================================================
    // Opt-In Fallback 1: NetEase Cloud Music 3.x ([P1-7] Works Minimized to Tray!)
    // =========================================================================

    private unsafe MediaSnapshot? TryReadNetEaseFallback()
    {
        if (!_wasapi.IsExeAudioActive("cloudmusic.exe"))
            return null;

        // Enumerate OrpheusBrowserHost HWNDs WITHOUT IsWindowVisible filtering!
        var titles = new List<string>();
        GCHandle handle = GCHandle.Alloc(titles);
        try
        {
            PInvoke.EnumWindows(&EnumNetEaseWindowsCallback, new LPARAM(GCHandle.ToIntPtr(handle)));
        }
        finally
        {
            handle.Free();
        }

        foreach (string rawTitle in titles)
        {
            if (TryParseNetEaseTrackTitle(rawTitle, out string title, out string? artist))
            {
                return new MediaSnapshot(
                    ObservedAtUtc: _time.GetUtcNow(),
                    MonotonicTimestamp: _time.GetTimestamp(),
                    SourceAppId: "cloudmusic.exe",
                    SourceDisplayName: "网易云音乐",
                    Title: title,
                    Artist: artist,
                    Album: null,
                    IsPlaying: true,
                    IsTransientGap: false);
            }
        }

        return null;
    }

    internal static bool TryParseNetEaseTrackTitle(string? rawTitle, out string title, out string? artist)
    {
        title = string.Empty;
        artist = null;
        if (string.IsNullOrWhiteSpace(rawTitle))
            return false;

        string cleaned = rawTitle.Trim();

        // Strip known localized NetEase app suffixes
        string[] suffixes = [" - 网易云音乐", " - NetEase Cloud Music", " — 网易云音乐"];
        foreach (string suffix in suffixes)
        {
            if (cleaned.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                cleaned = cleaned[..^suffix.Length].Trim();
        }

        // Reject exact idle/home titles
        if (cleaned.Length == 0
            || cleaned.Equals("网易云音乐", StringComparison.OrdinalIgnoreCase)
            || cleaned.Equals("NetEase Cloud Music", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Require " - " separator for track/artist disambiguation
        int sep = cleaned.LastIndexOf(" - ", StringComparison.Ordinal);
        if (sep <= 0 || sep + 3 >= cleaned.Length)
            return false;

        title = cleaned[..sep].Trim();
        artist = cleaned[(sep + 3)..].Trim();
        return title.Length > 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe BOOL EnumNetEaseWindowsCallback(HWND hwnd, LPARAM lParam)
    {
        // Deliberately NO IsWindowVisible check so minimized-to-tray playback is detected ([P1-7])!
        char* classBuf = stackalloc char[64];
        int classLen = PInvoke.GetClassNameW(hwnd, new PWSTR(classBuf), 64);
        if (classLen != "OrpheusBrowserHost".Length
            || !new ReadOnlySpan<char>(classBuf, classLen).SequenceEqual("OrpheusBrowserHost"))
        {
            return true;
        }

        char* titleBuf = stackalloc char[512];
        int titleLen = PInvoke.GetWindowTextW(hwnd, new PWSTR(titleBuf), 512);
        if (titleLen > 0 && GCHandle.FromIntPtr(lParam.Value).Target is List<string> list)
        {
            list.Add(new string(titleBuf, 0, titleLen));
        }

        return true;
    }

    // =========================================================================
    // Opt-In Fallback 2: Foobar2000 Window Title + WASAPI Gate
    // =========================================================================

    private unsafe MediaSnapshot? TryReadFoobar2000Fallback()
    {
        if (!_wasapi.IsExeAudioActive("foobar2000.exe"))
            return null;

        var candidates = new List<(uint Pid, string Title)>();
        GCHandle handle = GCHandle.Alloc(candidates);
        try
        {
            PInvoke.EnumWindows(&EnumFoobarWindowsCallback, new LPARAM(GCHandle.ToIntPtr(handle)));
        }
        finally
        {
            handle.Free();
        }

        foreach ((uint pid, string rawTitle) in candidates)
        {
            if (!string.Equals(_pidToExeNameLower(pid), "foobar2000.exe", StringComparison.Ordinal))
                continue;

            string cleaned = rawTitle.Trim();
            int fbSuffix = cleaned.LastIndexOf("[foobar2000", StringComparison.OrdinalIgnoreCase);
            if (fbSuffix > 0)
                cleaned = cleaned[..fbSuffix].Trim();

            if (cleaned.Length == 0 || cleaned.Equals("foobar2000", StringComparison.OrdinalIgnoreCase))
                continue;

            string title = cleaned;
            string? artist = null;
            int sep = cleaned.IndexOf(" - ", StringComparison.Ordinal);
            if (sep > 0 && sep + 3 < cleaned.Length)
            {
                artist = cleaned[..sep].Trim();
                title = cleaned[(sep + 3)..].Trim();
            }

            return new MediaSnapshot(
                ObservedAtUtc: _time.GetUtcNow(),
                MonotonicTimestamp: _time.GetTimestamp(),
                SourceAppId: "foobar2000.exe",
                SourceDisplayName: "foobar2000",
                Title: title,
                Artist: artist,
                Album: null,
                IsPlaying: true,
                IsTransientGap: false);
        }

        return null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe BOOL EnumFoobarWindowsCallback(HWND hwnd, LPARAM lParam)
    {
        char* titleBuf = stackalloc char[512];
        int titleLen = PInvoke.GetWindowTextW(hwnd, new PWSTR(titleBuf), 512);
        if (titleLen <= 0)
            return true;

        ReadOnlySpan<char> span = new(titleBuf, titleLen);
        if (!span.Contains("foobar2000", StringComparison.OrdinalIgnoreCase))
            return true;

        uint pid = 0;
        _ = PInvoke.GetWindowThreadProcessId(hwnd, &pid);
        if (pid != 0 && GCHandle.FromIntPtr(lParam.Value).Target is List<(uint Pid, string Title)> list)
            list.Add((pid, new string(span)));

        return true;
    }

    // =========================================================================
    // Opt-In Fallback 3: LX Music Desktop (127.0.0.1:23330/status, 64 KB cap)
    // =========================================================================

    private async Task<MediaSnapshot?> TryReadLxMusicFallbackAsync(CancellationToken ct)
    {
        if (!_wasapi.IsExeAudioActive("lx-music-desktop.exe"))
            return null;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LxMusicStatusUri);
            using HttpResponseMessage resp = await _lxHttpClient
                .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
                return null;

            if (resp.Content.Headers.ContentLength is > MaxLxMusicResponseBytes)
                return null;

            await using Stream body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream(4096);
            byte[] buf = new byte[4096];
            int total = 0;
            while (true)
            {
                int read = await body.ReadAsync(buf, ct).ConfigureAwait(false);
                if (read == 0)
                    break;
                total += read;
                if (total > MaxLxMusicResponseBytes)
                    return null;
                ms.Write(buf, 0, read);
            }

            ms.Position = 0;
            LxMusicStatusDto? dto = JsonSerializer.Deserialize(ms, WaipWindowsJsonContext.Default.LxMusicStatusDto);
            if (dto is null || !string.Equals(dto.Status, "playing", StringComparison.OrdinalIgnoreCase))
                return null;

            string title = dto.Name?.Trim() ?? string.Empty;
            if (title.Length == 0)
                return null;

            return new MediaSnapshot(
                ObservedAtUtc: _time.GetUtcNow(),
                MonotonicTimestamp: _time.GetTimestamp(),
                SourceAppId: "lx-music-desktop.exe",
                SourceDisplayName: "LX Music",
                Title: title,
                Artist: string.IsNullOrWhiteSpace(dto.Singer) ? null : dto.Singer.Trim(),
                Album: string.IsNullOrWhiteSpace(dto.AlbumName) ? null : dto.AlbumName.Trim(),
                IsPlaying: true,
                IsTransientGap: false);
        }
        catch
        {
            return null;
        }
    }

    private static (string ExeLower, string FriendlyName) NormalizeSmtcSourceApp(string aumid)
    {
        if (string.IsNullOrWhiteSpace(aumid))
            return (string.Empty, string.Empty);

        string trimmed = aumid.Trim();
        string lower = trimmed.ToLowerInvariant();

        if (lower.Contains("spotify", StringComparison.Ordinal))
            return ("spotify.exe", "Spotify");
        if (lower.Contains("applemusic", StringComparison.Ordinal) || lower.Contains("appleinc.applemusic", StringComparison.Ordinal))
            return ("applemusic.exe", "Apple Music");
        if (lower.Contains("zunemusic", StringComparison.Ordinal) || lower.Contains("microsoft.media.player", StringComparison.Ordinal))
            return ("microsoft.media.player.exe", "Media Player");
        if (lower.Contains("cloudmusic", StringComparison.Ordinal))
            return ("cloudmusic.exe", "网易云音乐");
        if (lower.Contains("qqmusic", StringComparison.Ordinal))
            return ("qqmusic.exe", "QQ音乐");
        if (lower.Contains("foobar2000", StringComparison.Ordinal))
            return ("foobar2000.exe", "foobar2000");
        if (lower.Contains("lx-music", StringComparison.Ordinal))
            return ("lx-music-desktop.exe", "LX Music");
        if (lower.Contains("cider", StringComparison.Ordinal))
            return ("cider.exe", "Cider");
        if (lower.Contains("musicbee", StringComparison.Ordinal))
            return ("musicbee.exe", "MusicBee");

        // Extract exe basename if AUMID is a Win32 path or ends with .exe
        int bangIdx = lower.IndexOf('!');
        string beforeBang = bangIdx > 0 ? lower[..bangIdx] : lower;
        string fileName = Path.GetFileName(beforeBang);
        if (fileName.EndsWith(".exe", StringComparison.Ordinal))
            return (fileName, Path.GetFileNameWithoutExtension(fileName));

        return (lower, trimmed);
    }

    private static bool IsInConfiguredAllowlist(string sourceExeLower, IReadOnlyList<string> allowlist)
    {
        for (int i = 0; i < allowlist.Count; i++)
        {
            if (string.Equals(allowlist[i], sourceExeLower, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool AreEquivalent(MediaSnapshot? a, MediaSnapshot? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null)
            return false;

        return a.IsPlaying == b.IsPlaying
               && a.IsTransientGap == b.IsTransientGap
               && string.Equals(a.SourceAppId, b.SourceAppId, StringComparison.Ordinal)
               && string.Equals(a.Title, b.Title, StringComparison.Ordinal)
               && string.Equals(a.Artist, b.Artist, StringComparison.Ordinal)
               && string.Equals(a.Album, b.Album, StringComparison.Ordinal);
    }

    private void DetachSmtc()
    {
        GlobalSystemMediaTransportControlsSessionManager? mgr = _smtcManager;
        _smtcManager = null;
        if (mgr is not null)
        {
            try { mgr.SessionsChanged -= OnSmtcSessionsChanged; } catch { }
        }

        lock (_sessionOrderLock)
        {
            foreach (var s in _subscribedSessions)
            {
                try
                {
                    s.PlaybackInfoChanged -= OnSmtcSessionUpdated;
                    s.MediaPropertiesChanged -= OnSmtcSessionUpdated;
                }
                catch { }
            }
            _subscribedSessions.Clear();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        DetachSmtc();
        _channel.Writer.TryComplete();
        _evalSignal.Dispose();
        _lxHttpClient.Dispose();
    }

    private readonly record struct ScoredMediaCandidate(
        MediaSnapshot Snapshot,
        int PriorityRank,
        long PlayingSinceTs);
}
