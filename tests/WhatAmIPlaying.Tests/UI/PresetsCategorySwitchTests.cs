namespace WhatAmIPlaying.Tests.UI;

using System.Runtime.CompilerServices;
using WhatAmIPlaying.Core.Arbitration;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Rules;
using WhatAmIPlaying.UI.Localization;
using WhatAmIPlaying.UI.Services;
using WhatAmIPlaying.UI.ViewModels;
using Xunit;

[Collection("Localization")]
public sealed class PresetsCategorySwitchTests
{
    [Fact]
    public void LocalizationService_ZhCnAndEnUs_HaveExactKeyParityAndAnimeGameCategory()
    {
        IReadOnlyDictionary<string, string> zh = LocalizationService.ZhCnTable;
        IReadOnlyDictionary<string, string> en = LocalizationService.EnUsTable;

        string[] missingInEn = zh.Keys.Except(en.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        string[] missingInZh = en.Keys.Except(zh.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToArray();

        Assert.Empty(missingInEn);
        Assert.Empty(missingInZh);
        Assert.Equal(zh.Count, en.Count);

        foreach (KeyValuePair<string, string> pair in zh)
            Assert.False(string.IsNullOrWhiteSpace(pair.Value), $"Empty zh-CN value for '{pair.Key}'.");
        foreach (KeyValuePair<string, string> pair in en)
            Assert.False(string.IsNullOrWhiteSpace(pair.Value), $"Empty en-US value for '{pair.Key}'.");

        Assert.DoesNotContain("73", zh["Presets.Title"], StringComparison.Ordinal);
        Assert.DoesNotContain("73", en["Presets.Title"], StringComparison.Ordinal);

        string originalLang = LocalizationService.Current.CurrentLanguage;
        try
        {
            LocalizationService.Current.SetLanguage("zh-CN");
            Assert.Equal("二次元游戏", LocalizationService.Current.GetCategoryLabel(PresetCategories.AnimeGame));
            Assert.Equal("二次元游戏", LocalizationService.Current.GetCategoryLabel(" ANIME_GAME "));
            Assert.Equal("游戏", LocalizationService.Current.GetCategoryLabel(PresetCategories.Game));
            Assert.Equal("模拟器", LocalizationService.Current.GetCategoryLabel(PresetCategories.Emulator));
            Assert.Equal("创作设计", LocalizationService.Current.GetCategoryLabel(PresetCategories.Creative));
            Assert.Equal("开发工具", LocalizationService.Current.GetCategoryLabel(PresetCategories.Dev));
            Assert.Equal("全部分类", LocalizationService.Current.GetCategoryLabel("all"));

            LocalizationService.Current.SetLanguage("en-US");
            Assert.Equal("Anime Games", LocalizationService.Current.GetCategoryLabel(PresetCategories.AnimeGame));
            Assert.Equal("Anime Games", LocalizationService.Current.GetCategoryLabel(" ANIME_GAME "));
            Assert.Equal("Games", LocalizationService.Current.GetCategoryLabel(PresetCategories.Game));
            Assert.Equal("Emulators", LocalizationService.Current.GetCategoryLabel(PresetCategories.Emulator));
            Assert.Equal("Creative", LocalizationService.Current.GetCategoryLabel(PresetCategories.Creative));
            Assert.Equal("Dev Tools", LocalizationService.Current.GetCategoryLabel(PresetCategories.Dev));
            Assert.Equal("All", LocalizationService.Current.GetCategoryLabel("all"));
        }
        finally
        {
            LocalizationService.Current.SetLanguage(originalLang);
        }
    }

    [Fact]
    public async Task PresetsViewModel_Loads338Presets_FiveCategorySwitchesAndIsolatesAnimeGameFromGame()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var controller = new PresetsTestController(PresetCatalog.BuiltIn);
        using var vm = new PresetsViewModel(controller, new UiToastService(), new UiDialogService(), () => false);

        await vm.LoadAsync(ct);

        Assert.Equal(338, vm.TotalPresetCount);
        Assert.Equal(338, vm.VisiblePresetCount);
        Assert.Equal(338, vm.FilteredPresets.Count);

        Assert.Equal(5, vm.CategorySwitches.Count);
        Assert.Equal(PresetCategories.OrderedAll, vm.CategorySwitches.Select(s => s.CategoryKey).ToArray());

        Dictionary<string, PresetCategorySwitchViewModel> byKey = vm.CategorySwitches.ToDictionary(s => s.CategoryKey, StringComparer.Ordinal);
        Assert.Equal((169, 169, "169 / 169"), (byKey[PresetCategories.AnimeGame].ActiveCount, byKey[PresetCategories.AnimeGame].TotalCount, byKey[PresetCategories.AnimeGame].CountBadgeText));
        Assert.Equal((76, 76, "76 / 76"), (byKey[PresetCategories.Game].ActiveCount, byKey[PresetCategories.Game].TotalCount, byKey[PresetCategories.Game].CountBadgeText));
        Assert.Equal((38, 38, "38 / 38"), (byKey[PresetCategories.Emulator].ActiveCount, byKey[PresetCategories.Emulator].TotalCount, byKey[PresetCategories.Emulator].CountBadgeText));
        Assert.Equal((30, 30, "30 / 30"), (byKey[PresetCategories.Creative].ActiveCount, byKey[PresetCategories.Creative].TotalCount, byKey[PresetCategories.Creative].CountBadgeText));
        Assert.Equal((25, 25, "25 / 25"), (byKey[PresetCategories.Dev].ActiveCount, byKey[PresetCategories.Dev].TotalCount, byKey[PresetCategories.Dev].CountBadgeText));

        Assert.Equal(5, vm.TotalCategoryCount);
        Assert.Equal(5, vm.EnabledCategoryCount);
        Assert.False(vm.HasDisabledCategories);
        Assert.Null(vm.SelectedCategorySwitch);
        Assert.Equal(string.Empty, vm.SelectedCategoryCountBadgeText);
        Assert.False(vm.SelectedCategoryIsEnabled);
        Assert.False(vm.IsSelectedCategoryDisabled);

        // Filter to AnimeGame (169) — strictly isolated from Game
        vm.FilterCategoryAnimeGameCommand.Execute(null);
        Assert.True(vm.IsCategoryAnimeGame);
        Assert.False(vm.IsCategoryGame);
        Assert.True(vm.HasActiveCategoryFilter);
        Assert.Equal(169, vm.VisiblePresetCount);
        Assert.Equal(169, vm.FilteredPresets.Count);
        Assert.All(vm.FilteredPresets, item =>
        {
            Assert.Equal(PresetCategories.AnimeGame, item.Category);
            Assert.True(item.IsAnimeGameCategory);
        });
        Assert.Same(byKey[PresetCategories.AnimeGame], vm.SelectedCategorySwitch);

        // Filter to Game (76) — strictly isolated from AnimeGame
        vm.FilterCategoryGameCommand.Execute(null);
        Assert.True(vm.IsCategoryGame);
        Assert.False(vm.IsCategoryAnimeGame);
        Assert.Equal(76, vm.VisiblePresetCount);
        Assert.Equal(76, vm.FilteredPresets.Count);
        Assert.All(vm.FilteredPresets, item =>
        {
            Assert.Equal(PresetCategories.Game, item.Category);
            Assert.False(item.IsAnimeGameCategory);
        });
        Assert.Same(byKey[PresetCategories.Game], vm.SelectedCategorySwitch);

        // Category switch pill SelectCategoryCommand navigates straight to that category
        byKey[PresetCategories.Emulator].SelectCategoryCommand.Execute(null);
        Assert.True(vm.IsCategoryEmulator);
        Assert.Equal(38, vm.VisiblePresetCount);
        Assert.Same(byKey[PresetCategories.Emulator], vm.SelectedCategorySwitch);
    }

    [Fact]
    public async Task PresetsViewModel_CategoryMasterToggle_PersistsDisabledCategoriesPreservesOverridesUpdatesInPlaceAndRollsBack()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<PresetRule> animePresets = PresetCatalog.BuiltIn
            .Where(p => p.Category == PresetCategories.AnimeGame)
            .Take(2)
            .ToList();
        Assert.Equal(2, animePresets.Count);

        var disabledOverride = new RuleOverride(animePresets[0].PresetId, false, null, null, DateTimeOffset.UtcNow);
        var customNameOverride = new RuleOverride(animePresets[1].PresetId, true, "Custom Anime Title", null, DateTimeOffset.UtcNow);

        AppConfig initialConfig = AppConfig.CreateDefault() with
        {
            PresetOverrides = [disabledOverride, customNameOverride]
        };

        var controller = new PresetsTestController(PresetCatalog.BuiltIn, initialConfig);
        using var vm = new PresetsViewModel(controller, new UiToastService(), new UiDialogService(), () => false);
        await vm.LoadAsync(ct);

        vm.FilterCategoryAnimeGameCommand.Execute(null);
        PresetCategorySwitchViewModel animeSwitch = Assert.IsType<PresetCategorySwitchViewModel>(vm.SelectedCategorySwitch);
        Assert.True(animeSwitch.IsEnabled);
        Assert.Equal(168, animeSwitch.ActiveCount);
        Assert.Equal("168 / 169", animeSwitch.CountBadgeText);

        // Capture live PresetItemViewModel references to verify in-place updates (no list rebuild / scroll jump)
        PresetItemViewModel firstItem = vm.FilteredPresets.First(i => i.Preset.PresetId == animePresets[0].PresetId);
        PresetItemViewModel secondItem = vm.FilteredPresets.First(i => i.Preset.PresetId == animePresets[1].PresetId);
        Assert.False(firstItem.IsEnabled);
        Assert.True(secondItem.IsEnabled);
        Assert.Equal("Custom Anime Title", secondItem.EffectiveDisplayName);
        Assert.True(firstItem.IsCategoryEnabled);
        Assert.Equal(1.0, firstItem.CardOpacity);

        // Turn off AnimeGame category via TwoWay IsEnabled property (as ToggleSwitch does)
        animeSwitch.IsEnabled = false;
        await WaitUntilAsync(() => controller.SaveCount == 1, ct);

        Assert.NotNull(controller.LastSavedAppConfig);
        Assert.Equal([PresetCategories.AnimeGame], controller.LastSavedAppConfig!.DisabledPresetCategories);
        // Existing per-preset overrides MUST stay completely intact
        Assert.Equal(2, controller.LastSavedAppConfig.PresetOverrides.Count);
        Assert.Contains(controller.LastSavedAppConfig.PresetOverrides, o => o.PresetId == disabledOverride.PresetId && o.Enabled == false);
        Assert.Contains(controller.LastSavedAppConfig.PresetOverrides, o => o.PresetId == customNameOverride.PresetId && o.DisplayTemplateOverride == "Custom Anime Title");

        Assert.False(animeSwitch.IsEnabled);
        Assert.Equal(0, animeSwitch.ActiveCount);
        Assert.Equal("0 / 169", animeSwitch.CountBadgeText);
        Assert.Equal(4, vm.EnabledCategoryCount);
        Assert.True(vm.HasDisabledCategories);
        Assert.True(vm.IsSelectedCategoryDisabled);

        // Verify in-place updates on the exact same item instances
        Assert.Same(firstItem, vm.FilteredPresets.First(i => i.Preset.PresetId == animePresets[0].PresetId));
        Assert.Same(secondItem, vm.FilteredPresets.First(i => i.Preset.PresetId == animePresets[1].PresetId));
        Assert.False(firstItem.IsCategoryEnabled);
        Assert.True(firstItem.IsCategoryDisabled);
        Assert.Equal(0.62, firstItem.CardOpacity);
        Assert.False(firstItem.IsEnabled);
        Assert.True(secondItem.IsEnabled);
        Assert.Equal("Custom Anime Title", secondItem.EffectiveDisplayName);

        // Re-enable AnimeGame category -> restores ActiveCount=168 and per-preset overrides remain intact
        await vm.ToggleCategoryAsync(animeSwitch, true);
        Assert.Equal(2, controller.SaveCount);
        Assert.Empty(controller.LastSavedAppConfig!.DisabledPresetCategories!);
        Assert.Equal(2, controller.LastSavedAppConfig.PresetOverrides.Count);
        Assert.True(animeSwitch.IsEnabled);
        Assert.Equal(168, animeSwitch.ActiveCount);
        Assert.Equal("168 / 169", animeSwitch.CountBadgeText);
        Assert.Equal(5, vm.EnabledCategoryCount);
        Assert.False(vm.HasDisabledCategories);
        Assert.False(vm.IsSelectedCategoryDisabled);
        Assert.True(firstItem.IsCategoryEnabled);
        Assert.False(firstItem.IsCategoryDisabled);
        Assert.Equal(1.0, firstItem.CardOpacity);

        // Single-preset toggle and reset update category switch ActiveCount in place
        secondItem.IsEnabled = false;
        await WaitUntilAsync(() => controller.SaveCount == 3, ct);
        Assert.Equal(167, animeSwitch.ActiveCount);

        await secondItem.ResetCommand.ExecuteAsync(null);
        Assert.Equal(168, animeSwitch.ActiveCount);
        Assert.False(secondItem.HasOverride);

        // Save failure rolls back category switch state cleanly
        PresetCategorySwitchViewModel gameSwitch = vm.CategorySwitches.First(s => s.CategoryKey == PresetCategories.Game);
        controller.ThrowOnSaveAppConfig = true;
        gameSwitch.IsEnabled = false;
        await WaitUntilAsync(() => gameSwitch.IsEnabled, ct);
        Assert.True(gameSwitch.IsEnabled);
        Assert.Equal(76, gameSwitch.ActiveCount);
        Assert.Equal(5, vm.EnabledCategoryCount);
        Assert.False(vm.HasDisabledCategories);
    }

