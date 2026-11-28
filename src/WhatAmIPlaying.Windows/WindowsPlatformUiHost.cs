namespace WhatAmIPlaying.Windows;

using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Threading;
using Velopack;
using Velopack.Sources;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Sync;
using WhatAmIPlaying.UI.Services;
using WhatAmIPlaying.Windows.Storage;

/// <summary>
/// Windows desktop implementation of <see cref="IPlatformUiHost"/> injected into WaipAvaloniaApp.CreateRootView.
/// Runs strictly inside the --ui subprocess.
/// </summary>
internal sealed class WindowsPlatformUiHost : IPlatformUiHost
{
    private readonly Func<TopLevel?> _topLevelProvider;
    private readonly IConfigStore _configStore;

    public WindowsPlatformUiHost(Func<TopLevel?> topLevelProvider)
    {
        _topLevelProvider = topLevelProvider;
        _configStore = new LocalConfigStore(
            WindowsPaths.DataDirectory,
            PlatformKind.Windows,
            TimeProvider.System,
            WindowsPaths.GetMachineBindingHash);
    }

    public PlatformKind PlatformKind => PlatformKind.Windows;

    public string? OpenAutoStartTaskManagerNote =>
        WindowsAutoStartHelper.GetState() == AutoStartState.DisabledByTaskManager
            ? "Auto-Start was disabled in Windows Task Manager — toggle Auto-Start ON and Save to restore, or re-enable in Task Manager → Startup Apps."
            : null;

    public Task<bool> OpenUrlAsync(string url, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return Task.FromResult(false);
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri)
            {
                UseShellExecute = true
            });
            return Task.FromResult(true);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    public async Task<bool> CopyTextAsync(string text, CancellationToken ct = default)
    {
        if (text is null)
            return false;

        try
        {
            return await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                TopLevel? topLevel = _topLevelProvider();
                if (topLevel?.Clipboard is null)
                    return false;

                await topLevel.Clipboard.SetTextAsync(text);
                return true;
            });
        }
        catch
        {
            return false;
        }
    }

    public async Task<WindowsUpdateCheckResult?> CheckForWindowsUpdatesAsync(CancellationToken ct = default)
    {
        var aotSource = new WaipGithubUpdateSource(WindowsPaths.GitHubReleasesApiUrl);

        if (WindowsPaths.IsPortableMode)
        {
            try
            {
                return await aotSource.CheckLatestReleasePortableAsync(WindowsPaths.AppVersion, isPortable: true, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return new WindowsUpdateCheckResult(false, null, $"Portable update check failed: {ex.Message}", IsPortableBuild: true);
            }
        }

        try
        {
            // Try official Velopack GithubSource first; automatically fall back to AOT-clean WaipGithubUpdateSource
            // if Velopack's internal GithubSource hits STJ reflection restrictions ([P0-3]).
            UpdateManager? mgr = TryCreateUpdateManagerWithFallback(aotSource);
            if (mgr is null || !mgr.IsInstalled)
            {
                return await aotSource.CheckLatestReleasePortableAsync(WindowsPaths.AppVersion, isPortable: false, ct).ConfigureAwait(false);
            }

            UpdateInfo? update;
            try
            {
                update = await mgr.CheckForUpdatesAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
            {
                var fallbackMgr = new UpdateManager(aotSource);
                update = await fallbackMgr.CheckForUpdatesAsync().ConfigureAwait(false);
            }

            if (update is null)
            {
                return new WindowsUpdateCheckResult(
                    UpdateAvailable: false,
                    LatestVersion: WindowsPaths.AppVersion,
                    Message: $"Up to date (v{WindowsPaths.AppVersion}).",
                    IsPortableBuild: false);
            }

            string nextVer = update.TargetFullRelease.Version.ToString();
            return new WindowsUpdateCheckResult(
                UpdateAvailable: true,
                LatestVersion: nextVer,
                Message: $"Update v{nextVer} is available.",
                IsPortableBuild: false);
        }
        catch (Exception ex)
        {
            return new WindowsUpdateCheckResult(false, null, $"Update check failed: {ex.Message}", IsPortableBuild: false);
        }
    }

    private static UpdateManager? TryCreateUpdateManagerWithFallback(WaipGithubUpdateSource aotSource)
    {
        try
        {
            return new UpdateManager(new GithubSource(WindowsPaths.GitHubReleasesRepoUrl, null, false));
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            return new UpdateManager(aotSource);
        }
        catch
        {
            return null;
        }
    }

    public Task<IReadOnlyList<ConfigBackupEntry>> ListLocalBackupsAsync(CancellationToken ct = default)
        => _configStore.ListAppConfigBackupsAsync(ct);

    public Task<AppConfig?> RestoreLocalBackupAsync(string backupId, CancellationToken ct = default)
        => _configStore.RestoreAppConfigBackupAsync(backupId, ct);
}
