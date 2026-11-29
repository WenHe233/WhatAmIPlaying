<div align="center">

# WhatAmIPlaying

**100% Open-Source · Client-Free Steam Presence Sync for Windows & Android**

[![CI](https://github.com/WenHe233/WhatAmIPlaying/actions/workflows/ci.yml/badge.svg)](https://github.com/WenHe233/WhatAmIPlaying/actions/workflows/ci.yml)
[![Release](https://github.com/WenHe233/WhatAmIPlaying/actions/workflows/release.yml/badge.svg)](https://github.com/WenHe233/WhatAmIPlaying/actions/workflows/release.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](https://dotnet.microsoft.com/)
[![Platforms](https://img.shields.io/badge/Platforms-Windows%2010%2F11%20%7C%20Android%208--16-2ea44f.svg)](#quick-install)

[简体中文](README.md) | **English**

</div>

---

## Overview

**WhatAmIPlaying** syncs your allowlisted non-Steam games (such as *Genshin Impact*, *Honkai: Star Rail*, *VALORANT*, *Wuthering Waves*, *Arknights*, *Minecraft*), creative/developer tools, or currently playing music from **Windows 10/11** and **Android 8.0–16** directly to your Steam Friends list as **"In non-Steam game: {custom text}"** — without launching the official Steam desktop client.

Built **100% in pure C# (`.NET 10`) + `SteamKit2 v4.0` + `Avalonia 11.3` (`Semi.Avalonia` + `Irihi.Ursa`)**, with zero Rust, zero Kotlin, and zero Gradle glue. Core rules, privacy guardrails, arbitration FSM, Steam protocol handling, and encrypted sync are shared across both platforms.

---

## Key Highlights

- **Serverless, Zero-LAN Constant-`game_id` Cross-Device Arbitration**
  - Requires no relay server and no LAN discovery; Windows on broadband and Android on 5G coordinate cleanly using Steam CM's own `CMsgClientPersonaState` self-subscription.
  - Each installation derives a single constant 64-bit shortcut `game_id` (intentionally omitting `PriorityTier` bits from `ModID`). Switching tracks or tiers (Music ↔ App ↔ Game) on a device **never mutates `game_id` and never spams friends with duplicate launch toasts**.
  - Verified across 16 adversarial `VirtualSteamCm` scenarios: 5-state passive-yield FSM with zero flapping, zero split-brain, `<5 ms` emergency yield when a real Steam game starts, and background music auto-advance never preempting an active peer game.
- **Zero-Admin, Anti-Cheat-Safe Windows Monitor & `~15–25 MB` NativeAOT Subprocess**
  - **Same-Binary `--ui` Subprocess (`WhatAmIPlaying.exe`)**: The headless tray daemon (`--minimized`) never loads SkiaSharp, HarfBuzz, ANGLE, or Direct3D, keeping permanent Private Working Set at **`~15–25 MB`**. Opening Settings launches `WhatAmIPlaying.exe --ui` over an ACL-hardened local Named Pipe (`CurrentUser` SID only), and closing Settings terminates `--ui` for 100% instant OS GPU/RAM reclamation.
  - Hybrid `SetWinEventHook(WINEVENT_OUTOFCONTEXT)` + handle-less `NtQuerySystemInformation` + hardcoded **`AntiCheatSkipList`** (never calls `OpenProcess` on Vanguard, ACE, EAC, BattlEye, FACEIT, or COD).
  - 4-layer zero-admin AFK detection: rollover-safe `GetLastInputInfo`, drift-immune `XInput`, exe-basename-aggregated WASAPI audio tracking (fixing Chromium/Electron/NetEase child-PID mismatches), borderless fullscreen grace, and **Sunshine/Moonlight display-off streaming protection**.
  - Native `CsWinRT` SMTC media sync (filtering muted browser tabs), plus opt-in NetEase Cloud Music 3.x (works minimized to tray), Foobar2000, and LX Music fallback adapters.
- **Battery-First Android Standby & Pure FOSS Distribution**
  - **60-Second Screen-Off Clean Disconnect by Default**: Clears presence and disconnects from Steam CM 60 seconds after screen-off (`~0%` overnight battery drain; `<800 ms` reconnect on unlock hidden inside the 12s entry debounce). Opt-in **Screen-Off Music Continuity** is gated on battery exemption with 3s timed wake locks and a Doze reconnect-storm guard.
  - Mobile gaming polish: decoupled multi-resume split-screen persistence, **20s** full-screen quick-reply hold, **45s** incoming call/InCallUI hold (zero `READ_PHONE_STATE` permission), and swipe-away survival without `"already has a visual parent"` crashes on reopen.
  - Uses system BoringSSL (`Interop.AndroidCrypto`, zero bundled OpenSSL), hardware-backed `AndroidKeyStore` AES-256-GCM vault, verified **Android 15/16 16 KB ELF page alignment**, and zero Google Play Services / Firebase / trackers.
- **AES-256-GCM End-to-End Encrypted Config Sync**
  - Strict separation between synced config (`waip-config.json`), device-local config (`local-device.json`), and OS secret vaults.
  - Supports **HTTPS WebDAV** (anti-downgrade, anti-DNS-rebinding SSRF, opt-in LAN NAS) and **GitHub Secret Gist** (Fine-Grained PAT), with 3-way rule merge, 90-day deletion tombstones, 5 rolling backups, mandatory pre-push **`SecretLeakScanner`**, and optional **`PBKDF2-SHA256 (600,000 iterations) + AES-256-GCM`** client-side E2E encryption (`waip-config.enc.json`).
- **Modern `Semi.Avalonia` + `Irihi.Ursa` Shared UI**
  - 3-step "Working in 60s" progressive onboarding (QR-first on Windows, same-device Steam Guard Push Approval on Android), **5-Stage Live Match Inspector** (*"Why isn't my game showing?"* with 1-click `+ Add Rule`), 73 bilingual presets, unified 8-state visual grammar, and compile-time `zh-CN`/`en-US` localization.

---

## Architecture

```mermaid
flowchart TD
    Core["WhatAmIPlaying.Core (net10.0)<br/>Domain · Ports · 5-State FSM · RuleEngine · Sanitizers · IPC DTOs"]
    Steam["WhatAmIPlaying.Steam (net10.0)<br/>SteamKit2 v4.0 NativeAOT · ISteamPresencePort"]
    Sync["WhatAmIPlaying.Sync (net10.0)<br/>LocalConfigStore · 3-Way Merge · WebDAV/Gist · AES-256-GCM E2E"]
    UI["WhatAmIPlaying.UI (net10.0)<br/>Shared Avalonia 11.3 + Semi.Avalonia + Irihi.Ursa (IAppController ONLY)"]

    subgraph WIN ["WhatAmIPlaying.Windows (net10.0-windows10.0.19041.0 | Single NativeAOT Binary)"]
        WD["Headless Tray Daemon (~15-25 MB RSS)<br/>Zero Skia/D3D · CsWin32 · CsWinRT · CredMan/DPAPI"]
        PIPE["ACL-Hardened Local Named Pipe<br/>AOT Source-Gen JSON-RPC"]
        WUI["UI Subprocess (--ui)<br/>Exits on Close -> 100% OS RAM Reclaim"]
        WD <--> PIPE <--> WUI
    end

    subgraph AND ["WhatAmIPlaying.Android (net10.0-android | minSdk 26, targetSdk 36)"]
        ASVC["PresenceSyncService (specialUse FGS)<br/>UsageStats · MediaSession · BoringSSL · AndroidKeyStore"]
        CTRL["In-Process LocalAppController (WaipApplication)"]
        AUI["MainActivity (Avalonia SingleView)<br/>16 KB Aligned SkiaSharp/HarfBuzzSharp"]
        ASVC <--> CTRL <--> AUI
    end

    Tests["WhatAmIPlaying.Tests (net10.0)<br/>xUnit v3 · FakeTimeProvider · VirtualSteamCm"]

    Steam --> Core
    Sync --> Core
    UI --> Core
    WD --> Core & Steam & Sync
    WUI -.-> UI
    ASVC --> Core & Steam & Sync
    AUI -.-> UI
    Tests --> Core & Steam & Sync
```

---

## Quick Install

All official builds are published on [GitHub Releases](https://github.com/WenHe233/WhatAmIPlaying/releases) alongside `SHA256SUMS.txt` and GitHub Supply-Chain Build Provenance Attestations.

### Windows 10 / 11 (x64)

1. **Per-User Installer (Recommended — Velopack, zero UAC, automatic `.delta` updates)**
   - Download and run `WhatAmIPlaying-win-Setup.exe` from [Releases](https://github.com/WenHe233/WhatAmIPlaying/releases/latest). Installs into `%LOCALAPPDATA%\WhatAmIPlaying`.
2. **Portable `.zip`**
   - Download `WhatAmIPlaying-vX.Y.Z-win-x64-portable.zip` and extract anywhere. Includes `portable.flag` so data stays local; cloning the folder to another PC automatically detects `MachineGuid` changes and regenerates device identity to prevent session collisions.
3. **WinGet (Planned)**
   - Scheduled for submission to `microsoft/winget-pkgs` after the first stable release.

### Android 8.0 – 16 (`arm64-v8a` / `x86_64`)

1. **Obtainium (Recommended — auto-updates & bypasses Android 13–16 Restricted Settings)**
   - Install via [Obtainium](https://obtainium.imranr.dev/) using Android's `PackageInstaller.Session` so Usage Access and Notification Access are not blocked by Restricted Settings.
   - Import [`distribution/obtainium.json`](distribution/obtainium.json) or track `https://github.com/WenHe233/WhatAmIPlaying` with APK filter regex `android-arm64-v8a\.apk$`.
2. **IzzyOnDroid (F-Droid Compatible)**
   - Complete Fastlane metadata lives in [`fastlane/metadata/android/`](fastlane/metadata/android/) (`en-US` and `zh-CN`) with 100% FOSS dependencies for seamless IzzyOnDroid indexing.
3. **Direct APK Sideload**
   - Most phones use `WhatAmIPlaying-vX.Y.Z-android-arm64-v8a.apk` (emulators / x86_64 use `x86_64`).
   - If Android 13–16 shows **Restricted setting** when enabling Usage Access or Notification Access:
     1. Tap the blocked toggle once and tap **OK** on Android's warning dialog (required first to unlock the override menu).
     2. Open **App Info** for WhatAmIPlaying.
     3. Tap **`⋮` (top-right)** — or scroll to the **bottom on Xiaomi HyperOS** — and tap **Allow restricted settings**.
     4. Return to the permission screen and enable the toggle.

---

## Privacy & Anti-Cheat Security Statement

- **Per-Session Auto-Online with Strict Invisible Safety**: Defaults to `AutoOnlineWhenReporting`, raising only this separate CM session Online with `persona_set_by_user=false` while `ActiveOwner` (working seamlessly whether Desktop Steam is open or closed), enforcing hard gates against `Unknown` and `Invisible (7)`, and reverting this session offline 30 seconds after leaving `ActiveOwner` without disturbing Desktop Steam. Users may also opt into silent `PassiveOnly` mode in Settings.
- **Non-Overridable `HardSensitiveDenylist`**: Lowercase-enforced blocklist protects banking/payment apps (including Alipay, major banks, Google Wallet, Samsung Pay), password managers, 2FA authenticators, credential prompts, dialer/SMS apps, and multilingual private/incognito & web banking window titles. Opening a foreground password manager never drops a background `ProcessLifetime` game.
- **Anti-Cheat Red Lines & Least Privilege**:
  - Windows runs strictly as `asInvoker` (zero admin). Never calls `Process.MainModule`, `WINEVENT_INCONTEXT`, WMI `Win32_ProcessStartTrace`, or `PROCESS_VM_READ`/`SYNCHRONIZE` handle APIs. Processes on `AntiCheatSkipList` never receive `OpenProcess`. Linked with `/DEPENDENTLOADFLAG:0x800` against DLL side-loading. Layer 3 PlayStation/Switch Direct HID (`RIDEV_INPUTSINK`) is **OFF by default** and never registers keyboard or mouse usages.
  - JVM / Minecraft matching reads `%TEMP%\hsperfdata_*` with reparse-point rejection, a `64 KB` size cap, and **strictly first-token extraction** — never exposing `--accessToken` or CLI secrets.
  - All user regexes compile with linear-time `RegexOptions.NonBacktracking` (immune to ReDoS).
  - Android requests zero `QUERY_ALL_PACKAGES` and zero `READ_PHONE_STATE`. `MediaSessionAuthService` leaves `OnNotificationPosted` / `OnNotificationRemoved` completely empty and **never reads chat messages or OTP codes**.
  - Exported diagnostic reports pass through `LogSanitizer`, scrubbing JWTs, PATs, auth headers, private WebDAV/Gist URLs, SteamID64, IPs, and user directories.

---

## Android OEM Keep-Alive Summary

The app includes a non-blocking **Background Health Check** card with safe deep links. Summary per vendor:

| OEM Skin | Required Settings & Game Booster Exclusions |
| :--- | :--- |
| **Xiaomi / Redmi / POCO (HyperOS 2 / 3)** | (1) Enable Autostart; (2) Battery Saver → **No restrictions**; (3) Lock in Recents; (4) **Game Turbo → Memory Exceptions → Exclude WhatAmIPlaying**. |
| **OPPO / OnePlus / Realme (ColorOS 14–16)** | (1) Battery → **Allow foreground + Allow background + Allow auto launch**; (2) Lock in Recents; (3) **Games / HyperBoost → Exclude from memory cleanup**. |
| **vivo / iQOO (OriginOS 4–6)** | (1) Battery → **Allow high background power consumption**; (2) Permissions → **Autostart + Associated startup**; (3) Lock in Recents; (4) **Ultra Game Mode → Exclude from background cleanup**. |
| **Huawei (HarmonyOS 4.x / EMUI)** | Battery → App Launch → **Manage manually** (enable Auto-launch, Secondary launch, Run in background).<br/>**Important: HarmonyOS NEXT dropped Android APK support entirely and is not supported.** |
| **Samsung (One UI 6–8)** | App Info → Battery → **Unrestricted**; Battery → Background usage limits → add to **Never auto sleeping apps**. |
| **Stock Pixel / AOSP (Android 12–16)** | Battery → **Unrestricted**; disable **"Pause app activity if unused"**; prefer Obtainium install. |

---

## Build & Test from Source

### Prerequisites

- [`.NET 10 SDK`](https://dotnet.microsoft.com/download/dotnet/10.0) (pinned via [`global.json`](global.json))
- Windows NativeAOT publishing requires the Visual Studio **Desktop development with C++** toolset
- Android publishing requires Java 17, Android SDK (API 36), and the `.NET 10` Android workload: `dotnet workload install android`

### Commands

```bash
# 1. Run full unit tests & VirtualSteamCm dual-device arbitration simulation
dotnet test tests/WhatAmIPlaying.Tests/WhatAmIPlaying.Tests.csproj -c Release --logger trx

# 2. Publish Windows NativeAOT single binary (win-x64, zero-warning gate)
dotnet publish src/WhatAmIPlaying.Windows/WhatAmIPlaying.Windows.csproj \
  -c Release -r win-x64 --self-contained true \
  /p:PublishAot=true /p:TreatWarningsAsErrors=true -o ./dist/win-x64

# 3. Publish Android Release single-ABI APKs (~18 MB for arm64-v8a)
dotnet publish src/WhatAmIPlaying.Android/WhatAmIPlaying.Android.csproj \
  -c Release -f net10.0-android -r android-arm64 -o ./dist/android-arm64

#    For emulators / x86_64 devices:
dotnet publish src/WhatAmIPlaying.Android/WhatAmIPlaying.Android.csproj \
  -c Release -f net10.0-android -r android-x64 -o ./dist/android-x64
```

---

## Milestone 0 Live Protocol Probe (`ProtocolProbe`)

[`tools/WhatAmIPlaying.ProtocolProbe/`](tools/WhatAmIPlaying.ProtocolProbe/) is an interactive CLI for empirically verifying live 2-account Steam CM behavior (`M0-1a`..`M0-5`):

```bash
# 1. QR authentication + optional live CM logon & RefreshToken rotation check (M0-5)
dotnet run --project tools/WhatAmIPlaying.ProtocolProbe -- qr --test-rotate

#    Or username/password + Steam Guard Push Approval / TOTP / Email code (M0-5)
dotnet run --project tools/WhatAmIPlaying.ProtocolProbe -- cred --test-rotate

# 2. Dual concurrent sessions (S1 Win + S2 Android) verifying 64-bit ModID echo & overlap clear (M0-1a / M0-1b)
dotnet run --project tools/WhatAmIPlaying.ProtocolProbe -- m0-modid --fallback-clear

# 3. Consecutive track & cross-tier transitions under ONE constant game_id with zero Clear gaps (M0-2a / M0-2b)
dotnet run --project tools/WhatAmIPlaying.ProtocolProbe -- m0-toast --mode both --interval 12

# 4. Observe raw EPersonaState / Invisible(7) / real-game coexistence events (M0-3a / M0-4a / M0-4b)
dotnet run --project tools/WhatAmIPlaying.ProtocolProbe -- m0-persona --observe 30
#    Add --active-test to verify persona_set_by_user=false online/offline transitions
dotnet run --project tools/WhatAmIPlaying.ProtocolProbe -- m0-persona --active-test
```

> **Note:** Delete the temporary session file (default `%TEMP%/waip-protocol-probe-session.json`) after completing Milestone 0 verification.

---

## GitHub Actions Release & Secrets Setup

Two workflows ship out of the box:
- [`.github/workflows/ci.yml`](.github/workflows/ci.yml): Runs on `push`/`pull_request` to `main` — executes full tests (uploading `.trx`), publishes Windows NativeAOT + runs headless Skia-free (`<= 40 MB`) & `--ui` smoke tests, and publishes Android APKs + verifies `<= 35 MB`, `readelf -lW` 16 KB ELF alignment, and `zipalign -c -P 16 -v 4`.
- [`.github/workflows/release.yml`](.github/workflows/release.yml): Runs on `v*` tag pushes (e.g., `git tag v0.1.0 && git push origin v0.1.0`) or manual `workflow_dispatch` — builds Velopack Setup + automatic `.delta` patches + Portable `.zip` + ABI-split Android APKs + `obtainium.json` + `SHA256SUMS.txt` + Build Provenance Attestations and publishes a GitHub Release.

### Optional Signing Secrets & Variables (Unsigned/Fallback Builds Work Out-of-the-Box)

| Platform | Kind | Name | Purpose |
| :--- | :--- | :--- | :--- |
| **Android** | Secret | `ANDROID_KEYSTORE_BASE64` | Base64-encoded release `.keystore`/`.jks` (`base64 -w 0 release.keystore`) |
| **Android** | Secret | `ANDROID_KEY_ALIAS` | Keystore key alias |
| **Android** | Secret | `ANDROID_KEY_PASS` | Key password |
| **Android** | Secret | `ANDROID_STORE_PASS` | Keystore password |
| **Windows (Option A: PFX)** | Secret | `WINDOWS_SIGNING_CERT_B64` | Base64-encoded `.pfx` certificate (signs both `WhatAmIPlaying.exe` and `Setup.exe`) |
| **Windows (Option A: PFX)** | Secret | `WINDOWS_SIGNING_CERT_PASSWORD` | `.pfx` certificate password |
| **Windows (Option B: Azure Trusted Signing)** | Secrets + Vars | `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, `AZURE_CLIENT_SECRET` (Secrets)<br/>`AZURE_SIGNING_ENDPOINT`, `AZURE_SIGNING_ACCOUNT`, `AZURE_SIGNING_PROFILE` (Variables) | Enables Microsoft Azure Trusted Signing |

---

## Disclaimer & License

- **Affiliation Notice:** WhatAmIPlaying is an independent open-source project and is not affiliated with, endorsed by, or sponsored by Valve Corporation. Steam and the Steam logo are trademarks of Valve Corporation.
- **License:** Released under the [MIT License](LICENSE).
