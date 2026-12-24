using System.Runtime.ExceptionServices;

namespace TsubasaSharp.Streams;

/// <summary>
/// One duplex TSMS/1 stream. Reads return bytes in order and return 0 after the remote FIN has been consumed.
/// Writes are bounded-buffered and acknowledged by the peer; use <see cref="CompleteWritesAsync"/> to half-close.
/// Dispose or DisposeAsync resets a stream that has not completed both FIN directions cleanly.
/// </summary>
public sealed class MuxStream : Stream
{
    private sealed class SendChunk
    {
        public SendChunk(ulong seq, byte[]? payload, bool isFin)
        {
            Seq = seq;
            Payload = payload;
            IsFin = isFin;
        }

        public ulong Seq { get; }
        public byte[]? Payload { get; }
        public bool IsFin { get; }
        public bool PeerReceived { get; set; }
        public int TransmitCount { get; set; }
        public long LastSentAt { get; set; }
        public TimeSpan Rto { get; set; }
    }

    private sealed class ReceivedChunk
    {
        public ReceivedChunk(byte[] payload, bool isFin)
        {
            Payload = payload;
            IsFin = isFin;
        }

        public byte[] Payload { get; }
        public bool IsFin { get; }
        public int ReadOffset { get; set; }
    }

    private readonly StreamMux _mux;
    private readonly object _gate;
    private readonly uint _id;
    private readonly string _targetHost;
    private readonly int _targetPort;
    private readonly bool _remoteInitiated;
    private readonly int _windowChunks;
    private readonly int _maxSendBufferBytes;
    private readonly int _chunkPayloadBytes;
    private readonly TaskCompletionSource<MuxStream>? _openCompletion;
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SortedDictionary<ulong, ReceivedChunk> _received = new();
    private readonly List<SendChunk> _sendChunks = new();
    private int _bufferedSendBytes;
    private int _startedCount;
    private ulong _startedEndSeq;
    private ulong _receiveNextSeq;
    private ulong _deliverNextSeq;
    private ulong _nextSendSeq;
    private ulong _localFinSeq;
    private bool _localFinQueued;
    private bool _localFinAcked;
    private bool _remoteFinReceived;
    private bool _remoteFinReleased;
    private TaskCompletionSource? _readWaiter;
    private TaskCompletionSource? _writeWaiter;
    private long _statBytesSent;
    private long _statBytesReceived;
    private long _statPacketsSent;
    private long _statPacketsReceived;
    private long _statRetransmits;

