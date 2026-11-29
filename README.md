<div align="center">

# WhatAmIPlaying（在玩啥）

**100% 开源 · 免启动 Steam 客户端 · 跨 Windows 与 Android 的非 Steam 应用/游戏与媒体状态同步工具**

[![CI](https://github.com/WenHe233/WhatAmIPlaying/actions/workflows/ci.yml/badge.svg)](https://github.com/WenHe233/WhatAmIPlaying/actions/workflows/ci.yml)
[![Release](https://github.com/WenHe233/WhatAmIPlaying/actions/workflows/release.yml/badge.svg)](https://github.com/WenHe233/WhatAmIPlaying/actions/workflows/release.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](https://dotnet.microsoft.com/)
[![Platforms](https://img.shields.io/badge/Platforms-Windows%2010%2F11%20%7C%20Android%208--16-2ea44f.svg)](#快速安装)

**简体中文** | [English](README.en.md)

</div>

---

## 简介

**WhatAmIPlaying（在玩啥）** 让你无需在后台挂着厚重的官方 Steam 客户端，也能把 Windows 电脑或 Android 手机上正在游玩的白名单非 Steam 游戏（如《原神》《崩坏：星穹铁道》《无畏契约》《鸣潮》《明日方舟》《Minecraft》等）、创作/开发软件或正在聆听的音乐，安全、实时地同步为 Steam 好友列表可见的 **「正在玩非 Steam 游戏：{自定义文案}」**。

全项目采用 **100% 纯 C#（`.NET 10`）+ `SteamKit2 v4.0` + `Avalonia 11.3`（`Semi.Avalonia` + `Irihi.Ursa`）** 构建，无 Rust / Kotlin / Gradle 跨语言胶水，所有核心规则、隐私护栏、仲裁状态机与加密同步层跨端共享。

---

## 核心特性

- **纯无服务器、零局域网双端仲裁（恒定 64-bit `game_id`）**
  - 不依赖自建服务器，也不需要局域网发现；Windows 与 Android 即使分别处于宽带与 5G 移动网络下也能基于 Steam CM 自身 `CMsgClientPersonaState` 自订阅实现无感协同。
  - 每台安装实例持有全生命周期恒定不变的 64-bit 快捷方式 `game_id`（不将优先级编码进 `ModID`），单设备内切歌或跨层级切换（听歌 ↔ 应用 ↔ 游戏）**全程不改 `game_id`、零好友弹窗轰炸**。
  - 经 16 项对抗仿真验证的 5 状态被动让权状态机（零横跳、零脑裂、正版 Steam 游戏启动 `<5 ms` 瞬时退避、后台切歌永不抢占对端游戏）。
- **Windows 零管理员、反作弊安全采集 & `~15–25 MB` NativeAOT 驻留**
  - **同二进制 `--ui` 子进程架构**：后台托盘守护进程（`WhatAmIPlaying.exe --minimized`）永不加载 SkiaSharp / ANGLE / Direct3D，常驻私有工作集稳定在 **`~15–25 MB`**；打开设置时拉起 `WhatAmIPlaying.exe --ui`（经当前用户 SID ACL 加固的本机 Named Pipe 通信），关闭窗口即退出进程由系统 100% 回收 UI/GPU 内存。
  - 混合 `SetWinEventHook(WINEVENT_OUTOFCONTEXT)` + 无句柄 `NtQuerySystemInformation` + 内置 **`AntiCheatSkipList`**（对 Vanguard / ACE / EAC / BattlEye / FACEIT / COD 等内核反作弊进程绝不调用 `OpenProcess`）。
  - 4 层零管理员 AFK 防误判：无符号防溢出 `GetLastInputInfo`、防摇杆漂移 `XInput`、按进程名聚合的 WASAPI 音频活跃检测（修复 Chromium/Electron/网易云子进程 PID 不一致）、无边框全屏宽限与 **Sunshine/Moonlight 关屏串流防误清空**。
  - 原生 `CsWinRT` SMTC 媒体联动（自动过滤静音浏览器标签），可选网易云音乐 3.x（支持最小化托盘）、Foobar2000 与 LX Music 降级适配器。
- **Android 极致省电息屏策略 & 纯自由开源分发**
  - **默认息屏 60 秒干净断开 Steam 连接**（夜间 `~0%` 耗电，亮屏解锁 `<800 ms` 重连并隐身于 12 秒防抖内）；按需可开启「锁屏持续同步听歌」（电池白名单门控 + 3 秒限时唤醒锁 + Doze 防重连风暴守卫）。
  - 针对手游场景打磨：分屏多任务持续保活、全屏切出回消息 **20 秒速切暂挂**、来电/拨号界面 **45 秒暂挂**（零 `READ_PHONE_STATE` 权限）、划掉最近任务卡片不断开且重开零崩溃。
  - 直连系统 BoringSSL（`Interop.AndroidCrypto`，零 OpenSSL 打包）、纯硬件 `AndroidKeyStore` AES-256-GCM 凭据保险库、通过 Android 15/16 **16 KB ELF 内存页对齐**门禁、零 Google Play Services / Firebase / 追踪器。
- **AES-256-GCM 端到端加密配置同步**
  - 严格区分可同步配置（`waip-config.json`）、纯本机配置（`local-device.json`）与系统凭据保险库。
  - 支持 **HTTPS WebDAV**（防重定向降级、防 DNS 重绑定 SSRF，按需放行局域网 NAS）与 **GitHub Secret Gist**（Fine-Grained PAT），提供三方规则合并、90 天删除墓碑、5 份本地滚动回滚备份、推送前 **`SecretLeakScanner`** 强制防泄露扫描，以及可选 **`PBKDF2-SHA256 (600,000 次) + AES-256-GCM`** 客户端端到端加密（`waip-config.enc.json`）。
- **现代高颜值跨端界面（`Semi.Avalonia` + `Irihi.Ursa`）**
  - 3 步「60 秒上手」渐进引导（Windows 扫码优先，Android 单机 Steam Guard 推送审批优先）、**5 阶段实时诊断面板**（「为何未显示我的游戏？」一键加规则）、73 项双语内置预设、统一 8 态视觉语言与中/英编译期双语切换。

---

## 架构总览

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

## 快速安装

所有正式构建均发布于 [GitHub Releases](https://github.com/WenHe233/WhatAmIPlaying/releases)，并附带 `SHA256SUMS.txt` 与 GitHub Supply-Chain Build Provenance Attestations。

### Windows 10 / 11 (x64)

1. **安装版（推荐，Velopack，免管理员、支持增量 `.delta` 自动更新）**
   - 从 [Releases](https://github.com/WenHe233/WhatAmIPlaying/releases/latest) 下载并运行 `WhatAmIPlaying-win-Setup.exe`（默认安装至 `%LOCALAPPDATA%\WhatAmIPlaying`，不触发 UAC）。
2. **便携版（Portable `.zip`）**
   - 下载 `WhatAmIPlaying-vX.Y.Z-win-x64-portable.zip` 解压至任意目录即可运行；内置 `portable.flag`，凭据与配置自动隔离在同目录，若将文件夹复制到另一台电脑会自动检测 `MachineGuid` 变更并重置本机身份避免冲突。
3. **WinGet（规划中）**
   - 首个正式版本稳定后将提交至 `microsoft/winget-pkgs` 社区源，届时可通过 `winget install` 安装。

### Android 8.0 – 16 (`arm64-v8a` / `x86_64`)

1. **通过 Obtainium 安装与自动更新（强烈推荐）**
   - 使用 [Obtainium](https://obtainium.imranr.dev/) 可经 Android `PackageInstaller.Session` 安装，**自动绕过 Android 13–16「受限设置」拦截**并自动跟踪 GitHub Releases 更新。
   - 在 Obtainium 中导入本仓库的 [`distribution/obtainium.json`](distribution/obtainium.json)（或直接添加仓库地址 `https://github.com/WenHe233/WhatAmIPlaying`，APK 过滤正则 `android-arm64-v8a\.apk$`）。
2. **通过 IzzyOnDroid（F-Droid 兼容源）**
   - 本仓库已内置完整 [`fastlane/metadata/android/`](fastlane/metadata/android/) 中/英文元数据，且 100% 零专有闭源 SDK，可直接接入 IzzyOnDroid 仓库索引。
3. **直接下载 APK 安装**
   - 绝大多数安卓手机下载 `WhatAmIPlaying-vX.Y.Z-android-arm64-v8a.apk`（模拟器/x86_64 设备下载 `x86_64` 包）。
   - 若在 Android 13–16 上开启「使用情况访问」或「通知使用权」时遇到 **受限设置** 灰显：
     1. 先点一次被禁止的开关并在弹窗中点击「确定」（解锁右上角/底部放行入口）；
     2. 进入 **应用信息**；
     3. 点击右上角 `⋮`（小米 HyperOS 在页面底部）→ **允许受限设置** 并验证锁屏密码/指纹；
     4. 返回原权限页开启开关即可。

---

## 隐私与反作弊安全声明

- **默认按会话自动激活且严格保护 Steam 隐身状态**：默认采用 `AutoOnlineWhenReporting` 策略，仅在进入 `ActiveOwner` 广播时为本独立 CM 会话发送 `persona_set_by_user=false` 的上线报文（支持桌面端 Steam 已在线与已关闭两种场景），对 `Unknown` 与 `Invisible (7)` 设置不可绕过的硬门禁，并在离开上报状态 30 秒后自动将本会话回退离线、不干扰桌面端；亦可在设置中手动切换为纯静默 `PassiveOnly` 模式。
- **不可覆写的敏感应用硬屏蔽名单（`HardSensitiveDenylist`）**：内置全小写强校验屏蔽列表，自动拦截主流银行/支付（含支付宝、微信支付页、各大银行、Google Wallet、Samsung Pay）、密码管理器、2FA 令牌、系统凭据页、拨号/短信以及多语种浏览器无痕模式与网银窗口标题；前台弹出密码管理器不会误断后台正在运行的游戏。
- **反作弊红线与最小权限**：
  - Windows 全程非管理员运行（`asInvoker`），严禁调用 `Process.MainModule`、`WINEVENT_INCONTEXT`、WMI `Win32_ProcessStartTrace` 或任何 `PROCESS_VM_READ`/`SYNCHRONIZE` 句柄操作；对内置 `AntiCheatSkipList` 列表进程永不调用 `OpenProcess`；二进制链接 `/DEPENDENTLOADFLAG:0x800` 防 DLL 侧加载；Layer 3 手柄底层 `RIDEV_INPUTSINK` **默认关闭**（绝不挂钩键盘/鼠标）。
  - Minecraft / JVM 识别在读取 `%TEMP%\hsperfdata_*` 时拒绝符号链接、限制 `64 KB` 上限并**仅截取首个 Token**，彻底杜绝 `--accessToken` 等启动参数泄漏。
  - 自定义窗口标题正则强制使用 `.NET` 线性时间 `RegexOptions.NonBacktracking`，彻底免疫 ReDoS。
  - Android 零 `QUERY_ALL_PACKAGES`、零 `READ_PHONE_STATE`；音乐联动所需的 `MediaSessionAuthService` 将 `OnNotificationPosted` / `OnNotificationRemoved` 严格实现为空回调，**永不读取任何聊天内容或短信验证码**。
  - 所有导出诊断日志均经过 `LogSanitizer` 强力脱敏（抹除 JWT、PAT、Basic/Bearer、Gist/WebDAV 私域地址、SteamID64、IP 与用户名路径）。

---

## Android 国产 ROM 保活摘要

应用内提供非阻塞「后台保活体检页」，可按机型一键跳转设置。各主流系统关键项如下：

| 厂商系统 | 必须配置项与游戏加速白名单 |
| :--- | :--- |
| **小米 / Redmi / POCO（HyperOS 2 / 3）** | ① 开启自启动；② 省电策略设为 **无限制**；③ 最近任务加锁；④ **游戏加速（Game Turbo）→ 内存例外 → 排除 WhatAmIPlaying**。 |
| **OPPO / 一加 / 真我（ColorOS 14–16）** | ① 耗电管理开启 **允许完全后台行为 + 允许自启动**；② 最近任务加锁；③ **游戏助手 / HyperBoost 排除后台清理**。 |
| **vivo / iQOO（OriginOS 4–6）** | ① 电池 → **允许后台高耗电**；② 权限 → 开启 **自启动与关联启动**；③ 最近任务加锁；④ **游戏魔盒排除后台清理**。 |
| **华为（HarmonyOS 4.x / EMUI）** | 电池 → 应用启动管理 → 改为 **手动管理**（全开自启动、关联启动、后台活动）。<br/>**重要提示：HarmonyOS NEXT（纯血鸿蒙）已全面移除 Android APK 支持，因此不受支持。** |
| **三星（One UI 6–8）** | 应用信息 → 电池 → **不受限制**；电池 → 后台使用限制 → 加入 **从不自动休眠的应用**。 |
| **Pixel / 类原生 AOSP（Android 12–16）** | 电池设为 **不受限制**；关闭 **「长时间未使用时暂停应用活动」**；推荐使用 Obtainium 安装。 |

---

## 从源码构建与测试

### 前置依赖

- [`.NET 10 SDK`](https://dotnet.microsoft.com/download/dotnet/10.0)（版本由 [`global.json`](global.json) 锁定）
- 构建 Windows NativeAOT 需安装 Visual Studio 2022/2026 **C++ 桌面开发工具链**（MSVC 链接器）
- 构建 Android 需安装 Java 17、Android SDK（API 36）并安装 `.NET 10` Android 工作负载：`dotnet workload install android`

### 常用命令

```bash
# 1. 运行全量单元测试与 VirtualSteamCm 双设备对抗仿真测试
dotnet test tests/WhatAmIPlaying.Tests/WhatAmIPlaying.Tests.csproj -c Release --logger trx

# 2. 发布 Windows NativeAOT 单文件（win-x64，零告警门禁）
dotnet publish src/WhatAmIPlaying.Windows/WhatAmIPlaying.Windows.csproj \
  -c Release -r win-x64 --self-contained true \
  /p:PublishAot=true /p:TreatWarningsAsErrors=true -o ./dist/win-x64

# 3. 发布 Android Release 单架构 APK（推荐按 ABI 分别发布，arm64-v8a 约 ~18 MB）
dotnet publish src/WhatAmIPlaying.Android/WhatAmIPlaying.Android.csproj \
  -c Release -f net10.0-android -r android-arm64 -o ./dist/android-arm64

#    如需模拟器 / x86_64 包：
dotnet publish src/WhatAmIPlaying.Android/WhatAmIPlaying.Android.csproj \
  -c Release -f net10.0-android -r android-x64 -o ./dist/android-x64
```

---

## Milestone 0 真实 Steam 协议探针（`ProtocolProbe`）

[`tools/WhatAmIPlaying.ProtocolProbe/`](tools/WhatAmIPlaying.ProtocolProbe/) 提供了一个轻量级交互式命令行工具，可用于使用真实双 Steam 账号一键实证验证 2026 Steam CM 行为（`M0-1a` ~ `M0-5`）：

```bash
# 1. 扫码登录并保存临时探针凭据，同时验证 RefreshToken 轮换 (M0-5)
dotnet run --project tools/WhatAmIPlaying.ProtocolProbe -- qr --test-rotate

#    或测试账密 + Steam Guard 手机推送审批 / TOTP / 邮箱验证码登录 (M0-5)
dotnet run --project tools/WhatAmIPlaying.ProtocolProbe -- cred --test-rotate

# 2. 双会话 (S1 Windows + S2 Android) 实测 64-bit 自定义 ModID 原样回显及同文案清理行为 (M0-1a / M0-1b)
dotnet run --project tools/WhatAmIPlaying.ProtocolProbe -- m0-modid --fallback-clear

# 3. 恒定 game_id 连续切歌 5 次 + 跨层级切换，配合好友账号验证 0 次重复弹窗 (M0-2a / M0-2b)
dotnet run --project tools/WhatAmIPlaying.ProtocolProbe -- m0-toast --mode both --interval 12

# 4. 观测桌面 Steam Online(1) / Invisible(7) 与正版游戏共存事件 (M0-3a / M0-4a / M0-4b)
dotnet run --project tools/WhatAmIPlaying.ProtocolProbe -- m0-persona --observe 30
#    附加 --active-test 可主动验证 persona_set_by_user=false 上下线不干扰桌面端
dotnet run --project tools/WhatAmIPlaying.ProtocolProbe -- m0-persona --active-test
```

> **提示**：验证完成后请删除提示路径中的临时探针会话文件（默认位于系统临时目录 `waip-protocol-probe-session.json`）。

---

## GitHub Actions 自动发布与 Secrets 配置指南

本仓库已内置两条完整流水线：
- [`.github/workflows/ci.yml`](.github/workflows/ci.yml)：`push`/`PR` 自动运行全量测试、Windows NativeAOT 编译与无 Skia/D3D 内存红线冒烟测试、Android Release 编译与 `<= 35 MB` + 16 KB ELF 页对齐门禁。
- [`.github/workflows/release.yml`](.github/workflows/release.yml)：推送 `v*` 标签（如 `git tag v0.1.0 && git push origin v0.1.0`）或在 Actions 页面手动 `workflow_dispatch` 输入版本号即可自动打包 **Velopack 安装包（含 `.delta` 增量补丁）+ Portable `.zip` + Android 分架构 APK + `obtainium.json` + `SHA256SUMS.txt` + Build Provenance Attestations** 并发布 GitHub Release。

### 可选签名 Secrets / Variables（未配置时亦可开箱即用发布未签名/回退签名版本）

| 平台 | 类型 | 名称 | 用途说明 |
| :--- | :--- | :--- | :--- |
| **Android** | Secret | `ANDROID_KEYSTORE_BASE64` | Base64 编码的 `.keystore` / `.jks` 发布密钥库（生成命令：`base64 -w 0 release.keystore`） |
| **Android** | Secret | `ANDROID_KEY_ALIAS` | Keystore 密钥别名 |
| **Android** | Secret | `ANDROID_KEY_PASS` | 密钥密码 |
| **Android** | Secret | `ANDROID_STORE_PASS` | Keystore 存储密码 |
| **Windows（方式 A：PFX）** | Secret | `WINDOWS_SIGNING_CERT_B64` | Base64 编码的代码签名 `.pfx` 证书（自动签名主程序与 `Setup.exe`） |
| **Windows（方式 A：PFX）** | Secret | `WINDOWS_SIGNING_CERT_PASSWORD` | `.pfx` 证书密码 |
| **Windows（方式 B：Azure Trusted Signing）** | Secrets + Vars | `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, `AZURE_CLIENT_SECRET`（Secrets）<br/>`AZURE_SIGNING_ENDPOINT`, `AZURE_SIGNING_ACCOUNT`, `AZURE_SIGNING_PROFILE`（Variables） | 启用微软 Azure Trusted Signing 托管签名 |

---

## 声明与开源协议

- **非官方声明**：WhatAmIPlaying 为独立开源社区项目，与 Valve Corporation 及 Steam 没有任何隶属、背书或合作关系。Steam 及 Steam 徽标均为 Valve Corporation 的注册商标。
- **开源协议**：本项目基于 [MIT License](LICENSE) 开源。
