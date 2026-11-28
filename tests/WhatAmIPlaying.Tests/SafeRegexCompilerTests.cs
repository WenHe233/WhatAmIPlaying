namespace WhatAmIPlaying.Tests;

using System.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using WhatAmIPlaying.Core.Arbitration;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Rules;
using Xunit;

public sealed class SafeRegexCompilerTests
{
    [Theory]
    [InlineData("(?=abc)abc")]       // Positive lookahead
    [InlineData("(?!abc)def")]       // Negative lookahead
    [InlineData("(?<=abc)def")]      // Positive lookbehind
    [InlineData("(?<!abc)def")]      // Negative lookbehind
    [InlineData("(a)\\1")]           // Backreference
    [InlineData("(?>a+)b")]          // Atomic group
    public void TryCompile_RejectsUnsupportedNonBacktrackingConstructs(string pattern)
    {
        var compiler = new SafeRegexCompiler();
        var (compiled, error, message) = compiler.TryCompile(pattern);

        Assert.Null(compiled);
        Assert.Equal(RegexValidationError.UnsupportedNonBacktracking, error);
        Assert.False(string.IsNullOrWhiteSpace(message));
    }

    [Fact]
    public void TryCompile_RejectsEmptyAndOverlongPatterns()
    {
        var compiler = new SafeRegexCompiler();

        var (emptyCompiled, emptyError, _) = compiler.TryCompile(string.Empty);
        Assert.Null(emptyCompiled);
        Assert.Equal(RegexValidationError.PatternTooLong, emptyError);

        string exactMax = new('a', SafeRegexCompiler.MaxPatternLength);
        var (exactCompiled, exactError, _) = compiler.TryCompile(exactMax);
        Assert.NotNull(exactCompiled);
        Assert.Equal(RegexValidationError.None, exactError);

        string overMax = new('a', SafeRegexCompiler.MaxPatternLength + 1);
        var (overCompiled, overError, _) = compiler.TryCompile(overMax);
        Assert.Null(overCompiled);
        Assert.Equal(RegexValidationError.PatternTooLong, overError);
    }

    [Fact]
    public void TryCompile_EnforcesMaximumFiveCaptureGroups()
    {
        var compiler = new SafeRegexCompiler();

        var (fiveCompiled, fiveError, _) = compiler.TryCompile("(a)(b)(c)(d)(e)");
        Assert.NotNull(fiveCompiled);
        Assert.Equal(RegexValidationError.None, fiveError);

        var (sixCompiled, sixError, _) = compiler.TryCompile("(a)(b)(c)(d)(e)(f)");
        Assert.Null(sixCompiled);
        Assert.Equal(RegexValidationError.TooManyCaptureGroups, sixError);
    }

    [Fact]
    public void TryCompile_RejectsInvalidRegexSyntax()
    {
        var compiler = new SafeRegexCompiler();
        var (compiled, error, _) = compiler.TryCompile("[unclosed(group");

        Assert.Null(compiled);
        Assert.Equal(RegexValidationError.InvalidSyntax, error);
    }