    internal MuxStream(
        StreamMux mux,
        uint id,
        string targetHost,
        int targetPort,
        bool remoteInitiated,
        StreamState state)
    {
        _mux = mux;
        _gate = mux.SyncRoot;
        _id = id;
        _targetHost = targetHost;
        _targetPort = targetPort;
        _remoteInitiated = remoteInitiated;
        State = state;
        _windowChunks = mux.WindowChunks;
        _maxSendBufferBytes = mux.MaxSendBufferBytes;
        _chunkPayloadBytes = mux.ChunkPayloadBytes;
        if (!remoteInitiated)
            _openCompletion = new TaskCompletionSource<MuxStream>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Application-assigned stream identifier. Client-opened IDs are odd; server-opened IDs are even.</summary>
    public uint Id => _id;

    /// <summary>The host requested by OPEN (not yet dialed by this library).</summary>
    public string TargetHost => _targetHost;

    /// <summary>The port requested by OPEN (not yet dialed by this library).</summary>
    public int TargetPort => _targetPort;

    /// <summary>True after both FIN directions completed cleanly.</summary>
    public bool IsCompleted
    {
        get
        {
            lock (_gate) return State == StreamState.Completed;
        }
    }

    /// <summary>A consistent snapshot of this stream's data-plane counters.</summary>
    public StreamStatistics Statistics
    {
        get
        {
            lock (_gate)
            {
                return new StreamStatistics(
                    _statBytesSent, _statBytesReceived, _statPacketsSent, _statPacketsReceived, _statRetransmits);
            }
        }
    }

    internal bool RemoteInitiated => _remoteInitiated;
    internal StreamState State;
    internal Exception? TerminalException;
    internal long OpenStartedAt;
    internal long OpenLastSentAt;
    internal TimeSpan OpenRto;
    internal LinkedListNode<MuxStream>? AcceptNode;
    internal bool LocalFinAcked => _localFinAcked;
    internal bool RemoteFinReleased => _remoteFinReleased;
    internal ulong ReceiveNextSeq => _receiveNextSeq;
    internal ulong ReleasedSeq => _deliverNextSeq;
    internal Task<MuxStream> OpenTask => _openCompletion!.Task;
    internal TaskCompletionSource<MuxStream>? OpenCompletion => _openCompletion;

    internal void ClearAcceptNodeLocked() => AcceptNode = null;

    internal void RemoveAcceptNodeLocked()
    {
        if (AcceptNode is { } node)
        {
            node.List?.Remove(node);
            AcceptNode = null;
        }
    }

    internal void ClearTransferStateLocked()
    {
        _sendChunks.Clear();
        _received.Clear();
        _bufferedSendBytes = 0;
        _startedCount = 0;
    }

    internal void FailFromMuxFaultLocked(Exception error)
    {
        State = StreamState.Reset;
        TerminalException = error;
        _openCompletion?.TrySetException(error);
        ClearTransferStateLocked();
        WakeAllWaitersLocked();
    }

    internal void WakeAllWaitersLocked()
    {
        var writeWaiter = _writeWaiter;
        _writeWaiter = null;
        writeWaiter?.TrySetResult();
        var readWaiter = _readWaiter;
        _readWaiter = null;
        readWaiter?.TrySetResult();
    }

    private void ThrowIfFaultedLocked()
    {
        if (_mux.Fatal is { } fatal) ExceptionDispatchInfo.Capture(fatal).Throw();
    }

    private void ThrowIfWritableLocked()
    {
        ThrowIfFaultedLocked();
        switch (State)
        {
            case StreamState.Accepted:
                return;
            case StreamState.Closing:
                throw new InvalidOperationException("The write side of this stream has been closed.");
            case StreamState.Completed:
                throw new InvalidOperationException("The stream completed cleanly.");
            case StreamState.Reset:
                ExceptionDispatchInfo.Capture(TerminalException ?? new StreamResetException(_id, StreamResetReason.Other)).Throw();
                return;
            default:
                throw new InvalidOperationException("The stream has not been accepted by both endpoints yet.");
        }
    }

    private void ThrowIfReadableLocked()
    {
        ThrowIfFaultedLocked();
        switch (State)
        {
            case StreamState.Accepted:
            case StreamState.Closing:
            case StreamState.Completed:
                return;
            case StreamState.Reset:
                ExceptionDispatchInfo.Capture(TerminalException ?? new StreamResetException(_id, StreamResetReason.Other)).Throw();
                return;
            default:
                throw new InvalidOperationException("The stream has not been accepted by both endpoints yet.");
        }
    }

    /// <summary>
    /// Server-side: accepts a remote OPEN after the caller has dialed <see cref="TargetHost"/>:<see cref="TargetPort"/>
    /// (or decided to accept without dialing). Sends OPEN_ACK to unblock the client's OpenAsync.
    /// </summary>
    public void AcceptOpen()
    {
        byte[] ack;
        lock (_gate)
        {
            if (!_remoteInitiated || State != StreamState.AwaitingDecision)
                throw new InvalidOperationException("AcceptOpen applies only to an accepted remote open awaiting a decision.");
            ThrowIfFaultedLocked();
            State = StreamState.Accepted;
            ack = StreamProtocol.BuildOpenAck(_id);
        }
        _mux.SendOne(ack);
    }

    /// <summary>Server-side: rejects a remote OPEN. Causes the client's OpenAsync to throw StreamOpenRejectedException.</summary>
    public void RejectOpen(StreamRejectReason reason = StreamRejectReason.Refused)
    {
        if (!StreamProtocol.IsValidRejectReason(reason))
            throw new ArgumentOutOfRangeException(nameof(reason), reason, "Unknown reject reason.");
        byte[] reject;
        lock (_gate)
        {
            if (!_remoteInitiated || State != StreamState.AwaitingDecision)
                throw new InvalidOperationException("RejectOpen applies only to an accepted remote open awaiting a decision.");
            ThrowIfFaultedLocked();
            State = StreamState.Reset;
            TerminalException = new StreamResetException(_id, StreamResetReason.Cancelled);
            reject = StreamProtocol.BuildOpenReject(_id, reason);
            _mux.DetachStreamLocked(this, reason);
        }
        _mux.SendOne(reject);
    }

    internal byte[]? HandleIncomingDataLocked(ulong seq, bool isFin, ReadOnlySpan<byte> payload)
    {
        _statPacketsReceived++;
        if (_remoteFinReceived) return BuildAckLocked();
        if (seq < _deliverNextSeq) return BuildAckLocked();
        if (seq > _receiveNextSeq && seq - _receiveNextSeq >= (ulong)_windowChunks) return BuildAckLocked();
        if (seq > StreamProtocol.SequenceLimit) return null;
        if (_received.ContainsKey(seq)) return BuildAckLocked();

        byte[]? copy = isFin ? null : payload.ToArray();
        _received.Add(seq, new ReceivedChunk(copy ?? Array.Empty<byte>(), isFin));
        if (!isFin) _statBytesReceived += copy!.Length;
        if (_receiveNextSeq == seq)
        {
            do
            {
                _receiveNextSeq++;
            }
            while (_received.ContainsKey(_receiveNextSeq));
        }

        AdvanceDeliveryLocked();
        if (State == StreamState.Accepted || State == StreamState.Closing)
        {
            var readWaiter = _readWaiter;
            _readWaiter = null;
            readWaiter?.TrySetResult();
        }
        return BuildAckLocked();
    }

    private void AdvanceDeliveryLocked()
    {
        if (!_received.TryGetValue(_deliverNextSeq, out var next) || !next.IsFin) return;
        _received.Remove(_deliverNextSeq);
        _deliverNextSeq++;
        _remoteFinReceived = true;
        _remoteFinReleased = true;
        _mux.TryCompleteCleanLocked(this);
    }

    internal List<byte[]>? HandleAckLocked(ulong ackSeq, ulong releasedSeq, ReadOnlySpan<AckRange> sackRanges)
    {
        if (ackSeq > _startedEndSeq || releasedSeq > _startedEndSeq) return null;

        for (int i = 0; i < _startedCount; i++)
        {
            var chunk = _sendChunks[i];
            if (chunk.Seq < ackSeq) chunk.PeerReceived = true;
            foreach (var range in sackRanges)
            {
                if (chunk.Seq >= range.Start && chunk.Seq < range.End) chunk.PeerReceived = true;
            }
        }

        int removeCount = 0;
        while (removeCount < _sendChunks.Count && _sendChunks[removeCount].Seq < releasedSeq)
        {
            var chunk = _sendChunks[removeCount];
            _bufferedSendBytes -= chunk.Payload?.Length ?? 0;
            if (chunk.IsFin && chunk.Seq + 1 <= ackSeq) _localFinAcked = true;
            removeCount++;
        }
        if (removeCount > 0)
        {
            _sendChunks.RemoveRange(0, removeCount);
            _startedCount = Math.Max(0, _startedCount - removeCount);
            WakeWriteWaitersLocked();
        }
        if (_localFinQueued && ackSeq > _localFinSeq) _localFinAcked = true;

        List<byte[]>? packets = null;
        PumpSendLocked(ref packets);
        _mux.TryCompleteCleanLocked(this);
        return packets;
    }

    private void WakeWriteWaitersLocked()
    {
        var waiter = _writeWaiter;
        _writeWaiter = null;
        waiter?.TrySetResult();
    }

    private void EnqueueChunkLocked(ulong seq, byte[]? payload, bool isFin)
    {
        _sendChunks.Add(new SendChunk(seq, payload, isFin));
    }

    internal void PumpSendLocked(ref List<byte[]>? packets)
    {
        if (State != StreamState.Accepted && State != StreamState.Closing) return;
        long now = _mux.GetTimestamp();
        while (_startedCount < _sendChunks.Count && _startedCount < _windowChunks)
        {
            var chunk = _sendChunks[_startedCount];
            TransmitLocked(chunk, now, retransmit: false, ref packets);
            _startedCount++;
            if (chunk.Seq + 1 > _startedEndSeq) _startedEndSeq = chunk.Seq + 1;
        }
    }

    internal void PumpSendLocked(List<byte[]> packets)
    {
        List<byte[]>? nullable = packets;
        PumpSendLocked(ref nullable);
    }

    private void TransmitLocked(SendChunk chunk, long now, bool retransmit, ref List<byte[]>? packets)
    {
        packets ??= new List<byte[]>();
        packets.Add(StreamProtocol.BuildData(_id, chunk.Seq, chunk.IsFin, chunk.Payload));
        chunk.LastSentAt = now;
        chunk.TransmitCount++;
        _statPacketsSent++;
        if (retransmit)
        {
            _statRetransmits++;
            chunk.Rto = _mux.NextRto(chunk.Rto);
        }
        else
        {
            chunk.Rto = _mux.InitialRto;
            _statBytesSent += chunk.Payload?.Length ?? 0;
        }
    }

    internal void RetransmitDueLocked(long now, List<byte[]> packets)
    {
        bool allPeerReceived = _startedCount > 0;
        for (int i = 0; i < _startedCount; i++)
        {
            var chunk = _sendChunks[i];
            if (!chunk.PeerReceived) allPeerReceived = false;
            if (chunk.PeerReceived || chunk.TransmitCount == 0) continue;
            if (_mux.GetElapsedTime(chunk.LastSentAt, now) >= chunk.Rto)
            {
                List<byte[]>? nullable = packets;
                TransmitLocked(chunk, now, retransmit: true, ref nullable);
            }
        }

        // An ACK may mark every in-flight chunk PeerReceived while the later releasedSeq that frees
        // send-buffer space is lost. PeerReceived suppresses normal retransmission, so when a writer
        // or the send window is waiting for release, probe with the oldest in-flight chunk to make
        // the peer emit its current ackSeq/releasedSeq again.
        if (!allPeerReceived) return;
        bool waitingForRelease = (_startedCount >= _windowChunks && _sendChunks.Count > _startedCount) ||
                                 _writeWaiter is not null;
        if (!waitingForRelease) return;
        var oldest = _sendChunks[0];
        if (oldest.TransmitCount > 0 && _mux.GetElapsedTime(oldest.LastSentAt, now) >= oldest.Rto)
        {
            List<byte[]>? nullable = packets;
            TransmitLocked(oldest, now, retransmit: true, ref nullable);
        }
    }

    private byte[] BuildAckLocked()
    {
        Span<AckRange> ranges = stackalloc AckRange[_mux.AckRangeLimit];
        int count = 0;
        bool have = false;
        ulong start = 0;
        ulong end = 0;
        foreach (ulong seq in _received.Keys)
        {
            if (seq < _receiveNextSeq) continue;
            if (!have)
            {
                start = seq;
                end = seq + 1;
                have = true;
            }
            else if (seq == end)
            {
                end++;
            }
            else
            {
                ranges[count++] = new AckRange(start, end);
                if (count >= _mux.AckRangeLimit)
                {
                    have = false;
                    break;
                }
                start = seq;
                end = seq + 1;
            }
        }
        if (have && count < _mux.AckRangeLimit) ranges[count++] = new AckRange(start, end);
        return StreamProtocol.BuildAck(_id, _receiveNextSeq, _deliverNextSeq, ranges[..count]);
    }

    /// <summary>
    /// Queues FIN after all previously accepted writes. The write side is closed immediately; the read side stays open.
    /// Safe to call more than once; a reset or disposed stream throws the terminal exception.
    /// </summary>
    public ValueTask CompleteWritesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<byte[]>? packets = null;
        lock (_gate)
        {
            if (State == StreamState.Accepted)
            {
                if (_nextSendSeq > StreamProtocol.SequenceLimit)
                    throw new StreamLimitException("The stream sequence space is exhausted.");
                State = StreamState.Closing;
                ulong finSeq = _nextSendSeq++;
                _localFinSeq = finSeq;
                _localFinQueued = true;
                EnqueueChunkLocked(finSeq, null, isFin: true);
                PumpSendLocked(ref packets);
            }
            else if (State == StreamState.Closing)
            {
                // Already half-closed; FIN may still be waiting for send-window space.
                return ValueTask.CompletedTask;
            }
            else if (State == StreamState.Completed)
            {
                return ValueTask.CompletedTask;
            }
            else if (State == StreamState.Reset)
            {
                ThrowIfFaultedLocked();
                ExceptionDispatchInfo.Capture(TerminalException ?? new StreamResetException(_id, StreamResetReason.Other)).Throw();
            }
            else
            {
                throw new InvalidOperationException("The stream has not been accepted by both endpoints yet.");
            }
        }
        if (packets != null) _mux.SendMany(packets);
        return ValueTask.CompletedTask;
    }

