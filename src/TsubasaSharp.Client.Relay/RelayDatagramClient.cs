using TsubasaSharp.Protocol;
using System.Threading.Channels;

namespace TsubasaSharp.Client.Relay;

/// <summary>Client-side state machine for relay UDP datagram flows within one authenticated session.</summary>
internal sealed class RelayDatagramClient : IAsyncDisposable
{
    private const int MaxPendingCloseFrames = 1024;
    private readonly Action<byte[]> _sendFrame;
    private readonly RelayUdpOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private readonly object _closePumpGate = new();
    private readonly Dictionary<uint, RelayUdpFlow> _flows = new();
    private readonly Channel<uint> _pendingCloseFrames;
    private uint _nextFlowId;
    private int _disposed;
    private Task? _disposeTask;
    private Task? _closePump;
    private long _unknownFrames;
    private long _invalidFrames;
    private long _droppedCloseFrames;

    public RelayDatagramClient(Action<byte[]> sendFrame, RelayUdpOptions options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(sendFrame);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        options.Validate();
        _sendFrame = sendFrame;
        _options = options;
        _timeProvider = timeProvider;
        _pendingCloseFrames = Channel.CreateBounded<uint>(new BoundedChannelOptions(MaxPendingCloseFrames)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false,
        }, _ => Interlocked.Increment(ref _droppedCloseFrames));
    }

    public int ActiveFlows
    {
        get
        {
            lock (_gate) return _flows.Count;
        }
    }

    public long UnknownFrames => Interlocked.Read(ref _unknownFrames);

    public long InvalidFrames => Interlocked.Read(ref _invalidFrames);

    /// <summary>Best-effort CLOSE frames dropped because the background pump was stalled and the bounded queue was full.</summary>
    public long DroppedCloseFrames => Interlocked.Read(ref _droppedCloseFrames);

    public async ValueTask<RelayUdpFlow> OpenAsync(string host, int port, CancellationToken ct)
    {
        RelayUdpFlow flow;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(RelayStreamClient));
            if (_flows.Count >= _options.MaxFlows)
                throw new InvalidOperationException($"The relay UDP flow limit ({_options.MaxFlows}) has been reached.");
            uint flowId = NextFlowIdLocked();
            flow = new RelayUdpFlow(this, flowId, host, port, _options.MaxQueuedDatagrams, _timeProvider);
            _flows.Add(flowId, flow);
        }
        try
        {
            long startTimestamp = _timeProvider.GetTimestamp();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                _sendFrame(RelayDatagramProtocol.BuildOpenFrame(flow.FlowId, host, port));
                Task delay = Task.Delay(_options.OpenRetryInterval, _timeProvider, ct);
                Task winner = await Task.WhenAny(flow.OpenCompletion, delay).ConfigureAwait(false);
                if (winner == flow.OpenCompletion)
                {
                    await flow.OpenCompletion.ConfigureAwait(false);
                    return flow;
                }
                await delay.ConfigureAwait(false);
                if (_options.OpenTimeout != Timeout.InfiniteTimeSpan
                    && _timeProvider.GetElapsedTime(startTimestamp) >= _options.OpenTimeout)
                {
                    throw new TimeoutException($"Timed out after {_options.OpenTimeout} waiting for the relay to open UDP flow {flow.FlowId} to {host}:{port}.");
                }
            }
        }
        catch
        {
            CloseFlow(flow, notifyRelay: true);
            throw;
        }
    }

    /// <summary>Handles a parsed relay UDP outer frame from the authenticated receive loop.</summary>
    public void HandleFrame(ReadOnlySpan<byte> outerFrame)
    {
        if (!RelayDatagramProtocol.TryParseFrame(outerFrame, out RelayDatagramPacket packet))
        {
            Interlocked.Increment(ref _invalidFrames);
            return;
        }
        RelayUdpFlow? flow;
        lock (_gate) _flows.TryGetValue(packet.FlowId, out flow);
        if (flow is null)
        {
            Interlocked.Increment(ref _unknownFrames);
            return;
        }
        switch (packet.Type)
        {
            case RelayDatagramPacketType.OpenAck:
                flow.MarkOpened();
                break;
            case RelayDatagramPacketType.OpenError:
                flow.MarkOpenFailed(new RelayUdpOpenException(packet.FlowId, flow.TargetHost, flow.TargetPort, packet.Error));
                RemoveFlow(flow);
                break;
            case RelayDatagramPacketType.Data:
                flow.OnData(packet.Payload);
                break;
            case RelayDatagramPacketType.Close:
                flow.OnRemoteClose(packet.CloseReason);
                RemoveFlow(flow);
                break;
            default:
                Interlocked.Increment(ref _invalidFrames);
                break;
        }
    }

    public void SendData(RelayUdpFlow flow, ReadOnlySpan<byte> payload)
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(RelayStreamClient));
        _sendFrame(RelayDatagramProtocol.BuildDataFrame(flow.FlowId, payload));
    }

    internal void CloseFlow(RelayUdpFlow flow, bool notifyRelay)
    {
        bool removed = RemoveFlow(flow);
        flow.CompleteFromDispose();
        if (!notifyRelay || !removed) return;
        // Closing a flow is a local operation. The transport send can block indefinitely
        // behind a full reliable send window, so hand the best-effort CLOSE notification
        // to one background pump instead of running it on the caller's thread.
        QueueClose(flow.FlowId);
    }

    private void QueueClose(uint flowId)
    {
        if (!_pendingCloseFrames.Writer.TryWrite(flowId)) return;
        EnsureClosePump();
    }

    private void EnsureClosePump()
    {
        if (Volatile.Read(ref _closePump) is not null) return;
        lock (_closePumpGate)
        {
            _closePump ??= Task.Run(PumpCloseFramesAsync);
        }
    }

    private async Task PumpCloseFramesAsync()
    {
        try
        {
            while (await _pendingCloseFrames.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (_pendingCloseFrames.Reader.TryRead(out uint flowId))
                {
                    try { _sendFrame(RelayDatagramProtocol.BuildCloseFrame(flowId, RelayDatagramCloseReason.Normal)); }
                    catch (Exception) { }
                }
            }
        }
        catch (Exception) { }
    }

    /// <summary>The background close pump, or a completed task when no close was queued. Disposal must let it drain while the carrier is still usable.</summary>
    internal Task ClosePumpCompletion
    {
        get
        {
            lock (_closePumpGate) return _closePump ?? Task.CompletedTask;
        }
    }

    private bool RemoveFlow(RelayUdpFlow flow)
    {
        lock (_gate)
        {
            if (_flows.TryGetValue(flow.FlowId, out RelayUdpFlow? existing) && ReferenceEquals(existing, flow))
            {
                _flows.Remove(flow.FlowId);
                return true;
            }
            return false;
        }
    }

    /// <summary>Terminates every flow when the relay session ends. The argument is the terminal fault, or null for a clean shutdown.</summary>
    public void FailAll(Exception? fault)
    {
        RelayUdpFlow[] flows;
        lock (_gate)
        {
            flows = new RelayUdpFlow[_flows.Count];
            _flows.Values.CopyTo(flows, 0);
            _flows.Clear();
        }
        foreach (RelayUdpFlow flow in flows)
        {
            if (fault is null) flow.FailCleanShutdown();
            else flow.Fail(new InvalidOperationException($"The relay session ended: {fault.Message}", fault));
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposeTask is null)
            {
                Volatile.Write(ref _disposed, 1);
                // Complete every live flow and enqueue its best-effort CLOSE. The single close
                // pump serializes those sends off this thread, so disposal cannot block behind a
                // carrier send that is already waiting for window space.
                RelayUdpFlow[] flows = new RelayUdpFlow[_flows.Count];
                _flows.Values.CopyTo(flows, 0);
                _flows.Clear();
                foreach (RelayUdpFlow flow in flows)
                {
                    flow.CompleteFromDispose();
                    QueueClose(flow.FlowId);
                }
                _pendingCloseFrames.Writer.TryComplete();
                // A concurrent CloseFlow can have written its id and been preempted before
                // starting the pump. Completing the writer must not let disposal observe a
                // missing pump and close the carrier while that queued CLOSE is still pending.
                EnsureClosePump();
                _disposeTask = Task.CompletedTask;
            }
            return new ValueTask(_disposeTask);
        }
    }

    private uint NextFlowIdLocked()
    {
        for (int attempt = 0; attempt < 65536; attempt++)
        {
            _nextFlowId = unchecked(_nextFlowId + 1);
            if (_nextFlowId != 0 && !_flows.ContainsKey(_nextFlowId)) return _nextFlowId;
        }
        throw new InvalidOperationException("No relay UDP flow identifiers are available.");
    }
}
