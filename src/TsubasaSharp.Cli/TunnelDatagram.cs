using TsubasaSharp.Protocol;

namespace TsubasaSharp.Cli;

internal delegate void TunnelWireSink(ReadOnlySpan<byte> wire);
internal delegate void TunnelMessageSink(ReadOnlySpan<byte> payload);

/// <summary>
/// Builds DATA/FRAG inner frames within the 1200-byte wire budget and, when FEC
/// is enabled, wraps every source frame in an outer FECDATA frame and emits
/// FECREPAIR frames at generation close. Send and Flush are serialized because
/// the FEC encoder is stateful; the flush timer and send loop share one sender.
/// With HARQ enabled, sealed sources are retained for NACK answers and every
/// FEC frame carries the upstream-compatible FieldFEC declaration.
/// </summary>
internal sealed class TunnelDatagramSender
{
    public const int MaxWireDatagram = 1200;
    public const int MaxDataPayload = MaxWireDatagram - ProtocolConstants.DataOverhead - TunnelFrameCodec.DataHeaderSize;
    public const int MaxFragmentPayload = MaxWireDatagram - ProtocolConstants.DataOverhead - TunnelFrameCodec.FragHeaderSize;

    private readonly Session _session;
    private readonly Action<byte[]> _sendWire;
    private readonly TunnelWireSink? _sendWireFast;
    private OuterFecSender? _fec;
    private bool _harq;
    private byte[] _fields;
    private readonly bool _adaptive;
    private readonly object _gate = new();
    private uint _sequence;
    private ushort _nextMessageId;