    /// <summary>Writes all bytes in order, applying per-stream backpressure while waiting for ACK release.</summary>
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        new(WriteCoreAsync(buffer, cancellationToken));

    /// <summary>Array overload of <see cref="WriteAsync(ReadOnlyMemory{byte}, CancellationToken)"/>.</summary>
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return WriteCoreAsync(buffer.AsMemory(offset, count), cancellationToken);
    }

    private async Task WriteCoreAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int chunkLength = Math.Min(_chunkPayloadBytes, buffer.Length - offset);
                List<byte[]>? packets = null;
                TaskCompletionSource? waiter = null;
                Task waitTask = Task.CompletedTask;
                while (true)
                {
                    lock (_gate)
                    {
                        ThrowIfWritableLocked();
                        if (_bufferedSendBytes + chunkLength <= _maxSendBufferBytes)
                        {
                            if (_nextSendSeq > StreamProtocol.SequenceLimit)
                                throw new StreamLimitException("The stream sequence space is exhausted.");
                            byte[] payload = buffer.Slice(offset, chunkLength).ToArray();
                            EnqueueChunkLocked(_nextSendSeq++, payload, isFin: false);
                            _bufferedSendBytes += chunkLength;
                            PumpSendLocked(ref packets);
                            waiter = null;
                            break;
                        }
                        waiter = _writeWaiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        waitTask = waiter.Task;
                    }
                    try
                    {
                        await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        lock (_gate)
                        {
                            if (ReferenceEquals(_writeWaiter, waiter)) _writeWaiter = null;
                        }
                        throw;
                    }
                }
                if (packets != null) _mux.SendMany(packets);
                offset += chunkLength;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Reads ordered bytes; returns 0 only after remote FIN is reached or the stream completed cleanly.</summary>
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        new(ReadCoreAsync(buffer, cancellationToken));

    /// <summary>Array overload of <see cref="ReadAsync(Memory{byte}, CancellationToken)"/>.</summary>
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadCoreAsync(buffer.AsMemory(offset, count), cancellationToken);
    }

    private async Task<int> ReadCoreAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty) return 0;
        await _readGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                TaskCompletionSource? waiter = null;
                Task waitTask = Task.CompletedTask;
                byte[]? ack = null;
                int result = -1;
                lock (_gate)
                {
                    ThrowIfReadableLocked();
                    if (State == StreamState.Completed) return 0;
                    if (_received.TryGetValue(_deliverNextSeq, out var chunk) && !chunk.IsFin && chunk.ReadOffset < chunk.Payload.Length)
                    {
                        int take = Math.Min(buffer.Length, chunk.Payload.Length - chunk.ReadOffset);
                        chunk.Payload.AsSpan(chunk.ReadOffset, take).CopyTo(buffer.Span);
                        chunk.ReadOffset += take;
                        result = take;
                        if (chunk.ReadOffset == chunk.Payload.Length)
                        {
                            _received.Remove(_deliverNextSeq);
                            _deliverNextSeq++;
                            AdvanceDeliveryLocked();
                        }
                        ack = BuildAckLocked();
                    }
                    else if (_remoteFinReleased)
                    {
                        result = 0;
                    }
                    else
                    {
                        waiter = _readWaiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        waitTask = waiter.Task;
                    }
                }
                if (result >= 0)
                {
                    if (ack != null) _mux.SendOne(ack);
                    return result;
                }
                try
                {
                    await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_readWaiter, waiter)) _readWaiter = null;
                    }
                    throw;
                }
            }
        }
        finally
        {
            _readGate.Release();
        }
    }

    /// <summary>
    /// Aborts the stream with a RESET(reason), failing pending and future reads/writes with StreamResetException.
    /// No-op after clean completion or a prior reset. For an unaccepted remote open, Dispose sends OPEN_REJECT instead.
    /// </summary>
    public ValueTask ResetAsync(StreamResetReason reason = StreamResetReason.Cancelled)
    {
        if (!StreamProtocol.IsValidResetReason(reason))
            throw new ArgumentOutOfRangeException(nameof(reason), reason, "Unknown reset reason.");
        byte[]? packet = null;
        lock (_gate)
        {
            if (State is StreamState.Completed or StreamState.Reset or StreamState.Opening) return ValueTask.CompletedTask;
            var error = new StreamResetException(_id, reason);
            bool unacceptedRemoteOpen = State == StreamState.AwaitingDecision && _remoteInitiated;
            State = StreamState.Reset;
            TerminalException = error;
            if (unacceptedRemoteOpen)
            {
                packet = StreamProtocol.BuildOpenReject(_id, StreamRejectReason.Refused);
            }
            else
            {
                packet = StreamProtocol.BuildReset(_id, reason);
            }
            _mux.DetachStreamLocked(this, StreamRejectReason.Refused);
        }
        if (packet != null) _mux.SendOne(packet);
        return ValueTask.CompletedTask;
    }

    /// <summary>Resets the stream if it has not completed both FIN directions cleanly; idempotent.</summary>
    public override ValueTask DisposeAsync()
    {
        AbortAndSend();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    /// <summary>Synchronous counterpart of <see cref="DisposeAsync"/>.</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing) AbortAndSend();
        base.Dispose(disposing);
        GC.SuppressFinalize(this);
    }

    private void AbortAndSend()
    {
        byte[]? packet = null;
        lock (_gate)
        {
            if (State is StreamState.Completed or StreamState.Reset or StreamState.Opening) return;
            Exception error = new ObjectDisposedException(nameof(MuxStream));
            if (State == StreamState.AwaitingDecision && _remoteInitiated)
            {
                State = StreamState.Reset;
                TerminalException = error;
                packet = StreamProtocol.BuildOpenReject(_id, StreamRejectReason.Refused);
                _mux.DetachStreamLocked(this, StreamRejectReason.Refused);
            }
            else if (State is StreamState.Accepted or StreamState.Closing || State == StreamState.AwaitingAccept)
            {
                State = StreamState.Reset;
                TerminalException = error;
                packet = StreamProtocol.BuildReset(_id, StreamResetReason.Disposed);
                _mux.DetachStreamLocked(this);
            }
        }
        if (packet != null) _mux.SendOne(packet);
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use ReadAsync.");
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use WriteAsync.");
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
