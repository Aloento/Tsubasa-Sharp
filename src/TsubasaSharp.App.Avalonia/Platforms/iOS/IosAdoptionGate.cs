namespace TsubasaSharp.App.Avalonia.Platforms.iOS;

/// <summary>
/// Serializes the initial/foreground adoption pass with user commands without holding a session lock across
/// Apple's asynchronous NETunnelProviderManager callbacks. It is pure managed code so the host tests can
/// exercise the wait/release behavior without an iOS workload.
/// </summary>
internal sealed class IosAdoptionGate
{
    private readonly object _gate = new();
    private TaskCompletionSource<bool>? _pending;

    /// <summary>Starts a new adoption pass unless one is already running.</summary>
    internal TaskCompletionSource<bool>? TryBegin()
    {
        lock (_gate)
        {
            if (_pending is not null)
                return null;
            _pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            return _pending;
        }
    }

    /// <summary>True while an adoption pass is pending. Callers transition state under their own lock after checking this.</summary>
    internal bool IsPending
    {
        get
        {
            lock (_gate)
                return _pending is not null;
        }
    }

    /// <summary>Ends the pass and releases every command waiting for it. Stale completions are ignored.</summary>
    internal void Complete(TaskCompletionSource<bool> completion)
    {
        ArgumentNullException.ThrowIfNull(completion);
        lock (_gate)
        {
            if (!ReferenceEquals(_pending, completion))
                return;
            _pending = null;
        }
        completion.TrySetResult(true);
    }

    /// <summary>
    /// Waits until no adoption pass is running. Cancellation abandons only this caller's wait; it does not
    /// cancel or complete the adoption pass itself.
    /// </summary>
    internal async Task WaitAsync(CancellationToken ct)
    {
        while (true)
        {
            Task? pending;
            lock (_gate)
                pending = _pending?.Task;
            if (pending is null)
                return;
            await pending.WaitAsync(ct).ConfigureAwait(false);
        }
    }
}