    [Fact]
    public async Task PresetsViewModel_LanguageSwitchUpdatesDynamicLabels_AndDisposeUnsubscribesCleanly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string originalLang = LocalizationService.Current.CurrentLanguage;
        try
        {
            LocalizationService.Current.SetLanguage("zh-CN");
            var controller = new PresetsTestController(PresetCatalog.BuiltIn);
            using (var vm = new PresetsViewModel(controller, new UiToastService(), new UiDialogService(), () => false))
            {
                await vm.LoadAsync(ct);
                vm.FilterCategoryAnimeGameCommand.Execute(null);
                PresetCategorySwitchViewModel animeSwitch = vm.SelectedCategorySwitch!;

                Assert.Equal("二次元游戏", animeSwitch.CategoryLabel);
                Assert.Equal("5 / 5 个分类已开启", vm.CategorySwitchesSummaryText);
                Assert.Equal("启用「二次元游戏」分类全部预设", vm.SelectedCategoryMasterToggleText);
                Assert.Contains("二次元游戏", vm.SelectedCategoryDisabledBannerText, StringComparison.Ordinal);

                var raisedProps = new HashSet<string>(StringComparer.Ordinal);
                vm.PropertyChanged += (_, e) => { if (e.PropertyName is not null) raisedProps.Add(e.PropertyName); };
                bool switchLabelRaised = false;
                animeSwitch.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(PresetCategorySwitchViewModel.CategoryLabel)) switchLabelRaised = true; };

