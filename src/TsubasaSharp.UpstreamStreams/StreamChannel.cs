namespace TsubasaSharp.UpstreamStreams;

/// <summary>
/// One multiplexed stream: reliable, ordered byte delivery over upstream STREAM frames with its
/// own receive window, FIN and RESET handling. One reader and one writer may await concurrently;
/// all mutable state is guarded by the owning StreamConnection gate.
/// </summary>
public sealed class StreamChannel
{
    private const int MaxInboundDatagrams = 64;
    private readonly record struct InboundDatagram(byte[] Data, long ReceivedAtMilliseconds);

    private readonly StreamConnection _connection;
    private readonly ByteChunkQueue _pending = new();
    private readonly Queue<StreamFrame> _control = new();
    private readonly SortedDictionary<ulong, byte[]> _segments = new();
    private readonly ByteChunkQueue _readQueue = new();
    private TaskCompletionSource? _readSignal;
    private TaskCompletionSource? _writeSignal;
    private ulong _sendOffset;
    private bool _finQueued;
    private bool _finSent;
    private ulong _finOffset;
    private bool _openPending;
    internal ulong _peerMax = StreamProtocol.BaselineStreamWindow;
    internal bool _peerTold;
    private ulong _recvMax;
    private ulong _recvHigh;
    private ulong _recvNext;
    private bool _finReceived;
    private ulong _finRecvOffset;
    private ulong _consumed;
    private ulong _said;
    private bool _resetSent;
    private bool _resetReceived;
    private byte _resetCode;
    private bool _resetControlPending;
    private readonly Queue<InboundDatagram> _datagrams = new();
    private TaskCompletionSource? _datagramSignal;
    internal double _latelyBytes;
    internal double _answerBytes;

    internal StreamChannel(StreamConnection connection, ulong id, bool isLocal, string address, bool openPending)
    {
        _connection = connection;
        Id = id;
        IsLocal = isLocal;
        Address = address;
        Accepted = isLocal;
        _openPending = openPending;
        _recvMax = connection.Options.StreamWindow;
    }

    public ulong Id { get; }
    public bool IsLocal { get; }
    public string Address { get; internal set; }
    public bool Accepted { get; internal set; }
    public bool WritesCompleted => _finQueued;
    public bool IsReset => _resetSent || _resetReceived;
    public byte ResetCode => _resetCode;

    /// <summary>Number of received datagrams waiting to be read. Inbound datagrams do not expire.</summary>
    public int QueuedDatagramCount
    {
        get { lock (_connection.Gate) return _datagrams.Count; }
    }

    /// <summary>Age of the oldest queued datagram on the connection clock, or zero when the inbox is empty.</summary>
    public long OldestInboundDatagramAgeMilliseconds
    {
        get
        {
            lock (_connection.Gate)
            {
                if (_datagrams.Count == 0) return 0;
                return Math.Max(0, _connection.NowMilliseconds - _datagrams.Peek().ReceivedAtMilliseconds);
            }
        }
    }

