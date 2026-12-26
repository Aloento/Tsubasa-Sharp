using System.Text;

namespace TsubasaSharp.UpstreamStreams;

/// <summary>
/// Upstream Tsubasa stream connection: numbered packets with TALLY reports, OPEN/STREAM/FIN/RESET,
/// MAXDATA/WINDOWS flow control, MEMBER stripe accounting, WREPAIR forward erasure correction and
/// DATAGRAM delivery. Congestion control and pacing are sender-local policy on top of the wire
/// protocol; they do not change the bytes the peer reads.
/// </summary>
public sealed class StreamConnection
{
    private const int MaxAcceptBacklog = 4096;
    private const int MaxRecvSets = 4096;
    private const int StripeSpanLimit = 1024;
    private const int MaxOutgoingDatagrams = 64;
    private const long DatagramLifetimeMilliseconds = 50;
    private const long BriefSpanMilliseconds = 8;
    private const long BriefLifetimeMilliseconds = 1000;
    private const int PacketOverhead = 28;
    private const long MaxCongestionWindow = 64L * 1024 * 1024;
    private const int MaxRepairsPerStripe = 4 * StreamProtocol.StripeMax;
    // A whole-symbol repair carries an entire member packet plus the repair packet's own
    // headers. Member packets leave this much room so a WREPAIR with the longest packet as
    // its symbol always fits MaxPacketSize: 20 bytes for packet number + below, and 22 bytes
    // for type, first, span, k, seed, and coded length.
    private const int WholeRepairHeaderReserve = 20 + 22;
    private const int LocalPathId = 0;

    private sealed class SentPacket
    {
        public SentPacket(ulong pn, byte[] bytes, long sentAt, SendStripe stripe, int index, bool urgent = false)
        {
            Pn = pn;
            Bytes = bytes;
            LastSentAt = sentAt;
            SentAt = sentAt;
            Stripe = stripe;
            Index = index;
            Urgent = urgent;
        }

        public ulong Pn { get; }
        public byte[] Bytes { get; }
        public long SentAt { get; }
        public long LastSentAt { get; set; }
        public SendStripe Stripe { get; }
        public int Index { get; }
        public bool Arrived { get; set; }
        public bool Urgent { get; }
    }

    private sealed class SendStripe
    {
        public ulong First;
        public ulong LastPn;
        public readonly List<SentPacket> Members = new();
        public readonly List<StreamFecRepair> Generated = new();
        public bool Closed;
        public bool Done;
        public bool Whole;
        public int Got;
        public int RemoteRepairs;
        public int PendingRepairs;
        public int RepairTarget;
        public int SentRepairs;
        public uint GeneratedBaseIndex;
        public bool MissingKnown;
        public bool CoverageKnown;
        public bool Priority;
        public bool Brief;
        public bool Beside;
        public long OpenedAtMilliseconds;
        public long DeadlineMilliseconds;
        public long RideByMilliseconds;
        public int Span => LastPn > First ? (int)(LastPn - First) : 0;
        public int K => Members.Count;
    }

    private readonly record struct PendingRepair(SendStripe Stripe, StreamFecRepair Repair, uint RepairIndex);

    private sealed class RecvStripe
    {
        public ulong First;
        public int Span;
        public int K;
        public int E;
        /// <summary>True for one symbol per source packet; false for the two-half coding.</summary>
        public bool Uncut;
        public bool Whole;
        public readonly Dictionary<int, byte[]> Members = new();
        public readonly List<StreamFecRepair> Repairs = new();
        public int Got => K > 0 ? Math.Min(Members.Count, K) : Members.Count;
    }

    private readonly record struct OutgoingDatagram(ulong StreamId, byte[] Data, long QueuedAt);

    private readonly object _gate = new();
    private readonly StreamConnectionOptions _options;
    private readonly Action<ReadOnlyMemory<byte>> _send;
    private readonly Func<long> _now;
    private readonly bool _reads312;
    private readonly bool _reads310;
    private long _malformedPackets;
    private string? _lastWireError;
    private long _datagramsSent;
    private long _datagramsDropped;
    private long _datagramsReceived;
    private long _datagramsOverrun;
    private long _datagramCrowdedEventCount;
    private bool _hasCrowdedAt;
    private long _crowdedAtMilliseconds;
    private double _busiestLatelyBytes;
    private double _worthBytes;
    private long _lastStreamActivityUpdate;
    private bool _hasStreamActivityUpdate;
    private readonly SortedDictionary<ulong, SentPacket> _unacked = new();
    private readonly List<SendStripe> _stripes = new();
    private readonly Queue<PendingRepair> _repairs = new();
    private readonly Queue<PendingRepair> _urgentRepairs = new();
    private readonly Queue<PendingRepair> _briefRepairs = new();
    private readonly List<RecvStripe> _recvSets = new();
    private readonly Queue<OutgoingDatagram> _datagrams = new();
    private readonly Dictionary<ulong, StreamChannel> _channels = new();
    private readonly List<StreamChannel> _channelList = new();
    private readonly Queue<StreamChannel> _acceptQueue = new();
    private readonly Queue<StreamFrame> _ctrl = new();
    private readonly HashSet<ulong> _recvAhead = new();
    private TaskCompletionSource? _acceptSignal;
    private int _cursor;
    private SendStripe? _openStripe;
    private SendStripe? _openBriefStripe;
    private uint _nextRepairIndex;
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
    private ulong _recvBase = 1;
    private ulong _recvNext = 1;
    private ulong _recvLargest;
    private ulong _farLargest;
    private ulong _farSettled;
    private ulong _farNext;
    private bool _closed;
    private bool _hasBriefSend;
    private long _lastBriefSentAtMilliseconds;
    private double _briefGapMilliseconds = BriefSpanMilliseconds;
    private long _briefDueAtMilliseconds;
    private bool _hasTally;
    private long _lastTallyAtMilliseconds;

    private readonly PathCongestionEstimator _congestion;
    private readonly PacingShaper _pacer;
    private readonly IStreamSendScheduler _scheduler;
    private readonly StreamPathView[] _pathViews = new StreamPathView[1];
    private long _lastRestartBurstBytes;
    private ulong _ackSequence;
    private bool _ackFrequencySent;
    private int _advertisedAckEvery = -1;
    private long _advertisedAckDelayUs = -1;
    private ulong _peerAckFrequencySequence;
    private int _peerAckEvery = StreamProtocol.DefaultAckEvery;
    private long _peerAckDelayUs = 5000;

    /// <summary>Creates one endpoint. Send is invoked with each complete stream-layer packet to wrap in the outer 0x0F frame.</summary>
    public StreamConnection(StreamConnectionOptions options, Action<ReadOnlyMemory<byte>> send)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(send);
        options.Validate();
        _options = options;
        _send = send;
        _now = options.NowMilliseconds ?? (static () => Environment.TickCount64);
        _reads312 = options.Reads312;
        _reads310 = options.Reads310 || options.Reads312;
        _nextLocalStreamId = options.IsClient ? 1UL : 2UL;
        // Start from the older baseline for the peer's limits. An endpoint that has not seen our
        // WINDOWS frame may still enforce those smaller limits, so never assume the raised local
        // defaults on its behalf.
        _peerWindow = StreamProtocol.BaselineStreamWindow;
        _connPeerMax = StreamProtocol.BaselineConnectionWindow;
        _connRecvMax = options.ConnectionWindow;
        // Always announce local receive windows in a numbered packet. The 310 baseline only sent
        // them for non-default options and otherwise assumed both ends used the default, which no
        // longer holds after raising the defaults here.
        _windowsDue = true;
        _congestion = new PathCongestionEstimator(new PathEstimatorOptions
        {
            MaxDatagramBytes = options.MaxPacketSize,
            InitialWindowBytes = Math.Max(16384L, 16L * options.MaxPacketSize),
            MinimumWindowPackets = 2,
            MaximumWindowBytes = MaxCongestionWindow,
        });
        _pacer = new PacingShaper(options.MaxPacketSize + PacketOverhead);
        _scheduler = options.SendScheduler ?? new PriorityLatencyScheduler();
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

    /// <summary>Sender congestion window in bytes, derived from delivery rate and RTT (BDP).</summary>
    public long CongestionWindow
    {
        get
        {
            lock (_gate) return _congestion.CongestionWindow;
        }
    }

    /// <summary>Smoothed round-trip time in milliseconds, or 0 before a sample of at least 1 ms is available.</summary>
    public double SmoothedRoundTripMilliseconds
    {
        get
        {
            lock (_gate) return _congestion.SmoothedRoundTripMilliseconds;
        }
    }

    /// <summary>Minimum RTT in the estimator's rolling window, or 0 before a sample.</summary>
    public double MinimumRoundTripMilliseconds
    {
        get { lock (_gate) return _congestion.MinRoundTripMilliseconds; }
    }

