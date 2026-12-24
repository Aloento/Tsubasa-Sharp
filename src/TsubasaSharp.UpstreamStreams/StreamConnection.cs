using System.Text;

namespace TsubasaSharp.UpstreamStreams;

/// <summary>
/// Minimal reliable stream connection speaking the upstream Tsubasa stream wire format:
/// numbered packets with TALLY reports, OPEN/STREAM/FIN/RESET, MAXDATA/WINDOWS flow control,
/// and retransmission of unacknowledged packets driven by Tick. FEC (REPAIR/MEMBER) and
/// DATAGRAM/ACKFREQ are parsed but not acted on in this slice.
/// </summary>
public sealed class StreamConnection
{
    private const int MaxAcceptBacklog = 64;

    private sealed class SentPacket
    {
        public SentPacket(byte[] bytes, long lastSentAt)
        {
            Bytes = bytes;
            LastSentAt = lastSentAt;
        }

        public byte[] Bytes { get; }
        public long LastSentAt { get; set; }
    }

    private readonly object _gate = new();
    private readonly StreamConnectionOptions _options;
    private readonly Action<ReadOnlyMemory<byte>> _send;
    private readonly Func<long> _now;
    private readonly SortedDictionary<ulong, SentPacket> _unacked = new();
    private readonly Dictionary<ulong, StreamChannel> _channels = new();
    private readonly List<StreamChannel> _channelList = new();
    private readonly Queue<StreamChannel> _acceptQueue = new();
    private readonly Queue<StreamFrame> _ctrl = new();
    private readonly HashSet<ulong> _recvAhead = new();
    private TaskCompletionSource? _acceptSignal;
    private int _cursor;
    private ulong _nextLocalStreamId;
    private ulong _nextPacketNumber;
    private ulong _peerWindow;
    private ulong _connPeerMax;
    private ulong _connSent;
    private ulong _connConsumed;
    private ulong _connRecvd;
    private ulong _connRecvMax;
    private bool _connTold;
    private bool _windowsDue;
    private ulong _recvNext = 1;
    private ulong _recvLargest;
    private ulong _farLargest;
    private ulong _farSettled;
    private ulong _farNext;
    private bool _closed;

