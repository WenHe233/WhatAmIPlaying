namespace WhatAmIPlaying.Windows.Storage;

using Microsoft.Win32;

public enum AutoStartState : byte
{
    Disabled = 0,
    Enabled = 1,
    DisabledByTaskManager = 2
}

/// <summary>
/// Zero-admin HKCU Run + StartupApproved\Run auto-start helper.
/// Truthfully reports Task Manager override state and never silently overrides Task Manager unless explicitly re-enabled.
/// </summary>
internal static class WindowsAutoStartHelper
{
    private const string RunSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupApprovedSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "WhatAmIPlaying";

    public static AutoStartState GetState()
    {
        try
        {
            using RegistryKey? runKey = Registry.CurrentUser.OpenSubKey(RunSubKeyPath, writable: false);
            string? command = runKey?.GetValue(ValueName) as string;
            if (string.IsNullOrWhiteSpace(command))
                return AutoStartState.Disabled;

            using RegistryKey? approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedSubKeyPath, writable: false);
            if (approvedKey?.GetValue(ValueName) is byte[] raw && raw.Length >= 1)
            {
                // Odd first byte (0x03, 0x07, etc.) means disabled in Windows Task Manager / Settings -> Startup Apps.
                // Even first byte (0x02, 0x06) or missing value means enabled.
                if ((raw[0] & 0x01) != 0)
                    return AutoStartState.DisabledByTaskManager;
            }

            return AutoStartState.Enabled;
        }
        catch
        {
            return AutoStartState.Disabled;
        }
    }

    public static void SetEnabled(bool enabled)
    {
        try
        {
            if (enabled)
            {
                string? exePath = WindowsPaths.GetCurrentExecutablePath();
                if (string.IsNullOrWhiteSpace(exePath))
                    return;

                using RegistryKey runKey = Registry.CurrentUser.CreateSubKey(RunSubKeyPath, writable: true);
                runKey.SetValue(ValueName, $"\"{exePath}\" --minimized", RegistryValueKind.String);

                // Reset StartupApproved byte[0] to 0x02 ONLY when user explicitly toggles auto-start back ON.
                using RegistryKey? approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedSubKeyPath, writable: true);
                if (approvedKey?.GetValue(ValueName) is byte[] existing && existing.Length >= 1 && (existing[0] & 0x01) != 0)
                {
                    byte[] enabledBytes = new byte[Math.Max(12, existing.Length)];
                    enabledBytes[0] = 0x02;
                    approvedKey.SetValue(ValueName, enabledBytes, RegistryValueKind.Binary);
                }
            }
            else
            {
                RemoveStartupRegistration();
            }
        }
        catch
        {
            // Registry write best-effort under restricted environments.
        }
    }

    /// <summary>
    /// Called by Velopack post-install/update callback to refresh the executable path if auto-start was already enabled,
    /// without overriding Task Manager disablement.
    /// </summary>
    public static void SyncStartupRegistrationIfEnabled()
    {
        if (GetState() == AutoStartState.Enabled)
        {
            string? exePath = WindowsPaths.GetCurrentExecutablePath();
            if (string.IsNullOrWhiteSpace(exePath))
                return;

            try
            {
                using RegistryKey runKey = Registry.CurrentUser.CreateSubKey(RunSubKeyPath, writable: true);
                runKey.SetValue(ValueName, $"\"{exePath}\" --minimized", RegistryValueKind.String);
            }
            catch
            {
            }
        }
    }

    public static void RemoveStartupRegistration()
    {
        try
        {
            using RegistryKey? runKey = Registry.CurrentUser.OpenSubKey(RunSubKeyPath, writable: true);
            if (runKey?.GetValue(ValueName) is not null)
                runKey.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch
        {
        }
    }
}
