using System.Net;

namespace TsubasaSharp.Protocol;

public delegate void TunnelWireSink(ReadOnlySpan<byte> wire);
public delegate void TunnelMessageSink(ReadOnlySpan<byte> payload);

/// <summary>
/// Builds DATA/FRAG inner frames within the 1200-byte wire budget and, when FEC
/// is enabled, wraps every source frame in an outer FECDATA frame and emits
/// FECREPAIR frames at generation close. Send and Flush are serialized because
/// the FEC encoder is stateful; the flush timer and send loop share one sender.
/// With HARQ enabled, sealed sources are retained for NACK answers and every
/// FEC frame carries the upstream-compatible FieldFEC declaration.
/// </summary>
public sealed class TunnelDatagramSender
{
    public const int MaxWireDatagram = 1200;
    public const int MaxDataPayload = MaxWireDatagram - ProtocolConstants.DataOverhead - TunnelFrameCodec.DataHeaderSize;
    public const int MaxFragmentPayload = MaxWireDatagram - ProtocolConstants.DataOverhead - TunnelFrameCodec.FragHeaderSize;
    /// <summary>Largest whole message accepted: an IPv6 maximum packet (40-byte header + 65535-byte payload). Messages above 65535 use extended fragments.</summary>
    public const int MaxMessageBytes = ushort.MaxValue + 40;