    /// <summary>Largest RTT in the recent queue-delay window, or 0 before a sample.</summary>
    public double MaximumRecentRoundTripMilliseconds
    {
        get { lock (_gate) return _congestion.MaxRecentRoundTripMilliseconds; }
    }

    /// <summary>Maximum recent delivery rate in bytes per second (zero before an ACK sample).</summary>
    public double EstimatedBandwidthBytesPerSecond
    {
        get { lock (_gate) return _congestion.EstimatedBandwidthBytesPerSecond; }
    }

    /// <summary>Bandwidth-delay product implied by the delivery-rate and minimum-RTT estimates.</summary>
    public double BdpBytes
    {
        get { lock (_gate) return _congestion.BdpBytes; }
    }

    /// <summary>Current congestion-control phase for this path.</summary>
    public CongestionControlPhase CongestionPhase
    {
        get { lock (_gate) return _congestion.Phase; }
    }

    /// <summary>Current pacing gain multiplier chosen by Startup, ProbeBandwidth, or Recovery.</summary>
    public double PacingGain
    {
        get { lock (_gate) return _congestion.PacingGain; }
    }

    /// <summary>Current pacer rate in bytes per second (BDP bandwidth times pacing gain).</summary>
    public double PacingRateBytesPerSecond
    {
        get { lock (_gate) return _congestion.PacingRateBytesPerSecond; }
    }

    /// <summary>True while the latest report says the sender ran out of application data below its window.</summary>
    public bool IsApplicationLimited
    {
        get { lock (_gate) return _congestion.IsApplicationLimited; }
    }

    /// <summary>Classification of the most recent loss report.</summary>
    public PathLossKind LastLossKind
    {
        get { lock (_gate) return _congestion.LastLossKind; }
    }

    /// <summary>Number of distinct burst-loss spells or timeout spell entries.</summary>
    public int LossSpellCount
    {
        get { lock (_gate) return _congestion.LossSpellCount; }
    }

    /// <summary>Number of idle-restart bursts granted to this sender.</summary>
    public long RestartCount
    {
        get { lock (_gate) return _congestion.RestartCount; }
    }

    /// <summary>Bytes of one-shot pacer credit granted by the most recent restart.</summary>
    public long LastRestartBurstBytes
    {
        get { lock (_gate) return _lastRestartBurstBytes; }
    }

    /// <summary>Acknowledgment packet threshold requested by the peer's newest ACKFREQ (1..8).</summary>
    public int PeerAckEvery
    {
        get
        {
            lock (_gate) return _peerAckEvery;
        }
    }

    /// <summary>Acknowledgment delay in microseconds requested by the peer's newest ACKFREQ (0..5000).</summary>
    public long PeerAckDelayMicroseconds
    {
        get
        {
            lock (_gate) return _peerAckDelayUs;
        }
    }

    /// <summary>Stream send limit currently believed for the peer (baseline until it announces a window).</summary>
    public ulong PeerStreamWindowBytes
    {
        get
        {
            lock (_gate) return _peerWindow;
        }
    }

    /// <summary>Connection send limit currently believed for the peer (baseline until it announces a window).</summary>
    public ulong PeerConnectionWindowBytes
    {
        get
        {
            lock (_gate) return _connPeerMax;
        }
    }

    /// <summary>Largest DATAGRAM payload this connection accepts, leaving room for frame and packet framing.</summary>
    public int MaxDatagramSize => Math.Max(0, _options.MaxPacketSize - 64);

    /// <summary>Number of incoming stream packets rejected as malformed wire data.</summary>
    public long MalformedPacketCount => Interlocked.Read(ref _malformedPackets);

    /// <summary>Reason the most recent malformed stream packet was rejected, or null if none was rejected.</summary>
    public string? LastWireError => Volatile.Read(ref _lastWireError);

    /// <summary>True when the peer's negotiated capabilities allow the compact Cap312 stream-layer forms.</summary>
    public bool PeerReadsCompactStream { get => _reads312; }

    /// <summary>Datagram frames placed into sent packets; queued frames that expired or were displaced are not included.</summary>
    public long DatagramsSent { get { lock (_gate) return _datagramsSent; } }

    /// <summary>Queued datagrams discarded because of overflow, expiry, or a vanished stream.</summary>
    public long DatagramsDropped { get { lock (_gate) return _datagramsDropped; } }

    /// <summary>Datagram frames received for an existing or newly accepted stream, including inbox overruns.</summary>
    public long DatagramsReceived { get { lock (_gate) return _datagramsReceived; } }

    /// <summary>Inbound datagrams accepted after the per-stream inbox had to discard its oldest entry.</summary>
    public long DatagramsOverrun { get { lock (_gate) return _datagramsOverrun; } }

    /// <summary>Times a datagram was marked crowded after waiting beyond one brief span, or dropped past its lifetime.</summary>
    public long DatagramCrowdedEventCount { get { lock (_gate) return _datagramCrowdedEventCount; } }

    /// <summary>Latest vanished packet-length finding from the path estimator, or zero.</summary>
    public int VanishedLengthBytes
    {
        get { lock (_gate) return _congestion.LatestVanishedLengthBytes; }
    }

    /// <summary>Number of distinct vanished-length findings on this connection.</summary>
    public int VanishedLengthEventCount
    {
        get { lock (_gate) return _congestion.VanishedLengthEventCount; }
    }

    internal object Gate => _gate;
    internal StreamConnectionOptions Options => _options;
    internal bool IsClosedLocked => _closed;
    internal long NowMilliseconds => _now();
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

    internal void EnqueueDatagramLocked(ulong streamId, byte[] data)
    {
        if (_datagrams.Count >= MaxOutgoingDatagrams)
        {
            _datagrams.Dequeue();
            _datagramsDropped++;
        }
        _datagrams.Enqueue(new OutgoingDatagram(streamId, data, _now()));
    }

    private void MarkDatagramCrowdedLocked(long now)
    {
        _hasCrowdedAt = true;
        _crowdedAtMilliseconds = now;
        _datagramCrowdedEventCount++;
    }

    internal void RecomputeBusiestLatelyLocked()
    {
        double busiest = 0;
        foreach (StreamChannel channel in _channelList)
            if (channel._latelyBytes > busiest) busiest = channel._latelyBytes;
        _busiestLatelyBytes = busiest;
    }

    /// <summary>
    /// Ages per-stream recent send totals and unanswered volumes once per report interval.
    /// A stream with little recent traffic is a candidate for the beside lane when its peer
    /// has not sent data since this side started answering: its bytes can then leave in the
    /// brief stripe, whose FEC repairs are scheduled ahead of bulk work.
    /// </summary>
    private void UpdateStreamActivityLocked(long now)
    {
        _worthBytes = Math.Max(0, _congestion.BdpBytes);
        if (!_hasStreamActivityUpdate)
        {
            _lastStreamActivityUpdate = now;
            _hasStreamActivityUpdate = true;
            RecomputeBusiestLatelyLocked();
            return;
        }
        long elapsed = now - _lastStreamActivityUpdate;
        if (elapsed <= 0)
        {
            RecomputeBusiestLatelyLocked();
            return;
        }
        double rtt = Math.Max(1.0, _congestion.SmoothedRoundTripMilliseconds);
        long trips = Math.Min(63L, (long)(elapsed / rtt));
        _lastStreamActivityUpdate = now;
        if (trips > 0)
        {
            double decay = Math.Pow(0.5, trips);
            double debit = trips * _worthBytes / 16.0;
            foreach (StreamChannel channel in _channelList)
            {
                channel._latelyBytes *= decay;
                channel._answerBytes = Math.Max(0, channel._answerBytes - debit);
            }
        }
        RecomputeBusiestLatelyLocked();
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
        catch (Exception error) when (error is StreamWireException or ArgumentException or OverflowException)
        {
            Interlocked.Increment(ref _malformedPackets);
            Volatile.Write(ref _lastWireError, error.Message);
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

            if (!_closed && packet.PacketNumber != 0)
                OnNumberedPacketLocked(packet);

            if (!_closed)
            {
                FlushPendingLocked(outbox);
                if (_recvLargest > 0 && packet.PacketNumber != 0)
                    outbox.Add(StreamPacket.ReportOnly(BuildTallyLocked()).Encode());
            }
        }
        Dispatch(outbox);
    }

