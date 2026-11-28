namespace WhatAmIPlaying.Windows.Monitors;

using System.Runtime.CompilerServices;
using Microsoft.Win32.SafeHandles;
using WhatAmIPlaying.Core.Ports;
using global::Windows.Win32;
using global::Windows.Win32.Foundation;
using global::Windows.Win32.System.Registry;

/// <summary>
/// &lt;5ms local real-Steam-game detector watching HKCU\Software\Valve\Steam\RunningAppID
/// via asynchronous RegNotifyChangeKeyValue + ThreadPool.RegisterWaitForSingleObject.
/// Immediately emits the current state on subscription (fixes Round-1 replay=0 startup bug).
/// </summary>
internal sealed class WindowsLocalSteamDetector : ILocalSteamDetector
{
    private const string SteamRegistrySubKey = @"Software\Valve\Steam";
    private const string RunningAppIdValueName = "RunningAppID";
    private static readonly TimeSpan MissingKeyRetryInterval = TimeSpan.FromSeconds(30);

    public async IAsyncEnumerable<bool> WatchLocalSteamGameRunningAsync([EnumeratorCancellation] CancellationToken ct)
    {
        bool? lastEmitted = null;

        while (!ct.IsCancellationRequested)
        {
            if (!TryOpenSteamKey(out HKEY hKey))
            {
                // Steam not installed yet -> emit false immediately and poll lazily every 30s
                if (lastEmitted != false)
                {
                    lastEmitted = false;
                    yield return false;
                }

                await Task.Delay(MissingKeyRetryInterval, ct).ConfigureAwait(false);
                continue;
            }

            try
            {
                using var waitEvent = new ManualResetEvent(false);

                while (!ct.IsCancellationRequested)
                {
                    bool isRunning = ReadRunningAppIdNonZero(hKey);
                    if (lastEmitted != isRunning)
                    {
                        lastEmitted = isRunning;
                        yield return isRunning;
                    }

                    WIN32_ERROR regErr = RegisterKeyChangeNotification(hKey, waitEvent);
                    if (regErr != WIN32_ERROR.ERROR_SUCCESS)
                        break; // Re-open key cleanly

                    await WaitForEventAsync(waitEvent, ct).ConfigureAwait(false);
                    waitEvent.Reset();
                }
            }
            finally
            {
                CloseKey(hKey);
            }
        }
    }

    private static unsafe WIN32_ERROR RegisterKeyChangeNotification(HKEY hKey, ManualResetEvent waitEvent)
    {
        HANDLE hEvent = new((void*)waitEvent.SafeWaitHandle.DangerousGetHandle());
        return PInvoke.RegNotifyChangeKeyValue(
            hKey,
            false,
            REG_NOTIFY_FILTER.REG_NOTIFY_CHANGE_LAST_SET,
            hEvent,
            true);
    }

    private static unsafe bool TryOpenSteamKey(out HKEY hKey)
    {
        HKEY hkcu = new((void*)unchecked((nint)0x80000001));
        HKEY opened = default;
        fixed (char* pSubKey = SteamRegistrySubKey)
        {
            WIN32_ERROR err = PInvoke.RegOpenKeyExW(
                hkcu,
                new PCWSTR(pSubKey),
                0,
                REG_SAM_FLAGS.KEY_READ | REG_SAM_FLAGS.KEY_NOTIFY,
                &opened);

            if (err == WIN32_ERROR.ERROR_SUCCESS && !opened.IsNull)
            {
                hKey = opened;
                return true;
            }
        }

        hKey = default;
        return false;
    }

    private static void CloseKey(HKEY hKey)
    {
        if (!hKey.IsNull)
            PInvoke.RegCloseKey(hKey);
    }

    private static unsafe bool ReadRunningAppIdNonZero(HKEY hKey)
    {
        uint value = 0;
        uint valueSize = sizeof(uint);
        REG_VALUE_TYPE valueType;

        fixed (char* pValName = RunningAppIdValueName)
        {
            WIN32_ERROR err = PInvoke.RegQueryValueExW(
                hKey,
                new PCWSTR(pValName),
                null,
                &valueType,
                (byte*)&value,
                &valueSize);

            return err == WIN32_ERROR.ERROR_SUCCESS
                   && valueType == REG_VALUE_TYPE.REG_DWORD
                   && value != 0;
        }
    }

    private static Task WaitForEventAsync(WaitHandle handle, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        RegisteredWaitHandle regWait = ThreadPool.RegisterWaitForSingleObject(
            handle,
            static (state, _) => ((TaskCompletionSource)state!).TrySetResult(),
            tcs,
            Timeout.Infinite,
            executeOnlyOnce: true);

        CancellationTokenRegistration ctReg = ct.Register(
            static state => ((TaskCompletionSource)state!).TrySetCanceled(),
            tcs);

        return AwaitAndCleanupAsync(tcs.Task, regWait, ctReg);

        static async Task AwaitAndCleanupAsync(
            Task task,
            RegisteredWaitHandle waitHandle,
            CancellationTokenRegistration tokenReg)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            finally
            {
                waitHandle.Unregister(null);
                await tokenReg.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