    /// <summary>Creates one endpoint. Send is invoked with each complete stream-layer packet to wrap in the outer 0x0F frame.</summary>
    public StreamConnection(StreamConnectionOptions options, Action<ReadOnlyMemory<byte>> send)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(send);
        options.Validate();
        _options = options;
        _send = send;
        _now = options.NowMilliseconds ?? (static () => Environment.TickCount64);
        _nextLocalStreamId = options.IsClient ? 1UL : 2UL;
        _peerWindow = StreamProtocol.DefaultStreamWindow;
        _connPeerMax = StreamProtocol.DefaultConnectionWindow;
        _connRecvMax = options.ConnectionWindow;
        _windowsDue = options.StreamWindow != StreamProtocol.DefaultStreamWindow
            || options.ConnectionWindow != StreamProtocol.DefaultConnectionWindow;
    }

    public bool IsClient => _options.IsClient;

    public bool IsClosed
    {
        get
        {
            lock (_gate) return _closed;
        }
    }

    /// <summary>The highest packet number assigned so far (0 before the first send).</summary>
    public ulong LastSentPacketNumber
    {
        get
        {
            lock (_gate) return _nextPacketNumber;
        }
    }

    public int UnacknowledgedPacketCount
    {
        get
        {
            lock (_gate) return _unacked.Count;
        }
    }

    internal object Gate => _gate;
    internal StreamConnectionOptions Options => _options;
    internal bool IsClosedLocked => _closed;
    internal ulong ConnectionPeerMaximum { get => _connPeerMax; set => _connPeerMax = value; }
    internal ulong ConnectionSent { get => _connSent; set => _connSent = value; }
    internal ulong ConnectionConsumed { get => _connConsumed; set => _connConsumed = value; }
    internal ulong ConnectionReceived { get => _connRecvd; set => _connRecvd = value; }
    internal ulong ConnectionRecvMaximum { get => _connRecvMax; set => _connRecvMax = value; }

    internal void ThrowIfClosedLocked()
    {
        if (_closed) throw new StreamConnectionClosedException();
    }

    internal void QueueConnectionControlLocked(StreamFrame frame)
    {
        _ctrl.Enqueue(frame);
    }

    internal static TaskCompletionSource GetSignal(ref TaskCompletionSource? signal)
    {
        return signal ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal static void Pulse(ref TaskCompletionSource? signal)
    {
        TaskCompletionSource? current = signal;
        signal = null;
        current?.TrySetResult();
    }

    /// <summary>Opens a locally originated stream; the returned channel is accepted immediately and sends OPEN first.</summary>
    public StreamChannel Open(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (Encoding.UTF8.GetByteCount(address) > StreamProtocol.MaxOpenAddressBytes)
            throw new ArgumentOutOfRangeException(nameof(address), "an OPEN address may hold at most 255 UTF-8 bytes");
        List<byte[]> outbox = new();
        StreamChannel channel;
        lock (_gate)
        {
            ThrowIfClosedLocked();
            if (_channels.Count >= _options.MaxStreams)
                throw new InvalidOperationException("the stream limit has been reached");
            ulong id = _nextLocalStreamId;
            _nextLocalStreamId += 2;
            channel = new StreamChannel(this, id, isLocal: true, address, openPending: true);
            _channels.Add(id, channel);
            _channelList.Add(channel);
            FlushPendingLocked(outbox);
        }
        Dispatch(outbox);
        return channel;
    }

    /// <summary>Waits until the peer's OPEN creates an acceptable stream.</summary>
    public async ValueTask<StreamChannel> AcceptAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task wait;
            lock (_gate)
            {
                ThrowIfClosedLocked();
                if (_acceptQueue.Count > 0) return _acceptQueue.Dequeue();
                wait = GetSignal(ref _acceptSignal).Task;
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Feeds one parsed stream-layer packet (inner bytes of an outer 0x0F frame).</summary>
    public void ReceivePacket(ReadOnlySpan<byte> encodedPacket)
    {
        StreamPacket packet;
        try
        {
            packet = StreamPacket.Parse(encodedPacket);
        }
        catch (StreamWireException)
        {
            return;
        }

        List<byte[]> outbox = new();
        lock (_gate)
        {
            if (_closed) return;
            if (packet.Below > packet.PacketNumber) return;

            foreach (StreamFrame report in packet.ReportFrames)
            {
                if (report is TallyFrame tally) OnTallyLocked(tally, outbox);
                else if (report is GoneFrame)
                {
                    CloseInternalLocked();
                    break;
                }
            }

            if (packet.PacketNumber != 0 && !_closed)
            {
                ulong pn = packet.PacketNumber;
                ulong watermark = pn - packet.Below;
                if (watermark > _recvNext)
                {
                    _recvNext = watermark;
                    if (_recvAhead.Count > 0) _recvAhead.RemoveWhere(pnSeen => pnSeen < _recvNext);
                }
                bool duplicate = pn < _recvNext || !_recvAhead.Add(pn);
                if (pn > _recvLargest) _recvLargest = pn;
                if (!duplicate)
                {
                    foreach (StreamFrame frame in packet.Frames) ApplyOwnFrameLocked(frame);
                    while (_recvAhead.Remove(_recvNext)) _recvNext++;
                }
                if (!_closed)
                {
                    FlushPendingLocked(outbox);
                    if (_recvLargest > 0)
                    {
                        ulong top = _recvLargest == ulong.MaxValue ? ulong.MaxValue : _recvLargest + 1;
                        ulong nextClamped = Math.Min(_recvNext, top);
                        TallyFrame tally = new(_recvLargest, nextClamped, nextClamped, Array.Empty<TallyStripe>());
                        outbox.Add(StreamPacket.ReportOnly(tally).Encode());
                    }
                }
            }
            else if (!_closed)
            {
                FlushPendingLocked(outbox);
            }
        }
        Dispatch(outbox);
    }

    /// <summary>Retransmits unacknowledged packets older than RetransmitMilliseconds and flushes new frames.</summary>
    public void Tick()
    {
        List<byte[]> outbox = new();
        lock (_gate)
        {
            if (_closed) return;
            long now = _now();
            foreach (SentPacket sent in _unacked.Values)
            {
                if (now - sent.LastSentAt >= _options.RetransmitMilliseconds)
                {
                    outbox.Add(sent.Bytes);
                    sent.LastSentAt = now;
                }
            }
            FlushPendingLocked(outbox);
        }
        Dispatch(outbox);
    }

    /// <summary>Closes the connection locally, failing all blocked and later stream operations.</summary>
    public void Close()
    {
        lock (_gate)
        {
            CloseInternalLocked();
        }
    }

    private void ApplyOwnFrameLocked(StreamFrame frame)
    {
        switch (frame)
        {
            case StreamDataFrame data:
            {
                StreamChannel? channel = GetPeerChannelLocked(data.StreamId);
                channel?.OnStreamFrameLocked(data);
                break;
            }
            case OpenFrame open:
                OnOpenLocked(open);
                break;
            case MaxDataFrame max:
                OnMaxDataLocked(max);
                break;
            case ResetFrame reset:
                if (_channels.TryGetValue(reset.StreamId, out StreamChannel? resetChannel))
                    resetChannel.AbortFromPeerLocked(reset.Code);
                break;
            case WindowsFrame windows:
                OnWindowsLocked(windows);
                break;
            default:
                // PING, ACKFREQ, DATAGRAM, MEMBER, REPAIR: parsed, not acted on in this slice.
                break;
        }
    }

    private void OnOpenLocked(OpenFrame frame)
    {
        StreamChannel? channel = GetPeerChannelLocked(frame.StreamId);
        if (channel is null) return;
        bool announce = channel.Address.Length == 0 && !channel.Accepted;
        channel.Address = frame.Address;
        if (!announce) return;
        channel.Accepted = true;
        if (_acceptQueue.Count >= MaxAcceptBacklog)
        {
            channel.InitiateResetLocked(StreamResetCodes.DialFailed);
            return;
        }
        _acceptQueue.Enqueue(channel);
        Pulse(ref _acceptSignal);
    }

    private StreamChannel? GetPeerChannelLocked(ulong id)
    {
        if (_channels.TryGetValue(id, out StreamChannel? existing)) return existing;
        if (id == 0) return null;
        bool odd = (id & 1) != 0;
        if (odd == _options.IsClient) return null;
        if (_channels.Count >= _options.MaxStreams) return null;
        StreamChannel created = new(this, id, isLocal: false, address: string.Empty, openPending: false);
        _channels.Add(id, created);
        _channelList.Add(created);
        return created;
    }

    private void OnMaxDataLocked(MaxDataFrame frame)
    {
        if (frame.StreamId == 0)
        {
            _connTold = true;
            if (frame.Maximum > _connPeerMax) _connPeerMax = frame.Maximum;
        }
        else if (_channels.TryGetValue(frame.StreamId, out StreamChannel? channel))
        {
            if (frame.Maximum >= channel._peerMax || !channel._peerTold)
            {
                channel._peerMax = frame.Maximum;
                channel._peerTold = true;
            }
        }
        PulseAllWritersLocked();
    }

    private void OnWindowsLocked(WindowsFrame frame)
    {
        if (!_connTold) _connPeerMax = frame.ConnectionWindow;
        _peerWindow = frame.StreamWindow;
        foreach (StreamChannel channel in _channelList) channel.ApplyPeerWindowLocked(_peerWindow);
        PulseAllWritersLocked();
    }

    private void PulseAllWritersLocked()
    {
        foreach (StreamChannel channel in _channelList) channel.PulseWrite();
    }

    private void OnTallyLocked(TallyFrame tally, List<byte[]> outbox)
    {
        if (tally.Largest > _nextPacketNumber)
        {
            outbox.Add(StreamPacket.ReportOnly(new GoneFrame()).Encode());
            CloseInternalLocked();
            return;
        }
        if (tally.Largest < _farLargest || tally.Settled < _farSettled || tally.Next < _farNext) return;
        _farLargest = tally.Largest;
        _farSettled = tally.Settled;
        _farNext = tally.Next;
        if (_unacked.Count == 0) return;
        List<ulong>? retire = null;
        foreach (ulong pn in _unacked.Keys)
        {
            if (pn >= tally.Next) break;
            (retire ??= new List<ulong>()).Add(pn);
        }
        if (retire is null) return;
        foreach (ulong pn in retire) _unacked.Remove(pn);
    }

    private void CloseInternalLocked()
    {
        if (_closed) return;
        _closed = true;
        _ctrl.Clear();
        _unacked.Clear();
        foreach (StreamChannel channel in _channelList) channel.OnConnectionClosedLocked();
        _acceptQueue.Clear();
        Pulse(ref _acceptSignal);
    }

    /// <summary>Builds as many numbered packets from queued frames as the peer's windows and MaxPacketSize allow.</summary>
    internal void FlushPendingLocked(List<byte[]> outbox)
    {
        if (_closed) return;
        while (true)
        {
            ulong pn = _nextPacketNumber + 1;
            ulong watermark = pn;
            if (_unacked.Count > 0)
            {
                foreach (ulong key in _unacked.Keys)
                {
                    watermark = key;
                    break;
                }
            }
            WireWriter writer = new();
            writer.WriteUvarint(pn);
            writer.WriteUvarint(pn - watermark);

            bool windowsWritten = false;
            if (_windowsDue)
            {
                int before = writer.Length;
                new WindowsFrame(_options.StreamWindow, _options.ConnectionWindow).EncodeTo(writer);
                if (writer.Length <= _options.MaxPacketSize) windowsWritten = true;
                else writer.Truncate(before);
            }
            bool any = windowsWritten;

            while (_ctrl.Count > 0)
            {
                int before = writer.Length;
                _ctrl.Peek().EncodeTo(writer);
                if (writer.Length > _options.MaxPacketSize)
                {
                    writer.Truncate(before);
                    break;
                }
                _ctrl.Dequeue();
                any = true;
            }

            int lastIndex = -1;
            if (_channelList.Count > 0)
            {
                bool progress = true;
                while (progress && writer.Length < _options.MaxPacketSize)
                {
                    progress = false;
                    int count = _channelList.Count;
                    for (int step = 0; step < count; step++)
                    {
                        int index = (_cursor + step) % count;
                        if (_channelList[index].TryFillPacketLocked(writer, _options.MaxPacketSize))
                        {
                            progress = true;
                            any = true;
                            lastIndex = index;
                            if (writer.Length >= _options.MaxPacketSize) break;
                        }
                    }
                }
            }

            if (!any) break;
            if (windowsWritten) _windowsDue = false;
            _nextPacketNumber = pn;
            byte[] bytes = writer.ToArray();
            _unacked.Add(pn, new SentPacket(bytes, _now()));
            outbox.Add(bytes);
            if (lastIndex >= 0 && _channelList.Count > 0) _cursor = (lastIndex + 1) % _channelList.Count;
        }
    }

    internal void Dispatch(List<byte[]> outbox)
    {
        for (int i = 0; i < outbox.Count; i++) _send(outbox[i]);
    }
}