    /// <summary>
    /// Resends unacknowledged packets older than RetransmitMilliseconds (including repair packets), closes a
    /// stalled open stripe and queues missing repair symbols, then flushes new work. Retransmission is a
    /// fallback to forward erasure correction for a peer that is slow to report; the wire remains the
    /// stream protocol's numbered packets, WREPAIR and MEMBER frames.
    /// </summary>
    public void Tick()
    {
        List<byte[]> outbox = new();
        lock (_gate)
        {
            if (_closed) return;
            long now = _now();
            ExpireBriefStripesLocked(now);
            CloseBriefIfDueLocked(now);
            long retransmitAfter = RetransmitThresholdMillisecondsLocked();
            if (_openStripe is { } open && open.Members.Any(member => !member.Arrived && now - member.SentAt >= retransmitAfter))
                CloseOpenStripeLocked();
            bool timedOut = false;
            foreach (SentPacket sent in _unacked.Values)
            {
                if (sent.Arrived) continue;
                // Brief/datagram stripes are repaired forward, never retransmitted as packets.
                if (sent.Stripe.Brief) continue;
                if (now - sent.LastSentAt >= retransmitAfter)
                {
                    outbox.Add(sent.Bytes);
                    sent.LastSentAt = now;
                    timedOut = true;
                    _congestion.OnRetransmit(now, sent.Pn, sent.Bytes.Length + PacketOverhead);
                }
            }
            if (timedOut)
            {
                _congestion.OnRetransmitTimeout(now);
                _pacer.Pause(now);
            }
            foreach (SendStripe stripe in _stripes)
            {
                if (!stripe.Done && stripe.MissingKnown) EnsureRepairsLocked(stripe);
            }
            FlushPendingLocked(outbox);
        }
        Dispatch(outbox);
    }

    /// <summary>
    /// The configured retransmit interval is a floor; once an RTT sample exists the sender waits
    /// at least SmoothedRTT + 4*RTTVAR so high-RTT paths do not spuriously resend while their first
    /// report is still in flight.
    /// </summary>
    private long RetransmitThresholdMillisecondsLocked()
    {
        long threshold = _options.RetransmitMilliseconds;
        if (_congestion.HasRoundTripSample)
        {
            double adaptive = _congestion.SmoothedRoundTripMilliseconds + 4.0 * _congestion.RoundTripVarianceMilliseconds;
            if (adaptive > threshold) threshold = (long)Math.Ceiling(adaptive);
        }
        return Math.Max(1, threshold);
    }

    /// <summary>Closes the connection locally, failing all blocked and later stream operations.</summary>
    public void Close()
    {
        lock (_gate)
        {
            CloseInternalLocked();
        }
    }

    private void OnNumberedPacketLocked(StreamPacket packet)
    {
        ulong pn = packet.PacketNumber;
        ulong watermark = pn - packet.Below;
        AdvanceReceiveWatermarkLocked(watermark);

        bool duplicate = pn < _recvNext || !_recvAhead.Add(pn);
        if (pn > _recvLargest) _recvLargest = pn;
        if (duplicate) return;

        foreach (StreamFrame frame in packet.Frames)
        {
            switch (frame)
            {
                case MemberFrame member:
                    OnMemberLocked(pn, member, packet.OwnPart);
                    break;
                case WholeRepairFrame whole:
                    OnRepairLocked(whole);
                    break;
                case RepairFrame half:
                    OnRepairLocked(half);
                    break;
                default:
                    ApplyOwnFrameLocked(frame);
                    break;
            }
        }
        AdvanceRecvNextLocked();
    }

    private void AdvanceReceiveWatermarkLocked(ulong watermark)
    {
        if (watermark <= _recvBase) return;
        _recvBase = watermark;
        _recvSets.RemoveAll(set => set.First < watermark);
        if (watermark > _recvNext) _recvNext = watermark;
        _recvAhead.RemoveWhere(pn => pn < watermark);
        AdvanceRecvNextLocked();
    }

    private void AdvanceRecvNextLocked()
    {
        while (_recvNext != ulong.MaxValue && _recvAhead.Remove(_recvNext)) _recvNext++;
    }

    private int FindRecvSetIndex(ulong first)
    {
        int low = 0, high = _recvSets.Count - 1;
        while (low <= high)
        {
            int middle = low + ((high - low) >> 1);
            ulong value = _recvSets[middle].First;
            if (value == first) return middle;
            if (value < first) low = middle + 1;
            else high = middle - 1;
        }
        return ~low;
    }

    private RecvStripe GetOrCreateRecvSet(ulong first)
    {
        int index = FindRecvSetIndex(first);
        if (index >= 0) return _recvSets[index];
        int insertAt = ~index;
        if (_recvSets.Count >= MaxRecvSets)
        {
            for (int i = 0; i < _recvSets.Count; i++)
            {
                if (_recvSets[i].Whole)
                {
                    _recvSets.RemoveAt(i);
                    if (i < insertAt) insertAt--;
                    break;
                }
            }
            if (_recvSets.Count >= MaxRecvSets) throw new InvalidOperationException("receive stripe table is full");
            index = FindRecvSetIndex(first);
            insertAt = ~index;
        }
        RecvStripe created = new() { First = first };
        _recvSets.Insert(insertAt, created);
        return created;
    }

    private void OnMemberLocked(ulong pn, MemberFrame member, byte[] ownPart)
    {
        if (member.Offset >= pn) return;
        ulong first = pn - member.Offset;
        if (first == 0 || first < _recvBase || member.Index >= StreamProtocol.StripeMax) return;
        RecvStripe? set;
        try
        {
            set = GetOrCreateRecvSet(first);
        }
        catch (InvalidOperationException)
        {
            return;
        }
        if (set.Whole) return;
        int index = (int)member.Index;
        if (set.K > 0 && index >= set.K) return;
        if (set.Members.ContainsKey(index)) return;
        set.Members[index] = ownPart;
        if (set.K > 0)
        {
            if (set.Members.Count >= set.K) MarkRecvWholeLocked(set);
            else TryRecvSetLocked(set);
        }
    }

    private void OnRepairLocked(WholeRepairFrame repair) =>
        OnRepairLocked(repair.First, repair.Span, repair.K, repair.Seed, repair.Coded, whole: true, repair.Brief);

    private void OnRepairLocked(RepairFrame repair) =>
        OnRepairLocked(repair.First, repair.Span, repair.K, repair.Seed, repair.Coded, whole: false, repair.Brief);

    private void OnRepairLocked(ulong first, ulong span, ulong k, uint seed, ReadOnlyMemory<byte> coded, bool whole, bool brief)
    {
        if (first == 0 || first < _recvBase) return;
        if (k < 1 || k > StreamProtocol.StripeMax) return;
        if (span >= StripeSpanLimit || k > span + 1) return;
        if (first > ulong.MaxValue - span) return;
        if (coded.Length == 0 || coded.Length > ushort.MaxValue) return;

        int existing = FindRecvSetIndex(first);
        if (existing >= 0)
        {
            RecvStripe found = _recvSets[existing];
            if (found.Whole) return;
            if (found.K > 0 && (found.K != (int)k || found.Span != (int)span
                || found.E != coded.Length || found.Uncut != whole)) return;
        }
        else if (first < _recvNext)
        {
            // A repair for a stripe already wholly below the contiguous watermark is redundant.
            return;
        }

        RecvStripe set;
        try
        {
            set = GetOrCreateRecvSet(first);
        }
        catch (InvalidOperationException)
        {
            return;
        }
        if (set.Whole) return;
        if (set.K == 0)
        {
            set.K = (int)k;
            set.Span = (int)span;
            set.E = coded.Length;
            set.Uncut = whole;
        }
        else if (set.K != (int)k || set.Span != (int)span || set.E != coded.Length || set.Uncut != whole)
        {
            return;
        }
        if (set.Repairs.Count >= 2 * set.K + 8) return;

        byte[] repairBytes = coded.ToArray();
        for (int i = 0; i < set.Repairs.Count; i++)
        {
            StreamFecRepair present = set.Repairs[i];
            if (present.Seed == seed && present.Coded.AsSpan().SequenceEqual(repairBytes)) return;
        }
        set.Repairs.Add(new StreamFecRepair(seed, repairBytes));
        TryRecvSetLocked(set);
    }