                LocalizationService.Current.SetLanguage("en-US");

                Assert.True(switchLabelRaised);
                Assert.Equal("Anime Games", animeSwitch.CategoryLabel);
                Assert.Equal("5 / 5 categories active", vm.CategorySwitchesSummaryText);
                Assert.Equal("Enable all \"Anime Games\" presets", vm.SelectedCategoryMasterToggleText);
                Assert.Contains("Anime Games", vm.SelectedCategoryDisabledBannerText, StringComparison.Ordinal);
                Assert.Contains(nameof(PresetsViewModel.SelectedCategoryLabel), raisedProps);
                Assert.Contains(nameof(PresetsViewModel.CategorySwitchesSummaryText), raisedProps);
                Assert.Contains(nameof(PresetsViewModel.SelectedCategoryMasterToggleText), raisedProps);
                Assert.Contains(nameof(PresetsViewModel.SelectedCategoryDisabledBannerText), raisedProps);
            }

            // Leak guard: Dispose() must detach LocalizationService from PresetsViewModel, CategorySwitches, and FilteredPresets
            static async Task<(WeakReference VmRef, WeakReference SwitchRef, WeakReference ItemRef)> CreateLoadAndDisposeAsync(CancellationToken token)
            {
                var c = new PresetsTestController(PresetCatalog.BuiltIn.Take(10).ToList());
                var localVm = new PresetsViewModel(c, new UiToastService(), new UiDialogService(), () => false);
                await localVm.LoadAsync(token);

                var refs = (
                    new WeakReference(localVm),
                    new WeakReference(localVm.CategorySwitches[0]),
                    new WeakReference(localVm.FilteredPresets[0]));

                localVm.Dispose();
                return refs;
            }

            var (vmRef, switchRef, itemRef) = await CreateLoadAndDisposeAsync(ct);

            LocalizationService.Current.SetLanguage("zh-CN");
            LocalizationService.Current.SetLanguage("en-US");

            for (int i = 0; i < 4 && (vmRef.IsAlive || switchRef.IsAlive || itemRef.IsAlive); i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            Assert.False(vmRef.IsAlive, "PresetsViewModel was retained by LocalizationService after Dispose().");
            Assert.False(switchRef.IsAlive, "PresetCategorySwitchViewModel was retained by LocalizationService after Dispose().");
            Assert.False(itemRef.IsAlive, "PresetItemViewModel was retained by LocalizationService after Dispose().");
        }
        finally
        {
            LocalizationService.Current.SetLanguage(originalLang);
        }
    }

    [Fact]
    public async Task OnboardingViewModel_Step2_RespectsDisabledCategoryAndReEnablesWhenUserExplicitlyChecksPreset()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        PresetRule anime1 = PresetCatalog.BuiltIn.First(p => p.Platform == PlatformKind.Windows && p.Category == PresetCategories.AnimeGame);
        PresetRule anime2 = PresetCatalog.BuiltIn.First(p => p.Platform == PlatformKind.Windows && p.Category == PresetCategories.AnimeGame && p.PresetId != anime1.PresetId);
        PresetRule normalGame = PresetCatalog.BuiltIn.First(p => p.Platform == PlatformKind.Windows && p.Category == PresetCategories.Game);

        AppConfig initial = AppConfig.CreateDefault() with
        {
            DisabledPresetCategories = [PresetCategories.AnimeGame]
        };

        var controller = new PresetsTestController(
            [anime1, anime2, normalGame],
            initial,
            selectableApps:
            [
                new SelectableApp(anime1.TargetPlatformId, "Anime 1", PlatformKind.Windows, true, false, anime1.PresetId),
                new SelectableApp(anime2.TargetPlatformId, "Anime 2", PlatformKind.Windows, true, false, anime2.PresetId),
                new SelectableApp(normalGame.TargetPlatformId, "Normal Game", PlatformKind.Windows, true, false, normalGame.PresetId)
            ]);

        using var onboardingVm = new OnboardingViewModel(
            controller,
            new StubWindowsPlatformHost(),
            new UiToastService(),
            () => Task.CompletedTask,
            dispatchToUi: static action => { action(); return Task.CompletedTask; });

        await onboardingVm.InitializeAsync(startAtStep: 2, ct);
        Assert.Equal(3, onboardingVm.DetectedPresets.Count);

        DetectedPresetItemViewModel item1 = onboardingVm.DetectedPresets.Single(d => d.Preset.PresetId == anime1.PresetId);
        DetectedPresetItemViewModel item2 = onboardingVm.DetectedPresets.Single(d => d.Preset.PresetId == anime2.PresetId);
        DetectedPresetItemViewModel itemGame = onboardingVm.DetectedPresets.Single(d => d.Preset.PresetId == normalGame.PresetId);

        // Disabled anime_game category items start unchecked; enabled game category item starts checked
        Assert.False(item1.IsSelected);
        Assert.False(item2.IsSelected);
        Assert.True(itemGame.IsSelected);
        Assert.True(item1.IsAnimeGameCategory);
        Assert.False(itemGame.IsAnimeGameCategory);

        // Leaving both anime games unchecked keeps anime_game disabled without adding bogus per-preset disable overrides
        await onboardingVm.GoToStep3Command.ExecuteAsync(null);
        Assert.NotNull(controller.LastSavedAppConfig);
        Assert.Equal([PresetCategories.AnimeGame], controller.LastSavedAppConfig!.DisabledPresetCategories);
        Assert.Empty(controller.LastSavedAppConfig.PresetOverrides);

        // Explicitly checking anime1 re-enables anime_game category while recording Enabled=false for still-unchecked anime2
        onboardingVm.GoBackToStep2Command.Execute(null);
        item1.IsSelected = true;
        await onboardingVm.GoToStep3Command.ExecuteAsync(null);

        Assert.Empty(controller.LastSavedAppConfig!.DisabledPresetCategories!);
        RuleOverride onlyOverride = Assert.Single(controller.LastSavedAppConfig.PresetOverrides);
        Assert.Equal(anime2.PresetId, onlyOverride.PresetId);
        Assert.Equal(false, onlyOverride.Enabled);
    }

    [Fact]
    public void PresetsView_AxamlGuards_OrderAnimeGameChipAndExposeCategoryMasterSwitches()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WhatAmIPlaying.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        string axaml = File.ReadAllText(Path.Combine(dir!.FullName, "src", "WhatAmIPlaying.UI", "Views", "PresetsView.axaml"));

        int allIdx = axaml.IndexOf("FilterCategoryAllCommand", StringComparison.Ordinal);
        int animeIdx = axaml.IndexOf("FilterCategoryAnimeGameCommand", StringComparison.Ordinal);
        int gameIdx = axaml.IndexOf("FilterCategoryGameCommand", StringComparison.Ordinal);
        Assert.True(allIdx >= 0 && animeIdx > allIdx && gameIdx > animeIdx,
            "AnimeGame filter chip must appear right after All and before Game.");

        Assert.Contains("Theme=\"{StaticResource CardExpander}\"", axaml, StringComparison.Ordinal);
        Assert.Contains("IsExpanded=\"False\"", axaml, StringComparison.Ordinal);
        Assert.Contains("SelectedCategoryIsEnabled, Mode=TwoWay", axaml, StringComparison.Ordinal);
        Assert.Contains("SelectedCategoryCountBadgeText", axaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding SelectedCategoryDisabledBannerText}\"", axaml, StringComparison.Ordinal);
        Assert.Contains("MaxHeight=\"132\"", axaml, StringComparison.Ordinal);
        Assert.Contains("Opacity=\"{Binding CardOpacity}\"", axaml, StringComparison.Ordinal);
        Assert.Contains("Classes.Purple=\"{Binding IsAnimeGameCategory}\"", axaml, StringComparison.Ordinal);
        Assert.Contains("IsEnabled=\"{Binding IsCategoryEnabled}\"", axaml, StringComparison.Ordinal);
        Assert.DoesNotContain("73", axaml, StringComparison.Ordinal);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(3);
        while (!predicate() && DateTime.UtcNow < deadline)
            await Task.Delay(15, ct);
        Assert.True(predicate(), "Timed out waiting for async UI state convergence.");
    }

    private sealed class StubWindowsPlatformHost : IPlatformUiHost
    {
        public PlatformKind PlatformKind => PlatformKind.Windows;
    }

    private sealed class PresetsTestController : IAppController
    {
        private readonly IReadOnlyList<PresetRule> _presets;
        private readonly IReadOnlyList<SelectableApp> _selectableApps;
        private AppConfig _currentAppConfig;
        private LocalDeviceConfig _currentLocalConfig;

        public PresetsTestController(
            IReadOnlyList<PresetRule> presets,
            AppConfig? initialConfig = null,
            IReadOnlyList<SelectableApp>? selectableApps = null)
        {
            _presets = presets;
            _currentAppConfig = initialConfig ?? AppConfig.CreateDefault();
            _selectableApps = selectableApps ?? [];
            _currentLocalConfig = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Windows));
        }

        public bool ThrowOnSaveAppConfig { get; set; }
        public int SaveCount { get; private set; }
        public AppConfig? LastSavedAppConfig { get; private set; }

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

        public Task<AppConfig> GetAppConfigAsync(CancellationToken ct) => Task.FromResult(_currentAppConfig);

        public Task SaveAppConfigAsync(AppConfig config, CancellationToken ct)
        {
            if (ThrowOnSaveAppConfig)
                throw new InvalidOperationException("Simulated save failure");

            _currentAppConfig = config;
            LastSavedAppConfig = config;
            SaveCount++;
            return Task.CompletedTask;
        }

        public Task<LocalDeviceConfig> GetLocalDeviceConfigAsync(CancellationToken ct) => Task.FromResult(_currentLocalConfig);
        public Task SaveLocalDeviceConfigAsync(LocalDeviceConfig config, CancellationToken ct) { _currentLocalConfig = config; return Task.CompletedTask; }
        public Task<IReadOnlyList<SelectableApp>> ListSelectableAppsAsync(CancellationToken ct) => Task.FromResult(_selectableApps);
        public Task<IReadOnlyList<PresetRule>> ListBuiltInPresetsAsync(CancellationToken ct) => Task.FromResult(_presets);
        public Task<Rule> QuickAddRuleAsync(string platformId, string displayName, PriorityTier tier, CancellationToken ct) => throw new NotImplementedException();
        public Task SetPrivacyPauseAsync(TimeSpan? duration, bool pause, CancellationToken ct) => Task.CompletedTask;
        public Task ForceClearPresenceAsync(CancellationToken ct) => Task.CompletedTask;
        public async IAsyncEnumerable<UiAuthProgress> StartQrLoginAsync([EnumeratorCancellation] CancellationToken ct) { await Task.CompletedTask; yield break; }
        public async IAsyncEnumerable<UiAuthProgress> StartCredentialLoginAsync(string username, char[] passwordBuffer, IAuthChallengeResponder responder, [EnumeratorCancellation] CancellationToken ct) { await Task.CompletedTask; yield break; }
        public Task SignOutAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SaveSyncSecretAsync(SyncSecret secret, CancellationToken ct) => Task.CompletedTask;
        public Task<SyncOperationResult> TriggerSyncAsync(CancellationToken ct) => Task.FromResult(new SyncOperationResult(true, "OK", 0, 0, 0));
        public Task<SyncOperationResult> TestSyncTargetAsync(SyncTargetConfig target, SyncSecret? authSecret, CancellationToken ct) => Task.FromResult(new SyncOperationResult(true, "OK", 0, 0, 0));
        public Task<string> ExportConfigJsonAsync(CancellationToken ct) => Task.FromResult("{}");
        public Task<SyncOperationResult> ImportConfigJsonAsync(string json, CancellationToken ct) => Task.FromResult(new SyncOperationResult(true, "OK", 0, 0, 0));
        public Task<IReadOnlyList<DiagnosticEvent>> GetRecentDiagnosticsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DiagnosticEvent>>([]);
        public Task<string> BuildSanitizedDiagnosticReportAsync(CancellationToken ct) => Task.FromResult(string.Empty);
        public Task RequestDaemonShutdownAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
