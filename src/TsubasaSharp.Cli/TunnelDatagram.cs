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
    private readonly OuterFecSender? _fec;
    private readonly bool _harq;
    private readonly byte[] _fields;
    private readonly object _gate = new();
    private uint _sequence;
    private ushort _nextMessageId;
    private SizeWindow _shapeWindow;
    private int _shapeMaxWire = MaxWireDatagram;

    public TunnelDatagramSender(
        Session session,
        Action<byte[]> sendWire,
        int fecRepairs = 0,
        int fecGeneration = 16,
        bool harq = false,
        TunnelWireSink? sendWireFast = null)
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

    public bool FecEnabled => _fec != null;
    public bool HarqEnabled => _harq;
    public bool ShapeEnabled
    {
        get { lock (_gate) return _shapeWindow.IsActive; }
    }
    public SizeWindow ActiveShapeWindow
    {
        get { lock (_gate) return _shapeWindow; }
    }
    public TimeSpan FlushInterval { get; init; } = TimeSpan.FromMilliseconds(20);

    /// <summary>
    /// Applies a peer's SIZES declaration to our egress. Only the basic unframed
    /// path (no FEC/HARQ/obfs) is shaped here; an empty window clears shaping.
    /// </summary>
    public void ApplyShape(SizeWindow window, int maxWire)
    {
        lock (_gate)
        {
            if (!window.IsActive)
            {
                _shapeWindow = default;
                _shapeMaxWire = MaxWireDatagram;
                return;
            }
            int effectiveMax = Math.Min(Math.Max(maxWire, 0), MaxWireDatagram);
            var candidate = new SizingParams(
                ProtocolConstants.DataOverhead,
                TunnelFrameCodec.DataHeaderSize,
                TunnelFrameCodec.FragHeaderSize,
                effectiveMax, window, SizePolicy.Auto);
            candidate.Validate();
            _shapeWindow = window;
            _shapeMaxWire = effectiveMax;
        }
    }

    /// <summary>Seals a raw control plaintext (PROBEREQ/PROBE/SIZES) without a DATA wrapper.</summary>
    public void SendRawControl(byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        byte[] wire;
        lock (_gate) wire = _session.Send(plaintext);
        _sendWire(wire);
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
        SizeWindow window = _shapeWindow;
        int maxWire = _shapeMaxWire;
        if (window.IsActive)
        {
            SendShapedDirect(datagram, sink, plaintext, wire, window, maxWire);
            return;
        }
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

    /// <summary>
    /// Auto sizing (pad out of the forbidden window when it fits, otherwise split
    /// FRAG chunks below it) without allocating per datagram. This mirrors
    /// PacketSizing.Params.Plan for the basic unframed path.
    /// </summary>
    private void SendShapedDirect(ReadOnlySpan<byte> datagram, TunnelWireSink sink, Span<byte> plaintext, Span<byte> wire, SizeWindow window, int maxWire)
    {
        if (datagram.Length > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(datagram), "UDP datagram exceeds 65535 bytes");
        int dataWire = ProtocolConstants.DataOverhead + TunnelFrameCodec.DataHeaderSize + datagram.Length;
        bool canPadUp = window.IsActive && window.Hi + 1 <= maxWire;
        if (dataWire <= maxWire && !window.Contains(dataWire))
        {
            uint seq = _sequence++;
            int plainLength = TunnelFrameCodec.BuildDataInto(plaintext, datagram, seq);
            int wireLength = _session.SealInto(plaintext[..plainLength], wire);
            sink(wire[..wireLength]);
            return;
        }
        if (dataWire <= maxWire && window.Contains(dataWire) && canPadUp)
        {
            uint seq = _sequence++;
            int plainLength = TunnelFrameCodec.BuildDataInto(plaintext, datagram, seq);
            int paddedPlain = Math.Max(window.Hi + 1 - ProtocolConstants.DataOverhead, plainLength);
            plaintext[plainLength..paddedPlain].Clear();
            int wireLength = _session.SealInto(plaintext[..paddedPlain], wire);
            sink(wire[..wireLength]);
            return;
        }
        int target = window.IsActive && window.Hi < maxWire ? maxWire : window.IsActive ? window.Lo - 1 : maxWire;
        int perChunk = target - ProtocolConstants.DataOverhead - TunnelFrameCodec.FragHeaderSize;
        if (perChunk <= 0) throw new InvalidOperationException($"no legal shaped chunk for window={window} maxWire={maxWire}");
        uint fragmentSeq = _sequence++;
        ushort messageId = _nextMessageId++;
        ushort total = (ushort)datagram.Length;
        for (int offset = 0; offset < datagram.Length; offset += perChunk)
        {
            int length = Math.Min(perChunk, datagram.Length - offset);
            int plainLength = TunnelFrameCodec.BuildFragInto(plaintext, messageId, fragmentSeq, (ushort)offset, total, datagram.Slice(offset, length));
            int chunkWire = ProtocolConstants.DataOverhead + plainLength;
            int sealPlain = plainLength;
            if (window.Contains(chunkWire) && canPadUp)
            {
                sealPlain = Math.Max(window.Hi + 1 - ProtocolConstants.DataOverhead, plainLength);
                plaintext[plainLength..sealPlain].Clear();
            }
            int wireLength = _session.SealInto(plaintext[..sealPlain], wire);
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
        if (_fec == null)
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
    private readonly Func<TimeSpan> _clock;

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
    /// <summary>Optional callbacks for packet-size calibration frames and SIZES fields.</summary>
    public Action<uint, SizeProbeSpec[]>? ProbeRequestReceived { get; set; }
    public Action<uint, ushort>? ProbeReceived { get; set; }
    public Action<SizeShapeField>? ShapeReceived { get; set; }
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
        if (!ReorderEnabled && (opened[0] & TunnelFrameCodec.FlagFields) == 0 && TunnelFrameCodec.TryParseDataView(opened, out _, out ReadOnlySpan<byte> payload))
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
        if (!parsed.Success || parsed.Split is not { } split || parsed.Frame is not { } frame) return Array.Empty<byte[]>();

        // SIZES declarations can ride on any frame (including an otherwise empty
        // fields-only frame); process them before the frame-specific routing.
        ReadOnlySpan<byte> fields = split.FieldsBytes;
        while (fields.Length >= 2)
        {
            byte tag = fields[0];
            int fieldLength = fields[1];
            if (fields.Length < 2 + fieldLength) break;
            if (tag == SizeProbeCodec.ShapeFieldTag && fieldLength == 8
                && SizeProbeCodec.TryDecodeShapeField(fields[..(2 + fieldLength)], out SizeShapeField? shape, out _)
                && shape is { } decoded)
            {
                ShapeReceived?.Invoke(decoded);
            }
            fields = fields[(2 + fieldLength)..];
        }

        if (frame.Type == (byte)TunnelFrameType.ProbeRequest)
        {
            if (SizeProbeCodec.TryParseProbeRequest(split.FrameBytes, out SizeProbeRequest? request) && request != null)
                ProbeRequestReceived?.Invoke(request.Generation, request.Specs);
            return Array.Empty<byte[]>();
        }
        if (frame.Type == (byte)TunnelFrameType.Probe)
        {
            if (SizeProbeCodec.TryParseProbe(split.FrameBytes, out SizeProbeFrame? probe) && probe is { } p)
                ProbeReceived?.Invoke(p.Generation, p.Size);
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