    private void TryRecvSetLocked(RecvStripe set)
    {
        if (set.K == 0 || set.Whole) return;
        int absent = 0;
        for (int i = 0; i < set.K; i++) if (!set.Members.ContainsKey(i)) absent++;
        if (absent == 0)
        {
            MarkRecvWholeLocked(set);
            return;
        }
        int sourcesNeeded = set.Uncut ? absent : 2 * absent;
        if (set.Repairs.Count < sourcesNeeded) return;

        int sourceCount = set.Uncut ? set.K : 2 * set.K;
        ReadOnlyMemory<byte>?[] sources = new ReadOnlyMemory<byte>?[sourceCount];
        if (set.Uncut)
        {
            for (int i = 0; i < set.K; i++)
            {
                if (set.Members.TryGetValue(i, out byte[]? own))
                    sources[i] = own;
            }
        }
        else
        {
            for (int i = 0; i < set.K; i++)
            {
                if (!set.Members.TryGetValue(i, out byte[]? own)) continue;
                int firstHalf = (own.Length + 1) / 2;
                sources[2 * i] = own.AsMemory(0, firstHalf);
                sources[2 * i + 1] = own.AsMemory(firstHalf);
            }
        }
        StreamFecRepair[] repairs = set.Repairs.ToArray();
        if (!StreamFec.TryRebuild(sources, repairs, set.E, out byte[]?[]? recovered) || recovered is null) return;

        List<byte[]> rebuilt = new();
        if (set.Uncut)
        {
            for (int i = 0; i < set.K; i++)
            {
                if (set.Members.ContainsKey(i)) continue;
                rebuilt.Add(recovered[i] ?? Array.Empty<byte>());
            }
        }
        else
        {
            for (int i = 0; i < set.K; i++)
            {
                if (set.Members.ContainsKey(i)) continue;
                byte[]? left = recovered[2 * i];
                byte[]? right = recovered[2 * i + 1];
                if (left is null || right is null) return;
                byte[] own = new byte[left.Length + right.Length];
                left.CopyTo(own, 0);
                right.CopyTo(own, left.Length);
                rebuilt.Add(own);
            }
        }
        MarkRecvWholeLocked(set);
        foreach (byte[] own in rebuilt) OnRebuiltLocked(own);
    }

    private static void MarkRecvWholeLocked(RecvStripe set)
    {
        set.Whole = true;
        set.Members.Clear();
        set.Repairs.Clear();
    }

    private void OnRebuiltLocked(byte[] ownPart)
    {
        StreamPacket packet;
        try
        {
            packet = StreamPacket.Parse(ownPart);
        }
        catch (StreamWireException)
        {
            return;
        }
        if (packet.PacketNumber == 0 || packet.Below > packet.PacketNumber) return;
        ulong pn = packet.PacketNumber;
        if (pn < _recvNext || !_recvAhead.Add(pn))
        {
            AdvanceRecvNextLocked();
            return;
        }
        if (pn > _recvLargest) _recvLargest = pn;
        foreach (StreamFrame frame in packet.Frames)
        {
            switch (frame)
            {
                case MemberFrame:
                case RepairFrame:
                case WholeRepairFrame:
                    break;
                default:
                    ApplyOwnFrameLocked(frame);
                    break;
            }
        }
        AdvanceRecvNextLocked();
    }

    private TallyFrame BuildTallyLocked()
    {
        ulong top = _recvLargest;
        ulong topPlusOne = top == ulong.MaxValue ? ulong.MaxValue : top + 1;
        ulong next = Math.Min(_recvNext, topPlusOne);
        SetsBelowLocked(next);

        int count = Math.Min(_recvSets.Count, StreamProtocol.MaxTallyStripesNamed);
        List<TallyStripe> stripes = new(count);
        for (int i = 0; i < count; i++)
        {
            RecvStripe set = _recvSets[i];
            if (set.Whole) stripes.Add(TallyStripe.WholeStripe(set.First));
            else
            {
                int packets = set.K > 0 ? Math.Min(set.Got, set.K) : Math.Min(set.Got, StreamProtocol.StripeMax);
                stripes.Add(new TallyStripe(set.First, false, packets, Math.Min(set.Repairs.Count, StreamProtocol.StripeRepairsMax)));
            }
        }
        // Packets below the settled mark are no longer kept: settling is immediate here, which is
        // more aggressive than the upstream lateness estimate but is a valid TALLY snapshot.
        return new TallyFrame(top, topPlusOne, next, stripes, _recvSets.Count > count);
    }

    private void SetsBelowLocked(ulong next)
    {
        while (_recvSets.Count > 1 && _recvSets[1].First <= next) _recvSets.RemoveAt(0);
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
            case DatagramFrame datagram:
                if (_channels.TryGetValue(datagram.StreamId, out StreamChannel? datagramChannel))
                {
                    if (datagramChannel.PushDatagramLocked(datagram.Data.ToArray())) _datagramsOverrun++;
                    _datagramsReceived++;
                }
                break;
            case AckFrequencyFrame frequency:
                if (frequency.Sequence > _peerAckFrequencySequence)
                {
                    _peerAckFrequencySequence = frequency.Sequence;
                    _peerAckEvery = (int)Math.Clamp(frequency.Every, 1UL, (ulong)StreamProtocol.DefaultAckEvery);
                    _peerAckDelayUs = (long)Math.Min(frequency.DelayMicroseconds, 5000UL);
                }
                break;
            default:
                // PING is answered implicitly by the report sent for the packet that carried it.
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
        long now = _now();

        CloseOpenStripeLocked();
        IReadOnlyList<TallyStripe> named = tally.Stripes;
        int namedIndex = 0;
        ulong lastNamed = tally.Stripes.Count > 0 ? tally.Stripes[^1].First : 0;
        ulong stop = Math.Max(tally.Settled, tally.Next);
        for (int i = 0; i < _stripes.Count; i++)
        {
            SendStripe stripe = _stripes[i];
            if (stripe.First >= stop && stripe.First > lastNamed) break;
            if (stripe.Done) continue;
            while (namedIndex < named.Count && named[namedIndex].First < stripe.First) namedIndex++;
            foreach (SentPacket member in stripe.Members)
                if (member.Pn < tally.Next) member.Arrived = true;

            bool covered = false;
            if (stripe.Closed && stripe.First + (ulong)stripe.Span < tally.Next)
            {
                MarkSendStripeWholeLocked(stripe);
            }
            else if (namedIndex < named.Count && named[namedIndex].First == stripe.First)
            {
                TallyStripe entry = named[namedIndex];
                if (entry.Whole)
                {
                    if (stripe.Closed) MarkSendStripeWholeLocked(stripe);
                    else stripe.MissingKnown = false;
                }
                else
                {
                    covered = true;
                    stripe.Got = Math.Min(entry.Packets, stripe.K);
                    stripe.RemoteRepairs = entry.Repairs;
                    if (stripe.Got == stripe.K && stripe.Closed) MarkSendStripeWholeLocked(stripe);
                }
            }
            else if (stripe.First < tally.Settled && (!tally.More || stripe.First < lastNamed))
            {
                covered = true;
                int below = 0;
                foreach (SentPacket member in stripe.Members)
                    if (member.Pn < tally.Next) below++;
                stripe.Got = Math.Min(below, stripe.K);
                stripe.RemoteRepairs = 0;
                if (stripe.Got == stripe.K && stripe.Closed) MarkSendStripeWholeLocked(stripe);
            }
            if (!stripe.Done && covered)
            {
                stripe.CoverageKnown = true;
                stripe.MissingKnown = stripe.Got < stripe.K;
            }
        }
        _stripes.RemoveAll(stripe => stripe.Done);

        int newlyAcked = 0;
        int newlyLost = 0;
        long newlyAckedBytes = 0;
        long newlyLostBytes = 0;
        ulong newestAckedPacket = 0;
        List<ulong>? retired = null;
        List<PathPacketOutcome>? lengthOutcomes = null;
        foreach (KeyValuePair<ulong, SentPacket> entry in _unacked)
        {
            if (entry.Key >= tally.Settled) break;
            (retired ??= new List<ulong>()).Add(entry.Key);
            long packetBytes = entry.Value.Bytes.Length + PacketOverhead;
            // Next is the receiver's contiguous watermark: every numbered packet below it arrived,
            // including WREPAIR packets, which are not members of a SendStripe and so were never marked
            // through the member loop above. A repair sent before the gap closed is also credited once
            // its stripe is done (the receiver rebuilt that whole stripe). Counting delivered repairs
            // as loss would turn FEC recovery into a spurious congestion backoff.
            bool repairDeliveredWithStripe = entry.Value.Index < 0 && entry.Value.Stripe.Whole;
            bool delivered = entry.Value.Arrived || entry.Key < tally.Next || repairDeliveredWithStripe;
            if (delivered)
            {
                newlyAcked++;
                newlyAckedBytes += packetBytes;
                newestAckedPacket = entry.Key;
            }
            else
            {
                newlyLost++;
                newlyLostBytes += packetBytes;
            }
            (lengthOutcomes ??= new List<PathPacketOutcome>(Math.Max(1, retired.Count))).Add(
                new PathPacketOutcome(entry.Key, packetBytes, entry.Value.LastSentAt, delivered));
        }
        if (retired is not null)
        {
            foreach (ulong pn in retired) _unacked.Remove(pn);
        }

        foreach (SendStripe stripe in _stripes)
        {
            if (!stripe.Done && stripe.MissingKnown) EnsureRepairsLocked(stripe);
        }

        if (retired is not null)
        {
            // App-limited means there is no queued control, repair, datagram, or application data left
            // while the path still has window headroom. The estimator pauses Startup plateau checks and
            // begins a new Startup probe once the application resumes and reports become non-empty.
            bool appLimited = !HasWorkLocked() && InFlightBytesLocked() < _congestion.CongestionWindow;
            PathAckResult decision = _congestion.OnAck(now, new PathAckObservation
            {
                LargestReceivedPacketNumber = tally.Largest,
                NewestAckedPacketNumber = newlyAcked > 0 ? newestAckedPacket : 0,
                NewlyAckedPackets = newlyAcked,
                NewlyAckedBytes = newlyAckedBytes,
                LostPackets = newlyLost,
                LostBytes = newlyLostBytes,
                AppLimited = appLimited,
                PacketOutcomes = lengthOutcomes,
                ToldAtMilliseconds = _hasTally
                    ? _lastTallyAtMilliseconds + (long)Math.Ceiling(Math.Max(0, _congestion.RoundTripVarianceMilliseconds))
                    : long.MinValue,
            });
            if (_congestion.HasRoundTripSample && !_pacer.IsPrimed) _pacer.Prime(now);
            if (decision.EnteredRecovery || (decision.Phase == CongestionControlPhase.Recovery && decision.LossKind == PathLossKind.Burst))
                _pacer.Pause(now);
            UpdateStreamActivityLocked(now);
            MaybeQueueAckFrequencyLocked();
            _hasTally = true;
            _lastTallyAtMilliseconds = now;
        }
    }

