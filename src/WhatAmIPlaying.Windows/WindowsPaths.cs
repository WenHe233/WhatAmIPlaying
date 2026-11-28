namespace WhatAmIPlaying.Windows;

using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using WhatAmIPlaying.Core.Arbitration;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Sanitization;

/// <summary>
/// Authoritative Windows storage path, portable mode detection, and MachineGuid binding hash helper.
/// </summary>
internal static class WindowsPaths
{
    public const string PortableFlagFileName = "portable.flag";
    public const string AppVersion = "0.1.0";
    public const string GitHubReleasesRepoUrl = "https://github.com/WenHe233/WhatAmIPlaying";
    public const string GitHubReleasesApiUrl = "https://api.github.com/repos/WenHe233/WhatAmIPlaying/releases?per_page=10";

    private static readonly Lazy<bool> CachedPortableFlag = new(() =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, PortableFlagFileName)));

    private static readonly Lazy<string?> CachedMachineBindingHash = new(ComputeMachineBindingHash);

    public static bool IsPortableMode => CachedPortableFlag.Value;

    public static string DataDirectory
    {
        get
        {
            if (IsPortableMode)
                return Path.Combine(AppContext.BaseDirectory, "data");

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "WhatAmIPlaying");
        }
    }

    public static string PortableSecretsDirectory => Path.Combine(DataDirectory, "secrets");

    public static string? GetMachineBindingHash() => CachedMachineBindingHash.Value;

    public static string? GetCurrentExecutablePath()
    {
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath))
            return Path.GetFullPath(processPath);

        string candidate = Path.Combine(AppContext.BaseDirectory, "WhatAmIPlaying.exe");
        return File.Exists(candidate) ? candidate : null;
    }

    /// <summary>
    /// Detects cloned Portable .zip folders on a second PC via MachineGuid hash mismatch ([P1-1] &amp; [P3-1]).
    /// Regenerates InstallId, LoginId, MachineId, and DeviceTag, and wipes undecryptable DPAPI secrets so two PCs never collide.
    /// </summary>
    public static async Task<bool> HandlePortableCloneIfDetectedAsync(
        IConfigStore configStore,
        ISecureCredentialStore credentialStore,
        DiagnosticRingBuffer diagnostics,
        CancellationToken ct)
    {
        if (!IsPortableMode)
            return false;

        string? currentBinding = GetMachineBindingHash();
        if (string.IsNullOrWhiteSpace(currentBinding))
            return false;

        LocalDeviceConfig local = await configStore.LoadLocalDeviceConfigAsync(ct).ConfigureAwait(false);
        if (string.Equals(local.Identity.MachineBindingHash, currentBinding, StringComparison.Ordinal))
            return false;

        if (string.IsNullOrWhiteSpace(local.Identity.MachineBindingHash))
        {
            // Backfill binding hash on first launch without discarding valid local identity
            LocalDeviceConfig stamped = local with
            {
                Identity = local.Identity with { MachineBindingHash = currentBinding }
            };
            await configStore.SaveLocalDeviceConfigAsync(stamped, ct).ConfigureAwait(false);
            return false;
        }

        // Portable directory was copied to a different Windows machine!
        DeviceIdentity regenerated = DeviceIdentityFactory.RegenerateForClone(PlatformKind.Windows, currentBinding);
        LocalDeviceConfig updated = local with
        {
            Identity = regenerated,
            OnboardingCompleted = false
        };

        await WipeAllCredentialsBestEffortAsync(credentialStore, ct).ConfigureAwait(false);
        await configStore.SaveLocalDeviceConfigAsync(updated, ct).ConfigureAwait(false);

        diagnostics.Record(
            DiagnosticLevel.Warning,
            "Storage",
            "PORTABLE_CLONE_DETECTED",
            "Portable installation moved to a new Windows machine; regenerated DeviceIdentity and cleared machine-bound secrets.");

        return true;
    }

    private static async Task WipeAllCredentialsBestEffortAsync(ISecureCredentialStore store, CancellationToken ct)
    {
        try { await store.DeleteSteamCredentialsAsync(ct).ConfigureAwait(false); } catch { }
        try { await store.DeleteSyncSecretAsync(SyncSecretKind.WebDavPassword, ct).ConfigureAwait(false); } catch { }
        try { await store.DeleteSyncSecretAsync(SyncSecretKind.GitHubGistPat, ct).ConfigureAwait(false); } catch { }
        try { await store.DeleteSyncSecretAsync(SyncSecretKind.E2ePassphrase, ct).ConfigureAwait(false); } catch { }
    }

    private static string? ComputeMachineBindingHash()
    {
        try
        {
            using RegistryKey? cryptoKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography", writable: false);
            string? machineGuid = cryptoKey?.GetValue("MachineGuid") as string;
            if (string.IsNullOrWhiteSpace(machineGuid))
                return null;

            byte[] utf8 = Encoding.UTF8.GetBytes("waip:machine-binding:v1:" + machineGuid.Trim().ToLowerInvariant());
            byte[] hash = SHA256.HashData(utf8);
            return Convert.ToHexStringLower(hash);
        }
        catch
        {
            return null;
        }
    }
}
