namespace WhatAmIPlaying.UI.Services;

using WhatAmIPlaying.Core.Ports;

/// <summary>
/// Thread-safe interactive bridge implementing IAuthChallengeResponder for Steam Guard Push &amp; 5-char TOTP/Email PinCode input.
/// </summary>
public sealed class UiAuthChallengeResponder : IAuthChallengeResponder
{
    private readonly Action<AuthChallengeKind, string?, bool> _onCodeRequested;
    private readonly Action _onPushRequired;
    private readonly Lock _lock = new();
    private TaskCompletionSource<string?>? _pendingTcs;

    public UiAuthChallengeResponder(
        Action<AuthChallengeKind, string?, bool> onCodeRequested,
        Action onPushRequired)
    {
        _onCodeRequested = onCodeRequested;
        _onPushRequired = onPushRequired;
    }

    public Task<string?> RequestCodeAsync(
        AuthChallengeKind kind,
        string? maskedHint,
        bool previousIncorrect,
        CancellationToken ct)
    {
        TaskCompletionSource<string?> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            _pendingTcs?.TrySetResult(null);
            _pendingTcs = tcs;
        }

        CancellationTokenRegistration reg = ct.Register(() =>
        {
            tcs.TrySetResult(null);
        });

        _onCodeRequested(kind, maskedHint, previousIncorrect);

        return AwaitWithCleanupAsync(tcs, reg);
    }

    public Task NotifyPushConfirmationRequiredAsync(CancellationToken ct)
    {
        _onPushRequired();
        return Task.CompletedTask;
    }

    public void SubmitCode(string? code)
    {
        TaskCompletionSource<string?>? tcs;
        lock (_lock)
        {
            tcs = _pendingTcs;
            _pendingTcs = null;
        }

        tcs?.TrySetResult(string.IsNullOrWhiteSpace(code) ? null : code.Trim().ToUpperInvariant());
    }

    public void CancelPending()
    {
        SubmitCode(null);
    }

    private static async Task<string?> AwaitWithCleanupAsync(
        TaskCompletionSource<string?> tcs,
        CancellationTokenRegistration registration)
    {
        await using (registration)
        {
            return await tcs.Task.ConfigureAwait(false);
        }
    }
}