    private void MaybeQueueAckFrequencyLocked()
    {
        if (!_congestion.HasRoundTripSample) return;
        long cwnd = _congestion.CongestionWindow;
        int every = (int)Math.Clamp(cwnd / (4L * _options.MaxPacketSize), 1L, (long)StreamProtocol.DefaultAckEvery);
        long delayMicroseconds = Math.Clamp((long)(_congestion.SmoothedRoundTripMilliseconds * 250.0), 1000L, 5000L);
        if (_ackFrequencySent && every == _advertisedAckEvery && delayMicroseconds == _advertisedAckDelayUs) return;
        _ackSequence++;
        _ctrl.Enqueue(new AckFrequencyFrame(_ackSequence, (ulong)every, (ulong)delayMicroseconds));
        _advertisedAckEvery = every;
        _advertisedAckDelayUs = delayMicroseconds;
        _ackFrequencySent = true;
    }

    private void MarkSendStripeWholeLocked(SendStripe stripe)
    {
        if (stripe.Done) return;
        if (_openBriefStripe == stripe)
        {
            _openBriefStripe = null;
            _briefDueAtMilliseconds = 0;
        }
        stripe.Whole = true;
        stripe.Got = stripe.K;
        foreach (SentPacket member in stripe.Members) member.Arrived = true;
        stripe.Done = true;
        DropQueuedRepairsLocked(_repairs, stripe);
        DropQueuedRepairsLocked(_urgentRepairs, stripe);
        DropQueuedRepairsLocked(_briefRepairs, stripe);
    }

    private static void DropQueuedRepairsLocked(Queue<PendingRepair> queue, SendStripe stripe)
    {
        int count = queue.Count;
        for (int i = 0; i < count; i++)
        {
            PendingRepair pending = queue.Dequeue();
            if (pending.Stripe == stripe)
            {
                if (stripe.PendingRepairs > 0) stripe.PendingRepairs--;
            }
            else
            {
                queue.Enqueue(pending);
            }
        }
    }

    private void CloseOpenStripeLocked()
    {
        if (_openStripe is { } stripe)
        {
            stripe.Closed = true;
            _openStripe = null;
            if (!stripe.Done) EnsureRepairsLocked(stripe);
        }
    }

    private void CloseOpenBriefStripeLocked()
    {
        if (_openBriefStripe is { } stripe)
        {
            long now = _now();
            if (stripe.K > 0)
            {
                int quarter = _options.MaxPacketSize / 4;
                if (stripe.Brief)
                {
                    int longest = 0;
                    foreach (SentPacket member in stripe.Members)
                        if (member.Bytes.Length > longest) longest = member.Bytes.Length;
                    if (longest + 22 <= quarter) stripe.RideByMilliseconds = now + BriefSpanMilliseconds;
                }
                else if (stripe.Beside)
                {
                    long size = 0;
                    foreach (SentPacket member in stripe.Members) size += member.Bytes.Length;
                    if (size <= (long)quarter * stripe.K) stripe.RideByMilliseconds = now + BriefSpanMilliseconds;
                }
            }
            stripe.Closed = true;
            _openBriefStripe = null;
            _briefDueAtMilliseconds = 0;
            if (!stripe.Done) EnsureRepairsLocked(stripe);
        }
    }

    private bool IsBriefCrowdedLocked(long now)
    {
        return _hasCrowdedAt
            && now - _crowdedAtMilliseconds < (long)Math.Ceiling(_congestion.SmoothedRoundTripMilliseconds);
    }

    private void CloseBriefIfDueLocked(long now)
    {
        if (_openBriefStripe is not null && now >= _briefDueAtMilliseconds) CloseOpenBriefStripeLocked();
    }

    private void ExpireBriefStripesLocked(long now)
    {
        foreach (SendStripe stripe in _stripes)
        {
            if (!stripe.Brief || stripe.Beside || stripe.Done || now - stripe.OpenedAtMilliseconds < BriefLifetimeMilliseconds) continue;
            stripe.Closed = true;
            // An expired brief stripe was not acknowledged. Marking it finished only stops further
            // FEC and retransmission; it deliberately does not mark its members arrived for CC.
            stripe.Done = true;
            DropQueuedRepairsLocked(_briefRepairs, stripe);
            if (_openBriefStripe == stripe)
            {
                _openBriefStripe = null;
                _briefDueAtMilliseconds = 0;
            }
        }
    }

    private static int BinomialLossQuantile(int packets, double lossRate, double confidence = 0.97)
    {
        if (packets <= 0) return 0;
        double p = Math.Clamp(lossRate, 0.0, 0.5);
        if (p <= 0) return 0;
        double term = Math.Pow(1.0 - p, packets);
        double cdf = term;
        int lost = 0;
        while (lost < packets && cdf < confidence)
        {
            lost++;
            term *= (packets - lost + 1) / (double)lost * p / (1.0 - p);
            cdf += term;
        }
        return lost;
    }

    /// <summary>
    /// A whole numbered packet is a single source, so one dependent WREPAIR symbol is enough per
    /// missing packet. Closed stripes also queue a small loss-rate-derived tail before a report
    /// arrives; the 97% binomial tail covers a long stripe without waiting a full RTT for TALLY.
    /// </summary>
    private void EnsureRepairsLocked(SendStripe stripe)
    {
        if (stripe.Done || !stripe.Closed || stripe.K == 0) return;
        if (stripe.Brief && !stripe.Beside && _now() - stripe.OpenedAtMilliseconds >= BriefLifetimeMilliseconds) return;
        int missing = stripe.MissingKnown ? stripe.K - stripe.Got : 0;
        int cap = Math.Min(4 * stripe.K + 8, MaxRepairsPerStripe);
        double lossRate = _congestion.SmoothedLossFraction;
        bool crowded = IsBriefCrowdedLocked(_now());
        double confidence = stripe.Brief
            ? (crowded ? 0.5 : 0.999)
            : stripe.Beside ? (crowded ? 0.97 : 0.999) : 0.97;
        int tail = BinomialLossQuantile(stripe.K, lossRate, confidence);
        if (tail == 0 && stripe.K >= 2 && (!stripe.Priority || lossRate >= 0.01)) tail = 1;
        int want = Math.Min(cap, Math.Max(0, missing) + tail);
        if (want <= 0) return;

        if (stripe.Generated.Count < want)
        {
            int add = want - stripe.Generated.Count;
            if (stripe.Generated.Count == 0) stripe.GeneratedBaseIndex = _nextRepairIndex;
            ReadOnlyMemory<byte>[] sources = new ReadOnlyMemory<byte>[stripe.K];
            for (int i = 0; i < stripe.K; i++) sources[i] = stripe.Members[i].Bytes;
            int symbolLength = StreamFec.SymbolLength(sources);
            StreamFecRepair[] generated = StreamFec.EncodeRepairs(sources, symbolLength, unchecked((int)_nextRepairIndex), add);
            _nextRepairIndex = unchecked(_nextRepairIndex + (uint)add);
            stripe.Generated.AddRange(generated);
        }

        // RepairTarget is the cumulative number of symbols already queued or sent for this stripe.
        // A report can race ahead of repair packets that are still in flight: do not generate a
        // fresh batch merely because RemoteRepairs is temporarily below the target. Add symbols
        // only when the target grows (for example a larger loss-rate tail) or when every symbol
        // already accounted for has arrived and the stripe still lacks enough equations.
        int required = missing;
        int coveredAfterArrival = stripe.RemoteRepairs + stripe.PendingRepairs
            + Math.Max(0, stripe.SentRepairs - stripe.RemoteRepairs);
        if (required > coveredAfterArrival)
            want = Math.Max(want, Math.Min(cap, stripe.RepairTarget + (required - coveredAfterArrival)));
        if (want > stripe.RepairTarget)
        {
            int add = want - stripe.RepairTarget;
            Queue<PendingRepair> repairQueue = stripe.Brief || stripe.Beside
                ? _briefRepairs
                : stripe.Priority ? _urgentRepairs : _repairs;
            for (int i = 0; i < add; i++)
            {
                int pick = (stripe.RepairTarget + i) % stripe.Generated.Count;
                PendingRepair pending = new(stripe, stripe.Generated[pick], stripe.GeneratedBaseIndex + (uint)pick);
                repairQueue.Enqueue(pending);
                stripe.PendingRepairs++;
            }
            stripe.RepairTarget = want;
        }
    }
    private void CloseInternalLocked()
    {
        if (_closed) return;
        _closed = true;
        _ctrl.Clear();
        _unacked.Clear();
        _stripes.Clear();
        _repairs.Clear();
        _urgentRepairs.Clear();
        _briefRepairs.Clear();
        _datagrams.Clear();
        _recvSets.Clear();
        _recvAhead.Clear();
        _openStripe = null;
        _openBriefStripe = null;
        _briefDueAtMilliseconds = 0;
        _hasBriefSend = false;
        _briefGapMilliseconds = BriefSpanMilliseconds;
        foreach (StreamChannel channel in _channelList) channel.OnConnectionClosedLocked();
        _acceptQueue.Clear();
        Pulse(ref _acceptSignal);
    }

