using System.Buffers.Binary;
using System.Runtime.ExceptionServices;

namespace TsubasaSharp.Streams;

/// <summary>
/// Minimal local reliable multiplexed stream transport over an unreliable datagram callback.
/// This is a provisional Tsubasa-Sharp protocol (TSMS/1) and is not upstream streams wire-compatible.
/// </summary>
public sealed class StreamMux : IAsyncDisposable
{
    public const int DefaultMaxPacketBytes = 1000;
    public const int MaxAllowedPacketBytes = StreamProtocol.MaxPacketBytes;
    public const int MinPacketBytes = StreamProtocol.MinPacketBytes;
    public const int MaxTargetHostBytes = StreamProtocol.MaxTargetHostBytes;
    public const byte ProtocolVersion = StreamProtocol.Version;

    private enum RemoteOpenKind : byte
    {
        Closed = 0,
        Rejected = 1,
    }

    private readonly record struct RemoteOpenMemory(RemoteOpenKind Kind, StreamRejectReason Reason);
    private readonly record struct CompletedAck(ulong AckSeq, ulong ReleasedSeq);

    private readonly object _syncRoot = new();
    private readonly object _sendGate = new();
    private readonly Action<ReadOnlyMemory<byte>> _send;
    private readonly StreamMuxOptions _options;
    private readonly TimeProvider _time;
    private readonly int _chunkPayloadBytes;
    private readonly int _maxStreams;
    private readonly int _maxPendingAccepts;
    private readonly int _windowChunks;
    private readonly int _maxSendBufferBytes;
    private readonly int _ackRangeLimit;
    private readonly uint _localParity;
    private readonly uint _remoteParity;
    private readonly TimeSpan _initialRto;
    private readonly TimeSpan _maxRto;
    private readonly TimeSpan _openTimeout;
    private readonly Dictionary<uint, MuxStream> _streams = new();
    private readonly LinkedList<MuxStream> _acceptQueue = new();
    private readonly Dictionary<uint, RemoteOpenMemory> _recentRemoteOpens = new();
    private readonly Queue<uint> _recentRemoteOpenOrder = new();
    private readonly Dictionary<uint, CompletedAck> _recentCompleted = new();
    private readonly Queue<uint> _recentCompletedOrder = new();
    private ITimer? _timer;
    private TaskCompletionSource? _acceptWaiter;
    private ulong _nextStreamId;
    private volatile bool _disposed;
    private volatile bool _sendDisabled;
    private volatile Exception? _fatal;