    /// <summary>Writes all bytes into the local send buffer, flushing what the peer's windows allow.</summary>
    public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int written = 0;
        while (written < buffer.Length)
        {
            List<byte[]> outbox = new();
            Task? wait = null;
            lock (_connection.Gate)
            {
                _connection.ThrowIfClosedLocked();
                ThrowIfResetLocked();
                if (_finQueued) throw new InvalidOperationException("writes are already completed for this stream");
                int room = Math.Max(0, _connection.Options.SendBuffer - (int)_pending.Count);
                if (room == 0)
                {
                    wait = StreamConnection.GetSignal(ref _writeSignal).Task;
                }
                else
                {
                    int take = Math.Min(room, buffer.Length - written);
                    _pending.Enqueue(buffer.Span.Slice(written, take));
                    written += take;
                }
                _connection.FlushPendingLocked(outbox);
            }
            _connection.Dispatch(outbox);
            if (wait is not null) await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Queues the FIN at the current end of the write side; it is sent after all buffered bytes.</summary>
    public void CompleteWrites()
    {
        List<byte[]> outbox = new();
        lock (_connection.Gate)
        {
            _connection.ThrowIfClosedLocked();
            ThrowIfResetLocked();
            if (_finQueued) return;
            _finQueued = true;
            _finOffset = _sendOffset + (ulong)_pending.Count;
            _connection.FlushPendingLocked(outbox);
        }
        _connection.Dispatch(outbox);
    }

    /// <summary>Sends one unreliable DATAGRAM on this stream; it is never retransmitted or reordered for the application.</summary>
    public void SendDatagram(ReadOnlyMemory<byte> datagram)
    {
        List<byte[]> outbox = new();
        lock (_connection.Gate)
        {
            _connection.ThrowIfClosedLocked();
            ThrowIfResetLocked();
            if (_finQueued) throw new InvalidOperationException("writes are already completed for this stream");
            if (datagram.Length > _connection.MaxDatagramSize)
                throw new ArgumentOutOfRangeException(nameof(datagram), "a datagram must fit in one packet");
            _connection.EnqueueDatagramLocked(Id, datagram.ToArray());
            _connection.FlushPendingLocked(outbox);
        }
        _connection.Dispatch(outbox);
    }

    /// <summary>Reads the next received datagram, or null once the peer's FIN arrived and no datagram is queued.</summary>
    public async ValueTask<byte[]?> ReadDatagramAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task wait;
            lock (_connection.Gate)
            {
                _connection.ThrowIfClosedLocked();
                ThrowIfResetLocked();
                if (_datagrams.Count > 0) return _datagrams.Dequeue().Data;
                if (_finReceived) return null;
                wait = StreamConnection.GetSignal(ref _datagramSignal).Task;
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Reads received bytes; returns 0 only after the peer's FIN and all earlier bytes were read.</summary>
    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) return 0;
        while (true)
        {
            List<byte[]> outbox = new();
            Task? wait = null;
            int n;
            lock (_connection.Gate)
            {
                _connection.ThrowIfClosedLocked();
                ThrowIfResetLocked();
                n = _readQueue.CopyTo(buffer.Span);
                if (n > 0)
                {
                    _readQueue.Discard(n);
                    _consumed += (ulong)n;
                    _connection.ConnectionConsumed += (ulong)n;
                    QueueWindowUpdatesLocked();
                    _connection.FlushPendingLocked(outbox);
                }
                else if (_finReceived && _recvNext >= _finRecvOffset)
                {
                    _connection.FlushPendingLocked(outbox);
                }
                else
                {
                    wait = StreamConnection.GetSignal(ref _readSignal).Task;
                }
            }
            _connection.Dispatch(outbox);
            if (n > 0 || wait is null) return n;
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Sends RESET with the given reset code and fails local blocked readers and writers.</summary>
    public void Reset(byte code = StreamResetCodes.Stopped)
    {
        List<byte[]> outbox = new();
        lock (_connection.Gate)
        {
            _connection.ThrowIfClosedLocked();
            if (_resetSent || _resetReceived) return;
            InitiateResetLocked(code);
            _connection.FlushPendingLocked(outbox);
        }
        _connection.Dispatch(outbox);
    }

    internal void OnConnectionClosedLocked()
    {
        StreamConnection.Pulse(ref _readSignal);
        StreamConnection.Pulse(ref _writeSignal);
        StreamConnection.Pulse(ref _datagramSignal);
    }

    internal void PulseWrite()
    {
        StreamConnection.Pulse(ref _writeSignal);
    }

    internal void ApplyPeerWindowLocked(ulong window)
    {
        if (!_peerTold) _peerMax = window;
    }

    internal void AbortFromPeerLocked(byte code)
    {
        if (_resetReceived) return;
        _resetReceived = true;
        _resetCode = code;
        _pending.Clear();
        _control.Clear();
        StreamConnection.Pulse(ref _readSignal);
        StreamConnection.Pulse(ref _writeSignal);
        StreamConnection.Pulse(ref _datagramSignal);
    }

    internal void InitiateResetLocked(byte code)
    {
        if (_resetSent || _resetReceived) return;
        _resetSent = true;
        _resetCode = code;
        _resetControlPending = true;
        _pending.Clear();
        _control.Clear();
        StreamConnection.Pulse(ref _readSignal);
        StreamConnection.Pulse(ref _writeSignal);
        StreamConnection.Pulse(ref _datagramSignal);
    }

    internal bool PushDatagramLocked(byte[] data)
    {
        if (_resetReceived) return false;
        bool overrun = _datagrams.Count >= MaxInboundDatagrams;
        if (overrun) _datagrams.Dequeue();
        _datagrams.Enqueue(new InboundDatagram(data, _connection.NowMilliseconds));
        StreamConnection.Pulse(ref _datagramSignal);
        return overrun;
    }

    /// <summary>True when a call to TryFillPacketLocked could append something without changing peer-visible state.</summary>
    internal bool HasSendableLocked()
    {
        if (_resetControlPending) return true;
        if (_resetSent || _resetReceived) return false;
        if (IsLocal && _openPending) return true;
        if (_control.Count > 0) return true;
        return HasBulkSendableLocked();
    }

    /// <summary>True when this channel has a control frame that should be isolated from bulk data.</summary>
    internal bool HasPriorityControlLocked()
    {
        if (_resetControlPending) return true;
        if (_resetSent || _resetReceived) return false;
        if (IsLocal && _openPending) return true;
        return _control.Count > 0;
    }

    /// <summary>True when stream data or a FIN can be sent, ignoring control frames.</summary>
    internal bool HasBulkSendableLocked()
    {
        if (_resetSent || _resetReceived) return false;
        if (_pending.Count > 0)
        {
            ulong peerRoom = _peerMax > _sendOffset ? _peerMax - _sendOffset : 0;
            ulong connRoom = _connection.ConnectionPeerMaximum > _connection.ConnectionSent
                ? _connection.ConnectionPeerMaximum - _connection.ConnectionSent
                : 0;
            if (peerRoom > 0 && connRoom > 0) return true;
        }
        return _finQueued && !_finSent && _pending.Count == 0 && _sendOffset == _finOffset;
    }

    internal long PendingByteCount => _pending.Count;

    internal bool IsBesideCandidateLocked(double busiestLatelyBytes, double worthBytes, bool reads312)
    {
        return reads312
            && _latelyBytes * 2.0 < busiestLatelyBytes
            && _answerBytes < worthBytes;
    }

    /// <summary>Appends at most one queued control frame (reset, open, or flow-control update).</summary>
    internal bool TryFillPriorityControlLocked(WireWriter writer, int maxPacket)
    {
        int before = writer.Length;
        if (_resetControlPending)
        {
            new ResetFrame(Id, _resetCode).EncodeTo(writer);
            if (writer.Length > maxPacket)
            {
                writer.Truncate(before);
                return false;
            }
            _resetControlPending = false;
            return true;
        }
        if (_resetSent || _resetReceived) return false;
        if (IsLocal && _openPending)
        {
            new OpenFrame(Id, Address).EncodeTo(writer);
            if (writer.Length > maxPacket)
            {
                writer.Truncate(before);
                return false;
            }
            _openPending = false;
            return true;
        }
        if (_control.Count > 0)
        {
            StreamFrame frame = _control.Peek();
            frame.EncodeTo(writer);
            if (writer.Length > maxPacket)
            {
                writer.Truncate(before);
                return false;
            }
            _control.Dequeue();
            return true;
        }
        return false;
    }

    /// <summary>Appends at most one frame to the packet being built; rolls back the writer on failure.</summary>
    internal bool TryFillPacketLocked(WireWriter writer, int maxPacket)
    {
        int before = writer.Length;
        if (_resetControlPending)
        {
            new ResetFrame(Id, _resetCode).EncodeTo(writer);
            if (writer.Length > maxPacket)
            {
                writer.Truncate(before);
                return false;
            }
            _resetControlPending = false;
            return true;
        }
        if (_resetSent || _resetReceived) return false;
        if (IsLocal && _openPending)
        {
            new OpenFrame(Id, Address).EncodeTo(writer);
            if (writer.Length > maxPacket)
            {
                writer.Truncate(before);
                return false;
            }
            _openPending = false;
            return true;
        }
        if (_control.Count > 0)
        {
            _control.Peek().EncodeTo(writer);
            if (writer.Length > maxPacket)
            {
                writer.Truncate(before);
                return false;
            }
            _control.Dequeue();
            return true;
        }

        return TryFillBulkPacketLocked(writer, maxPacket);
    }

    /// <summary>Appends stream data or FIN only; control frames remain queued for the priority path.</summary>
    internal bool TryFillBulkPacketLocked(WireWriter writer, int maxPacket)
    {
        if (_resetSent || _resetReceived) return false;
        int before = writer.Length;
        int fixedLength = 2 + Uvarint.EncodedLength(Id) + Uvarint.EncodedLength(_sendOffset);
        ulong peerRoom = _peerMax > _sendOffset ? _peerMax - _sendOffset : 0;
        ulong connRoom = _connection.ConnectionPeerMaximum > _connection.ConnectionSent
            ? _connection.ConnectionPeerMaximum - _connection.ConnectionSent
            : 0;
        ulong credit = Math.Min(peerRoom, connRoom);
        ReadOnlyMemory<byte> head = _pending.PeekContiguous();
        int maxByCredit = (int)Math.Min((ulong)head.Length, credit);
        int n = Math.Min(maxByCredit, maxPacket);
        while (n > 0 && before + fixedLength + Uvarint.EncodedLength((ulong)n) + n > maxPacket) n--;

        if (n == 0)
        {
            if (_finQueued && !_finSent && _pending.Count == 0 && _sendOffset == _finOffset)
            {
                new StreamDataFrame(Id, _sendOffset, ReadOnlyMemory<byte>.Empty, true).EncodeTo(writer);
                if (writer.Length > maxPacket)
                {
                    writer.Truncate(before);
                    return false;
                }
                _finSent = true;
                return true;
            }
            return false;
        }

        bool fin = _finQueued && !_finSent && _sendOffset + (ulong)n == _finOffset;
        new StreamDataFrame(Id, _sendOffset, head[..n], fin).EncodeTo(writer);
        if (writer.Length > maxPacket)
        {
            writer.Truncate(before);
            return false;
        }
        _pending.Discard(n);
        _sendOffset += (ulong)n;
        _connection.ConnectionSent += (ulong)n;
        _latelyBytes += n;
        _answerBytes += n;
        _connection.RecomputeBusiestLatelyLocked();
        if (fin) _finSent = true;
        StreamConnection.Pulse(ref _writeSignal);
        return true;
    }

    internal void OnStreamFrameLocked(StreamDataFrame frame)
    {
        ulong length = (ulong)frame.Data.Length;
        if (frame.Offset > ulong.MaxValue - length)
        {
            InitiateResetLocked(StreamResetCodes.FlowControlViolation);
            return;
        }
        ulong end = frame.Offset + length;
        if (_resetSent || _resetReceived)
        {
            // The peer counts what it sent on a reset stream against the connection window.
            if (end > _recvHigh)
            {
                _connection.ConnectionReceived += end - _recvHigh;
                _recvHigh = end;
            }
            return;
        }
        ulong window = _connection.Options.StreamWindow;
        ulong tolerance = Math.Max(StreamProtocol.DefaultStreamWindow, window) - window;
        if (end > _recvMax && end - _recvMax > tolerance)
        {
            InitiateResetLocked(StreamResetCodes.FlowControlViolation);
            return;
        }
        if (end > _recvHigh)
        {
            _connection.ConnectionReceived += end - _recvHigh;
            _recvHigh = end;
        }
        if (frame.Fin)
        {
            _finReceived = true;
            _finRecvOffset = end;
            StreamConnection.Pulse(ref _datagramSignal);
        }
        if (length > 0) _answerBytes = 0;
        if (length == 0 || end <= _recvNext) return;

        if (frame.Offset > _recvNext)
        {
            if (!_segments.TryGetValue(frame.Offset, out byte[]? existing) || existing.Length < frame.Data.Length)
                _segments[frame.Offset] = frame.Data.ToArray();
            return;
        }

        int skip = (int)(_recvNext - frame.Offset);
        ReadOnlyMemory<byte> slice = frame.Data[skip..];
        _readQueue.Enqueue(slice.Span);
        _recvNext += (ulong)slice.Length;
        AbsorbSegmentsLocked();
        StreamConnection.Pulse(ref _readSignal);
    }

    private void AbsorbSegmentsLocked()
    {
        while (_segments.Count > 0)
        {
            SortedDictionary<ulong, byte[]>.Enumerator enumerator = _segments.GetEnumerator();
            if (!enumerator.MoveNext()) break;
            ulong offset = enumerator.Current.Key;
            if (offset > _recvNext) break;
            byte[] data = enumerator.Current.Value;
            _segments.Remove(offset);
            ulong end = offset + (ulong)data.Length;
            if (end <= _recvNext) continue;
            int skip = (int)(_recvNext - offset);
            ReadOnlyMemory<byte> slice = data.AsMemory(skip);
            _readQueue.Enqueue(slice.Span);
            _recvNext += (ulong)slice.Length;
        }
    }

    private void QueueWindowUpdatesLocked()
    {
        StreamConnectionOptions options = _connection.Options;
        if (!_finReceived && !_resetReceived && !_resetSent)
        {
            ulong window = options.StreamWindow;
            ulong backlog = _recvHigh > _recvNext ? _recvHigh - _recvNext : 0;
            ulong limit = _consumed + window + backlog;
            ulong step = Math.Max(window / StreamProtocol.WindowStepDivisor, 1);
            if (limit >= _recvMax + window / StreamProtocol.WindowStepDivisor || _consumed >= _said + step)
            {
                if (limit > _recvMax) _recvMax = limit;
                _said = _consumed;
                _control.Enqueue(new MaxDataFrame(Id, _recvMax));
            }
        }

        ulong connWindow = options.ConnectionWindow;
        ulong next = _connection.ConnectionConsumed + connWindow;
        ulong connRecvMax = _connection.ConnectionRecvMaximum;
        ulong recvd = _connection.ConnectionReceived;
        ulong consumed = Math.Min(_connection.ConnectionConsumed, recvd);
        ulong held = recvd - consumed;
        ulong freeWindow = connWindow - Math.Min(held, connWindow);
        ulong connStep = Math.Max(freeWindow / StreamProtocol.WindowStepDivisor, 1);
        if (next >= connRecvMax + connStep)
        {
            _connection.ConnectionRecvMaximum = next;
            _connection.QueueConnectionControlLocked(new MaxDataFrame(0, next));
        }
    }

    private void ThrowIfResetLocked()
    {
        if (_resetSent || _resetReceived) throw new StreamResetException(_resetCode);
    }
}