    public TunnelDatagramSender(
        Session session,
        Action<byte[]> sendWire,
        int fecRepairs = 0,
        int fecGeneration = 16,
        bool harq = false,
        TunnelWireSink? sendWireFast = null,
        bool adaptive = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sendWire);
        ArgumentOutOfRangeException.ThrowIfNegative(fecRepairs);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fecRepairs, 256);
        ArgumentOutOfRangeException.ThrowIfLessThan(fecGeneration, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fecGeneration, 256);
        if (harq && fecRepairs <= 0)
            throw new ArgumentException("HARQ requires outer FEC (fecRepairs > 0)", nameof(harq));
        _session = session;
        _sendWire = sendWire;
        _sendWireFast = sendWireFast;
        _harq = harq;
        _adaptive = adaptive;
        _fields = Array.Empty<byte>();
        if (fecRepairs > 0)
        {
            if (harq)
            {
                _fields = FecFieldConfig.Build(fecRepairs, harq: true, keep: true);
                _fec = new OuterFecSender(
                    fecGeneration,
                    fecRepairs,
                    OuterFecSender.MaxInnerFrameBytesForMtu(MaxWireDatagram - FecFieldConfig.WireOverhead),
                    OuterFecHarqOptions.Default,
                    _fields);
            }
            else
            {
                _fec = new OuterFecSender(
                    fecGeneration,
                    fecRepairs,
                    OuterFecSender.MaxInnerFrameBytesForMtu(MaxWireDatagram));
            }
        }
    }

    public bool FecEnabled => Volatile.Read(ref _fec) != null;
    public bool HarqEnabled => _harq;
    public bool AdaptiveEnabled => _adaptive;
    public TimeSpan FlushInterval { get; init; } = TimeSpan.FromMilliseconds(20);

    /// <summary>Switches an adaptive basic tunnel to FEC+HARQ without renegotiating the session.</summary>
    public bool EnableAdaptiveFec(int repairs = AdaptivePathMonitor.DefaultRepairs, int generation = AdaptivePathMonitor.DefaultGeneration)
    {
        if (!_adaptive) throw new InvalidOperationException("sender was not created in adaptive mode");
        ArgumentOutOfRangeException.ThrowIfLessThan(repairs, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(repairs, 256);
        ArgumentOutOfRangeException.ThrowIfLessThan(generation, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(generation, 256);
        lock (_gate)
        {
            if (_fec != null) return false;
            byte[] fields = FecFieldConfig.Build(repairs, harq: true, keep: true);
            _fields = fields;
            _fec = new OuterFecSender(
                generation,
                repairs,
                OuterFecSender.MaxInnerFrameBytesForMtu(MaxWireDatagram - FecFieldConfig.WireOverhead),
                OuterFecHarqOptions.Default,
                fields);
            _harq = true;
            return true;
        }
    }

    public void Send(ReadOnlySpan<byte> datagram)
    {
        lock (_gate)
        {
            // The common unframed path writes the frame and sealed datagram into two
            // fixed stack buffers. No per-packet managed allocation or callback array
            // is required; the generic path below remains for FEC/array-only callers.
            if (_fec == null && _sendWireFast != null)
            {
                SendDirect(datagram, _sendWireFast);
                return;
            }
            uint seq = _sequence++;
            int fieldReserve = _harq ? FecFieldConfig.WireOverhead : 0;
            int dataBudget = _fec == null ? MaxDataPayload : MaxDataPayload - OuterFecSender.FecDataHeaderSize - OuterFecSender.RepairWireReserve - fieldReserve;
            if (datagram.Length <= dataBudget)
            {
                byte[] frame = TunnelFrameCodec.BuildData(datagram, seq);
                EmitInner(frame);
                return;
            }
            if (datagram.Length > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(datagram), "UDP datagram exceeds 65535 bytes");
            ushort messageId = _nextMessageId++;
            ushort total = (ushort)datagram.Length;
            int fragmentBudget = _fec == null ? MaxFragmentPayload : MaxFragmentPayload - OuterFecSender.FecDataHeaderSize - OuterFecSender.RepairWireReserve - fieldReserve;
            for (int offset = 0; offset < datagram.Length; offset += fragmentBudget)
            {
                int length = Math.Min(fragmentBudget, datagram.Length - offset);
                byte[] frame = TunnelFrameCodec.BuildFrag(messageId, seq, (ushort)offset, total, datagram.Slice(offset, length));
                EmitInner(frame);
            }
        }
    }

    private void SendDirect(ReadOnlySpan<byte> datagram, TunnelWireSink sink)
    {
        Span<byte> plaintext = stackalloc byte[MaxWireDatagram];
        Span<byte> wire = stackalloc byte[MaxWireDatagram];
        uint seq = _sequence++;
        if (datagram.Length <= MaxDataPayload)
        {
            int plainLength = TunnelFrameCodec.BuildDataInto(plaintext, datagram, seq);
            int wireLength = _session.SealInto(plaintext[..plainLength], wire);
            sink(wire[..wireLength]);
            return;
        }
        if (datagram.Length > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(datagram), "UDP datagram exceeds 65535 bytes");
        ushort messageId = _nextMessageId++;
        ushort total = (ushort)datagram.Length;
        for (int offset = 0; offset < datagram.Length; offset += MaxFragmentPayload)
        {
            int length = Math.Min(MaxFragmentPayload, datagram.Length - offset);
            int plainLength = TunnelFrameCodec.BuildFragInto(plaintext, messageId, seq, (ushort)offset, total, datagram.Slice(offset, length));
            int wireLength = _session.SealInto(plaintext[..plainLength], wire);
            sink(wire[..wireLength]);
        }
    }

    private void EmitInner(byte[] innerFrame)
    {
        if (_fec == null)
        {
            _sendWire(_session.Send(innerFrame));
            return;
        }
        foreach (byte[] outerFrame in _fec.Wrap(innerFrame))
            _sendWire(_session.Send(outerFrame));
    }

    /// <summary>Flushes a partially filled FEC generation as FECREPAIR frames.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (_fec == null) return;
            foreach (byte[] outerFrame in _fec.Flush())
                _sendWire(_session.Send(outerFrame));
        }
    }

    /// <summary>
    /// Answers NACK entries using the retained HARQ sender. Session sealing and
    /// repair generation happen under the sender gate; socket sends happen after
    /// releasing it so a receive loop is not held under our state lock.
    /// </summary>
    public int AnswerNack(ReadOnlySpan<NackEntry> entries)
    {
        if (!_harq || _fec == null) return 0;
        List<byte[]>? wireFrames = null;
        lock (_gate)
        {
            IReadOnlyList<byte[]> repairs = _fec.AnswerNack(entries);
            if (repairs.Count == 0) return 0;
            wireFrames = new List<byte[]>(repairs.Count);
            foreach (byte[] repair in repairs)
                wireFrames.Add(_session.Send(repair));
        }
        foreach (byte[] wireFrame in wireFrames)
            _sendWire(wireFrame);
        return wireFrames.Count;
    }

    /// <summary>
    /// Seals caller-built plaintext frames (NACKs) under the same send gate as
    /// data so session send state is never touched concurrently, then sends the
    /// resulting wire datagrams outside the gate.
    /// </summary>
    public int SendPlaintextFrames(IReadOnlyList<byte[]> plaintextFrames)
    {
        ArgumentNullException.ThrowIfNull(plaintextFrames);
        if (plaintextFrames.Count == 0) return 0;
        var wireFrames = new List<byte[]>(plaintextFrames.Count);
        lock (_gate)
        {
            foreach (byte[] frame in plaintextFrames)
                wireFrames.Add(_session.Send(frame));
        }
        foreach (byte[] wireFrame in wireFrames)
            _sendWire(wireFrame);
        return wireFrames.Count;
    }

    /// <summary>Periodic timer for partial generations; completes only on cancellation.</summary>
    public async Task FlushLoopAsync(CancellationToken ct)
    {
        if (_fec == null && !_adaptive)
        {
            // Must not complete while FEC is off: callers include this task in a
            // WhenAny that governs the session lifetime. Completing here used to
            // tear down every non-FEC tunnel immediately after the handshake.
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            return;
        }
        using var timer = new PeriodicTimer(FlushInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                Flush();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }
}