    /// <summary>
    /// Creates a mux and starts its single background maintenance timer (via <see cref="StreamMuxOptions.TimeProvider"/>).
    /// <paramref name="send"/> is called synchronously, one encoded TSMS packet at a time, and is serialized by this mux.
    /// It is never called while the mux state lock is held, so it may synchronously feed the peer and re-enter this mux.
    /// A callback that throws faults the mux and fails all pending operations.
    /// </summary>
    public StreamMux(Action<ReadOnlyMemory<byte>> send, StreamMuxOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(send);
        _send = send;
        _options = options ?? new StreamMuxOptions();
        if (_options.TimeProvider is null) throw new ArgumentException("TimeProvider must not be null.", nameof(options));
        _time = _options.TimeProvider;
        if (_options.Role is not (StreamMuxRole.Client or StreamMuxRole.Server))
            throw new ArgumentOutOfRangeException(nameof(options), "Role must be Client or Server.");
        if (_options.MaxPacketBytes is < MinPacketBytes or > MaxAllowedPacketBytes)
            throw new ArgumentOutOfRangeException(nameof(options), $"MaxPacketBytes must be in [{MinPacketBytes}, {MaxAllowedPacketBytes}].");
        if (_options.WindowChunks is < 1 or > 256)
            throw new ArgumentOutOfRangeException(nameof(options), "WindowChunks must be in [1, 256].");
        if (_options.MaxStreams is < 1 or > 1024)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxStreams must be in [1, 1024].");
        if (_options.MaxPendingAccepts < 1 || _options.MaxPendingAccepts > _options.MaxStreams)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxPendingAccepts must be in [1, MaxStreams].");
        _chunkPayloadBytes = StreamProtocol.ChunkPayloadBytes(_options.MaxPacketBytes);
        if (_options.MaxSendBufferBytes < _chunkPayloadBytes || _options.MaxSendBufferBytes > 64 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxSendBufferBytes must be at least one full chunk and at most 64 MiB.");
        if (_options.RetransmitTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "RetransmitTimeout must be positive.");
        if (_options.MaxRetransmitTimeout < _options.RetransmitTimeout)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxRetransmitTimeout must not be less than RetransmitTimeout.");
        if (_options.TickInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "TickInterval must be positive.");
        if (_options.OpenTimeout <= TimeSpan.Zero && _options.OpenTimeout != Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(options), "OpenTimeout must be positive or Timeout.InfiniteTimeSpan.");

        _maxStreams = _options.MaxStreams;
        _maxPendingAccepts = _options.MaxPendingAccepts;
        _windowChunks = _options.WindowChunks;
        _maxSendBufferBytes = _options.MaxSendBufferBytes;
        _initialRto = _options.RetransmitTimeout;
        _maxRto = _options.MaxRetransmitTimeout;
        _openTimeout = _options.OpenTimeout;
        _localParity = _options.Role == StreamMuxRole.Client ? 1u : 0u;
        _remoteParity = _localParity ^ 1u;
        _nextStreamId = _localParity == 1u ? 1UL : 2UL;
        _ackRangeLimit = Math.Min(
            StreamProtocol.MaxAckRanges,
            (_options.MaxPacketBytes - StreamProtocol.HeaderSize - StreamProtocol.AckFixedBody) / StreamProtocol.AckRangeSize);
        _timer = _time.CreateTimer(static state => ((StreamMux)state!).OnMaintenanceTimer(), this, _options.TickInterval, _options.TickInterval);
    }

    /// <summary>The validated options supplied at construction.</summary>
    public StreamMuxOptions Options => _options;

    /// <summary>Largest DATA payload carried by one encoded packet for this mux.</summary>
    public int ChunkPayloadBytes => _chunkPayloadBytes;

    internal object SyncRoot => _syncRoot;
    internal int WindowChunks => _windowChunks;
    internal int MaxSendBufferBytes => _maxSendBufferBytes;
    internal int AckRangeLimit => _ackRangeLimit;
    internal TimeSpan InitialRto => _initialRto;
    internal bool IsDisposed => _disposed;
    internal Exception? Fatal => _fatal;

    internal long GetTimestamp() => _time.GetTimestamp();

    internal TimeSpan GetElapsedTime(long startTimestamp, long endTimestamp) =>
        _time.GetElapsedTime(startTimestamp, endTimestamp);

    internal TimeSpan NextRto(TimeSpan current)
    {
        long maxTicks = _maxRto.Ticks;
        long doubled = current.Ticks > maxTicks / 2 ? maxTicks : current.Ticks * 2;
        if (doubled > maxTicks) doubled = maxTicks;
        if (doubled < _initialRto.Ticks) doubled = _initialRto.Ticks;
        return TimeSpan.FromTicks(doubled);
    }

    internal void ThrowIfFaulted()
    {
        if (_fatal is { } fault) ExceptionDispatchInfo.Capture(fault).Throw();
    }

    private void ThrowIfUnavailableLocked()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(StreamMux));
        if (_fatal is { } fault) ExceptionDispatchInfo.Capture(fault).Throw();
    }

    /// <summary>Opens a stream to a target. Completes after the server calls AcceptOpen, or throws on rejection/timeout/reset.</summary>
    public async ValueTask<MuxStream> OpenAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        StreamProtocol.ValidateTarget(host, port);
        cancellationToken.ThrowIfCancellationRequested();
        MuxStream stream;
        byte[] openPacket;
        Task<MuxStream> openTask;
        lock (_syncRoot)
        {
            ThrowIfUnavailableLocked();
            if (_streams.Count >= _maxStreams)
                throw new StreamLimitException($"The mux already has {_maxStreams} live streams.");
            if (_nextStreamId > uint.MaxValue)
                throw new StreamLimitException("The local stream identifier space is exhausted.");
            uint id = (uint)_nextStreamId;
            _nextStreamId += 2;
            stream = new MuxStream(this, id, host, port, remoteInitiated: false, StreamState.Opening);
            long now = GetTimestamp();
            stream.OpenStartedAt = now;
            stream.OpenLastSentAt = now;
            stream.OpenRto = _initialRto;
            _streams.Add(id, stream);
            openPacket = StreamProtocol.BuildOpen(id, host, port);
            openTask = stream.OpenTask;
        }

        SendOne(openPacket);
        try
        {
            return await openTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (openTask.IsCompletedSuccessfully) return openTask.Result;
            byte[]? reset = null;
            lock (_syncRoot)
            {
                if (stream.State == StreamState.Opening)
                {
                    stream.State = StreamState.Reset;
                    stream.TerminalException = new OperationCanceledException("The stream open was cancelled.", cancellationToken);
                    stream.OpenCompletion?.TrySetCanceled(cancellationToken);
                    reset = StreamProtocol.BuildReset(stream.Id, StreamResetReason.Cancelled);
                    DetachStreamLocked(stream);
                }
            }
            if (reset != null) SendOne(reset);
            throw;
        }
    }

    /// <summary>
    /// Waits for a remote OPEN, which is queued once (duplicates are coalesced). The returned stream exposes
    /// TargetHost/TargetPort. The accepting side must dial and then call AcceptOpen or RejectOpen.
    /// </summary>
    public async ValueTask<MuxStream> AcceptStreamAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (true)
        {
            Task waitTask;
            lock (_syncRoot)
            {
                ThrowIfUnavailableLocked();
                while (_acceptQueue.First is { } node)
                {
                    _acceptQueue.RemoveFirst();
                    var stream = node.Value;
                    stream.ClearAcceptNodeLocked();
                    if (stream.State == StreamState.AwaitingAccept)
                    {
                        stream.State = StreamState.AwaitingDecision;
                        return stream;
                    }
                }
                waitTask = GetAcceptWaitTaskLocked();
            }
            await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private Task GetAcceptWaitTaskLocked()
    {
        _acceptWaiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _acceptWaiter.Task;
    }

    private void WakeAcceptWaitersLocked()
    {
        var waiter = _acceptWaiter;
        _acceptWaiter = null;
        waiter?.TrySetResult();
    }

    /// <summary>
    /// Feeds one encoded TSMS packet received from the tunnel. Safe to call concurrently with all other methods.
    /// Malformed, truncated, oversized, unknown, or out-of-window packets are ignored; this method never throws for
    /// malformed input. A data packet for an unknown stream elicits RESET(UnknownStream); recent clean completions
    /// are remembered briefly so a retransmitted final FIN receives a final ACK instead.
    /// </summary>
    public void ReceivePacket(ReadOnlySpan<byte> packet)
    {
        if (_disposed || _fatal != null) return;
        if (packet.Length < StreamProtocol.HeaderSize || packet.Length > _options.MaxPacketBytes) return;
        if (!StreamProtocol.HasMagic(packet)) return;
        if (packet[4] != StreamProtocol.Version || packet[7] != 0) return;
        byte type = packet[5];
        byte flags = packet[6];
        uint streamId = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(8, 4));
        int bodyLength = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(12, 2));
        if (streamId == 0 || bodyLength != packet.Length - StreamProtocol.HeaderSize) return;
        ReadOnlySpan<byte> body = packet[StreamProtocol.HeaderSize..];

        switch (type)
        {
            case StreamProtocol.TypeOpen:
            {
                if (flags != 0 || body.Length < 4) return;
                int port = BinaryPrimitives.ReadUInt16BigEndian(body);
                if (port == 0) return;
                int hostLength = body[2];
                if (hostLength == 0 || body.Length != 3 + hostLength) return;
                if (!StreamProtocol.TryDecodeHost(body[3..], out string host)) return;
                byte[]? reply;
                lock (_syncRoot)
                {
                    if (_disposed || _fatal != null) return;
                    reply = HandleOpenLocked(streamId, host, port);
                }
                if (reply != null) SendOne(reply);
                return;
            }
            case StreamProtocol.TypeOpenAck:
            {
                if (flags != 0 || !body.IsEmpty) return;
                lock (_syncRoot)
                {
                    if (_disposed || _fatal != null) return;
                    if (_streams.TryGetValue(streamId, out var stream) && stream.State == StreamState.Opening)
                    {
                        stream.State = StreamState.Accepted;
                        stream.OpenCompletion?.TrySetResult(stream);
                    }
                }
                return;
            }
            case StreamProtocol.TypeOpenReject:
            {
                if (flags != 0 || body.Length != 1 || body[0] == 0) return;
                var reason = StreamProtocol.DecodeRejectReason(body[0]);
                lock (_syncRoot)
                {
                    if (_disposed || _fatal != null) return;
                    if (_streams.TryGetValue(streamId, out var stream) && stream.State == StreamState.Opening)
                    {
                        var rejection = new StreamOpenRejectedException(streamId, stream.TargetHost, stream.TargetPort, reason);
                        stream.State = StreamState.Reset;
                        stream.TerminalException = rejection;
                        stream.OpenCompletion?.TrySetException(rejection);
                        DetachStreamLocked(stream);
                    }
                }
                return;
            }
            case StreamProtocol.TypeData:
            {
                if ((flags & ~StreamProtocol.FlagFin) != 0 || body.Length < 8) return;
                bool isFin = (flags & StreamProtocol.FlagFin) != 0;
                ReadOnlySpan<byte> payload = body[8..];
                if (isFin ? payload.Length != 0 : payload.Length == 0) return;
                ulong seq = BinaryPrimitives.ReadUInt64BigEndian(body);
                byte[]? reply = null;
                lock (_syncRoot)
                {
                    if (_disposed || _fatal != null) return;
                    if (_streams.TryGetValue(streamId, out var stream))
                    {
                        if (stream.State is StreamState.Accepted or StreamState.Closing)
                            reply = stream.HandleIncomingDataLocked(seq, isFin, payload);
                    }
                    else if (_recentCompleted.TryGetValue(streamId, out var completed))
                    {
                        reply = StreamProtocol.BuildAck(streamId, completed.AckSeq, completed.ReleasedSeq, ReadOnlySpan<AckRange>.Empty);
                    }
                    else
                    {
                        reply = StreamProtocol.BuildReset(streamId, StreamResetReason.UnknownStream);
                    }
                }
                if (reply != null) SendOne(reply);
                return;
            }
            case StreamProtocol.TypeAck:
            {
                if (flags != 0 || body.Length < StreamProtocol.AckFixedBody) return;
                ulong ackSeq = BinaryPrimitives.ReadUInt64BigEndian(body);
                ulong releasedSeq = BinaryPrimitives.ReadUInt64BigEndian(body[8..]);
                int rangeCount = body[16];
                if (body.Length != StreamProtocol.AckFixedBody + rangeCount * StreamProtocol.AckRangeSize) return;
                if (rangeCount > StreamProtocol.MaxWireAckRanges) return;
                if (releasedSeq > ackSeq || ackSeq > StreamProtocol.SequenceLimit + 1) return;
                Span<AckRange> ranges = stackalloc AckRange[StreamProtocol.MaxWireAckRanges];
                ulong previousEnd = ackSeq;
                for (int i = 0; i < rangeCount; i++)
                {
                    int at = StreamProtocol.AckFixedBody + i * StreamProtocol.AckRangeSize;
                    ulong start = BinaryPrimitives.ReadUInt64BigEndian(body[at..]);
                    ulong end = BinaryPrimitives.ReadUInt64BigEndian(body[(at + 8)..]);
                    if (start < ackSeq || start < previousEnd || start >= end || end > StreamProtocol.SequenceLimit + 1) return;
                    ranges[i] = new AckRange(start, end);
                    previousEnd = end;
                }
                List<byte[]>? outgoing = null;
                lock (_syncRoot)
                {
                    if (_disposed || _fatal != null) return;
                    if (_streams.TryGetValue(streamId, out var stream) && stream.State is StreamState.Accepted or StreamState.Closing)
                        outgoing = stream.HandleAckLocked(ackSeq, releasedSeq, ranges[..rangeCount]);
                }
                if (outgoing != null) SendMany(outgoing);
                return;
            }
            case StreamProtocol.TypeReset:
            {
                if (flags != 0 || body.Length != 1 || body[0] == 0) return;
                var reason = StreamProtocol.DecodeResetReason(body[0]);
                lock (_syncRoot)
                {
                    if (_disposed || _fatal != null) return;
                    if (_streams.TryGetValue(streamId, out var stream))
                        FailStreamFromResetLocked(stream, reason);
                }
                return;
            }
            default:
                return;
        }
    }

    private byte[]? HandleOpenLocked(uint streamId, string host, int port)
    {
        if ((streamId & 1u) != _remoteParity) return null;
        if (_streams.TryGetValue(streamId, out var existing))
        {
            if (existing.State is StreamState.AwaitingAccept or StreamState.AwaitingDecision) return null;
            if (existing.State is StreamState.Accepted or StreamState.Closing) return StreamProtocol.BuildOpenAck(streamId);
            return null;
        }
        if (_recentRemoteOpens.TryGetValue(streamId, out var memory))
        {
            return StreamProtocol.BuildOpenReject(
                streamId,
                memory.Kind == RemoteOpenKind.Rejected ? memory.Reason : StreamRejectReason.UnknownStream);
        }
        if (_streams.Count >= _maxStreams)
        {
            RememberRemoteOpenLocked(streamId, new RemoteOpenMemory(RemoteOpenKind.Rejected, StreamRejectReason.TooManyStreams));
            return StreamProtocol.BuildOpenReject(streamId, StreamRejectReason.TooManyStreams);
        }
        if (_acceptQueue.Count >= _maxPendingAccepts)
        {
            RememberRemoteOpenLocked(streamId, new RemoteOpenMemory(RemoteOpenKind.Rejected, StreamRejectReason.ServerBusy));
            return StreamProtocol.BuildOpenReject(streamId, StreamRejectReason.ServerBusy);
        }
        var stream = new MuxStream(this, streamId, host, port, remoteInitiated: true, StreamState.AwaitingAccept);
        _streams.Add(streamId, stream);
        stream.AcceptNode = _acceptQueue.AddLast(stream);
        WakeAcceptWaitersLocked();
        return null;
    }

    private void RememberRemoteOpenLocked(uint streamId, RemoteOpenMemory memory)
    {
        if (_recentRemoteOpens.ContainsKey(streamId))
        {
            _recentRemoteOpens[streamId] = memory;
            return;
        }
        _recentRemoteOpens.Add(streamId, memory);
        _recentRemoteOpenOrder.Enqueue(streamId);
        while (_recentRemoteOpens.Count > StreamProtocol.HistoryLimit)
        {
            uint evicted = _recentRemoteOpenOrder.Dequeue();
            _recentRemoteOpens.Remove(evicted);
        }
    }

    private void AddRecentCompletedLocked(uint streamId, ulong ackSeq, ulong releasedSeq)
    {
        var ack = new CompletedAck(ackSeq, releasedSeq);
        if (!_recentCompleted.ContainsKey(streamId))
        {
            _recentCompleted.Add(streamId, ack);
            _recentCompletedOrder.Enqueue(streamId);
        }
        else
        {
            _recentCompleted[streamId] = ack;
        }
        while (_recentCompleted.Count > StreamProtocol.HistoryLimit)
        {
            uint evicted = _recentCompletedOrder.Dequeue();
            _recentCompleted.Remove(evicted);
        }
    }

    private void FailStreamFromResetLocked(MuxStream stream, StreamResetReason reason)
    {
        var error = new StreamResetException(stream.Id, reason);
        stream.State = StreamState.Reset;
        stream.TerminalException = error;
        stream.OpenCompletion?.TrySetException(error);
        DetachStreamLocked(stream);
    }

    internal void DetachStreamLocked(MuxStream stream, StreamRejectReason? rejectedReason = null)
    {
        if (_streams.TryGetValue(stream.Id, out var current) && ReferenceEquals(current, stream))
            _streams.Remove(stream.Id);
        stream.RemoveAcceptNodeLocked();
        stream.ClearTransferStateLocked();
        if (stream.RemoteInitiated)
        {
            RememberRemoteOpenLocked(
                stream.Id,
                rejectedReason is { } reason
                    ? new RemoteOpenMemory(RemoteOpenKind.Rejected, reason)
                    : new RemoteOpenMemory(RemoteOpenKind.Closed, default));
        }
        stream.WakeAllWaitersLocked();
    }

    internal void TryCompleteCleanLocked(MuxStream stream)
    {
        if (stream.State is not (StreamState.Accepted or StreamState.Closing)) return;
        if (!stream.LocalFinAcked || !stream.RemoteFinReleased) return;
        stream.State = StreamState.Completed;
        if (_streams.TryGetValue(stream.Id, out var current) && ReferenceEquals(current, stream))
            _streams.Remove(stream.Id);
        stream.RemoveAcceptNodeLocked();
        AddRecentCompletedLocked(stream.Id, stream.ReceiveNextSeq, stream.ReleasedSeq);
        if (stream.RemoteInitiated)
            RememberRemoteOpenLocked(stream.Id, new RemoteOpenMemory(RemoteOpenKind.Closed, default));
        stream.ClearTransferStateLocked();
        stream.WakeAllWaitersLocked();
    }

    private void OnMaintenanceTimer()
    {
        if (_disposed || _sendDisabled) return;
        List<byte[]>? packets = null;
        try
        {
            lock (_syncRoot)
            {
                if (_disposed || _fatal != null || _streams.Count == 0) return;
                packets = new List<byte[]>();
                MaintenanceLocked(packets);
            }
        }
        catch (Exception ex)
        {
            _sendDisabled = true;
            FaultMux(ex);
            return;
        }
        if (packets.Count > 0) SendMany(packets);
    }

    private void MaintenanceLocked(List<byte[]> packets)
    {
        long now = GetTimestamp();
        var snapshot = new List<MuxStream>(_streams.Values);
        foreach (var stream in snapshot)
        {
            StreamState state = stream.State;
            if (state == StreamState.Opening)
            {
                if (_openTimeout != Timeout.InfiniteTimeSpan &&
                    GetElapsedTime(stream.OpenStartedAt, now) >= _openTimeout)
                {
                    var timeout = new StreamOpenTimeoutException(stream.Id, stream.TargetHost, stream.TargetPort, _openTimeout);
                    stream.State = StreamState.Reset;
                    stream.TerminalException = timeout;
                    stream.OpenCompletion?.TrySetException(timeout);
                    packets.Add(StreamProtocol.BuildReset(stream.Id, StreamResetReason.Cancelled));
                    DetachStreamLocked(stream);
                    continue;
                }
                if (GetElapsedTime(stream.OpenLastSentAt, now) >= stream.OpenRto)
                {
                    stream.OpenLastSentAt = now;
                    stream.OpenRto = NextRto(stream.OpenRto);
                    packets.Add(StreamProtocol.BuildOpen(stream.Id, stream.TargetHost, stream.TargetPort));
                }
            }
            else if (state is StreamState.Accepted or StreamState.Closing)
            {
                stream.PumpSendLocked(packets);
                stream.RetransmitDueLocked(now, packets);
            }
        }
    }

    internal void SendOne(byte[] packet)
    {
        lock (_sendGate)
        {
            if (_sendDisabled) return;
            try
            {
                _send(packet);
            }
            catch (Exception ex)
            {
                _sendDisabled = true;
                FaultMux(ex);
            }
        }
    }

    internal void SendMany(List<byte[]> packets)
    {
        if (packets.Count == 0) return;
        lock (_sendGate)
        {
            if (_sendDisabled) return;
            foreach (var packet in packets)
            {
                try
                {
                    _send(packet);
                }
                catch (Exception ex)
                {
                    _sendDisabled = true;
                    FaultMux(ex);
                    break;
                }
            }
        }
    }

    private void SendBestEffort(List<byte[]> packets)
    {
        lock (_sendGate)
        {
            foreach (var packet in packets)
            {
                try
                {
                    _send(packet);
                }
                catch (Exception)
                {
                    // The mux is already disposed; shutdown cannot do anything useful with a failing tunnel.
                }
            }
        }
    }

    private void FaultMux(Exception cause)
    {
        ITimer? timer;
        lock (_syncRoot)
        {
            if (_disposed || _fatal != null) return;
            var fault = new StreamMuxException("The datagram send callback threw an exception.", cause);
            _fatal = fault;
            _sendDisabled = true;
            var snapshot = new List<MuxStream>(_streams.Values);
            foreach (var stream in snapshot)
                stream.FailFromMuxFaultLocked(fault);
            _streams.Clear();
            _acceptQueue.Clear();
            _recentRemoteOpens.Clear();
            _recentRemoteOpenOrder.Clear();
            _recentCompleted.Clear();
            _recentCompletedOrder.Clear();
            WakeAcceptWaitersLocked();
            timer = _timer;
            _timer = null;
        }
        timer?.Dispose();
    }

    /// <summary>Stops the timer, fails all pending work, and best-effort sends RESET(Disposed) for live streams.</summary>
    public ValueTask DisposeAsync()
    {
        ITimer? timer = null;
        List<byte[]>? resets = null;
        lock (_syncRoot)
        {
            if (_disposed) return ValueTask.CompletedTask;
            _disposed = true;
            if (_streams.Count > 0)
            {
                var snapshot = new List<MuxStream>(_streams.Values);
                foreach (var stream in snapshot)
                {
                    (resets ??= new List<byte[]>()).Add(StreamProtocol.BuildReset(stream.Id, StreamResetReason.Disposed));
                    stream.FailFromMuxFaultLocked(new ObjectDisposedException(nameof(StreamMux)));
                }
            }
            _streams.Clear();
            _acceptQueue.Clear();
            _recentRemoteOpens.Clear();
            _recentRemoteOpenOrder.Clear();
            _recentCompleted.Clear();
            _recentCompletedOrder.Clear();
            WakeAcceptWaitersLocked();
            _sendDisabled = true;
            timer = _timer;
            _timer = null;
        }
        timer?.Dispose();
        if (resets != null) SendBestEffort(resets);
        return ValueTask.CompletedTask;
    }
}
