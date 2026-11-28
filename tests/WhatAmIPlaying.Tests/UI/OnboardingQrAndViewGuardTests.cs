namespace WhatAmIPlaying.Tests.UI;

using System.Runtime.CompilerServices;
using Avalonia.Media;
using WhatAmIPlaying.Core.Arbitration;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.UI.Services;
using WhatAmIPlaying.UI.ViewModels;
using Xunit;

public sealed class OnboardingQrAndViewGuardTests
{
    [Theory]
    [InlineData("https://s.team/q/1/10346847118290261441")]
    [InlineData("https://s.team/q/1/14190831405988888692")]
    public void QrCodeVectorBuilder_BuildRuns_ProducesValidFinderPatternsAndBoundedMatrix(string steamQrUrl)
    {
        QrCodeVectorBuilder.QrVectorData data = QrCodeVectorBuilder.BuildRuns(steamQrUrl);

        Assert.True(data.Size >= 21, $"Expected QR matrix >= 21, got {data.Size}");
        Assert.NotEmpty(data.Runs);

        // Reconstruct boolean matrix from runs and verify bounds + 3 corner finder patterns
        bool[,] matrix = new bool[data.Size, data.Size];
        int darkCount = 0;
        foreach (QrCodeVectorBuilder.QrModuleRun run in data.Runs)
        {
            Assert.InRange(run.X, 0, data.Size - 1);
            Assert.InRange(run.Y, 0, data.Size - 1);
            Assert.True(run.Width > 0 && run.X + run.Width <= data.Size);

            for (int dx = 0; dx < run.Width; dx++)
            {
                Assert.False(matrix[run.X + dx, run.Y], "Overlapping QR module runs detected.");
                matrix[run.X + dx, run.Y] = true;
                darkCount++;
            }
        }

        // Standard QR top-left, top-right, and bottom-left 7x7 finder outer borders must be solid dark
        for (int i = 0; i < 7; i++)
        {
            Assert.True(matrix[i, 0]);
            Assert.True(matrix[0, i]);
            Assert.True(matrix[data.Size - 7 + i, 0]);
            Assert.True(matrix[i, data.Size - 7]);
        }

        double density = darkCount / (double)(data.Size * data.Size);
        Assert.InRange(density, 0.25, 0.75);
    }

    [Fact]
    public async Task OnboardingViewModel_AutoStartsQrAndTransitionsCleanlyThroughLoadingReadyErrorAndExpiry()
    {
        const string url = "https://s.team/q/1/10346847118290261441";
        var controller = new StubAppController();
        controller.EnqueueQrSequence(
            new UiAuthProgress.Connecting(),
            new UiAuthProgress.QrCodeReady(url, DateTimeOffset.UtcNow.AddSeconds(30)));

        var vm = new OnboardingViewModel(
            controller,
            new StubWindowsHost(),
            new UiToastService(),
            () => Task.CompletedTask,
            qrGeometryBuilder: _ => new PathGeometry(),
            dispatchToUi: static action => { action(); return Task.CompletedTask; });

        await vm.InitializeAsync(startAtStep: 1, TestContext.Current.CancellationToken);

        Assert.True(vm.UseQrAuth);
        Assert.True(vm.HasQrCode);
        Assert.Equal(url, vm.ActiveQrChallengeUrl);
        Assert.False(vm.ShowQrLoadingState);
        Assert.False(vm.ShowQrErrorState);
        Assert.False(vm.IsQrExpired);
        Assert.Null(vm.AuthErrorMessage);

        // Next attempt fails with STEAM_CONNECT_FAILED -> displays localized inline error inside QR area
        controller.EnqueueQrSequence(
            new UiAuthProgress.Connecting(),
            new UiAuthProgress.Failed("STEAM_CONNECT_FAILED", IsExpiredOrCancelled: false));

        await vm.StartQrLoginCommand.ExecuteAsync(null);

        Assert.False(vm.HasQrCode);
        Assert.True(vm.ShowQrErrorState);
        Assert.False(vm.ShowTopErrorBanner); // Error shown inline inside QR box, not duplicated in top banner
        Assert.False(string.IsNullOrWhiteSpace(vm.AuthErrorMessage));
        Assert.DoesNotContain("STEAM_CONNECT_FAILED", vm.AuthErrorMessage!, StringComparison.Ordinal);

        // Expiry attempt -> displays IsQrExpired overlay
        controller.EnqueueQrSequence(
            new UiAuthProgress.Connecting(),
            new UiAuthProgress.QrCodeReady(url, DateTimeOffset.UtcNow.AddSeconds(30)),
            new UiAuthProgress.Failed("QR_EXPIRED", IsExpiredOrCancelled: true));

        await vm.StartQrLoginCommand.ExecuteAsync(null);

        Assert.True(vm.IsQrExpired);
        Assert.False(vm.ShowQrErrorState);
    }