    [Fact]
    public void TryMatchSafe_EvilReDoSPatternCompletesInLinearTime()
    {
        var compiler = new SafeRegexCompiler();
        var (regex, error, _) = compiler.TryCompile("(a+)+$", ignoreCase: false);

        Assert.Equal(RegexValidationError.None, error);
        Assert.NotNull(regex);

        // SafeRegexCompiler caps input at MaxInputLength (512); use 511 'a's + '!' so '!' is preserved
        string pathological = new string('a', 511) + "!";

        // Warm up JIT/DFA once, then measure
        _ = SafeRegexCompiler.TryMatchSafe(regex, "aaa!", out _, out _);

        var sw = Stopwatch.StartNew();
        bool matched = SafeRegexCompiler.TryMatchSafe(regex, pathological, out var match, out bool timedOut);
        sw.Stop();

        Assert.False(matched);
        Assert.False(timedOut);
        Assert.NotNull(match);
        Assert.False(match.Success);
        // Backtracking engines would take centuries on 511 'a's; NonBacktracking finishes in microseconds/single-digit ms
        Assert.True(sw.ElapsedMilliseconds < 100, $"Expected linear-time completion, took {sw.ElapsedMilliseconds}ms.");

        // Also verify 512 'a's + '!' (513 chars) finishes instantaneously without throwing or timing out
        string overBounded = new string('a', 512) + "!";
        sw.Restart();
        _ = SafeRegexCompiler.TryMatchSafe(regex, overBounded, out _, out bool overTimedOut);
        sw.Stop();
        Assert.False(overTimedOut);
        Assert.True(sw.ElapsedMilliseconds < 100, $"Expected linear-time completion on >512 input, took {sw.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public void JvmMainTargetRegex_IsBooleanPredicateOnly_NeverPopulatesCaptureGroups_P0_4()
    {
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var engine = new RuleEngine(fakeTime);

        var jvmRule = new Rule(
            RuleId: "custom-jvm-test",
            Platform: PlatformKind.Windows,
            TargetPlatformId: "javaw.exe",
            Tier: PriorityTier.NonSteamGame,
            TrackingMode: TrackingMode.ProcessLifetime,
            DisplayTemplate: "Minecraft [{1}|{2}|{3}|{4}|{5}]",
            PathContains: null,
            WindowTitleRegex: null,
            JvmMainTargetRegex: @"(net\.minecraft)\.(client)\.(main)\.(Main)(Extra)?",
            AllowRawWindowTitle: false,
            Enabled: true,
            UpdatedAtUtc: fakeTime.GetUtcNow());

        var config = AppConfig.CreateDefault(nowUtc: fakeTime.GetUtcNow()) with
        {
            CustomRules = [jvmRule]
        };
        var local = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Windows));

        var javaApp = new ObservedApp(
            PlatformId: "javaw.exe",
            DisplayLabel: "Java",
            WindowTitle: "Minecraft 1.21",
            PathHintNormalized: null,
            JvmMainTarget: "net.minecraft.client.main.Main",
            IsForeground: true,
            IsVisibleSplitScreen: false,
            IsFullscreen: false,
            IsAudioActive: true,
            ProcessKey: 1001);

        var snapshot = new ActivitySnapshot(
            ObservedAtUtc: fakeTime.GetUtcNow(),
            MonotonicTimestamp: fakeTime.GetTimestamp(),
            Platform: PlatformKind.Windows,
            ForegroundApp: javaApp,
            RunningApps: [javaApp],
            Interruption: TransientInterruptionKind.None);

        var result = engine.Evaluate(
            snapshot,
            media: null,
            idle: IdleState.CreateActive(fakeTime.GetTimestamp()),
            pause: PrivacyPauseState.Inactive,
            config: config,
            local: local,
            presets: []);

        Assert.Equal(RuleVerdictKind.MatchedRule, result.Explanation.Verdict);
        Assert.NotNull(result.Candidate);
        // Capture groups {1}..{5} MUST remain empty strings — never populated from JvmMainTargetRegex!
        Assert.Equal("Minecraft [||||]", result.Candidate.DisplayText);
        Assert.DoesNotContain("net.minecraft", result.Candidate.DisplayText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Main", result.Candidate.DisplayText, StringComparison.Ordinal);
    }

    [Fact]
    public void WindowTitleRegex_PopulatesCaptureGroupsOnNonBrowserApp()
    {
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var engine = new RuleEngine(fakeTime);

        var editorRule = new Rule(
            RuleId: "custom-vscode-workspace",
            Platform: PlatformKind.Windows,
            TargetPlatformId: "code.exe",
            Tier: PriorityTier.WhitelistedApp,
            TrackingMode: TrackingMode.ForegroundOnly,
            DisplayTemplate: "Coding {1} - VS Code",
            PathContains: null,
            WindowTitleRegex: @"^.+ - ([^-]+) - Visual Studio Code$",
            JvmMainTargetRegex: null,
            AllowRawWindowTitle: false,
            Enabled: true,
            UpdatedAtUtc: fakeTime.GetUtcNow());

        var config = AppConfig.CreateDefault(nowUtc: fakeTime.GetUtcNow()) with
        {
            CustomRules = [editorRule]
        };
        var local = LocalDeviceConfig.CreateDefault(DeviceIdentityFactory.CreateNew(PlatformKind.Windows));

        var codeApp = new ObservedApp(
            PlatformId: "code.exe",
            DisplayLabel: "Visual Studio Code",
            WindowTitle: "Program.cs - WhatAmIPlaying - Visual Studio Code",
            PathHintNormalized: null,
            JvmMainTarget: null,
            IsForeground: true,
            IsVisibleSplitScreen: false,
            IsFullscreen: false,
            IsAudioActive: false,
            ProcessKey: 2002);

        var snapshot = new ActivitySnapshot(
            fakeTime.GetUtcNow(),
            fakeTime.GetTimestamp(),
            PlatformKind.Windows,
            codeApp,
            [codeApp],
            TransientInterruptionKind.None);

        var result = engine.Evaluate(
            snapshot,
            null,
            IdleState.CreateActive(fakeTime.GetTimestamp()),
            PrivacyPauseState.Inactive,
            config,
            local,
            presets: []);

        Assert.Equal(RuleVerdictKind.MatchedRule, result.Explanation.Verdict);
        Assert.NotNull(result.Candidate);
        Assert.Equal("Coding WhatAmIPlaying - VS Code", result.Candidate.DisplayText);
    }
}