    private bool HasWorkLocked()
    {
        if (_repairs.Count > 0 || _urgentRepairs.Count > 0 || _briefRepairs.Count > 0
            || _ctrl.Count > 0 || _datagrams.Count > 0) return true;
        if (WindowsNeedPromptSendLocked) return true;
        foreach (StreamChannel channel in _channelList)
            if (channel.HasSendableLocked()) return true;
        return false;
    }

    private bool HasUrgentWorkLocked()
    {
        if (_ctrl.Count > 0 || _datagrams.Count > 0 || WindowsNeedPromptSendLocked) return true;
        foreach (StreamChannel channel in _channelList)
            if (channel.HasPriorityControlLocked()) return true;
        return false;
    }

    private bool HasBulkWorkLocked()
    {
        foreach (StreamChannel channel in _channelList)
            if (channel.HasBulkSendableLocked()) return true;
        return false;
    }

    private bool TryDequeueRepairLocked(bool brief, out PendingRepair pending)
    {
        if (brief)
        {
            while (_briefRepairs.Count > 0)
            {
                PendingRepair candidate = _briefRepairs.Dequeue();
                if (candidate.Stripe.PendingRepairs > 0) candidate.Stripe.PendingRepairs--;
                if (candidate.Stripe.Done) continue;
                pending = candidate;
                return true;
            }
            pending = default;
            return false;
        }
        for (int pass = 0; pass < 2; pass++)
        {
            Queue<PendingRepair> queue = pass == 0 ? _urgentRepairs : _repairs;
            while (queue.Count > 0)
            {
                PendingRepair candidate = queue.Dequeue();
                if (candidate.Stripe.PendingRepairs > 0) candidate.Stripe.PendingRepairs--;
                if (candidate.Stripe.Done) continue;
                pending = candidate;
                return true;
            }
        }
        pending = default;
        return false;
    }

    private int UrgentInFlightPacketsLocked()
    {
        int count = 0;
        foreach (SentPacket packet in _unacked.Values)
            if (!packet.Arrived && packet.Urgent) count++;
        return count;
    }

    private long UrgentInFlightBytesLocked()
    {
        long total = 0;
        foreach (SentPacket packet in _unacked.Values)
            if (!packet.Arrived && packet.Urgent) total += packet.Bytes.Length + PacketOverhead;
        return total;
    }

    private StreamPathView BuildPathViewLocked(long now, long inflightBytes)
    {
        return new StreamPathView(
            LocalPathId,
            Available: true,
            _congestion.SmoothedRoundTripMilliseconds,
            _congestion.MinRoundTripMilliseconds,
            _congestion.PacingRateBytesPerSecond,
            _pacer.Tokens,
            _pacer.IsPrimed,
            _congestion.PacingGain,
            _congestion.CongestionWindow,
            inflightBytes,
            UrgentInFlightPacketsLocked(),
            UrgentInFlightBytesLocked(),
            now);
    }

    // A window smaller than the baseline must be announced at once: a peer may still use the
    // baseline and, more importantly, stop sending stream-window credits after it has sent FIN.
    // Raised windows are safe to announce lazily on the next numbered packet.
    private bool WindowsNeedPromptSendLocked =>
        _windowsDue && (_options.StreamWindow < StreamProtocol.BaselineStreamWindow
            || _options.ConnectionWindow < StreamProtocol.BaselineConnectionWindow);

    private long InFlightBytesLocked()
    {
        long total = 0;
        foreach (SentPacket packet in _unacked.Values)
            if (!packet.Arrived) total += packet.Bytes.Length + PacketOverhead;
        return total;
    }

    private int FillDatagramsLocked(WireWriter body, int limit, long now)
    {
        int written = 0;
        while (_datagrams.Count > 0)
        {
            OutgoingDatagram datagram = _datagrams.Peek();
            long age = now - datagram.QueuedAt;
            if (!_channels.ContainsKey(datagram.StreamId))
            {
                _datagrams.Dequeue();
                _datagramsDropped++;
                continue;
            }
            if (age > DatagramLifetimeMilliseconds)
            {
                _datagrams.Dequeue();
                _datagramsDropped++;
                MarkDatagramCrowdedLocked(now);
                continue;
            }
            int before = body.Length;
            new DatagramFrame(datagram.StreamId, datagram.Data).EncodeTo(body);
            if (body.Length > limit)
            {
                body.Truncate(before);
                break;
            }
            _datagrams.Dequeue();
            written++;
            _datagramsSent++;
            if (age > BriefSpanMilliseconds) MarkDatagramCrowdedLocked(now);
        }
        return written;
    }

    /// <summary>
    /// Appends one bulk stream frame chosen from the current stream activity classes. A packet
    /// never mixes a beside-lane reply with ordinary bulk data; the next packet starts with a
    /// fresh class decision. Among eligible streams, prompt replies (recently idle, low recent
    /// send volume, or small pending queues) go before large bulk flows, then the lowest recent
    /// send volume wins with the cursor breaking ties, preserving round-robin fairness.
    /// </summary>
    private bool TryFillNextBulkLocked(WireWriter body, int limit, ref bool hasStreamFrame, ref bool packetBeside)
    {
        int count = _channelList.Count;
        if (count == 0) return false;
        int bestIndex = -1;
        bool bestBeside = false;
        int bestTier = int.MaxValue;
        double bestLately = double.PositiveInfinity;
        for (int step = 0; step < count; step++)
        {
            int index = (_cursor + step) % count;
            StreamChannel channel = _channelList[index];
            if (!channel.HasBulkSendableLocked()) continue;
            double lately = channel._latelyBytes;
            bool sooner = lately * 2.0 < _busiestLatelyBytes;
            bool beside = channel.IsBesideCandidateLocked(_busiestLatelyBytes, _worthBytes, _reads312);
            if (hasStreamFrame && beside != packetBeside) continue;
            int tier = beside || sooner || channel.PendingByteCount <= 512 ? 0 : 1;
            if (tier < bestTier || (tier == bestTier && lately < bestLately))
            {
                bestIndex = index;
                bestBeside = beside;
                bestTier = tier;
                bestLately = lately;
            }
        }
        if (bestIndex < 0) return false;
        if (!_channelList[bestIndex].TryFillBulkPacketLocked(body, limit)) return false;
        hasStreamFrame = true;
        packetBeside = bestBeside;
        _cursor = (bestIndex + 1) % count;
        return true;
    }