    [Fact]
    public async Task OnboardingViewModel_OverlappingStartQrLogin_DoesNotClobberNewerSessionBusyState()
    {
        var firstReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondProceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int callCount = 0;

        var controller = new StubAppController(customQrStream: async (ct) =>
        {
            int id = Interlocked.Increment(ref callCount);
            if (id == 1)
            {
                return StreamFirst(ct);
            }
            return StreamSecond(ct);
        });

        async IAsyncEnumerable<UiAuthProgress> StreamFirst([EnumeratorCancellation] CancellationToken ct)
        {
            yield return new UiAuthProgress.Connecting();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally
            {
                firstReleased.TrySetResult();
            }
        }

        async IAsyncEnumerable<UiAuthProgress> StreamSecond([EnumeratorCancellation] CancellationToken ct)
        {
            yield return new UiAuthProgress.Connecting();
            await secondProceed.Task.WaitAsync(ct);
            yield return new UiAuthProgress.QrCodeReady("https://s.team/q/1/7777777", DateTimeOffset.UtcNow.AddSeconds(30));
        }

        var vm = new OnboardingViewModel(
            controller,
            new StubWindowsHost(),
            new UiToastService(),
            () => Task.CompletedTask,
            qrGeometryBuilder: _ => new PathGeometry(),
            dispatchToUi: static action => { action(); return Task.CompletedTask; });

        Task t1 = vm.StartQrLoginCommand.ExecuteAsync(null);
        Task t2 = vm.StartQrLoginCommand.ExecuteAsync(null);

        await firstReleased.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await t1.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Call #1's finally MUST NOT clobber Call #2's IsAuthBusy=true!
        Assert.True(vm.IsAuthBusy);
        Assert.True(vm.ShowQrLoadingState);

        secondProceed.TrySetResult();
        await t2.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.False(vm.IsAuthBusy);
        Assert.True(vm.HasQrCode);
        Assert.Equal("https://s.team/q/1/7777777", vm.ActiveQrChallengeUrl);
    }

    [Fact]
    public void AllUiViewsAndStyles_ContainZeroRegressionsForUrsaLoadingWrapperTimelineOrAvaloniaEllipseCorners()
    {
        string? repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);

        string uiDir = Path.Combine(repoRoot!, "src", "WhatAmIPlaying.UI");
        string[] axamlFiles = Directory.GetFiles(uiDir, "*.axaml", SearchOption.AllDirectories);
        Assert.NotEmpty(axamlFiles);