/// <summary>
/// Authenticates/decrypts one wire datagram per call, then either routes a plain
/// DATA/FRAG frame or feeds FECDATA/FECREPAIR outer frames to the outer FEC
/// decoder. One call may yield several application datagrams (a repair can
/// reconstruct more than one missing source). With HARQ enabled it also tracks
/// shortfalls and remembers authenticated inbound NACK entries for the owner.
/// Accept and the NACK collector share a lock; the class is safe to call from a
/// receive loop and a NACK scan loop concurrently.
/// </summary>
internal sealed class TunnelDatagramReceiver
{
    private readonly object _gate = new();
    private readonly FragmentReassembler _reassembler = new();
    private readonly OuterFecReceiver _fec;
    private readonly byte[] _nackFields;
    private readonly List<NackEntry> _receivedNacks = new();
    private readonly ReorderBuffer? _reorder;
    private readonly List<SizeProbeRequest> _probeRequests = new();
    private readonly List<SizeProbeFrame> _probeReplies = new();
    private readonly Func<TimeSpan> _clock;
    private int _receivedFec;
    private int _peerRequestedFec;

    public TunnelDatagramReceiver(bool harq = false, NackPolicy? policy = null, ReadOnlyMemory<byte> nackFields = default, ReorderConfig? reorder = null, Func<TimeSpan>? clock = null)
    {
        _fec = new OuterFecReceiver(32, harq, policy);
        _nackFields = nackFields.ToArray();
        if (!harq && _nackFields.Length != 0)
            throw new ArgumentException("NACK fields require HARQ to be enabled", nameof(nackFields));
        _clock = clock ?? (() => TimeSpan.FromMilliseconds(Environment.TickCount64));
        if (reorder != null)
        {
            _reorder = new ReorderBuffer(0, reorder.Depth, reorder.Hold);
            _reorder.AcceptLate(reorder.AcceptLate);
        }
    }

    public long RecoveredSymbols => _fec.RecoveredSymbols;
    public int OpenGenerations => _fec.OpenGenerations;
    public bool HarqEnabled => _fec.HarqEnabled;
    /// <summary>True after any authenticated outer-FEC frame arrived on this session.</summary>
    public bool ReceivedFec => Volatile.Read(ref _receivedFec) != 0;
    /// <summary>True after the peer explicitly reported loss on its incoming direction and asked this sender for FEC.</summary>
    public bool PeerRequestedFec => Volatile.Read(ref _peerRequestedFec) != 0;
    public bool ReorderEnabled => _reorder != null;
    public int ReorderPending
    {
        get
        {
            lock (_gate) return _reorder?.Pending ?? 0;
        }
    }

