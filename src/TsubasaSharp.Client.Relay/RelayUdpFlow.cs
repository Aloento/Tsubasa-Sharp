using System.Threading.Channels;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Client.Relay;

/// <summary>One received UDP datagram from a relay UDP flow.</summary>
public readonly struct RelayUdpDatagram
{
    public RelayUdpDatagram(ReadOnlyMemory<byte> payload) => Payload = payload;

    /// <summary>Datagram payload bytes.</summary>
    public ReadOnlyMemory<byte> Payload { get; }

    /// <summary>Payload length in bytes.</summary>
    public int Length => Payload.Length;
}

/// <summary>
/// One associated UDP flow to a fixed target through an authenticated relay session. Datagrams are sent
/// and received with datagram boundaries preserved. The flow owns a bounded receive queue; when it is
/// full new datagrams are dropped and counted. Dispose the flow to tell the relay to release the
/// association; no further datagrams are sent or received after disposal.
/// </summary>
public sealed class RelayUdpFlow : IAsyncDisposable
{
    /// <summary>Maximum UDP payload accepted by <see cref="SendAsync"/> (65,000 bytes).</summary>
    public const int MaxDatagramPayload = RelayDatagramProtocol.MaxDatagramPayload;

    private readonly RelayDatagramClient _owner;
    private readonly Channel<byte[]> _received;
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _receiveGate = new(1, 1);
    private Exception? _failure;
    private int _closed;
    private int _disposed;
    private long _dropped;
    private long _receivedDatagrams;
    private long _sentDatagrams;

    internal RelayUdpFlow(RelayDatagramClient owner, uint flowId, string targetHost, int targetPort, int maxQueuedDatagrams, TimeProvider timeProvider)
    {
        _owner = owner;
        FlowId = flowId;
        TargetHost = targetHost;
        TargetPort = targetPort;
        _timeProvider = timeProvider;
        _received = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(maxQueuedDatagrams)
        {
            SingleReader = false,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });
        // Observe open faults so a flow abandoned while opening cannot raise UnobservedTaskException.
        _ = _opened.Task.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>Non-zero flow identifier allocated by the client; echoed by the relay in every reply.</summary>
    public uint FlowId { get; }

    /// <summary>The target host sent verbatim to the relay in the OPEN request.</summary>
    public string TargetHost { get; }

    /// <summary>The target UDP port sent in the OPEN request.</summary>
    public int TargetPort { get; }

    /// <summary>True once the flow was closed locally, closed by the relay, or failed.</summary>
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>True once the caller disposed this flow through <see cref="DisposeAsync"/>.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Received datagrams dropped because the bounded receive queue was full.</summary>
    public long DroppedDatagrams => Interlocked.Read(ref _dropped);

    /// <summary>Received datagrams enqueued for <see cref="ReceiveAsync"/>.</summary>
    public long ReceivedDatagrams => Interlocked.Read(ref _receivedDatagrams);

    /// <summary>Datagrams accepted by <see cref="SendAsync"/> and sealed for transmission.</summary>
    public long SentDatagrams => Interlocked.Read(ref _sentDatagrams);

    internal Task OpenCompletion => _opened.Task;