    private bool CanRideBriefRepairLocked(PendingRepair pending, long now, ulong packetNumber,
        long inflightBytes, int wireReservation, bool paced)
    {
        SendStripe stripe = pending.Stripe;
        if (!stripe.Closed || stripe.Done || !(stripe.Brief || stripe.Beside)) return false;
        if (stripe.RideByMilliseconds <= now) return false;
        if (packetNumber < stripe.First || packetNumber - stripe.First > (1UL << 18)) return false;
        if (_datagrams.Count > 0 || HasUrgentWorkLocked()) return false;
        if (!HasBulkWorkLocked()) return false;
        if (inflightBytes + wireReservation > _congestion.CongestionWindow) return false;
        if (paced && _pacer.Tokens < wireReservation) return false;
        return true;
    }

    /// <summary>
    /// Chooses when the open brief stripe should close. A short burst of datagrams stays
    /// together, bounded by the 8 ms stripe span. The gap estimate adapts to recent traffic:
    /// an idle sender closes at once, while a sustained burst closes once quiet time or the
    /// span bound is reached. All times are supplied by the connection's injected clock.
    /// </summary>
    private void UpdateBriefDeadlineLocked(SendStripe stripe, long now)
    {
        long gap = _hasBriefSend
            ? Math.Min(BriefSpanMilliseconds, Math.Max(0L, now - _lastBriefSentAtMilliseconds))
            : BriefSpanMilliseconds;
        _lastBriefSentAtMilliseconds = now;
        _hasBriefSend = true;
        _briefGapMilliseconds = Math.Max(gap, _briefGapMilliseconds - _briefGapMilliseconds / 16.0);
        long spanEnd = stripe.OpenedAtMilliseconds + BriefSpanMilliseconds;
        long deadline;
        if (_briefGapMilliseconds >= BriefSpanMilliseconds || now + _briefGapMilliseconds > spanEnd)
        {
            deadline = now;
        }
        else
        {
            long quiet = now + (long)Math.Ceiling(2.0 * _briefGapMilliseconds);
            deadline = Math.Min(quiet, spanEnd);
        }
        stripe.DeadlineMilliseconds = deadline;
        _briefDueAtMilliseconds = deadline;
    }

    private void UpdateBesideDeadlineLocked(SendStripe stripe, long now)
    {
        double srtt = _congestion.SmoothedRoundTripMilliseconds;
        long eighth = Math.Max(1L, (long)Math.Ceiling(srtt / 8.0));
        long spanEnd = stripe.OpenedAtMilliseconds + eighth;
        long quiet = now + 2;
        long deadline = Math.Min(spanEnd, quiet);
        stripe.DeadlineMilliseconds = deadline;
        _briefDueAtMilliseconds = deadline;
    }

    private ulong WatermarkLocked(ulong pn)
    {
        while (_stripes.Count > 0 && _stripes[0].Done) _stripes.RemoveAt(0);
        return _stripes.Count > 0 ? _stripes[0].First : pn;
    }

