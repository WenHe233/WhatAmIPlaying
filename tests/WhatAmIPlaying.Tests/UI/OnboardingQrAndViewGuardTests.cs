namespace WhatAmIPlaying.Tests.UI;

using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia.Media;
using Ursa.Controls;
using WhatAmIPlaying.Core.Arbitration;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.UI.Localization;
using WhatAmIPlaying.UI.Services;
using WhatAmIPlaying.UI.ViewModels;
using Xunit;

[Collection("Localization")]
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
        Assert.False(vm.ShowRefreshQrButton);
        Assert.Equal(vm.Loc["Onboarding.Auth.QrExpiredTitle"], vm.QrStatusCaption);
    }

    [Fact]
    public async Task OnboardingViewModel_OverlappingStartQrLogin_CanRefreshDuringLiveSessionWithoutClobberingState()
    {
        var firstReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondProceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int callCount = 0;

        var controller = new StubAppController(customQrStream: ct =>
        {
            int id = Interlocked.Increment(ref callCount);
            return Task.FromResult(id == 1 ? StreamFirst(ct) : StreamSecond(ct));
        });

        async IAsyncEnumerable<UiAuthProgress> StreamFirst([EnumeratorCancellation] CancellationToken ct)
        {
            yield return new UiAuthProgress.Connecting();
            yield return new UiAuthProgress.QrCodeReady("https://s.team/q/1/1111111", DateTimeOffset.UtcNow.AddSeconds(30));
            firstReady.TrySetResult();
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
        await firstReady.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // During a live QR session, Refresh QR MUST remain executable (AllowConcurrentExecutions = true)!
        Assert.True(vm.HasQrCode);
        Assert.False(vm.IsAuthBusy);
        Assert.True(vm.StartQrLoginCommand.CanExecute(null));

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
    public async Task OnboardingViewModel_PostSignOutReset_ClearsSignedInStateAndAutoStartsQr()
    {
        var signedInProfile = new AccountProfile("steam:1", "user", 76561198000000001UL, "SignedPlayer", DateTimeOffset.UtcNow.AddDays(90));
        var controller = new StubAppController { SignedInAccount = signedInProfile };

        var vm = new OnboardingViewModel(
            controller,
            new StubWindowsHost(),
            new UiToastService(),
            () => Task.CompletedTask,
            qrGeometryBuilder: _ => new PathGeometry(),
            dispatchToUi: static action => { action(); return Task.CompletedTask; });

        await vm.InitializeAsync(startAtStep: 1, TestContext.Current.CancellationToken);
        Assert.True(vm.IsSignedIn);
        Assert.Equal("SignedPlayer", vm.SignedInAccountName);

        // Simulate Sign-Out and re-entering onboarding: IsSignedIn must reset to false and QR must auto-start!
        controller.SignedInAccount = null;
        controller.EnqueueQrSequence(
            new UiAuthProgress.Connecting(),
            new UiAuthProgress.QrCodeReady("https://s.team/q/1/9999999", DateTimeOffset.UtcNow.AddSeconds(30)));

        await vm.InitializeAsync(startAtStep: 1, TestContext.Current.CancellationToken);
        Assert.False(vm.IsSignedIn);
        Assert.Null(vm.SignedInAccountName);
        Assert.True(vm.HasQrCode);
        Assert.Equal("https://s.team/q/1/9999999", vm.ActiveQrChallengeUrl);

        // Empty credentials must surface an inline validation error instead of silently no-oping
        vm.SelectCredentialAuthModeCommand.Execute(null);
        await vm.StartCredentialLoginCommand.ExecuteAsync(null);
        Assert.False(string.IsNullOrWhiteSpace(vm.AuthErrorMessage));
    }

    [Fact]
    public void AllUiViewsStylesAndIcons_PassLayoutScrollNavDrawerAndVectorGuards()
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

            // Never wrap content in <u:Loading ...> or use <u:Timeline> or CornerRadius="999"
            Assert.DoesNotContain("<u:Loading ", text, StringComparison.Ordinal);
            Assert.DoesNotContain("<u:Loading>", text, StringComparison.Ordinal);
            Assert.DoesNotContain("<u:Timeline", text, StringComparison.Ordinal);
            Assert.DoesNotContain("CornerRadius=\"999\"", text, StringComparison.Ordinal);
            Assert.False(text.Contains("Value=\"999\"", StringComparison.Ordinal) && rel.EndsWith("WaipStyles.axaml", StringComparison.OrdinalIgnoreCase),
                $"Found CornerRadius 999 in {rel}");

            // Zero u:EnumSelector (reflection / raw English / exposes PlatformKind.Unknown) and zero u:SelectionList
            Assert.DoesNotContain("u:EnumSelector", text, StringComparison.Ordinal);
            Assert.DoesNotContain("u:SelectionList", text, StringComparison.Ordinal);

            // Zero <ScrollViewer Padding="..."> anywhere (causes bottom 53–72px clipping in Avalonia 11.3!)
            Assert.False(Regex.IsMatch(text, @"<ScrollViewer\b[^>]*\bPadding\s*="),
                $"ScrollViewer must never set Padding directly (causes bottom clipping): {rel}");

            // Zero ToggleButton with Mode=OneWay (self-unchecking active chip/tab bug)
            Assert.False(Regex.IsMatch(text, @"<ToggleButton\b[^>]*Mode=OneWay"),
                $"ToggleButton with Mode=OneWay self-unchecks on click in {rel}");

            if (rel.Contains($"{Path.DirectorySeparatorChar}Views{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                XDocument doc = XDocument.Parse(text);

                // Every <ScrollViewer> in views must disable horizontal scrolling and never be nested inside another <ScrollViewer>
                foreach (XElement sv in doc.Descendants().Where(e => e.Name.LocalName == "ScrollViewer"))
                {
                    XAttribute? hVis = sv.Attribute("HorizontalScrollBarVisibility");
                    Assert.True(hVis is not null && string.Equals(hVis.Value, "Disabled", StringComparison.Ordinal),
                        $"Vertical ScrollViewer in {rel} must set HorizontalScrollBarVisibility=\"Disabled\".");

                    bool hasAncestorScrollViewer = sv.Ancestors().Any(a => a.Name.LocalName == "ScrollViewer");
                    Assert.False(hasAncestorScrollViewer, $"Nested ScrollViewer mouse-wheel trap detected in {rel}.");
                }

                // Every <u:LoadingContainer> must stretch horizontally so inner lists never collapse to centered columns
                foreach (XElement lc in doc.Descendants().Where(e => e.Name.LocalName == "LoadingContainer"))
                {
                    Assert.Equal("Stretch", lc.Attribute("HorizontalContentAlignment")?.Value);
                }
            }
        }

        // MainShellView specific guards: IconBinding, HeaderBinding, TwoWay collapsed binding, OverlayDialogHost inside SafeAreaPadding
        string mainShellPath = Path.Combine(uiDir, "Views", "MainShellView.axaml");
        string mainShellText = File.ReadAllText(mainShellPath);
        Assert.Contains("IconBinding=", mainShellText, StringComparison.Ordinal);
        Assert.Contains("HeaderBinding=", mainShellText, StringComparison.Ordinal);
        Assert.Contains("IsHorizontalCollapsed=\"{Binding IsNavCollapsed, Mode=TwoWay}\"", mainShellText, StringComparison.Ordinal);

        XDocument shellDoc = XDocument.Parse(mainShellText);
        XElement? overlayHost = shellDoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "OverlayDialogHost");
        Assert.NotNull(overlayHost);
        Assert.True(
            overlayHost!.Ancestors().Any(a => a.Name.LocalName == "Grid" && a.Attribute("Margin")?.Value == "{Binding SafeAreaPadding}"),
            "OverlayDialogHost must live inside the SafeAreaPadding Grid.");

        // WaipIcons.axaml guard: every StreamGeometry subpath must close with Z/z (zero 1D stroke-only paths!)
        string iconsPath = Path.Combine(uiDir, "Assets", "WaipIcons.axaml");
        XDocument iconsDoc = XDocument.Parse(File.ReadAllText(iconsPath));
        List<XElement> geometries = iconsDoc.Descendants().Where(e => e.Name.LocalName == "StreamGeometry").ToList();
        Assert.NotEmpty(geometries);
        foreach (XElement geo in geometries)
        {
            string key = geo.Attributes().FirstOrDefault(a => a.Name.LocalName == "Key")?.Value ?? "(unknown)";
            string pathData = geo.Value.Trim();
            Assert.False(string.IsNullOrWhiteSpace(pathData), $"Empty StreamGeometry for {key}");

            string[] subpaths = Regex.Split(pathData, @"(?=[Mm])")
                .Where(static s => !string.IsNullOrWhiteSpace(s))
                .ToArray();
            Assert.NotEmpty(subpaths);
            foreach (string sub in subpaths)
            {
                Assert.True(
                    sub.TrimEnd().EndsWith('Z') || sub.TrimEnd().EndsWith('z'),
                    $"Icon {key} contains an open stroke-only subpath '{sub}' which renders broken/invisible in PathIcon.");
            }
        }

        // UiDialogService guard: disables overlapping Ursa close button and applies WaipDrawer/WaipDialog style classes
        string dialogSvcText = File.ReadAllText(Path.Combine(uiDir, "Services", "UiDialogService.cs"));
        Assert.Contains("IsCloseButtonVisible = false", dialogSvcText, StringComparison.Ordinal);
        Assert.Contains("StyleClass = DrawerStyleClass", dialogSvcText, StringComparison.Ordinal);
        Assert.Contains("StyleClass = DialogStyleClass", dialogSvcText, StringComparison.Ordinal);

        // WaipStyles guards: hides Ursa PART_CloseButton on WaipDialog/WaipDrawer, wraps FormItem AccessText & WaipPageTitle
        string stylesText = File.ReadAllText(Path.Combine(uiDir, "Styles", "WaipStyles.axaml"));
        Assert.Contains("u|CustomDialogControl.WaipDialog /template/ Button#PART_CloseButton", stylesText, StringComparison.Ordinal);
        Assert.Contains("u|CustomDrawerControl.WaipDrawer /template/ Button#PART_CloseButton", stylesText, StringComparison.Ordinal);
        Assert.Contains("u|FormItem /template/ AccessText", stylesText, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"Selector=""TextBlock\.WaipPageTitle""[\s\S]*?TextWrapping""\s+Value=""Wrap"""), stylesText);

        // RulesView guard: no unbounded nested ListBox inside outer ScrollViewer
        string rulesViewText = File.ReadAllText(Path.Combine(uiDir, "Views", "RulesView.axaml"));
        Assert.DoesNotContain("<ListBox", rulesViewText, StringComparison.Ordinal);

        // DashboardView guard: DualBadge binds semantic state Background/Foreground (never default green on error/pause)
        string dashboardViewText = File.ReadAllText(Path.Combine(uiDir, "Views", "DashboardView.axaml"));
        Assert.Contains("Background=\"{Binding StateSoftBackground}\"", dashboardViewText, StringComparison.Ordinal);
        Assert.Contains("Foreground=\"{Binding StateAccentBrush}\"", dashboardViewText, StringComparison.Ordinal);
    }

    [Fact]
    public void RuleEditorViewModel_ValidatesEmptyTemplateBrowserLockNoUnknownPlatformAndDeferredBlankError()
    {
        var editor = new RuleEditorViewModel(existing: null, defaultPlatform: PlatformKind.Unknown);

        // Never expose PlatformKind.Unknown
        Assert.DoesNotContain(editor.PlatformOptions, o => o.Value == PlatformKind.Unknown);
        Assert.Equal(PlatformKind.Windows, editor.Platform);

        // On initial blank new-rule open, CanSave is false, ValidationError is a clear sentence,
        // and VisibleValidationError stays hidden until user interacts or attempts save
        Assert.False(editor.CanSave);
        Assert.NotNull(editor.ValidationError);
        Assert.Null(editor.VisibleValidationError);

        // Attempting save reveals the clear validation sentence
        editor.SaveRuleCommand.Execute(null);
        Assert.NotNull(editor.VisibleValidationError);

        // Entering a valid target allows save, then clearing DisplayTemplate blocks save!
        editor.TargetPlatformId = "mygame.exe";
        Assert.True(editor.CanSave);

        editor.DisplayTemplate = "   ";
        Assert.False(editor.CanSave);
        Assert.NotNull(editor.VisibleValidationError);

        // Browser executable coerces TrackingMode to ForegroundOnly and disables AllowRawWindowTitle
        editor.DisplayTemplate = "{app}";
        editor.TrackingMode = TrackingMode.ProcessLifetime;
        editor.AllowRawWindowTitle = true;
        editor.TargetPlatformId = "chrome.exe";
        Assert.True(editor.IsKnownBrowser);
        Assert.Equal(TrackingMode.ForegroundOnly, editor.TrackingMode);
        Assert.False(editor.AllowRawWindowTitle);

        // Over-limit UTF-8 text raises IsOverByteLimit
        editor.DisplayTemplate = new string('中', 50); // 150 UTF-8 bytes > 128 B
        Assert.True(editor.IsOverByteLimit);
    }

    [Fact]
    public async Task SyncBackupViewModel_E2ePassphrasePersistsImmediatelyAndSyncNowSavesDirtyConfigFirst()
    {
        var controller = new StubAppController();
        var vm = new SyncBackupViewModel(controller, new StubWindowsHost(), new UiToastService(), new UiDialogService());
        await vm.LoadAsync(TestContext.Current.CancellationToken);

        vm.Provider = SyncProviderKind.WebDav;
        vm.WebDavEndpointUrl = "https://dav.example.com/waip/";

        // Setting E2E passphrase must write secret AND immediately persist E2eEncryptionEnabled=true to LocalDeviceConfig!
        await vm.ApplyAndPersistE2ePassphraseAsync("super-secret-passphrase");
        Assert.True(vm.E2eEncryptionEnabled);
        Assert.False(vm.IsDirty);
        Assert.Contains(controller.SavedSecrets, s => s.Kind == SyncSecretKind.E2ePassphrase);
        Assert.NotNull(controller.LastSavedLocalConfig);
        Assert.True(controller.LastSavedLocalConfig!.SyncTarget.E2eEncryptionEnabled);
        Assert.Equal(SyncProviderKind.WebDav, controller.LastSavedLocalConfig.SyncTarget.Provider);

        // Modifying endpoint and clicking Sync Now must save LocalDeviceConfig BEFORE triggering sync
        vm.WebDavEndpointUrl = "https://dav2.example.com/waip/";
        Assert.True(vm.IsDirty);
        await vm.TriggerSyncNowCommand.ExecuteAsync(null);
        Assert.False(vm.IsDirty);
        Assert.Equal("https://dav2.example.com/waip/", controller.LastSavedLocalConfig.SyncTarget.WebDavEndpointUrl);
        Assert.Equal(1, controller.TriggerSyncCallCount);

        // Empty JSON import must not call ImportConfigJsonAsync
        vm.JsonTransferText = "   ";
        await vm.ImportLocalJsonCommand.ExecuteAsync(null);
        Assert.Equal(0, controller.ImportJsonCallCount);
    }

    [Fact]
    public async Task SettingsPresetsRulesAndMusicViewModels_PersistThemeRollbackFailuresAndCleanNoOpOverrides()
    {
        var controller = new StubAppController();
        var host = new StubWindowsHost();
        var toast = new UiToastService();

        // 1. Settings: theme persists to LocalDeviceConfig and reloads cleanly
        var settingsVm = new SettingsDiagnosticsViewModel(controller, host, toast, () => { });
        await settingsVm.LoadAsync(TestContext.Current.CancellationToken);
        settingsVm.SelectedTheme = "Dark";
        await settingsVm.SaveSettingsCommand.ExecuteAsync(null);
        Assert.NotNull(controller.LastSavedLocalConfig);
        Assert.Equal("Dark", controller.LastSavedLocalConfig!.UiTheme);
        Assert.False(settingsVm.IsDirty);

        // 2. Presets: disabling then re-enabling removes empty no-op RuleOverride; save failure rolls back IsEnabled
        var samplePreset = new PresetRule(
            "preset-genshin",
            PlatformKind.Windows,
            "yuanshen.exe",
            PriorityTier.NonSteamGame,
            TrackingMode.ProcessLifetime,
            new Dictionary<string, string> { ["zh-CN"] = "原神", ["en-US"] = "Genshin Impact" },
            null,
            null,
            "game");
        controller.BuiltInPresets = [samplePreset];
        var presetsVm = new PresetsViewModel(controller, toast, new UiDialogService(), () => false);
        await presetsVm.LoadAsync(TestContext.Current.CancellationToken);
        PresetItemViewModel presetItem = Assert.Single(presetsVm.FilteredPresets);

        presetItem.IsEnabled = false;
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.True(presetItem.HasOverride);
        Assert.Single(controller.LastSavedAppConfig!.PresetOverrides);

        // Re-enabling back to default removes the empty no-op override cleanly
        presetItem.IsEnabled = true;
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(presetItem.HasOverride);
        Assert.Empty(controller.LastSavedAppConfig!.PresetOverrides);

        // Failing save rolls back preset IsEnabled in-place
        controller.ThrowOnSaveAppConfig = true;
        presetItem.IsEnabled = false;
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.True(presetItem.IsEnabled);
        controller.ThrowOnSaveAppConfig = false;

        // 3. Rules: failing toggle save rolls back IsEnabled without clearing FilteredRules
        var customRule = new Rule(
            "rule-1",
            PlatformKind.Windows,
            "starrail.exe",
            PriorityTier.NonSteamGame,
            TrackingMode.ProcessLifetime,
            "Star Rail",
            null,
            null,
            null,
            false,
            true,
            DateTimeOffset.UtcNow);
        controller.SetCurrentAppConfig(AppConfig.CreateDefault() with { CustomRules = [customRule] });
        var rulesVm = new RulesViewModel(controller, host, toast, new UiDialogService(), () => false);
        await rulesVm.LoadAsync(TestContext.Current.CancellationToken);
        RuleListItemViewModel ruleItem = Assert.Single(rulesVm.FilteredRules);
        controller.ThrowOnSaveAppConfig = true;
        ruleItem.IsEnabled = false;
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.True(ruleItem.IsEnabled);
        Assert.Same(ruleItem, Assert.Single(rulesVm.FilteredRules));
        controller.ThrowOnSaveAppConfig = false;

        // 4. MusicSync: hard-denied entries are removed from UI collection AND saved AppConfig
        var musicVm = new MusicSyncViewModel(controller, host, toast);
        await musicVm.LoadAsync(TestContext.Current.CancellationToken);
        musicVm.AllowedMediaSources.Add("spotify.exe");
        musicVm.AllowedMediaSources.Add("keepassxc.exe");
        await musicVm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(["spotify.exe"], musicVm.AllowedMediaSources);
        Assert.Equal(["spotify.exe"], controller.LastSavedAppConfig!.AllowedMediaSources);
    }

    [Fact]
    public async Task PassiveOfflineWarning_DashboardAndLiveInspector_ShowsLocalizedWarningAndEnablesAutoOnlineInOneClick()
    {
        Assert.Equal(PersonaOnlineMode.AutoOnlineWhenReporting, AppConfig.CreateDefault().PersonaOnlineMode);
        Assert.Equal(PersonaOnlineMode.AutoOnlineWhenReporting, MatchExplanation.Initial.ConfiguredPersonaMode);

        string originalLang = LocalizationService.Current.CurrentLanguage;
        try
        {
            LocalizationService.Current.SetLanguage("en-US");

            var controller = new StubAppController(
                initialConfig: AppConfig.CreateDefault() with { PersonaOnlineMode = PersonaOnlineMode.PassiveOnly });
            var toast = new UiToastService();
            var host = new StubWindowsHost();

            var dashboardVm = new DashboardViewModel(controller, host, toast, _ => { }, () => { });
            var inspectorVm = new LiveInspectorViewModel(controller, toast, (_, _) => Task.CompletedTask);
            var settingsVm = new SettingsDiagnosticsViewModel(controller, host, toast, () => { });

            // Settings default must be AutoOnlineWhenReporting and toggle cleanly
            Assert.Equal(PersonaOnlineMode.AutoOnlineWhenReporting, settingsVm.PersonaOnlineMode);
            Assert.True(settingsVm.IsAutoOnlineMode);
            Assert.False(settingsVm.IsPassiveOnlyMode);
            settingsVm.SelectPassiveOnlyModeCommand.Execute(null);
            Assert.Equal(PersonaOnlineMode.PassiveOnly, settingsVm.PersonaOnlineMode);
            Assert.True(settingsVm.IsPassiveOnlyMode);
            settingsVm.SelectAutoOnlineModeCommand.Execute(null);
            Assert.Equal(PersonaOnlineMode.AutoOnlineWhenReporting, settingsVm.PersonaOnlineMode);
            Assert.True(settingsVm.IsAutoOnlineMode);

            // Simulate live snapshot matching user's preview screenshot: Connected + ActiveOwner + Offline / PassiveOnly
            var passiveOfflineMatch = MatchExplanation.Initial with
            {
                ForegroundPlatformId = "antigravity.exe",
                ForegroundDisplayLabel = "Antigravity",
                Verdict = RuleVerdictKind.MatchedRule,
                MatchedRuleId = "custom-antigravity",
                ProposedDisplayText = "Antigravity",
                ProposedTier = PriorityTier.WhitelistedApp,
                ArbitrationState = ArbitrationStateKind.ActiveOwner,
                ObservedPersona = ObservedPersonaKind.Offline,
                ConfiguredPersonaMode = PersonaOnlineMode.PassiveOnly,
                IsSteamConnected = true,
                ModIdEchoVerified = false
            };
            var snapshot = new DashboardSnapshot(
                PresenceVisualState.Playing,
                SignedInAccount: new AccountProfile("steam:1", "user", 76561198000000001UL, "Player", DateTimeOffset.UtcNow.AddDays(90)),
                ActiveBroadcastText: "Antigravity",
                ActiveBroadcastTier: PriorityTier.WhitelistedApp,
                PrivacyPause: new PrivacyPauseState(true, false, null, DateTimeOffset.UtcNow.AddMinutes(15)),
                LiveMatch: passiveOfflineMatch,
                IsDaemonRunning: true,
                AppVersion: "0.1.0");

            dashboardVm.ApplySnapshot(snapshot);
            inspectorVm.ApplySnapshot(snapshot);

            Assert.True(dashboardVm.ShowPassiveOfflineWarning);
            Assert.True(dashboardVm.HasPrivacyPauseStatusText);
            Assert.True(inspectorVm.ShowPassiveOfflineWarning);
            Assert.Equal(TimelineItemType.Warning, inspectorVm.Stage5Type);
            Assert.Contains("(Session Offline · PassiveOnly)", inspectorVm.Stage5Detail, StringComparison.Ordinal);

            // Switching UI language to zh-CN updates Stage 5 live!
            LocalizationService.Current.SetLanguage("zh-CN");
            Assert.Contains("会话离线", inspectorVm.Stage5Detail, StringComparison.Ordinal);

            // Clicking 1-click enable from Dashboard saves AutoOnlineWhenReporting and hides banner
            await dashboardVm.EnableAutoOnlineCommand.ExecuteAsync(null);
            Assert.False(dashboardVm.ShowPassiveOfflineWarning);
            Assert.NotNull(controller.LastSavedAppConfig);
            Assert.Equal(PersonaOnlineMode.AutoOnlineWhenReporting, controller.LastSavedAppConfig!.PersonaOnlineMode);

            // Re-seed PassiveOnly config and test 1-click enable from LiveInspector
            controller.SetCurrentAppConfig(AppConfig.CreateDefault() with { PersonaOnlineMode = PersonaOnlineMode.PassiveOnly });
            await inspectorVm.EnableAutoOnlineCommand.ExecuteAsync(null);
            Assert.False(inspectorVm.ShowPassiveOfflineWarning);
            Assert.Equal(PersonaOnlineMode.AutoOnlineWhenReporting, controller.LastSavedAppConfig!.PersonaOnlineMode);
            Assert.Equal(TimelineItemType.Success, inspectorVm.Stage5Type);
            Assert.DoesNotContain("会话离线", inspectorVm.Stage5Detail, StringComparison.Ordinal);
        }
        finally
        {
            LocalizationService.Current.SetLanguage(originalLang);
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
        public Task<bool> CopyTextAsync(string text, CancellationToken ct = default) => Task.FromResult(true);
        public Task<IReadOnlyList<ConfigBackupEntry>> ListLocalBackupsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ConfigBackupEntry>>([]);
        public Task<AppConfig?> RestoreLocalBackupAsync(string backupId, CancellationToken ct = default)
            => Task.FromResult<AppConfig?>(null);
        public Task<WindowsUpdateCheckResult?> CheckForWindowsUpdatesAsync(CancellationToken ct = default)
            => Task.FromResult<WindowsUpdateCheckResult?>(null);
        public Task<AndroidHealthSnapshot?> GetAndroidHealthSnapshotAsync(CancellationToken ct = default)
            => Task.FromResult<AndroidHealthSnapshot?>(null);
    }

    private sealed class StubAppController : IAppController
    {
        private readonly Queue<UiAuthProgress[]> _qrSequences = new();
        private readonly Func<CancellationToken, Task<IAsyncEnumerable<UiAuthProgress>>>? _customQrStream;
        private AppConfig _currentAppConfig;
        private LocalDeviceConfig _currentLocalConfig;

        public StubAppController(
            Func<CancellationToken, Task<IAsyncEnumerable<UiAuthProgress>>>? customQrStream = null,
            AppConfig? initialConfig = null)
        {
            _customQrStream = customQrStream;
            _currentAppConfig = initialConfig ?? AppConfig.CreateDefault();
            _currentLocalConfig = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Windows));
        }

        public AccountProfile? SignedInAccount { get; set; }
        public IReadOnlyList<PresetRule> BuiltInPresets { get; set; } = [];
        public bool ThrowOnSaveAppConfig { get; set; }
        public AppConfig? LastSavedAppConfig { get; private set; }
        public LocalDeviceConfig? LastSavedLocalConfig { get; private set; }
        public List<SyncSecret> SavedSecrets { get; } = [];
        public int TriggerSyncCallCount { get; private set; }
        public int ImportJsonCallCount { get; private set; }

        public void SetCurrentAppConfig(AppConfig cfg) => _currentAppConfig = cfg;

        public void EnqueueQrSequence(params UiAuthProgress[] items) => _qrSequences.Enqueue(items);

        public Task<DashboardSnapshot> GetDashboardSnapshotAsync(CancellationToken ct)
            => Task.FromResult(new DashboardSnapshot(
                PresenceVisualState.ConnectedIdle,
                SignedInAccount: SignedInAccount,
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
            => Task.FromResult(_currentAppConfig);

        public Task SaveAppConfigAsync(AppConfig config, CancellationToken ct)
        {
            if (ThrowOnSaveAppConfig)
                throw new InvalidOperationException("Simulated save error");

            _currentAppConfig = config;
            LastSavedAppConfig = config;
            return Task.CompletedTask;
        }

        public Task<LocalDeviceConfig> GetLocalDeviceConfigAsync(CancellationToken ct)
            => Task.FromResult(_currentLocalConfig);

        public Task SaveLocalDeviceConfigAsync(LocalDeviceConfig config, CancellationToken ct)
        {
            _currentLocalConfig = config;
            LastSavedLocalConfig = config;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SelectableApp>> ListSelectableAppsAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<SelectableApp>>([]);

        public Task<IReadOnlyList<PresetRule>> ListBuiltInPresetsAsync(CancellationToken ct)
            => Task.FromResult(BuiltInPresets);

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

        public Task SaveSyncSecretAsync(SyncSecret secret, CancellationToken ct)
        {
            SavedSecrets.Add(secret);
            return Task.CompletedTask;
        }

        public Task<SyncOperationResult> TriggerSyncAsync(CancellationToken ct)
        {
            TriggerSyncCallCount++;
            return Task.FromResult(new SyncOperationResult(true, "OK", 0, 0, 0));
        }

        public Task<SyncOperationResult> TestSyncTargetAsync(SyncTargetConfig target, SyncSecret? authSecret, CancellationToken ct)
            => Task.FromResult(new SyncOperationResult(true, "OK", 0, 0, 0));

        public Task<string> ExportConfigJsonAsync(CancellationToken ct) => Task.FromResult("{}");

        public Task<SyncOperationResult> ImportConfigJsonAsync(string json, CancellationToken ct)
        {
            ImportJsonCallCount++;
            return Task.FromResult(new SyncOperationResult(true, "OK", 0, 0, 0));
        }

        public Task<IReadOnlyList<DiagnosticEvent>> GetRecentDiagnosticsAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<DiagnosticEvent>>([]);

        public Task<string> BuildSanitizedDiagnosticReportAsync(CancellationToken ct) => Task.FromResult("");
        public Task RequestDaemonShutdownAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