    /// <summary>Sends one datagram on this flow. A payload larger than <see cref="MaxDatagramPayload"/> is rejected before anything is sent.</summary>
    /// <exception cref="ArgumentException">The payload exceeds <see cref="MaxDatagramPayload"/>.</exception>
    /// <exception cref="ObjectDisposedException">The flow was disposed.</exception>
    /// <exception cref="InvalidOperationException">The flow is closed after a relay close or session failure.</exception>
    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        if (IsDisposed) throw new ObjectDisposedException(nameof(RelayUdpFlow));
        cancellationToken.ThrowIfCancellationRequested();
        if (IsClosed)
        {
            Exception? failure;
            lock (_gate) failure = _failure;
            throw new InvalidOperationException($"Relay UDP flow {FlowId} is closed.", failure);
        }
        if (payload.Length > RelayDatagramProtocol.MaxDatagramPayload)
            throw new ArgumentException($"The datagram payload exceeds the relay UDP maximum of {RelayDatagramProtocol.MaxDatagramPayload} bytes.", nameof(payload));
        _owner.SendData(this, payload.Span);
        Interlocked.Increment(ref _sentDatagrams);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Waits for the next received datagram. Returns null when the flow was disposed locally, closed
    /// cleanly by the relay (normal or idle timeout), or the session ended cleanly. Throws the stored
    /// <see cref="IOException"/> when the relay closed the flow after a forwarding error, or
    /// <see cref="InvalidOperationException"/> when the relay session faulted.
    /// </summary>
    public async ValueTask<RelayUdpDatagram?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        await _receiveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReceiveCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _receiveGate.Release();
        }
    }

    private async ValueTask<RelayUdpDatagram?> ReceiveCoreAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (await _received.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_received.Reader.TryRead(out byte[]? payload)) return new RelayUdpDatagram(payload);
                continue;
            }
            Exception? failure;
            lock (_gate) failure = _failure;
            if (failure is not null) throw failure;
            return null;
        }
    }

    /// <summary>Waits up to <paramref name="timeout"/> (measured with the configured <see cref="TimeProvider"/>) for the next datagram.</summary>
    /// <exception cref="TimeoutException">No datagram arrived before the timeout expired.</exception>
    public async ValueTask<RelayUdpDatagram?> ReceiveAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (timeout == Timeout.InfiniteTimeSpan) return await ReceiveAsync(cancellationToken).ConfigureAwait(false);
        if (timeout < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Timeout must be non-negative or Timeout.InfiniteTimeSpan.");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var state = new TimeoutState(timeoutCts);
        using ITimer timer = _timeProvider.CreateTimer(static s => ((TimeoutState)s!).Fire(), state, timeout, Timeout.InfiniteTimeSpan);
        try
        {
            await _receiveGate.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            try
            {
                return await ReceiveCoreAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            finally
            {
                _receiveGate.Release();
            }
        }
        catch (OperationCanceledException) when (state.Fired && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out after {timeout} waiting for a datagram on relay UDP flow {FlowId}.");
        }
    }

    /// <summary>Closes the flow locally and queues a best-effort CLOSE to the relay without waiting for the transport. Idempotent.</summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        _owner.CloseFlow(this, notifyRelay: true);
        return ValueTask.CompletedTask;
    }

    internal void MarkOpened()
    {
        if (IsClosed) return;
        _opened.TrySetResult();
    }

    internal void MarkOpenFailed(RelayUdpOpenException exception) => Terminate(exception, exception);

    internal void OnData(byte[] payload)
    {
        if (IsClosed) return;
        // Account for the datagram before it can become visible to a reader. Incrementing after
        // TryWrite leaves a race where ReceiveAsync has already returned the payload while
        // ReceivedDatagrams still reports the previous count. Roll the count back if the bounded
        // queue rejects the write; after the writer returns the final counters are exact.
        Interlocked.Increment(ref _receivedDatagrams);
        if (!_received.Writer.TryWrite(payload))
        {
            Interlocked.Decrement(ref _receivedDatagrams);
            Interlocked.Increment(ref _dropped);
        }
    }

    internal void OnRemoteClose(RelayDatagramCloseReason reason)
    {
        Exception? failure = reason == RelayDatagramCloseReason.Error
            ? new IOException($"The relay closed UDP flow {FlowId} after a forwarding error.")
            : null;
        Terminate(new InvalidOperationException($"The relay closed UDP flow {FlowId} before it opened."), failure);
    }

    internal void Fail(Exception failure) => Terminate(failure, failure);

    internal void FailCleanShutdown() => Terminate(new ObjectDisposedException(nameof(RelayStreamClient)), null);

    internal void CompleteFromDispose() => Terminate(new ObjectDisposedException(nameof(RelayUdpFlow)), null);

    private void Terminate(Exception openedFailure, Exception? streamFailure)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _opened.TrySetException(openedFailure);
        lock (_gate)
        {
            if (streamFailure is not null) _failure = streamFailure;
            _received.Writer.TryComplete();
            while (_received.Reader.TryRead(out _)) { }
        }
    }

    private sealed class TimeoutState
    {
        private readonly CancellationTokenSource _cts;
        private int _fired;

        public TimeoutState(CancellationTokenSource cts) => _cts = cts;

        public bool Fired => Volatile.Read(ref _fired) != 0;

        public void Fire()
        {
            Volatile.Write(ref _fired, 1);
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }
}