    /// <summary>
    /// Builds as many numbered packets as the peer's windows, congestion window, pacing budget and
    /// MaxPacketSize allow. A packet carrying anything but a WREPAIR is a stripe member and ends in a
    /// MEMBER frame; WREPAIR packets have priority and are not members. The open stripe is closed when it
    /// reaches the span or member limit, on a report, and when a tick finds it stalled.
    /// </summary>
    internal void FlushPendingLocked(List<byte[]> outbox)
    {
        if (_closed) return;
        long now = _now();
        long restartBurst = HasWorkLocked() ? _congestion.TryRestart(now) : 0;
        if (restartBurst > 0)
        {
            if (!_pacer.IsPrimed) _pacer.Prime(now);
            long validFor = Math.Max(50L, (long)Math.Ceiling(_congestion.MinRoundTripMilliseconds));
            _pacer.GrantBurst(now, restartBurst, validFor);
            _lastRestartBurstBytes = restartBurst;
        }
        bool paced = _pacer.IsPrimed;
        double pacingRate = _congestion.PacingRateBytesPerSecond;
        if (paced) _pacer.Refill(now, pacingRate);
        while (true)
        {
            CloseBriefIfDueLocked(now);
            ExpireBriefStripesLocked(now);
            if (!HasWorkLocked()) break;
            ulong pn = _nextPacketNumber + 1;
            ulong watermark = WatermarkLocked(pn);
            if (watermark > pn) watermark = pn;
            ulong below = pn - watermark;
            int headerLength = Uvarint.EncodedLength(pn) + Uvarint.EncodedLength(below);
            int maxPacket = _options.MaxPacketSize;
            if (headerLength + StreamProtocol.MemberRoom + 1 > maxPacket) break;
            int bodyLimit = maxPacket - headerLength - StreamProtocol.MemberRoom;
            int wireReservation = maxPacket + PacketOverhead;
            long inflight = InFlightBytesLocked();
            StreamPathView path = BuildPathViewLocked(now, inflight);
            _pathViews[0] = path;
            StreamSendDemand demand = new(
                HasUrgentWorkLocked(),
                _urgentRepairs.Count > 0 || _repairs.Count > 0,
                HasBulkWorkLocked(),
                wireReservation,
                PacketOverhead + 1)
            {
                BriefRepairReady = _briefRepairs.Count > 0,
            };
            StreamSendDecision decision = _scheduler.Choose(demand, _pathViews);
            if (decision.Class == StreamSendClass.None) break;
            bool urgent = decision.Class == StreamSendClass.Urgent;
            bool repair = decision.Class is StreamSendClass.Repair or StreamSendClass.BriefRepair;
            if (!decision.BypassCongestionWindow && inflight + PacketOverhead + 1 > _congestion.CongestionWindow) break;
            double tokenDeficit = Math.Max(0, wireReservation - _pacer.Tokens);
            if (paced && tokenDeficit > 0
                && (decision.Class is not (StreamSendClass.Urgent or StreamSendClass.BriefRepair)
                    || tokenDeficit > decision.PacingBorrowAllowanceBytes))
                break;

            PendingRepair pending = default;
            if (repair)
            {
                if (!TryDequeueRepairLocked(decision.Class == StreamSendClass.BriefRepair, out pending)) continue;
            }

            bool briefRepair = repair && (pending.Stripe.Brief || pending.Stripe.Beside);
            bool ride = repair && decision.Class == StreamSendClass.BriefRepair
                && CanRideBriefRepairLocked(pending, now, pn, inflight, wireReservation, paced);

            WireWriter body = new();
            WireWriter? windows = null;
            bool windowsWritten = false;
            bool datagramOnly = false;
            bool packetBeside = false;
            bool packetHasBulkFrame = false;
            bool promptWindows = WindowsNeedPromptSendLocked;
            if (repair)
            {
                uint ordinal = pending.RepairIndex;
                // The compact tail form has no length field and consumes the rest of the
                // packet, so it is valid only when the repair stands alone. A riding repair
                // uses the length-delimited non-last form before the stream data frame.
                bool compactRepair = !ride && _reads312
                    && pending.Stripe.First <= pn && pn - pending.Stripe.First < (1UL << 24)
                    && pending.Stripe.Span <= ushort.MaxValue && pending.Stripe.K <= 256
                    && ordinal <= ushort.MaxValue
                    && pending.Repair.Coded.Length > 0
                    && pending.Repair.Seed == StreamFec.RepairSeed(unchecked((int)ordinal));
                if (compactRepair)
                {
                    uint back = (uint)(pn - pending.Stripe.First);
                    byte flags = (byte)StreamFrameType.FlagUncut;
                    if (briefRepair) flags |= (byte)StreamFrameType.FlagBrief;
                    body.WriteByte((byte)((byte)StreamFrameType.LastRepair | flags));
                    body.WriteByte((byte)(back >> 16));
                    body.WriteByte((byte)(back >> 8));
                    body.WriteByte((byte)back);
                    body.WriteByte((byte)(pending.Stripe.Span >> 8));
                    body.WriteByte((byte)pending.Stripe.Span);
                    body.WriteByte((byte)(pending.Stripe.K - 1));
                    body.WriteByte((byte)(ordinal >> 8));
                    body.WriteByte((byte)ordinal);
                    body.WriteBytes(pending.Repair.Coded);
                }
                else if (briefRepair)
                {
                    new WholeRepairFrame(pending.Stripe.First, (ulong)pending.Stripe.Span,
                        (ulong)pending.Stripe.K, pending.Repair.Seed, pending.Repair.Coded)
                    {
                        Brief = true,
                    }.EncodeTo(body);
                }
                else
                {
                    body.WriteByte((byte)StreamFrameType.WholeRepair);
                    body.WriteUvarint(pending.Stripe.First);
                    body.WriteUvarint((ulong)pending.Stripe.Span);
                    body.WriteUvarint((ulong)pending.Stripe.K);
                    body.WriteUInt32BigEndian(pending.Repair.Seed);
                    body.WriteUvarint((ulong)pending.Repair.Coded.Length);
                    body.WriteBytes(pending.Repair.Coded);
                }
                if (ride)
                {
                    bool rideHasBulkFrame = false;
                    bool rideBeside = false;
                    while (body.Length < bodyLimit
                        && TryFillNextBulkLocked(body, bodyLimit, ref rideHasBulkFrame, ref rideBeside))
                    {
                    }
                    if (rideHasBulkFrame)
                    {
                        packetHasBulkFrame = true;
                        packetBeside = rideBeside;
                    }
                    else
                    {
                        // Without data to carry it, the repair goes out on its own.
                        ride = false;
                    }
                }
            }
            else
            {
                bodyLimit -= WholeRepairHeaderReserve;
                int fillLimit = bodyLimit;
                if (urgent && _reads312)
                {
                    // A brief packet carries only datagrams. WINDOWS/control stay due for the
                    // next packet instead of sharing a datagram's repair stripe.
                    datagramOnly = FillDatagramsLocked(body, fillLimit, now) > 0;
                }
                if (!datagramOnly && _windowsDue)
                {
                    WireWriter candidate = new();
                    new WindowsFrame(_options.StreamWindow, _options.ConnectionWindow).EncodeTo(candidate);
                    if (candidate.WrittenSpan.Length <= bodyLimit)
                    {
                        windows = candidate;
                        fillLimit = bodyLimit - candidate.WrittenSpan.Length;
                    }
                }
                for (int attempt = 0; !datagramOnly && attempt < 2; attempt++)
                {
                    if (urgent)
                    {
                        while (_ctrl.Count > 0)
                        {
                            int before = body.Length;
                            _ctrl.Peek().EncodeTo(body);
                            if (body.Length > fillLimit)
                            {
                                body.Truncate(before);
                                break;
                            }
                            _ctrl.Dequeue();
                        }
                        if (!_reads312) FillDatagramsLocked(body, fillLimit, now);
                        bool progress = true;
                        int lastIndex = -1;
                        while (progress && body.Length < fillLimit)
                        {
                            progress = false;
                            int count = _channelList.Count;
                            for (int step = 0; step < count; step++)
                            {
                                int index = (_cursor + step) % count;
                                if (_channelList[index].TryFillPriorityControlLocked(body, fillLimit))
                                {
                                    progress = true;
                                    lastIndex = index;
                                    if (body.Length >= fillLimit) break;
                                }
                            }
                        }
                        if (lastIndex >= 0 && _channelList.Count > 0) _cursor = (lastIndex + 1) % _channelList.Count;
                    }
                    else
                    {
                        while (body.Length < fillLimit
                            && TryFillNextBulkLocked(body, fillLimit, ref packetHasBulkFrame, ref packetBeside))
                        {
                        }
                    }
                    if (body.Length > 0 || windows is null || promptWindows) break;
                    // Nothing fit beside the reserved advertisement: drop the reservation and retry
                    // once so an oversized control frame still makes progress. WINDOWS stays due.
                    windows = null;
                    fillLimit = bodyLimit;
                }
                if (body.Length == 0 && !promptWindows) break;
            }

            SendStripe? stripe = null;
            int memberIndex = 0;
            bool brief = !repair && _reads312 && datagramOnly;
            bool beside = (!repair || ride) && _reads312 && packetHasBulkFrame && packetBeside && !brief;
            bool briefMember = brief || beside;
            if (!repair || ride)
            {
                if (brief || beside)
                {
                    if (_openBriefStripe is { } fullBrief)
                    {
                        if (fullBrief.Brief != brief || fullBrief.Beside != beside
                            || pn - fullBrief.First >= StripeSpanLimit
                            || fullBrief.Members.Count >= StreamProtocol.StripeMax)
                            CloseOpenBriefStripeLocked();
                    }
                    if (_openBriefStripe is null)
                    {
                        _openBriefStripe = new SendStripe
                        {
                            First = pn,
                            Priority = true,
                            Brief = brief,
                            Beside = beside,
                            OpenedAtMilliseconds = now,
                        };
                        _stripes.Add(_openBriefStripe);
                    }
                    stripe = _openBriefStripe;
                }
                else
                {
                    if (_openStripe is { } full
                        && (pn - full.First >= StripeSpanLimit || full.Members.Count >= StreamProtocol.StripeMax || full.Priority != urgent))
                        CloseOpenStripeLocked();
                    if (_openStripe is null)
                    {
                        _openStripe = new SendStripe { First = pn, Priority = urgent };
                        _stripes.Add(_openStripe);
                    }
                    stripe = _openStripe;
                }
                memberIndex = stripe.Members.Count;
                ulong memberOffset = pn - stripe.First;
                bool lastFits = _reads312 && memberIndex < 256 && memberOffset <= ushort.MaxValue;
                bool compactLastWritten = false;
                if (lastFits)
                {
                    // LAST consumes the rest of the packet, so any WINDOWS must precede it.
                    WireWriter withWindows = new();
                    withWindows.WriteBytes(body.WrittenSpan);
                    if (windows is not null) withWindows.WriteBytes(windows.WrittenSpan);
                    if (StreamPacket.TryEncodeLastMember(withWindows.WrittenSpan, (byte)memberIndex, (ushort)memberOffset, briefMember, out byte[] compact)
                        && headerLength + compact.Length <= maxPacket)
                    {
                        body = new WireWriter();
                        body.WriteBytes(compact);
                        compactLastWritten = true;
                        if (windows is not null) windowsWritten = true;
                    }
                    else if (windows is not null
                        && StreamPacket.TryEncodeLastMember(body.WrittenSpan, (byte)memberIndex, (ushort)memberOffset, briefMember, out byte[] compactNoWindows)
                        && headerLength + compactNoWindows.Length <= maxPacket)
                    {
                        body = new WireWriter();
                        body.WriteBytes(compactNoWindows);
                        compactLastWritten = true;
                    }
                }
                if (!compactLastWritten)
                {
                    new MemberFrame((ulong)memberIndex, memberOffset) { Brief = briefMember }.EncodeTo(body);
                    if (windows is not null)
                    {
                        int before = body.Length;
                        body.WriteBytes(windows.WrittenSpan);
                        if (body.Length + headerLength <= maxPacket) windowsWritten = true;
                        else body.Truncate(before);
                    }
                }
            }

            WireWriter writer = new();
            writer.WriteUvarint(pn);
            writer.WriteUvarint(below);
            writer.WriteBytes(body.WrittenSpan);
            byte[] bytes = writer.ToArray();
            int wireBytes = bytes.Length + PacketOverhead;
            if (paced)
            {
                bool reserved;
                if (decision.Class is StreamSendClass.Urgent or StreamSendClass.BriefRepair
                    && _pacer.Tokens < wireReservation)
                    reserved = _pacer.TryReserveBorrowing(now, pacingRate, wireReservation, decision.PacingBorrowAllowanceBytes);
                else
                    reserved = _pacer.TryReserve(now, pacingRate, wireReservation);
                if (!reserved) throw new InvalidOperationException("send scheduler admitted a packet that pacing rejected");
                if (wireReservation > wireBytes) _pacer.Refund(wireReservation - wireBytes);
            }
            _congestion.OnSend(now, pn, wireBytes);
            if (repair)
            {
                pending.Stripe.SentRepairs++;
            }
            if (!repair || ride)
            {
                SentPacket member = new(pn, bytes, now, stripe!, memberIndex, urgent);
                stripe!.Members.Add(member);
                stripe.LastPn = pn;
                _unacked.Add(pn, member);
                // A report can cover an open brief stripe before its next member arrives. When
                // that member is added the stripe is known to be short by at least one.
                if (stripe.CoverageKnown && stripe.Got < stripe.K) stripe.MissingKnown = true;
            }
            else
            {
                SentPacket repairPacket = new(pn, bytes, now, pending.Stripe, -1, pending.Stripe.Priority);
                _unacked.Add(pn, repairPacket);
            }
            _nextPacketNumber = pn;
            if (!repair || ride)
            {
                if (brief)
                {
                    UpdateBriefDeadlineLocked(stripe!, now);
                    if (_briefDueAtMilliseconds <= now) CloseOpenBriefStripeLocked();
                }
                else if (stripe!.Beside)
                {
                    UpdateBesideDeadlineLocked(stripe, now);
                }
                else if (urgent)
                {
                    // Non-datagram urgent stripes close on every member so their repairs and report
                    // can settle without waiting for a bulk stripe to reach its span.
                    CloseOpenStripeLocked();
                }
            }
            if (windowsWritten) _windowsDue = false;
            _scheduler.OnSent(path, decision.Class, wireBytes);
            outbox.Add(bytes);
        }
    }
    internal void Dispatch(List<byte[]> outbox)
    {
        for (int i = 0; i < outbox.Count; i++) _send(outbox[i]);
    }
}
