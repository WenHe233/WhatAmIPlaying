namespace WhatAmIPlaying.Android.Monitors;

using System.Runtime.CompilerServices;
using WhatAmIPlaying.Core.Ports;

/// <summary>
/// Android has no local desktop Steam client registry; emits false once and waits cleanly until cancelled.
/// Real Steam games on remote PCs are still observed via Steam CM PlayingSessionChanged / OwnPersonaObserved.
/// </summary>
public sealed class AndroidLocalSteamDetector : ILocalSteamDetector
{
    public async IAsyncEnumerable<bool> WatchLocalSteamGameRunningAsync([EnumeratorCancellation] CancellationToken ct)
    {
        yield return false;

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }
}