    public IReadOnlyList<byte[]> Accept(Session session, ReadOnlySpan<byte> wire)
    {
        lock (_gate)
        {
            SessionOpenResult opened = session.Open(wire);
            if (!opened.Success || opened.Plaintext == null) return Array.Empty<byte[]>();
            return RouteOpenedPlaintextLocked(opened.Plaintext);
        }
    }

    /// <summary>
    /// Stack-buffer fast path for an already-authenticated unframed DATA packet. The
    /// ciphertext is opened into caller-thread stack memory and the DATA payload is
    /// delivered as a span in place, so the steady-state unfragmented path allocates
    /// nothing. FRAG, FEC/NACK, unknown and jumbo frames reuse the existing router
    /// after a single authentication/replay check (never decrypting twice).
    /// </summary>
    public int AcceptFast(Session session, ReadOnlySpan<byte> wire, TunnelMessageSink sink)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sink);
        const int stackLimit = 2048;
        if (wire.Length < ProtocolConstants.DataOverhead || wire.Length > stackLimit)
        {
            IReadOnlyList<byte[]> fallback = Accept(session, wire);
            for (int i = 0; i < fallback.Count; i++) sink(fallback[i]);
            return fallback.Count;
        }
        Span<byte> plaintext = stackalloc byte[stackLimit];
        SessionOpenStatus status = session.OpenInto(wire, plaintext, out int plaintextLength, out _);
        if (status != SessionOpenStatus.Ok) return 0;
        ReadOnlySpan<byte> opened = plaintext[..plaintextLength];
        if (!ReorderEnabled && TunnelFrameCodec.TryParseDataView(opened, out _, out ReadOnlySpan<byte> payload))
        {
            sink(payload);
            return 1;
        }
        byte[] copy = opened.ToArray();
        lock (_gate)
        {
            IReadOnlyList<byte[]> messages = RouteOpenedPlaintextLocked(copy);
            for (int i = 0; i < messages.Count; i++) sink(messages[i]);
            return messages.Count;
        }
    }

    private IReadOnlyList<byte[]> RouteOpenedPlaintextLocked(byte[] plaintext)
    {
        ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(plaintext);
        if (!parsed.Success || parsed.Frame is not { } frame) return Array.Empty<byte[]>();

        if (frame.Type == (byte)TunnelFrameType.ProbeRequest)
        {
            if (parsed.Split != null && SizeProbeCodec.TryParseProbeRequest(parsed.Split.FrameBytes, out SizeProbeRequest? request) && request != null)
                _probeRequests.Add(request);
            return Array.Empty<byte[]>();
        }
        if (frame.Type == (byte)TunnelFrameType.Probe)
        {
            if (parsed.Split != null && SizeProbeCodec.TryParseProbe(parsed.Split.FrameBytes, out SizeProbeFrame? probe) && probe.HasValue)
                _probeReplies.Add(probe.Value);
            return Array.Empty<byte[]>();
        }

        if (frame.Type == (byte)TunnelFrameType.AdaptiveFecSignal)
        {
            // Directional activation request from a Tsubasa-Sharp adaptive peer:
            // it measured incoming loss from this sender and asks THIS sender to
            // protect its egress. Do not feed this private control to the decoder.
            Volatile.Write(ref _peerRequestedFec, 1);
            return Array.Empty<byte[]>();
        }

        if (frame.Type == (byte)TunnelFrameType.Nack)
        {
            if (_fec.HarqEnabled && frame.Nacks.Length > 0)
                _receivedNacks.AddRange(frame.Nacks);
            return Array.Empty<byte[]>();
        }

        if (frame.Type == (byte)TunnelFrameType.FecData || frame.Type == (byte)TunnelFrameType.FecRepair)
        {
            Volatile.Write(ref _receivedFec, 1);
            IReadOnlyList<byte[]> innerFrames = _fec.Accept(frame);
            if (innerFrames.Count == 0) return Array.Empty<byte[]>();
            TimeSpan now = _clock();
            List<byte[]>? messages = null;
            List<byte[]>? reorderScratch = _reorder != null ? new List<byte[]>(1) : null;
            foreach (byte[] innerFrameBytes in innerFrames)
            {
                ParsedPlaintext inner = TunnelFrameCodec.ParsePlaintext(innerFrameBytes);
                if (!inner.Success || inner.Frame is not { } innerFrame || !innerFrame.IsKnownType) continue;
                RouteInner(innerFrame, now, ref messages, reorderScratch);
            }
            return messages == null ? Array.Empty<byte[]>() : messages;
        }

        if (!frame.IsKnownType) return Array.Empty<byte[]>();
        List<byte[]>? direct = null;
        List<byte[]>? directScratch = _reorder != null ? new List<byte[]>(1) : null;
        RouteInner(frame, _clock(), ref direct, directScratch);
        return direct == null ? Array.Empty<byte[]>() : direct;
    }

    private void RouteInner(TunnelFrame frame, TimeSpan now, ref List<byte[]>? messages, List<byte[]>? reorderScratch)
    {
        switch ((TunnelFrameType)frame.Type)
        {
            case TunnelFrameType.Data:
                RoutePayload(frame.Seq, frame.Data, now, ref messages, reorderScratch);
                break;
            case TunnelFrameType.Frag:
                if (_reassembler.TryPush(frame, out byte[]? complete) && complete != null)
                    RoutePayload(frame.Seq, complete, now, ref messages, reorderScratch);
                break;
        }
    }

    private void RoutePayload(uint seq, byte[] payload, TimeSpan now, ref List<byte[]>? messages, List<byte[]>? reorderScratch)
    {
        if (_reorder == null)
        {
            (messages ??= new List<byte[]>(1)).Add(payload);
            return;
        }
        ArgumentNullException.ThrowIfNull(reorderScratch);
        reorderScratch.Clear();
        _reorder.Push(seq, payload, now, reorderScratch);
        _reorder.Release(now, reorderScratch);
        if (reorderScratch.Count == 0) return;
        (messages ??= new List<byte[]>(reorderScratch.Count)).AddRange(reorderScratch);
    }

    /// <summary>Releases held inner datagrams whose hold deadline has elapsed. No-op when reorder is off.</summary>
    public IReadOnlyList<byte[]> ReleaseDue(TimeSpan now)
    {
        lock (_gate)
        {
            if (_reorder == null || _reorder.Pending == 0) return Array.Empty<byte[]>();
            var emitted = new List<byte[]>(1);
            _reorder.Release(now, emitted);
            return emitted;
        }
    }

    public IReadOnlyList<byte[]> ReleaseDue() => ReleaseDue(_clock());

    /// <summary>Returns and clears authenticated peer probe requests for the adaptive controller.</summary>
    public IReadOnlyList<SizeProbeRequest> TakeProbeRequests()
    {
        lock (_gate)
        {
            if (_probeRequests.Count == 0) return Array.Empty<SizeProbeRequest>();
            SizeProbeRequest[] result = _probeRequests.ToArray();
            _probeRequests.Clear();
            return result;
        }
    }

    /// <summary>Returns and clears authenticated PROBE replies received since the last call.</summary>
    public IReadOnlyList<SizeProbeFrame> TakeProbeReplies()
    {
        lock (_gate)
        {
            if (_probeReplies.Count == 0) return Array.Empty<SizeProbeFrame>();
            SizeProbeFrame[] result = _probeReplies.ToArray();
            _probeReplies.Clear();
            return result;
        }
    }

    /// <summary>Returns and clears authenticated NACK entries observed since the last call.</summary>
    public IReadOnlyList<NackEntry> TakeReceivedNacks()
    {
        lock (_gate)
        {
            if (_receivedNacks.Count == 0) return Array.Empty<NackEntry>();
            NackEntry[] entries = _receivedNacks.ToArray();
            _receivedNacks.Clear();
            return entries;
        }
    }

    public IReadOnlyList<NackEntry> CollectDueNacks(TimeSpan now)
    {
        lock (_gate) return _fec.CollectDueNacks(now);
    }

    public IReadOnlyList<byte[]> BuildNackFrames(IReadOnlyList<NackEntry> entries)
    {
        lock (_gate) return _fec.BuildNackFrames(entries, _nackFields);
    }

    public IReadOnlyList<byte[]> CollectNackFrames(TimeSpan now)
    {
        lock (_gate)
        {
            IReadOnlyList<NackEntry> entries = _fec.CollectDueNacks(now);
            return entries.Count == 0 ? Array.Empty<byte[]>() : _fec.BuildNackFrames(entries, _nackFields);
        }
    }
}
