using System.Globalization;
using System.Text;
using System.Text.Json;
using Net.Codecrete.QrCodeGenerator;
using WhatAmIPlaying.Core.Arbitration;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;
using WhatAmIPlaying.Core.Serialization;
using WhatAmIPlaying.Steam;

namespace WhatAmIPlaying.ProtocolProbe;

internal static class Program
{
    private static readonly string DefaultSessionPath = Path.Combine(
        Path.GetTempPath(),
        "waip-protocol-probe-session.json");

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        if (args.Length == 0 || IsHelpFlag(args[0]))
        {
            PrintUsage();
            return 0;
        }

        string command = args[0].Trim().ToLowerInvariant();
        string[] subArgs = args[1..];

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Console.WriteLine();
            Console.WriteLine("[probe] Ctrl+C received — cancelling and clearing presence cleanly...");
            cts.Cancel();
        };

        try
        {
            return command switch
            {
                "qr" => await RunQrAuthAsync(subArgs, cts.Token).ConfigureAwait(false),
                "cred" => await RunCredentialAuthAsync(subArgs, cts.Token).ConfigureAwait(false),
                "m0-modid" => await RunModIdProbeAsync(subArgs, cts.Token).ConfigureAwait(false),
                "m0-toast" => await RunToastProbeAsync(subArgs, cts.Token).ConfigureAwait(false),
                "m0-persona" => await RunPersonaProbeAsync(subArgs, cts.Token).ConfigureAwait(false),
                _ => UnknownCommand(command)
            };
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Console.WriteLine("[probe] Cancelled by operator.");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[probe] Unhandled error ({ex.GetType().Name}): {LogSanitizer.ScrubForExport(ex.Message)}");
            return 1;
        }
    }

    /// <summary>
    /// M0-5 (QR path): Interactive QR login + optional live CM connect &amp; refresh-token rotation check.
    /// </summary>
    private static async Task<int> RunQrAuthAsync(string[] args, CancellationToken ct)
    {
        string savePath = GetOption(args, "--save") ?? DefaultSessionPath;
        bool noSave = HasFlag(args, "--no-save");
        bool testRotate = HasFlag(args, "--test-rotate");
        string deviceName = GetOption(args, "--device") ?? "WhatAmIPlaying M0 Probe (QR)";

        Console.WriteLine("=== Milestone 0 Probe: QR Authentication (M0-5) ===");
        Console.WriteLine($"Device friendly name: {deviceName}");

        var diagnostics = new DiagnosticRingBuffer(TimeProvider.System);
        await using ISteamPresencePort port = SteamPresencePortFactory.Create(TimeProvider.System, diagnostics);

        SteamCredentials? confirmed = null;
        await foreach (AuthProgress progress in port.BeginQrAuthAsync(deviceName, ct).ConfigureAwait(false))
        {
            switch (progress)
            {
                case AuthProgress.Connecting:
                    Console.WriteLine("[qr] Connecting to Steam CM...");
                    break;

                case AuthProgress.QrCodeReady ready:
                    Console.WriteLine();
                    Console.WriteLine($"[qr] Scan with Steam Mobile App (rotates around {ready.RotatesAtUtc.ToLocalTime():HH:mm:ss}):");
                    RenderQrToConsole(ready.ChallengeUrl);
                    Console.WriteLine($"[qr] Challenge URL: {ready.ChallengeUrl}");
                    break;

                case AuthProgress.Confirmed ok:
                    confirmed = ok.Credentials;
                    Console.WriteLine($"[qr] PASS: Authenticated! {ok.Credentials}");
                    break;

                case AuthProgress.Failed failed:
                    Console.Error.WriteLine($"[qr] FAILED: code={failed.ErrorCode}, expiredOrCancelled={failed.IsExpiredOrCancelled}");
                    return 2;
            }
        }

        if (confirmed is null)
        {
            Console.Error.WriteLine("[qr] Auth stream ended without Confirmed credentials.");
            return 2;
        }

        if (!noSave)
        {
            await SaveSessionAsync(savePath, confirmed, ct).ConfigureAwait(false);
        }

        if (testRotate)
        {
            await VerifyConnectAndOptionalRotateAsync(confirmed, testRotate: true, savePath, noSave, ct).ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>
    /// M0-5 (Credentials / Push path): Interactive Steam Guard Push Approval + TOTP/Email fallback login.
    /// </summary>
    private static async Task<int> RunCredentialAuthAsync(string[] args, CancellationToken ct)
    {
        string savePath = GetOption(args, "--save") ?? DefaultSessionPath;
        bool noSave = HasFlag(args, "--no-save");
        bool testRotate = HasFlag(args, "--test-rotate");
        string deviceName = GetOption(args, "--device") ?? "WhatAmIPlaying M0 Probe (Push)";
        string? username = GetOption(args, "--user");

        Console.WriteLine("=== Milestone 0 Probe: Credential + Steam Guard Push Authentication (M0-5) ===");
        if (string.IsNullOrWhiteSpace(username))
        {
            Console.Write("Steam account username: ");
            username = Console.ReadLine()?.Trim();
        }

        if (string.IsNullOrWhiteSpace(username))
        {
            Console.Error.WriteLine("[cred] Username is required.");
            return 2;
        }

        Console.Write("Steam password (hidden, zeroed immediately after handoff): ");
        char[] passwordBuffer = ReadSecretLine();

        var diagnostics = new DiagnosticRingBuffer(TimeProvider.System);
        await using ISteamPresencePort port = SteamPresencePortFactory.Create(TimeProvider.System, diagnostics);
        var responder = new ConsoleAuthChallengeResponder();

        SteamCredentials? confirmed = null;
        try
        {
            await foreach (AuthProgress progress in port.BeginCredentialAuthAsync(
                               username,
                               passwordBuffer,
                               deviceName,
                               responder,
                               ct).ConfigureAwait(false))
            {
                switch (progress)
                {
                    case AuthProgress.Connecting:
                        Console.WriteLine("[cred] Connecting to Steam CM...");
                        break;

                    case AuthProgress.WaitingForChallenge challenge:
                        Console.WriteLine(
                            $"[cred] Waiting for Steam Guard challenge: kind={challenge.Kind}, hint={challenge.MaskedTargetHint ?? "(none)"}, prevIncorrect={challenge.PreviousCodeWasIncorrect}");
                        break;

                    case AuthProgress.Confirmed ok:
                        confirmed = ok.Credentials;
                        Console.WriteLine($"[cred] PASS: Authenticated! {ok.Credentials}");
                        break;

                    case AuthProgress.Failed failed:
                        Console.Error.WriteLine($"[cred] FAILED: code={failed.ErrorCode}, expiredOrCancelled={failed.IsExpiredOrCancelled}");
                        return 2;
                }
            }
        }
        finally
        {
            Array.Clear(passwordBuffer, 0, passwordBuffer.Length);
        }

        if (confirmed is null)
        {
            Console.Error.WriteLine("[cred] Auth stream ended without Confirmed credentials.");
            return 2;
        }

        if (!noSave)
        {
            await SaveSessionAsync(savePath, confirmed, ct).ConfigureAwait(false);
        }

        if (testRotate)
        {
            await VerifyConnectAndOptionalRotateAsync(confirmed, testRotate: true, savePath, noSave, ct).ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>
    /// M0-1a &amp; M0-1b: Live 2-session (S1 Windows + S2 Android) constant 64-bit ModID echo verification
    /// plus optional same-name fallback clear test.
    /// </summary>
    private static async Task<int> RunModIdProbeAsync(string[] args, CancellationToken ct)
    {
        string sessionPath = GetOption(args, "--session") ?? DefaultSessionPath;
        ushort deviceTag = ParseHexTag(GetOption(args, "--tag"), defaultValue: 0x1A5);
        string rawText = GetOption(args, "--text") ?? "WAIP M0-1a Probe";
        bool runFallbackClear = HasFlag(args, "--fallback-clear");

        SteamCredentials? credentials = await LoadSessionAsync(sessionPath, ct).ConfigureAwait(false);
        if (credentials is null)
            return 2;

        string sanitizedText = TextSanitizer.SanitizeForSteam(rawText);
        DeviceIdentity s1Identity = DeviceIdentityFactory.CreateNew(PlatformKind.Windows) with { DeviceTag = deviceTag };
        DeviceIdentity s2Identity = DeviceIdentityFactory.CreateNew(PlatformKind.Android);
        if (s2Identity.DeviceTag == s1Identity.DeviceTag || s2Identity.LoginId == s1Identity.LoginId)
            s2Identity = DeviceIdentityFactory.RotateSessionIdentity(s2Identity);

        ulong expectedGameId = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Windows, s1Identity.DeviceTag);

        Console.WriteLine("=== Milestone 0 Probe: Dual-Session ModID Echo (M0-1a / M0-1b) ===");
        Console.WriteLine($"S1 (Windows): LoginId=0x{s1Identity.LoginId:X8}, DeviceTag=0x{s1Identity.DeviceTag:X3}, ConstantGameId=0x{expectedGameId:X16}");
        Console.WriteLine($"S2 (Android): LoginId=0x{s2Identity.LoginId:X8}, DeviceTag=0x{s2Identity.DeviceTag:X3}");
        Console.WriteLine($"Report text : \"{sanitizedText}\"");

        await using ISteamPresencePort s1 = SteamPresencePortFactory.Create(TimeProvider.System);
        await using ISteamPresencePort s2 = SteamPresencePortFactory.Create(TimeProvider.System);

        var s1Connected = new TaskCompletionSource<SteamSessionEvent.Connected>(TaskCreationOptions.RunContinuationsAsynchronously);
        var s2Connected = new TaskCompletionSource<SteamSessionEvent.Connected>(TaskCreationOptions.RunContinuationsAsynchronously);
        var s2ObservedEcho = new TaskCompletionSource<SteamSessionEvent.OwnPersonaObserved>(TaskCreationOptions.RunContinuationsAsynchronously);
        var s2ObservedPostClear = new TaskCompletionSource<SteamSessionEvent.OwnPersonaObserved>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool waitingForPostClear = false;

        using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        Task s1Pump = Task.Run(async () =>
        {
            try
            {
                await foreach (SteamSessionEvent ev in s1.Events.WithCancellation(pumpCts.Token).ConfigureAwait(false))
                {
                    LogSessionEvent("S1", ev, PlatformKind.Windows, s1Identity.DeviceTag);
                    if (ev is SteamSessionEvent.Connected c)
                        s1Connected.TrySetResult(c);
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);

        Task s2Pump = Task.Run(async () =>
        {
            try
            {
                await foreach (SteamSessionEvent ev in s2.Events.WithCancellation(pumpCts.Token).ConfigureAwait(false))
                {
                    LogSessionEvent("S2", ev, PlatformKind.Android, s2Identity.DeviceTag);
                    if (ev is SteamSessionEvent.Connected c)
                    {
                        s2Connected.TrySetResult(c);
                    }
                    else if (ev is SteamSessionEvent.OwnPersonaObserved obs)
                    {
                        if (!waitingForPostClear && (!string.IsNullOrEmpty(obs.GameName) || obs.GameId != 0))
                            s2ObservedEcho.TrySetResult(obs);
                        else if (waitingForPostClear)
                            s2ObservedPostClear.TrySetResult(obs);
                    }
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);

        try
        {
            await s1.ConnectAsync(new SteamConnectOptions(credentials, s1Identity, PlatformKind.Windows), ct).ConfigureAwait(false);
            await s2.ConnectAsync(new SteamConnectOptions(credentials, s2Identity, PlatformKind.Android), ct).ConfigureAwait(false);

            await Task.WhenAll(
                s1Connected.Task.WaitAsync(TimeSpan.FromSeconds(20), ct),
                s2Connected.Task.WaitAsync(TimeSpan.FromSeconds(20), ct)).ConfigureAwait(false);

            Console.WriteLine("[m0-modid] Both S1 & S2 connected. Waiting 2s for initial own persona state...");
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);

            Console.WriteLine($"[m0-modid] S1 sending SetGamesPlayedAsync(0x{expectedGameId:X16}, \"{sanitizedText}\")...");
            await s1.SetGamesPlayedAsync(expectedGameId, sanitizedText, ct).ConfigureAwait(false);

            SteamSessionEvent.OwnPersonaObserved? echo = null;
            try
            {
                echo = await s2ObservedEcho.Task.WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Console.Error.WriteLine("[m0-modid] TIMEOUT: S2 did not receive OwnPersonaObserved within 15s.");
                return 3;
            }

            DecodedPeerGameId classified = ModIdCodec.Classify(
                echo.GameId,
                echo.GamePlayedAppId,
                PlatformKind.Android,
                s2Identity.DeviceTag,
                modIdEchoVerified: true);

            Console.WriteLine();
            Console.WriteLine("--- M0-1a Result ---");
            Console.WriteLine($"Expected GameId : 0x{expectedGameId:X16}");
            Console.WriteLine($"Observed GameId : 0x{echo.GameId:X16}");
            Console.WriteLine($"Observed Name   : \"{echo.GameName}\"");
            Console.WriteLine($"Classified by S2: {classified.Classification} (Platform={classified.PeerPlatform}, Tag=0x{classified.PeerDeviceTag:X3})");

            if (echo.GameId == expectedGameId
                && classified.Classification == PeerGameIdClassification.SiblingPeer
                && classified.PeerPlatform == PlatformKind.Windows
                && classified.PeerDeviceTag == s1Identity.DeviceTag)
            {
                Console.WriteLine("[M0-1a] PASS: Steam CM echoed custom 64-bit shortcut ModID verbatim!");
            }
            else
            {
                Console.WriteLine("[M0-1a] NOTICE: Steam CM stripped or altered ModID -> WhatAmIPlaying will activate automatic Fallback Mode.");
            }

            if (runFallbackClear)
            {
                Console.WriteLine();
                Console.WriteLine("--- M0-1b Overlap Clear Probe ---");
                const string overlapTitle = "WAIP M0-1b Overlap";
                ulong s2GameId = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Android, s2Identity.DeviceTag);
                Console.WriteLine($"[m0-modid] S1 & S2 both reporting \"{overlapTitle}\"...");
                await s1.SetGamesPlayedAsync(expectedGameId, overlapTitle, ct).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                await s2.SetGamesPlayedAsync(s2GameId, overlapTitle, ct).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);

                waitingForPostClear = true;
                Console.WriteLine("[m0-modid] S1 sending ClearGamesPlayedAsync() — observing S2 echo for 8s...");
                await s1.ClearGamesPlayedAsync(ct).ConfigureAwait(false);

                try
                {
                    SteamSessionEvent.OwnPersonaObserved afterClear =
                        await s2ObservedPostClear.Task.WaitAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                    Console.WriteLine(
                        $"[M0-1b] Observed after S1 clear: GameId=0x{afterClear.GameId:X16}, Name=\"{afterClear.GameName}\"");
                }
                catch (TimeoutException)
                {
                    Console.WriteLine("[M0-1b] No persona change emitted within 8s after S1 clear (CM likely preserved S2 per-session).");
                }
            }

            return 0;
        }
        finally
        {
            await SafeClearAndDisconnectAsync(s1).ConfigureAwait(false);
            await SafeClearAndDisconnectAsync(s2).ConfigureAwait(false);
            await pumpCts.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(s1Pump, s2Pump).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// M0-2a &amp; M0-2b: Constant per-device game_id consecutive track switches &amp; cross-tier switches
    /// (zero intermediate Clear) so Friend Account B can confirm zero duplicate launch toasts.
    /// </summary>
    private static async Task<int> RunToastProbeAsync(string[] args, CancellationToken ct)
    {
        string sessionPath = GetOption(args, "--session") ?? DefaultSessionPath;
        int intervalSec = ParseInt(GetOption(args, "--interval"), defaultValue: 12, min: 3, max: 60);
        string mode = (GetOption(args, "--mode") ?? "both").ToLowerInvariant();

        SteamCredentials? credentials = await LoadSessionAsync(sessionPath, ct).ConfigureAwait(false);
        if (credentials is null)
            return 2;

        DeviceIdentity identity = DeviceIdentityFactory.CreateNew(PlatformKind.Windows);
        ulong constantGameId = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Windows, identity.DeviceTag);

        List<(string Gate, string Label)> sequence = mode switch
        {
            "track" =>
            [
                ("M0-2a", "🎵 Song A - Artist 1"),
                ("M0-2a", "🎵 Song B - Artist 2"),
                ("M0-2a", "🎵 Song C - Artist 3"),
                ("M0-2a", "🎵 Song D - Artist 4"),
                ("M0-2a", "🎵 Song E - Artist 5")
            ],
            "tier" =>
            [
                ("M0-2b", "🎵 Song A - Artist 1"),
                ("M0-2b", "Visual Studio Code"),
                ("M0-2b", "Genshin Impact"),
                ("M0-2b", "🎵 Song B - Artist 2")
            ],
            _ =>
            [
                ("M0-2a", "🎵 Song A - Artist 1"),
                ("M0-2a", "🎵 Song B - Artist 2"),
                ("M0-2a", "🎵 Song C - Artist 3"),
                ("M0-2a", "🎵 Song D - Artist 4"),
                ("M0-2a", "🎵 Song E - Artist 5"),
                ("M0-2b", "Visual Studio Code"),
                ("M0-2b", "Genshin Impact"),
                ("M0-2b", "🎵 Song F - Cross-Tier End")
            ]
        };

        Console.WriteLine("=== Milestone 0 Probe: Zero-Toast Constant game_id Check (M0-2a / M0-2b) ===");
        Console.WriteLine($"Constant GameId: 0x{constantGameId:X16} (interval={intervalSec}s, mode={mode})");
        Console.WriteLine("Watch Friend Account B on Steam Desktop & Steam Mobile:");
        Console.WriteLine("  Expected: 1 initial 'is now playing' toast on step 1, then ZERO toasts for all remaining transitions!");

        await using ISteamPresencePort port = SteamPresencePortFactory.Create(TimeProvider.System);
        var connectedTcs = new TaskCompletionSource<SteamSessionEvent.Connected>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        Task pump = Task.Run(async () =>
        {
            try
            {
                await foreach (SteamSessionEvent ev in port.Events.WithCancellation(pumpCts.Token).ConfigureAwait(false))
                {
                    LogSessionEvent("S1", ev, PlatformKind.Windows, identity.DeviceTag);
                    if (ev is SteamSessionEvent.Connected c)
                        connectedTcs.TrySetResult(c);
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);

        try
        {
            await port.ConnectAsync(new SteamConnectOptions(credentials, identity, PlatformKind.Windows), ct).ConfigureAwait(false);
            await connectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);

            for (int i = 0; i < sequence.Count; i++)
            {
                (string gate, string label) = sequence[i];
                string sanitized = TextSanitizer.SanitizeForSteam(label);
                Console.WriteLine($"[{gate}] Step {i + 1}/{sequence.Count}: SetGamesPlayedAsync(0x{constantGameId:X16}, \"{sanitized}\") [NO Clear gap]");
                await port.SetGamesPlayedAsync(constantGameId, sanitized, ct).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct).ConfigureAwait(false);
            }

            Console.WriteLine("[m0-toast] Sequence complete. Clearing presence now...");
            await port.ClearGamesPlayedAsync(ct).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            Console.WriteLine("[m0-toast] Done. Verify Friend Account B saw 0 duplicate toasts after Step 1.");
            return 0;
        }
        finally
        {
            await SafeClearAndDisconnectAsync(port).ConfigureAwait(false);
            await pumpCts.CancelAsync().ConfigureAwait(false);
            await pump.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// M0-4a, M0-4b &amp; M0-3a observation: Inspect raw EPersonaState / Invisible(7) / OnlineSessionInstances
    /// and optionally test persona_set_by_user=false Online/Offline transitions.
    /// </summary>
    private static async Task<int> RunPersonaProbeAsync(string[] args, CancellationToken ct)
    {
        string sessionPath = GetOption(args, "--session") ?? DefaultSessionPath;
        bool activeTest = HasFlag(args, "--active-test");
        int observeSec = ParseInt(GetOption(args, "--observe"), defaultValue: 20, min: 5, max: 300);
        string gameText = TextSanitizer.SanitizeForSteam(GetOption(args, "--game-text") ?? "WAIP M0-4 Persona Probe");

        SteamCredentials? credentials = await LoadSessionAsync(sessionPath, ct).ConfigureAwait(false);
        if (credentials is null)
            return 2;

        DeviceIdentity identity = DeviceIdentityFactory.CreateNew(PlatformKind.Windows);
        ulong constantGameId = ModIdCodec.EncodeConstantDeviceGameId(PlatformKind.Windows, identity.DeviceTag);

        Console.WriteLine("=== Milestone 0 Probe: Persona / Invisible(7) / Coexistence (M0-3a, M0-4a, M0-4b) ===");
        Console.WriteLine($"Active setByUser=false test: {(activeTest ? "ENABLED" : "DISABLED (passive observation only)")}");

        await using ISteamPresencePort port = SteamPresencePortFactory.Create(TimeProvider.System);
        var connectedTcs = new TaskCompletionSource<SteamSessionEvent.Connected>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        Task pump = Task.Run(async () =>
        {
            try
            {
                await foreach (SteamSessionEvent ev in port.Events.WithCancellation(pumpCts.Token).ConfigureAwait(false))
                {
                    LogSessionEvent("S1", ev, PlatformKind.Windows, identity.DeviceTag);
                    if (ev is SteamSessionEvent.Connected c)
                        connectedTcs.TrySetResult(c);
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);

        try
        {
            await port.ConnectAsync(new SteamConnectOptions(credentials, identity, PlatformKind.Windows), ct).ConfigureAwait(false);
            await connectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);

            if (!activeTest)
            {
                Console.WriteLine($"[m0-persona] Observing passive OwnPersonaObserved & PlayingSessionChanged events for {observeSec}s (press Ctrl+C to exit earlier)...");
                Console.WriteLine("  Tip: Toggle Desktop Steam between Online(1) / Invisible(7) or launch a real Steam game to verify M0-3a / M0-4a raw events.");
                await Task.Delay(TimeSpan.FromSeconds(observeSec), ct).ConfigureAwait(false);
                return 0;
            }

            Console.WriteLine("[m0-persona] Waiting 3s to record baseline OwnPersonaObserved before active test...");
            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);

            Console.WriteLine("[m0-persona] Step 1: Sending SetPersonaStateAsync(online: true) [persona_set_by_user=false]...");
            await port.SetPersonaStateAsync(online: true, ct).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);

            Console.WriteLine($"[m0-persona] Step 2: Sending SetGamesPlayedAsync(0x{constantGameId:X16}, \"{gameText}\") — check Account B now (10s)...");
            await port.SetGamesPlayedAsync(constantGameId, gameText, ct).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

            Console.WriteLine("[m0-persona] Step 3: Sending ClearGamesPlayedAsync()...");
            await port.ClearGamesPlayedAsync(ct).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);

            Console.WriteLine("[m0-persona] Step 4: Sending SetPersonaStateAsync(online: false) [persona_set_by_user=false] — confirm Desktop Steam stays Online on Account B (5s)...");
            await port.SetPersonaStateAsync(online: false, ct).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

            Console.WriteLine("[m0-persona] Active persona sequence complete.");
            return 0;
        }
        finally
        {
            await SafeClearAndDisconnectAsync(port).ConfigureAwait(false);
            await pumpCts.CancelAsync().ConfigureAwait(false);
            await pump.ConfigureAwait(false);
        }
    }

    private static async Task VerifyConnectAndOptionalRotateAsync(
        SteamCredentials credentials,
        bool testRotate,
        string savePath,
        bool noSave,
        CancellationToken ct)
    {
        Console.WriteLine("[m0-5] Verifying live CM logon with persisted RefreshToken...");
        await using ISteamPresencePort port = SteamPresencePortFactory.Create(TimeProvider.System);
        var connectedTcs = new TaskCompletionSource<SteamSessionEvent.Connected>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rotatedTcs = new TaskCompletionSource<SteamSessionEvent.RefreshTokenRotated>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        Task pump = Task.Run(async () =>
        {
            try
            {
                await foreach (SteamSessionEvent ev in port.Events.WithCancellation(pumpCts.Token).ConfigureAwait(false))
                {
                    if (ev is SteamSessionEvent.Connected c)
                        connectedTcs.TrySetResult(c);
                    else if (ev is SteamSessionEvent.RefreshTokenRotated r)
                        rotatedTcs.TrySetResult(r);
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);

        try
        {
            DeviceIdentity identity = DeviceIdentityFactory.CreateNew(PlatformKind.Windows);
            await port.ConnectAsync(new SteamConnectOptions(credentials, identity, PlatformKind.Windows), ct).ConfigureAwait(false);
            SteamSessionEvent.Connected connected = await connectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            Console.WriteLine($"[m0-5] PASS: Logged onto Steam CM (heartbeat={connected.HeartbeatSeconds}s).");

            if (testRotate)
            {
                Console.WriteLine("[m0-5] Calling TryRotateRefreshTokenAsync(allowRenewal: true)...");
                bool rotated = await port.TryRotateRefreshTokenAsync(credentials, ct).ConfigureAwait(false);
                Console.WriteLine($"[m0-5] Token rotation result: {(rotated ? "ROTATED" : "NOT_RENEWED (normal if token is brand-new)")}");
                if (rotated && rotatedTcs.Task.IsCompletedSuccessfully && !noSave)
                {
                    SteamSessionEvent.RefreshTokenRotated ev = await rotatedTcs.Task.ConfigureAwait(false);
                    SteamCredentials updated = credentials with
                    {
                        RefreshToken = ev.NewRefreshToken,
                        ExpiresAtUnixSec = ev.NewExpiresAtUnixSec
                    };
                    await SaveSessionAsync(savePath, updated, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            await SafeClearAndDisconnectAsync(port).ConfigureAwait(false);
            await pumpCts.CancelAsync().ConfigureAwait(false);
            await pump.ConfigureAwait(false);
        }
    }

    private static void LogSessionEvent(string label, SteamSessionEvent ev, PlatformKind selfPlatform, ushort selfTag)
    {
        string ts = DateTimeOffset.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        switch (ev)
        {
            case SteamSessionEvent.Connected c:
                Console.WriteLine($"[{ts}] [{label}] Connected (heartbeat={c.HeartbeatSeconds}s)");
                break;

            case SteamSessionEvent.Disconnected d:
                Console.WriteLine($"[{ts}] [{label}] Disconnected (reason={d.Reason}, rawEResult={d.RawEResult?.ToString(CultureInfo.InvariantCulture) ?? "none"})");
                break;

            case SteamSessionEvent.PlayingSessionChanged p:
                Console.WriteLine($"[{ts}] [{label}] PlayingSessionChanged (blocked={p.PlayingBlocked}, appId={p.PlayingAppId})");
                break;

            case SteamSessionEvent.OwnPersonaObserved o:
                DecodedPeerGameId decoded = ModIdCodec.Classify(o.GameId, o.GamePlayedAppId, selfPlatform, selfTag, modIdEchoVerified: true);
                Console.WriteLine(
                    $"[{ts}] [{label}] OwnPersonaObserved: Persona={o.PersonaKind}(raw={o.RawPersonaState}), Instances={o.OnlineSessionInstances}, RealAppId={o.GamePlayedAppId}, GameId=0x{o.GameId:X16} [{decoded.Classification}], Name=\"{o.GameName}\"");
                break;

            case SteamSessionEvent.RefreshTokenRotated r:
                Console.WriteLine($"[{ts}] [{label}] {r}");
                break;
        }
    }

    private static async Task SafeClearAndDisconnectAsync(ISteamPresencePort port)
    {
        try
        {
            using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await port.ClearGamesPlayedAsync(cleanupCts.Token).ConfigureAwait(false);
            await port.DisconnectAsync(cleanupCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cleanup on exit.
        }
    }

    private static async Task SaveSessionAsync(string path, SteamCredentials credentials, CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(credentials, WaipSecretJsonContext.Default.SteamCredentials);
        await File.WriteAllTextAsync(path, json, Encoding.UTF8, ct).ConfigureAwait(false);
        Console.WriteLine($"[session] Saved temporary probe credentials to: {path}");
        Console.WriteLine("[session] Reminder: delete this file after finishing Milestone 0 verification.");
    }

    private static async Task<SteamCredentials?> LoadSessionAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"[session] Probe session file not found: {path}");
            Console.Error.WriteLine("[session] Run `qr` or `cred` first to authenticate and create a temporary session file.");
            return null;
        }

        string json = await File.ReadAllTextAsync(path, Encoding.UTF8, ct).ConfigureAwait(false);
        SteamCredentials? credentials = JsonSerializer.Deserialize(json, WaipSecretJsonContext.Default.SteamCredentials);
        if (credentials is null || string.IsNullOrWhiteSpace(credentials.RefreshToken))
        {
            Console.Error.WriteLine($"[session] Invalid probe session file: {path}");
            return null;
        }

        Console.WriteLine($"[session] Loaded {credentials}");
        return credentials;
    }

    private static void RenderQrToConsole(string challengeUrl)
    {
        QrCode qr = QrCode.EncodeText(challengeUrl, QrCode.Ecc.Low);
        const int border = 2;
        int size = qr.Size;

        var sb = new StringBuilder();
        for (int y = -border; y < size + border; y += 2)
        {
            for (int x = -border; x < size + border; x++)
            {
                bool topDark = qr.GetModule(x, y);
                bool bottomDark = y + 1 < size + border && qr.GetModule(x, y + 1);

                // Invert for standard dark terminals (light background = white quiet zone)
                char glyph = (topDark, bottomDark) switch
                {
                    (false, false) => '█',
                    (false, true) => '▀',
                    (true, false) => '▄',
                    (true, true) => ' '
                };
                sb.Append(glyph);
            }
            sb.AppendLine();
        }

        Console.Write(sb.ToString());
    }

    private static char[] ReadSecretLine()
    {
        var chars = new List<char>(32);
        while (true)
        {
            ConsoleKeyInfo key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                break;
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (chars.Count > 0)
                    chars.RemoveAt(chars.Count - 1);
                continue;
            }

            if (!char.IsControl(key.KeyChar))
                chars.Add(key.KeyChar);
        }

        char[] buffer = chars.ToArray();
        chars.Clear();
        return buffer;
    }

    private static bool HasFlag(string[] args, string flag)
        => args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

    private static string? GetOption(string[] args, string option)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], option, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static ushort ParseHexTag(string? raw, ushort defaultValue)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return defaultValue;

        string cleaned = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? raw[2..] : raw;
        if (ushort.TryParse(cleaned, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort parsed)
            && parsed is >= 1 and <= 0x0FFF)
        {
            return parsed;
        }
        return defaultValue;
    }

    private static int ParseInt(string? raw, int defaultValue, int min, int max)
    {
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
            return Math.Clamp(value, min, max);
        return defaultValue;
    }

    private static bool IsHelpFlag(string arg)
        => arg is "-h" or "--help" or "help" or "/?";

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown subcommand: '{command}'.");
        PrintUsage();
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine(
            $"""
            WhatAmIPlaying Milestone 0 Live Protocol Probe CLI (M0-1a .. M0-5)

            Usage:
              dotnet run --project tools/WhatAmIPlaying.ProtocolProbe -- <subcommand> [options]

            Subcommands:
              qr          Authenticate via Steam QR code (M0-5)
                          Options: [--save <path>] [--no-save] [--device <name>] [--test-rotate]

              cred        Authenticate via username/password + Steam Guard Push / TOTP / Email (M0-5)
                          Options: [--user <name>] [--save <path>] [--no-save] [--device <name>] [--test-rotate]

              m0-modid    Open 2 concurrent sessions (S1 Win + S2 Android) and verify custom 64-bit ModID echo (M0-1a / M0-1b)
                          Options: [--session <path>] [--tag <hex, default 1A5>] [--text <name>] [--fallback-clear]

              m0-toast    Send consecutive track & cross-tier updates using ONE constant game_id with zero Clear gaps (M0-2a / M0-2b)
                          Options: [--session <path>] [--interval <sec, default 12>] [--mode <track|tier|both>]

              m0-persona  Observe raw EPersonaState / Invisible(7) / OnlineSessionInstances & optional setByUser=false test (M0-3a / M0-4a / M0-4b)
                          Options: [--session <path>] [--observe <sec, default 20>] [--active-test] [--game-text <name>]

            Default temporary session file:
              {DefaultSessionPath}
            """);
    }

    private sealed class ConsoleAuthChallengeResponder : IAuthChallengeResponder
    {
        public Task NotifyPushConfirmationRequiredAsync(CancellationToken ct)
        {
            Console.WriteLine("[cred] >>> Check your Steam Mobile App and tap 'Approve sign-in'!");
            return Task.CompletedTask;
        }

        public Task<string?> RequestCodeAsync(
            AuthChallengeKind kind,
            string? maskedHint,
            bool previousIncorrect,
            CancellationToken ct)
        {
            if (previousIncorrect)
                Console.WriteLine("[cred] Previous verification code was rejected by Steam. Please try again.");

            string prompt = kind switch
            {
                AuthChallengeKind.DeviceTotpCode => "Enter 5-character Steam Guard Mobile TOTP code (blank to cancel): ",
                AuthChallengeKind.EmailCode => $"Enter Steam Guard Email code sent to {maskedHint ?? "your email"} (blank to cancel): ",
                _ => "Enter Steam Guard code (blank to cancel): "
            };

            Console.Write(prompt);
            string? code = Console.ReadLine()?.Trim();
            return Task.FromResult(string.IsNullOrEmpty(code) ? null : code);
        }
    }
}