        foreach (string file in axamlFiles)
        {
            string text = File.ReadAllText(file);
            string rel = Path.GetRelativePath(repoRoot!, file);

            // Never wrap content in <u:Loading ...> (hides all children when IsLoading=false); use <u:LoadingContainer> or <u:LoadingIcon>
            Assert.DoesNotContain("<u:Loading ", text, StringComparison.Ordinal);
            Assert.DoesNotContain("<u:Loading>", text, StringComparison.Ordinal);

            // Never use <u:Timeline> / <u:TimelineItem> (prints 0001-01-01 00:00:00 by default)
            Assert.DoesNotContain("<u:Timeline", text, StringComparison.Ordinal);

            // Never use CornerRadius="999" (Avalonia/Skia scales rx=width/2, ry=height/2 into ugly ovals!)
            Assert.DoesNotContain("CornerRadius=\"999\"", text, StringComparison.Ordinal);
            Assert.False(text.Contains("Value=\"999\"", StringComparison.Ordinal) && rel.EndsWith("WaipStyles.axaml", StringComparison.OrdinalIgnoreCase),
                $"Found CornerRadius 999 in {rel}");
        }
    }

    private static string? FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "WhatAmIPlaying.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    private sealed class StubWindowsHost : IPlatformUiHost
    {
        public PlatformKind PlatformKind => PlatformKind.Windows;
        public string? OpenAutoStartTaskManagerNote => null;
        public Task<bool> CopyTextAsync(string text) => Task.FromResult(true);
        public Task<IReadOnlyList<ConfigBackupEntry>> ListLocalBackupsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ConfigBackupEntry>>([]);
        public Task<bool> RestoreLocalBackupAsync(string backupId, CancellationToken ct = default)
            => Task.FromResult(false);
        public Task<WindowsUpdateCheckResult?> CheckForWindowsUpdatesAsync(CancellationToken ct = default)
            => Task.FromResult<WindowsUpdateCheckResult?>(null);
        public Task<AndroidHealthSnapshot?> GetAndroidHealthSnapshotAsync(CancellationToken ct = default)
            => Task.FromResult<AndroidHealthSnapshot?>(null);
        public Task RequestAndroidUsageAccessAsync() => Task.CompletedTask;
        public Task RequestAndroidNotificationAccessAsync() => Task.CompletedTask;
        public Task RequestAndroidBatteryExemptionAsync() => Task.CompletedTask;
        public Task OpenAndroidAppDetailsAsync() => Task.CompletedTask;
    }

    private sealed class StubAppController : IAppController
    {
        private readonly Queue<UiAuthProgress[]> _qrSequences = new();
        private readonly Func<CancellationToken, Task<IAsyncEnumerable<UiAuthProgress>>>? _customQrStream;

        public StubAppController(Func<CancellationToken, Task<IAsyncEnumerable<UiAuthProgress>>>? customQrStream = null)
        {
            _customQrStream = customQrStream;
        }

        public void EnqueueQrSequence(params UiAuthProgress[] items) => _qrSequences.Enqueue(items);

        public Task<DashboardSnapshot> GetDashboardSnapshotAsync(CancellationToken ct)
            => Task.FromResult(new DashboardSnapshot(
                PresenceVisualState.ConnectedIdle,
                SignedInAccount: null,
                ActiveBroadcastText: null,
                ActiveBroadcastTier: PriorityTier.Idle,
                PrivacyPause: PrivacyPauseState.Inactive,
                LiveMatch: MatchExplanation.Initial,
                IsDaemonRunning: true,
                AppVersion: "0.1.0"));

        public async IAsyncEnumerable<DashboardSnapshot> SubscribeDashboardAsync([EnumeratorCancellation] CancellationToken ct)
        {
            yield return await GetDashboardSnapshotAsync(ct);
        }

        public Task<AppConfig> GetAppConfigAsync(CancellationToken ct)
            => Task.FromResult(AppConfig.CreateDefault());

        public Task SaveAppConfigAsync(AppConfig config, CancellationToken ct) => Task.CompletedTask;

        public Task<LocalDeviceConfig> GetLocalDeviceConfigAsync(CancellationToken ct)
            => Task.FromResult(LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Windows)));

        public Task SaveLocalDeviceConfigAsync(LocalDeviceConfig config, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<SelectableApp>> ListSelectableAppsAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<SelectableApp>>([]);

        public Task<IReadOnlyList<PresetRule>> ListBuiltInPresetsAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<PresetRule>>([]);

        public Task<Rule> QuickAddRuleAsync(string platformId, string displayName, PriorityTier tier, CancellationToken ct)
            => throw new NotImplementedException();

        public Task SetPrivacyPauseAsync(TimeSpan? duration, bool pause, CancellationToken ct) => Task.CompletedTask;
        public Task ForceClearPresenceAsync(CancellationToken ct) => Task.CompletedTask;

        public async IAsyncEnumerable<UiAuthProgress> StartQrLoginAsync([EnumeratorCancellation] CancellationToken ct)
        {
            if (_customQrStream is not null)
            {
                IAsyncEnumerable<UiAuthProgress> custom = await _customQrStream(ct);
                await foreach (UiAuthProgress p in custom.WithCancellation(ct))
                    yield return p;
                yield break;
            }

            UiAuthProgress[] items = _qrSequences.Count > 0 ? _qrSequences.Dequeue() : [];
            foreach (UiAuthProgress item in items)
            {
                ct.ThrowIfCancellationRequested();
                yield return item;
            }
        }

        public async IAsyncEnumerable<UiAuthProgress> StartCredentialLoginAsync(
            string username,
            char[] passwordBuffer,
            IAuthChallengeResponder responder,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task SignOutAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SaveSyncSecretAsync(SyncSecret secret, CancellationToken ct) => Task.CompletedTask;
        public Task<SyncOperationResult> TriggerSyncAsync(CancellationToken ct) => Task.FromResult(new SyncOperationResult(true, "OK", 0, 0, 0));
        public Task<SyncOperationResult> TestSyncTargetAsync(SyncTargetConfig target, SyncSecret? authSecret, CancellationToken ct) => Task.FromResult(new SyncOperationResult(true, "OK", 0, 0, 0));
        public Task<string> ExportConfigJsonAsync(CancellationToken ct) => Task.FromResult("{}");
        public Task<SyncOperationResult> ImportConfigJsonAsync(string json, CancellationToken ct) => Task.FromResult(new SyncOperationResult(true, "OK", 0, 0, 0));
        public Task<IReadOnlyList<DiagnosticEvent>> GetRecentDiagnosticsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DiagnosticEvent>>([]);
        public Task<string> BuildSanitizedDiagnosticReportAsync(CancellationToken ct) => Task.FromResult("");
        public Task RequestDaemonShutdownAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