    private const int MultipathFieldReserve = 128;
    private readonly Session _session;
    private readonly Action<byte[]> _sendWire;
    private readonly TunnelWireSink? _sendWireFast;
    private readonly MultipathSession? _multipath;
    private readonly Action<byte[], byte>? _sendWireWithPath;
    private OuterFecSender? _fec;
    private AdaptiveFecController? _adaptiveController;
    private TunnelDatagramReceiver? _adaptivePeer;
    private readonly TaskCompletionSource<bool> _fecEnabled = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
        bool adaptive = false,
        MultipathSession? multipath = null,
        Action<byte[], byte>? sendWireWithPath = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sendWire);
        ArgumentOutOfRangeException.ThrowIfNegative(fecRepairs);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fecRepairs, 256);
        ArgumentOutOfRangeException.ThrowIfLessThan(fecGeneration, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fecGeneration, 256);
        if (harq && fecRepairs <= 0)
            throw new ArgumentException("HARQ requires outer FEC (fecRepairs > 0)", nameof(harq));
        if (multipath != null && !ReferenceEquals(multipath.Session, session))
            throw new ArgumentException("multipath tracker belongs to another session", nameof(multipath));
        _session = session;
        _sendWire = sendWire;
        _sendWireFast = sendWireFast;
        _multipath = multipath;
        _sendWireWithPath = sendWireWithPath;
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
    /// <summary>True once continuous (FieldFEC-declared) adaptation was enabled on this sender.</summary>
    public bool ContinuousAdaptiveFecEnabled => Volatile.Read(ref _adaptiveController) != null;
    /// <summary>The continuous adaptation controller, or null while fixed/off FEC is in use.</summary>
    public AdaptiveFecController? AdaptiveFecController => Volatile.Read(ref _adaptiveController);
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
            _fecEnabled.TrySetResult(true);
            return true;
        }
    }

    /// <summary>
    /// Opts this sender into continuous adaptive FEC: FieldFEC declarations drive
    /// the peer's repairs, rest/wide come from the peer's measured calm state and
    /// redundancy is sized for the residual-loss target from a Wilson bound.
    /// Replaces a disabled FEC encoder; returns false if FEC is already configured.
    /// Call <see cref="AttachAdaptivePeer"/> with the session's receiver so the
    /// flush loop can feed loss samples back and apply the peer's declarations.
    /// </summary>
    public bool EnableContinuousAdaptiveFec(FecAdaptiveOptions? options = null)
    {
        options ??= FecAdaptiveOptions.Default;
        options.Validate();
        lock (_gate)
        {
            if (_fec != null || _adaptiveController != null) return false;
            OuterFecHarqOptions? harq = options.Harq ? OuterFecHarqOptions.Default : null;
            OuterFecSender fec = AdaptiveFecController.CreateSender(
                options,
                OuterFecSender.MaxInnerFrameBytesForMtu(MaxWireDatagram - FecFieldConfig.WireOverhead),
                harq);
            var controller = new AdaptiveFecController(fec, options);
            _fec = fec;
            _adaptiveController = controller;
            _harq = options.Harq;
            // The first ask names what we know before any sample: keep the peer's
            // current redundancy, plus HARQ capability when we opted in to it.
            FecDeclaration initial = controller.Ask(TimeSpan.Zero, FecLossSample.None, 0, 0, 0, 0);
            _fields = FecFieldConfig.Build(initial);
            _fecEnabled.TrySetResult(true);
            return true;
        }
    }

    /// <summary>
    /// Connects the receiver whose loss sample and rebuilt-symbol count drive
    /// continuous adaptation, and whose parsed peer declarations are applied to
    /// this sender. Call after both objects exist; safe to call while sending.
    /// </summary>
    public void AttachAdaptivePeer(TunnelDatagramReceiver receiver)
    {
        ArgumentNullException.ThrowIfNull(receiver);
        Volatile.Write(ref _adaptivePeer, receiver);
    }

    /// <summary>
    /// Applies a peer's FieldFEC declaration to continuous egress control. Fixed-FEC
    /// callers keep their configured redundancy and are not altered. Returns whether
    /// egress changed.
    /// </summary>
    public bool ApplyPeerFecDeclaration(FecDeclaration declaration)
    {
        lock (_gate)
        {
            AdaptiveFecController? controller = _adaptiveController;
            return controller != null && controller.ApplyPeerDeclaration(declaration);
        }
    }

    /// <summary>
    /// One continuous-adaptation step: asks for new repairs when the adapt interval
    /// elapsed or a calm ask was contradicted, then sends the declaration on its
    /// own field-only frame (rest-mode data frames carry no fields, so the peer
    /// would otherwise never learn that rest ended). Returns true when an ask was made.
    /// </summary>
    public bool TickAdaptiveFec(TimeSpan now, FecLossSample sample, ulong got, ulong of, ulong rebuilt, int peerSourceK, bool force = false)
    {
        if (Volatile.Read(ref _adaptiveController) == null) return false;
        SealedSend? declarationFrame = null;
        lock (_gate)
        {
            AdaptiveFecController? controller = _adaptiveController;
            if (controller == null) return false;
            bool stirred = controller.IsStirred(now, got, of, rebuilt);
            if (!stirred && controller.HasAdapted && now < controller.NextAdaptAt && !force) return false;
            controller.Ask(now, sample, got, of, rebuilt, peerSourceK);
            _fields = FecFieldConfig.Build(controller.CurrentDeclaration!.Value);
            declarationFrame = SealFrameLocked(TunnelFrameCodec.BuildNone(0, _fields));
        }
        if (declarationFrame is { } frame) EmitSealed(frame.Wire, frame.Path);
        return true;
    }

    /// <summary>One auto-adaptation step for the flush loop when a receiver is attached.</summary>
    private void StepAdaptive()
    {
        TunnelDatagramReceiver? peer = Volatile.Read(ref _adaptivePeer);
        AdaptiveFecController? controller = Volatile.Read(ref _adaptiveController);
        if (peer == null || controller == null) return;
        FecDeclaration? peerDeclaration = peer.PeerFecDeclaration;
        if (peerDeclaration is { } declaration)
            ApplyPeerFecDeclaration(declaration);
        TimeSpan now = peer.Now;
        FecLossSample sample = peer.GetLossSample(now);
        (ulong received, ulong of) = _session.Arrived;
        TickAdaptiveFec(now, sample, received, of, (ulong)peer.RecoveredSymbols, peer.PeerSourceK);
    }

    public void Send(ReadOnlySpan<byte> datagram)
    {
        lock (_gate)
        {
            // The common unframed path writes the frame and sealed datagram into two
            // fixed stack buffers. No per-packet managed allocation or callback array
            // is required; the generic path below remains for FEC/array-only callers.
            if (_multipath == null && _fec == null && _sendWireFast != null)
            {
                SendDirect(datagram, _sendWireFast);
                return;
            }
            uint seq = _sequence++;
            int fieldReserve = (_fields.Length != 0 ? FecFieldConfig.WireOverhead : 0) + (_multipath != null ? MultipathFieldReserve : 0);
            int outerReserve = _fec == null ? 0 : OuterFecSender.FecDataHeaderSize + OuterFecSender.RepairWireReserve;
            int dataBudget = MaxDataPayload - fieldReserve - outerReserve;
            if (datagram.Length <= dataBudget)
            {
                byte[] frame = TunnelFrameCodec.BuildData(datagram, seq);
                EmitInner(frame);
                return;
            }
            if (datagram.Length > MaxMessageBytes) throw new ArgumentOutOfRangeException(nameof(datagram), "UDP datagram exceeds 65575 bytes");
            ushort messageId = _nextMessageId++;
            bool extended = datagram.Length > ushort.MaxValue;
            int fragmentBudget = MaxFragmentPayload - fieldReserve - outerReserve - (extended ? 4 : 0);
            for (int offset = 0; offset < datagram.Length; offset += fragmentBudget)
            {
                int length = Math.Min(fragmentBudget, datagram.Length - offset);
                byte[] frame = extended
                    ? TunnelFrameCodec.BuildFragExtended(messageId, seq, (uint)offset, (uint)datagram.Length, datagram.Slice(offset, length))
                    : TunnelFrameCodec.BuildFrag(messageId, seq, (ushort)offset, (ushort)datagram.Length, datagram.Slice(offset, length));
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
        if (datagram.Length > MaxMessageBytes) throw new ArgumentOutOfRangeException(nameof(datagram), "UDP datagram exceeds 65575 bytes");
        ushort messageId = _nextMessageId++;
        bool extended = datagram.Length > ushort.MaxValue;
        int fragmentBudget = MaxFragmentPayload - (extended ? 4 : 0);
        for (int offset = 0; offset < datagram.Length; offset += fragmentBudget)
        {
            int length = Math.Min(fragmentBudget, datagram.Length - offset);
            int plainLength = extended
                ? TunnelFrameCodec.BuildFragExtendedInto(plaintext, messageId, seq, (uint)offset, (uint)datagram.Length, datagram.Slice(offset, length))
                : TunnelFrameCodec.BuildFragInto(plaintext, messageId, seq, (ushort)offset, (ushort)datagram.Length, datagram.Slice(offset, length));
            int wireLength = _session.SealInto(plaintext[..plainLength], wire);
            sink(wire[..wireLength]);
        }
    }

    private void EmitInner(byte[] innerFrame)
    {
        if (_multipath == null)
        {
            if (_fec == null)
            {
                _sendWire(_session.Send(innerFrame));
                return;
            }
            foreach (byte[] outerFrame in _fec.Wrap(innerFrame))
                _sendWire(_session.Send(outerFrame));
            return;
        }
        if (_fec == null)
        {
            EmitMultipath(innerFrame);
            return;
        }
        foreach (byte[] outerFrame in _fec.Wrap(innerFrame))
            EmitMultipath(outerFrame);
    }

    private void EmitMultipath(byte[] frame)
    {
        SealedPathPacket packet = _multipath!.Seal(frame, false, fieldRoom: MultipathFieldReserve);
        EmitSealed(packet.Wire, packet.Path);
    }

    private void EmitSealed(byte[] wire, byte path)
    {
        if (_sendWireWithPath != null) _sendWireWithPath(wire, path);
        else _sendWire(wire);
    }

    /// <summary>Flushes a partially filled FEC generation as FECREPAIR frames.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (_fec == null) return;
            foreach (byte[] outerFrame in _fec.Flush())
            {
                if (_multipath != null) EmitMultipath(outerFrame);
                else _sendWire(_session.Send(outerFrame));
            }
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
        List<SealedSend>? wireFrames = null;
        lock (_gate)
        {
            IReadOnlyList<byte[]> repairs = _fec.AnswerNack(entries);
            if (repairs.Count == 0) return 0;
            wireFrames = new List<SealedSend>(repairs.Count);
            foreach (byte[] repair in repairs)
                wireFrames.Add(SealFrameLocked(repair));
        }
        foreach (SealedSend sealedSend in wireFrames)
            EmitSealed(sealedSend.Wire, sealedSend.Path);
        return wireFrames.Count;
    }

    private readonly record struct SealedSend(byte[] Wire, byte Path);

    private SealedSend SealFrameLocked(byte[] plaintextFrame)
    {
        if (_multipath != null)
        {
            SealedPathPacket packet = _multipath.Seal(plaintextFrame, false, fieldRoom: MultipathFieldReserve);
            return new SealedSend(packet.Wire, packet.Path);
        }
        return new SealedSend(_session.Send(plaintextFrame), 0);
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
        var wireFrames = new List<SealedSend>(plaintextFrames.Count);
        lock (_gate)
        {
            foreach (byte[] frame in plaintextFrames)
                wireFrames.Add(SealFrameLocked(frame));
        }
        foreach (SealedSend sealedSend in wireFrames)
            EmitSealed(sealedSend.Wire, sealedSend.Path);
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
            // A later EnableAdaptiveFec/EnableContinuousAdaptiveFec wakes this loop
            // so the timer (and adaptation) really starts once FEC is turned on.
            try { await _fecEnabled.Task.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            if (ct.IsCancellationRequested) return;
        }
        using var timer = new PeriodicTimer(FlushInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                Flush();
                StepAdaptive();
            }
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
public sealed class TunnelDatagramReceiver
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
    private readonly MultipathSession? _multipath;
    private int _receivedFec;
    private int _peerRequestedFec;
    private FecDeclaration? _peerFecDeclaration;

    public TunnelDatagramReceiver(bool harq = false, NackPolicy? policy = null, ReadOnlyMemory<byte> nackFields = default, ReorderConfig? reorder = null, Func<TimeSpan>? clock = null, MultipathSession? multipath = null, Func<TimeSpan>? rttProvider = null)
    {
        _multipath = multipath;
        _fec = new OuterFecReceiver(32, harq, policy, rttProvider);
        // HARQ NACKs go out only once the peer's FieldFEC declaration says it
        // answers them; an old/plain peer must never be sent NACK frames.
        if (harq) _fec.SetPeerHarq(false);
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
    /// <summary>Current time on this receiver's clock (same base as loss observations and reorder).</summary>
    public TimeSpan Now => _clock();
    /// <summary>Peer generation size as learned from its repairs (0 until known); sizes our ask.</summary>
    public int PeerSourceK
    {
        get
        {
            lock (_gate) return _fec.PeerSourceK;
        }
    }
    /// <summary>Inbound loss estimate (Wilson inputs) over finalized generations, finalized-due first.</summary>
    public FecLossSample GetLossSample(TimeSpan now)
    {
        lock (_gate) return _fec.GetLossSample(now);
    }
    /// <summary>True once the peer declared it answers HARQ NACKs (requires local HARQ).</summary>
    public bool PeerHarqAllowed => _fec.PeerHarqAllowed;
    /// <summary>Latest FieldFEC declaration received from the peer, if any.</summary>
    public FecDeclaration? PeerFecDeclaration
    {
        get
        {
            lock (_gate) return _peerFecDeclaration;
        }
    }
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
        => Accept(session, wire, null);

    public IReadOnlyList<byte[]> Accept(Session session, ReadOnlySpan<byte> wire, IPEndPoint? remote)
    {
        if (_multipath != null && !ReferenceEquals(_multipath.Session, session))
            throw new ArgumentException("multipath tracker belongs to another session", nameof(session));
        lock (_gate)
        {
            SessionOpenResult opened = session.Open(wire);
            if (!opened.Success || opened.Plaintext == null) return Array.Empty<byte[]>();
            _multipath?.ObserveInbound(opened.Plaintext, opened.Header, wire.Length, remote);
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
    public int AcceptFast(Session session, ReadOnlySpan<byte> wire, TunnelMessageSink sink, IPEndPoint? remote = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sink);
        if (_multipath != null && !ReferenceEquals(_multipath.Session, session))
            throw new ArgumentException("multipath tracker belongs to another session", nameof(session));
        const int stackLimit = 2048;
        if (wire.Length < ProtocolConstants.DataOverhead || wire.Length > stackLimit)
        {
            IReadOnlyList<byte[]> fallback = Accept(session, wire, remote);
            for (int i = 0; i < fallback.Count; i++) sink(fallback[i]);
            return fallback.Count;
        }
        Span<byte> plaintext = stackalloc byte[stackLimit];
        SessionOpenStatus status = session.OpenInto(wire, plaintext, out int plaintextLength, out DataPacketHeader header);
        if (status != SessionOpenStatus.Ok) return 0;
        ReadOnlySpan<byte> opened = plaintext[..plaintextLength];
        _multipath?.ObserveInbound(opened, header, wire.Length, remote);
        if (!ReorderEnabled && (opened[0] & TunnelFrameCodec.FlagFields) == 0
            && TunnelFrameCodec.TryParseDataView(opened, out _, out ReadOnlySpan<byte> payload))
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

    /// <summary>
    /// Routes plaintext that the owning transport already authenticated and opened through this
    /// session. A relay receive loop opens every wire datagram once, then dispatches between the
    /// tunnel frame lanes; calling Accept again would re-open and fail the replay filter.
    /// The caller must only pass authenticated session plaintext. Never throws on malformed frames.
    /// </summary>
    public IReadOnlyList<byte[]> AcceptOpenedPlaintext(ReadOnlySpan<byte> plaintext)
    {
        if (plaintext.IsEmpty) return Array.Empty<byte[]>();
        byte[] copy = plaintext.ToArray();
        lock (_gate) return RouteOpenedPlaintextLocked(copy);
    }

    private IReadOnlyList<byte[]> RouteOpenedPlaintextLocked(byte[] plaintext)
    {
        ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(plaintext);
        if (!parsed.Success || parsed.Frame is not { } frame) return Array.Empty<byte[]>();

        // FieldFEC declarations can ride any frame (DATA/FRAG/None/FEC) in the
        // plaintext fields trailer. Read them before routing; they are control
        // only and never change the message delivered for the frame.
        if (parsed.Split != null && parsed.Split.FieldsBytes.Length != 0)
            ApplyFieldsLocked(parsed.Split.FieldsBytes);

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

    private void ApplyFieldsLocked(byte[] fieldsBytes)
    {
        FieldDecodeResult decoded = FieldCodec.DecodeFields(fieldsBytes);
        IReadOnlyList<TunnelField> fields = decoded.Fields;
        for (int i = 0; i < fields.Count; i++)
        {
            TunnelField field = fields[i];
            if (field.Tag != FecFieldConfig.Tag) continue;
            if (!FecFieldConfig.TryDecode(field.Value, out FecDeclaration declaration)) continue;
            _peerFecDeclaration = declaration;
            _fec.SetPeerHarq(declaration.Harq);
        }
    }

    /// <summary>Feeds an RTT estimate (from handshake probe or session timing) to HARQ retry scaling.</summary>
    public void UpdateRtt(TimeSpan rtt) => _fec.UpdateRtt(rtt);

    private void RouteInner(TunnelFrame frame, TimeSpan now, ref List<byte[]>? messages, List<byte[]>? reorderScratch)
    {
        switch ((TunnelFrameType)frame.Type)
        {
            case TunnelFrameType.Data:
                RoutePayload(frame.Seq, frame.Data, now, ref messages, reorderScratch);
                break;
            case TunnelFrameType.Frag:
            case TunnelFrameType.FragExtended:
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
