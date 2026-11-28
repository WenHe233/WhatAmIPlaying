using Android.App;
using Android.Content;
using Android.Runtime;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ports;

namespace WhatAmIPlaying.Android.Services;

/// <summary>
/// Hardened BOOT_COMPLETED / MY_PACKAGE_REPLACED receiver ([P2-4], [P3-3]):
/// - Strictly validates intent action to reject spoofed broadcasts.
/// - Rebinds MediaSessionAuthService post-update when Music Sync is enabled.
/// - Wraps StartForegroundService in try/catch (ForegroundServiceStartNotAllowedException) and falls back to one-tap notice.
/// </summary>
[Register("io/github/wenhe233/whatamiplaying/Services/BootCompletedReceiver")]
public sealed class BootCompletedReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null)
            return;

        string? action = intent?.Action;
        if (action != Intent.ActionBootCompleted && action != Intent.ActionMyPackageReplaced)
            return;

        Context appCtx = context.ApplicationContext ?? context;
        WaipApplication.InitializeCoreGraph(appCtx);

        PendingResult? pendingResult = GoAsync();
        _ = HandleBootOrUpgradeAsync(appCtx, action, pendingResult);
    }

    private static async Task HandleBootOrUpgradeAsync(Context appCtx, string action, PendingResult? pendingResult)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));

            LocalDeviceConfig local = await WaipApplication.ConfigStore.LoadLocalDeviceConfigAsync(cts.Token).ConfigureAwait(false);

            // Auto-heal NotificationListenerService binding on MIUI/HyperOS/ColorOS after APK update
            if (action == Intent.ActionMyPackageReplaced
                && local.MediaSyncEnabled
                && WaipApplication.HealthService.HasNotificationAccess())
            {
                PresenceSyncService.TryRequestMediaListenerRebind(appCtx);
            }

            if (!local.AutoStartEnabled)
                return;

            CredentialReadResult<SteamCredentials> credResult = await WaipApplication.CredentialStore
                .ReadSteamCredentialsAsync(cts.Token)
                .ConfigureAwait(false);
            if (credResult.Status != CredentialReadStatus.Found || credResult.Value is null)
                return;

            using var startIntent = new Intent();
            startIntent.SetComponent(new ComponentName(appCtx, Java.Lang.Class.FromType(typeof(PresenceSyncService))));
            startIntent.SetAction(PresenceSyncService.ActionStart);

            try
            {
                appCtx.StartForegroundService(startIntent);
            }
            catch (ForegroundServiceStartNotAllowedException)
            {
                WaipApplication.Diagnostics.Record(
                    DiagnosticLevel.Warning,
                    "Service",
                    "BOOT_FGS_NOT_ALLOWED",
                    "ForegroundServiceStartNotAllowedException on boot/update; posting one-tap resume notice.");
                PresenceSyncService.PostBootResumePromptNotification(appCtx);
            }
            catch (Exception ex)
            {
                WaipApplication.Diagnostics.Record(
                    DiagnosticLevel.Warning,
                    "Service",
                    "BOOT_FGS_FAILED",
                    $"Boot/update StartForegroundService failed ({ex.GetType().Name}); posting one-tap resume notice.");
                PresenceSyncService.PostBootResumePromptNotification(appCtx);
            }
        }
        catch
        {
        }
        finally
        {
            pendingResult?.Finish();
        }
    }
}
