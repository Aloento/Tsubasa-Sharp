using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using TsubasaSharp.Carrier;
using TsubasaSharp.Crypto;
using TsubasaSharp.FakeTcp;
using TsubasaSharp.Look;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Obfs;
using TsubasaSharp.Protocol;
using TsubasaSharp.Streams;
using TsubasaSharp.UpstreamStreams;

namespace TsubasaSharp.Client.Relay;

/// <summary>
/// Reusable relay stream client: v2 handshake over a selected datagram carrier (UDP or fake-TCP), optional
/// outer obfuscation, reliable streams over STREAM (0x0F) tunnel frames, and the negotiated relay UDP
/// datagram extension (0x10 outer frames) when the peer advertises <see cref="RelayDatagramProtocol.Capability"/>.
/// Streams use the upstream Tsubasa protocol (capability <see cref="ProtocolV2.CapStream"/>) when
/// selected by <see cref="RelayStreamClientOptions.UseUpstreamStreams"/> or the non-L3 fake-TCP default;
/// fixed UDP, the initial auto UDP offer and the L3 datagram opt-in use TsubasaSharp TSMS/1
/// (capability <see cref="ProtocolV2.CapTsm"/>). The two are distinct multiplexers and only one is used at a time.
/// </summary>
/// <remarks>
/// The client owns the active UDP socket or fake-TCP connection, the <see cref="Session"/>, the
/// multiplexer/rail and their receive loops. Auto mode tries UDP first, may use fake-TCP when runtime
/// capability detection succeeds, and—only when the relay advertises the private live-carrier capability—
/// measures delivered traffic bidirectionally, runs authenticated liveness probes, and can migrate an
/// established session between UDP and fake-TCP without replacing the Session, mux, or L3 rail state.
/// Fixed UDP and fixed fake-TCP modes never migrate. The caller owns the <see cref="ObfsCodec"/> (which
/// must outlive the client) and every stream returned by <see cref="OpenTcpAsync"/> or
/// <see cref="OpenStreamAsync"/>. Target host names are forwarded to the relay verbatim.
/// </remarks>
public sealed class RelayStreamClient : IAsyncDisposable
{
    private const int UdpBufferSize = 65535;
    private const int DisposeGracePeriodMilliseconds = 2000;
    // The unreliable fake-TCP wire never carries TSMS/1 for ordinary proxy streams: on that
    // carrier the non-L3 mode selects the upstream reliable stream protocol (CapStream) even
    // when UseUpstreamStreams is false. An explicit L3Datagrams opt-in is the only fake-TCP
    // TSMS/1 use, because the relay L3 control stream and private datagram capability are
    // defined in terms of the TSMS/1 control mux plus the shared encrypted datagram rail.
    private static bool UsesUpstreamStreamsOnCarrier(RelayStreamClientOptions options, CarrierKind carrier) =>
        options.UseUpstreamStreams || (carrier == CarrierKind.FakeTcp && options.L3Datagrams is null);

    internal static ulong RequiredCapabilities(RelayStreamClientOptions options, CarrierKind carrier) =>
        ProtocolV2.Cap312 | (UsesUpstreamStreamsOnCarrier(options, carrier) ? ProtocolV2.CapStream : ProtocolV2.CapTsm);

    // Auto mode keeps the established initial UDP offer: TSMS/1 unless the caller explicitly
    // selected upstream streams, which offers CapStream instead. Auto mode additionally offers
    // the private live-carrier capability only on the initial non-Look handshake; fixed carriers
    // keep their original offer and never advertise live migration.
    internal static ulong OfferedCapabilities(RelayStreamClientOptions options, CarrierKind carrier, bool autoSelection = false)
    {
        bool upstream = UsesUpstreamStreamsOnCarrier(options, carrier);
        // The relay UDP extension, layer 3 stream, and datagram rail are TsubasaSharp-private.
        // An upstream-stream session only carries CapStream plus the public post-quantum bit;
        // never advertise private capabilities on a path that speaks the upstream stream layer.
        ulong offer = RequiredCapabilities(options, carrier) | ProtocolV2.CapPq |
            (upstream
                ? 0
                : RelayDatagramProtocol.Capability | L3VpnProtocol.Capability |
                  (options.L3Datagrams is not null ? TunnelDatagramProtocol.Capability : 0));
        if (!upstream && autoSelection && options.Carrier == CarrierSelectionMode.Auto && options.LookName is null)
            offer |= RelayLiveCarrierProtocol.Capability;
        return offer;
    }

    private volatile IRelayWireTransport _wire;
    private readonly Session _session;
    private readonly IPEndPoint _remoteEndPoint;
    private readonly ObfsCodec? _obfs;
    private readonly ShortStreamEnvelope _shortEnvelope;
    private readonly uint _streamToken;
    private readonly TimeProvider _timeProvider;
    private readonly object _dispatchGate = new();
    private readonly SemaphoreSlim _switchGate = new(1, 1);
    private CancellationTokenSource _activeWireStop;
    private RelayLiveCarrierController? _liveCarrier;
    private Task _liveStartTask = Task.CompletedTask;
    private TaskCompletionSource<bool>? _switchAckSignal;
    private readonly object _pingGate = new();
    private TaskCompletionSource<bool>? _pingReplySignal;
    private uint _pingSequence;
    private int _pingReplies;
    private int _pingSent;
    private long _pingStartTimestamp;
    private long _pingFirstReplyTimestamp;
    private long _controlSequence;
    private long _outboundSinceMeasure;
    private long _udpDeliveredBytes;
    private long _fakeDeliveredBytes;
    private readonly object _retiredReceiveGate = new();
    private readonly List<Task> _retiredReceiveTasks = new();
    private readonly StreamMux? _mux;
    private readonly StreamConnection? _upstream;
    private readonly LinkReportTracker? _linkReports;
    private byte _lastLinkPath;
    private readonly RelayDatagramClient _udp;
    private readonly TunnelDatagramChannel? _l3Rail;
    private readonly RelayL3DatagramChannel? _l3Packets;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _sendGate = new();
    private readonly object _stateGate = new();
    private readonly object _disposeGate = new();
    private Task _receiveTask = Task.CompletedTask;
    private Task _tickTask = Task.CompletedTask;
    private Task? _disposeTask;
    private Exception? _fault;
    private int _alive = 1;
    private int _disposed;

    internal RelayStreamClient(IRelayWireTransport wire, Session session, ObfsCodec? obfs, StreamMuxOptions muxOptions, IPEndPoint remoteEndPoint, RelayUdpOptions udpOptions, TimeProvider timeProvider, TunnelDatagramRailOptions? l3DatagramOptions = null)
    {
        _wire = wire;
        _session = session;
        _obfs = obfs;
        _shortEnvelope = new ShortStreamEnvelope(session);
        _timeProvider = timeProvider;
        _remoteEndPoint = new IPEndPoint(remoteEndPoint.Address, remoteEndPoint.Port);
        _activeWireStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        SessionId = session.SessionId;
        NegotiatedCapabilities = session.NegotiatedCapabilities;
        _upstream = (session.NegotiatedCapabilities & ProtocolV2.CapStream) != 0
            ? new StreamConnection(new StreamConnectionOptions
            {
                IsClient = true,
                Reads312 = session.Has(ProtocolV2.Cap312),
                Reads310 = session.Has(ProtocolV2.Cap310),
            }, SendMuxPacket)
            : null;
        _mux = _upstream is null ? new StreamMux(SendMuxPacket, muxOptions) : null;
        // The upstream link's congestion and pacing account is driven by link-level delivery
        // reports carried as field trailers. Stream acknowledgements only settle the stream
        // sender's own accounting and cannot advance that path account.
        if (_upstream is not null) _linkReports = new LinkReportTracker();
        _streamToken = _upstream is not null && !session.Has(ProtocolV2.CapCarry)
            ? (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue)
            : 0;
        _udp = new RelayDatagramClient(SendOuterFrame, udpOptions, timeProvider);
        if (l3DatagramOptions is not null &&
            (session.NegotiatedCapabilities & TunnelDatagramProtocol.Capability) == TunnelDatagramProtocol.Capability)
        {
            _l3Rail = TunnelDatagramChannel.Create(session, SendSealedRailWire, l3DatagramOptions, "client");
            _l3Packets = new RelayL3DatagramChannel(_l3Rail);
        }
        if ((session.NegotiatedCapabilities & RelayLiveCarrierProtocol.Capability) == RelayLiveCarrierProtocol.Capability &&
            remoteEndPoint.AddressFamily == AddressFamily.InterNetwork && FakeTcpCapabilities.Probe().Supported)
        {
            _liveCarrier = new RelayLiveCarrierController(
                SwitchCarrierAsync,
                MeasureCarrierAsync,
                ProbeFakeTcpReachabilityAsync,
                TakeDeliveredBytes,
                timeProvider,
                fakeTcpSupported: true);
        }
    }

    /// <summary>Session identifier assigned by the relay handshake.</summary>
    public uint SessionId { get; }

    /// <summary>Capabilities negotiated by both peers. Always includes <see cref="ProtocolV2.CapTsm"/> or <see cref="ProtocolV2.CapStream"/> on a live client.</summary>
    public ulong NegotiatedCapabilities { get; }

    /// <summary>True when both peers negotiated <see cref="ProtocolV2.Cap312"/> (short session headers and frame forms).</summary>
    public bool SupportsCap312 => (NegotiatedCapabilities & ProtocolV2.Cap312) == ProtocolV2.Cap312;

    /// <summary>True when the live client uses the upstream Tsubasa reliable stream protocol rather than TSMS/1.</summary>
    public bool UsesUpstreamStreams => _upstream is not null;

    /// <summary>True when both peers negotiated <see cref="RelayDatagramProtocol.Capability"/> (private bit 33, relay UDP datagram extension v1).</summary>
    public bool SupportsRelayDatagram => (NegotiatedCapabilities & RelayDatagramProtocol.Capability) == RelayDatagramProtocol.Capability;

    /// <summary>Best-effort UDP flow CLOSE notifications dropped because the close pump was stalled and its bounded queue filled.</summary>
    public long DroppedUdpCloseNotifications => _udp.DroppedCloseFrames;

    /// <summary>True when both peers negotiated the opt-in Layer 3 VPN stream capability (private bit 34).</summary>
    public bool SupportsL3Vpn => (NegotiatedCapabilities & L3VpnProtocol.Capability) == L3VpnProtocol.Capability;

    /// <summary>
    /// True when this client offered <see cref="RelayStreamClientOptions.L3Datagrams"/> (private bit 35)
    /// and the relay negotiated it. A false value means no raw-IP rail exists; higher layers must not
    /// substitute a reliable TSMS stream for raw IP and may select their managed fallback.
    /// </summary>
    public bool SupportsL3Datagrams => _l3Packets is not null;

    /// <summary>
    /// Stable bounded whole-raw-IP packet channel bound to this client's authenticated Session and
    /// selected carrier, or null when <see cref="SupportsL3Datagrams"/> is false. Its TrySendAsync is
    /// drop-on-full and never waits; ReceiveAsync returns whole packets and then null when the channel
    /// is closed and drained. Disposing this channel stops only the datagram rail, not the client or
    /// the TSMS/1 control stream. The owning client also closes it during shutdown.
    /// </summary>
    public IL3VpnDatagramChannel? L3DatagramChannel => _l3Packets;

    /// <summary>The carrier currently selected for sending: UDP or fake-TCP. In auto mode this can change live with the negotiated relay; fixed modes never change it.</summary>
    public CarrierKind SelectedCarrier => _wire.Carrier;

    /// <summary>The live auto-carrier coordinator snapshot, or null when this connection is fixed or the relay did not negotiate live carrier migration.</summary>
    public CarrierSnapshot? CarrierState => _liveCarrier?.Snapshot;

    internal RelayLiveCarrierController? LiveCarrierForTests => _liveCarrier;
    internal Task LiveStartTaskForTests => _liveStartTask;
    internal ValueTask TickCarrierForTests(CancellationToken ct = default) => _liveCarrier?.TickAsync(ct) ?? ValueTask.CompletedTask;

    /// <summary>The relay endpoint the handshake was sent to. A copy is returned; mutating it does not affect the client.</summary>
    public IPEndPoint RemoteEndPoint => new(_remoteEndPoint.Address, _remoteEndPoint.Port);

    /// <summary>True until the client is disposed or the receive loop has stopped because of a fault.</summary>
    public bool IsAlive
    {
        get
        {
            lock (_stateGate) return _alive == 1 && _fault is null && Volatile.Read(ref _disposed) == 0;
        }
    }

    /// <summary>
    /// Completes when the receive loop exits. It completes faulted with the terminal error when the
    /// client faults, and successfully when the client is disposed. Observe this task (or subscribe to
    /// <see cref="Faulted"/>) to detect a terminal fault.
    /// </summary>
    public Task Completion => _completion.Task;

    /// <summary>The terminal receive/send fault, or null while alive or after a clean disposal.</summary>
    public Exception? FaultException
    {
        get
        {
            lock (_stateGate) return _fault;
        }
    }

    /// <summary>
    /// Raised exactly once when the receive loop exits, on the loop task. The argument is the terminal
    /// fault or null for a clean disposal. Handler exceptions are swallowed so shutdown cannot be blocked.
    /// </summary>
    public event Action<Exception?>? Faulted;

    /// <summary>
    /// Connects to a relay using the configured carrier policy, completes the authenticated v2 handshake
    /// with the STREAM capability, and starts the receive loop. The PSK is copied and never retained by the
    /// returned client. Auto mode starts on UDP, tries fake-TCP only when the runtime capability probe succeeds
    /// on an IPv4 endpoint, and falls back to UDP for the remaining overall handshake deadline.
    /// </summary>
    /// <param name="server">Relay endpoint (IPv4 is required for fake-TCP).</param>
    /// <param name="psk">32-byte pre-shared key also used by the obfuscation codec when <paramref name="obfs"/> is supplied.</param>
    /// <param name="obfs">Optional outer obfuscation codec. The caller retains ownership and must not dispose it before the client.</param>
    /// <param name="options">Handshake retry/timeout, time source, and mux tuning.</param>
    /// <param name="ct">Cancels connection attempts promptly. A timed-out overall handshake throws <see cref="TimeoutException"/>.</param>
    /// <exception cref="ArgumentException">The endpoint family or PSK length is invalid.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An option is outside its supported range.</exception>
    /// <exception cref="InvalidOperationException">The relay refused the protocol version or did not negotiate the STREAM capability.</exception>
    /// <exception cref="PlatformNotSupportedException">Explicit fake-TCP was requested but the runtime capability probe failed or the relay endpoint is IPv6.</exception>
    /// <exception cref="TimeoutException">The overall handshake deadline expired.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled the handshake.</exception>
    public static async ValueTask<RelayStreamClient> ConnectAsync(IPEndPoint server, ReadOnlyMemory<byte> psk, ObfsCodec? obfs = null, RelayStreamClientOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (server.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            throw new ArgumentException("Relay server endpoint must be an IPv4 or IPv6 endpoint.", nameof(server));
        if (psk.Length != ProtocolConstants.KeySize)
            throw new ArgumentException("PSK must be 32 bytes", nameof(psk));
        options ??= new RelayStreamClientOptions();
        ValidateOptions(options);
        if (options.LookName is not null)
        {
            ValidateLookName(options.LookName);
            if (options.PostQuantum == PostQuantumPolicy.Disabled)
                throw new ArgumentException("QUIC look is inherently hybrid post-quantum and cannot be used with PostQuantumPolicy.Disabled; use Opportunistic or Required.", nameof(options));
            if (obfs is not null)
                throw new ArgumentException("QUIC look replaces outer obfuscation; obfs must be null when LookName is set.", nameof(obfs));
            if (options.Carrier == CarrierSelectionMode.FakeTcp)
                throw new NotSupportedException("QUIC look is only available on the UDP carrier; fake-TCP is not supported with LookName.");
        }
        ct.ThrowIfCancellationRequested();

        byte[] pskCopy = psk.ToArray();
        IRelayWireTransport? wire = null;
        Session? session = null;
        try
        {
            (wire, session) = await ConnectWithCarrierAsync(server, pskCopy, obfs, options, ct).ConfigureAwait(false);
            bool upstreamStreams = UsesUpstreamStreamsOnCarrier(options, wire.Carrier);
            ulong required = RequiredCapabilities(options, wire.Carrier);
            if ((session.NegotiatedCapabilities & required) != required)
                throw new InvalidOperationException((session.NegotiatedCapabilities & (upstreamStreams ? ProtocolV2.CapStream : ProtocolV2.CapTsm)) == 0
                    ? (upstreamStreams
                        ? $"relay did not negotiate the upstream stream capability (negotiated=0x{session.NegotiatedCapabilities:x})"
                        : $"relay did not negotiate the TSMS/1 stream capability (negotiated=0x{session.NegotiatedCapabilities:x})")
                    : $"relay did not negotiate the Cap312 short wire capability (negotiated=0x{session.NegotiatedCapabilities:x})");
            if (options.PostQuantum == PostQuantumPolicy.Required && !session.Has(ProtocolV2.CapPq))
                throw new InvalidOperationException("post-quantum key exchange is required by local policy but the relay did not negotiate CapPq");
            if (session.Has(ProtocolV2.CapPq) && session.CanUpgradePostQuantum)
                await CompletePostQuantumAsync(wire, session, obfs, options, ct).ConfigureAwait(false);

            StreamMuxOptions muxOptions = BuildMuxOptions(options);
            var client = new RelayStreamClient(wire, session, obfs, muxOptions, server, options.UdpOptions ?? new RelayUdpOptions(), options.TimeProvider, options.L3Datagrams);
            wire = null;
            session = null;
            client.StartReceiving();
            return client;
        }
        finally
        {
            session?.Dispose();
            wire?.Dispose();
            CryptographicOperations.ZeroMemory(pskCopy);
        }
    }

    private static async ValueTask<(IRelayWireTransport Wire, Session Session)> ConnectWithCarrierAsync(
        IPEndPoint server, byte[] psk, ObfsCodec? obfs, RelayStreamClientOptions options, CancellationToken ct)
    {
        if (options.LookName is not null)
            return await ConnectLookUdpAsync(server, psk, options, ct).ConfigureAwait(false);

        switch (options.Carrier)
        {
            case CarrierSelectionMode.Udp:
                return await ConnectUdpAsync(server, psk, obfs, options, options.HandshakeTimeout, ct).ConfigureAwait(false);

            case CarrierSelectionMode.FakeTcp:
            {
                FakeTcpCapability capability = FakeTcpCapabilities.Probe();
                if (!capability.Supported)
                    throw new PlatformNotSupportedException("fake-TCP carrier is unavailable: " + capability.Detail);
                if (server.AddressFamily != AddressFamily.InterNetwork)
                    throw new PlatformNotSupportedException("fake-TCP carrier requires an IPv4 relay endpoint.");
                TimeSpan connectWindow = MinTimeout(options.FakeTcpConnectTimeout, options.HandshakeTimeout) ?? options.FakeTcpConnectTimeout;
                return await ConnectFakeTcpAsync(server, psk, obfs, options, connectWindow, ct).ConfigureAwait(false);
            }

            case CarrierSelectionMode.Auto:
            default:
                return await ConnectAutoAsync(server, psk, obfs, options, ct).ConfigureAwait(false);
        }
    }

    private static async ValueTask<(IRelayWireTransport Wire, Session Session)> ConnectAutoAsync(
        IPEndPoint server, byte[] psk, ObfsCodec? obfs, RelayStreamClientOptions options, CancellationToken ct)
    {
        FakeTcpCapability capability = FakeTcpCapabilities.Probe();
        bool fakeTcpUsable = capability.Supported && server.AddressFamily == AddressFamily.InterNetwork;
        if (!fakeTcpUsable)
            return await ConnectUdpAsync(server, psk, obfs, options, options.HandshakeTimeout, ct).ConfigureAwait(false);

        DateTimeOffset started = options.TimeProvider.GetUtcNow();
        TimeSpan? Remaining() => options.HandshakeTimeout == Timeout.InfiniteTimeSpan
            ? null
            : options.HandshakeTimeout - (options.TimeProvider.GetUtcNow() - started);

        // First phase: keep UDP as the normal carrier for a bounded window.
        TimeSpan firstWindow = MinTimeout(options.UdpFallbackDelay, Remaining()) ?? options.UdpFallbackDelay;
        if (firstWindow <= TimeSpan.Zero)
            throw HandshakeTimeoutException(server, options.HandshakeTimeout);
        (IRelayWireTransport Wire, Session Session)? udp = await TryConnectUdpAsync(server, psk, obfs, options, firstWindow, ct).ConfigureAwait(false);
        if (udp is not null)
            return udp.Value;

        ct.ThrowIfCancellationRequested();

        // Second phase: try fake-TCP only within a bounded window and fall back to UDP on failure.
        TimeSpan? remaining = Remaining();
        if (remaining is null || remaining > TimeSpan.Zero)
        {
            TimeSpan fakeWindow = MinTimeout(options.FakeTcpConnectTimeout, remaining) ?? options.FakeTcpConnectTimeout;
            if (fakeWindow > TimeSpan.Zero)
            {
                try
                {
                    return await ConnectFakeTcpAsync(server, psk, obfs, options, fakeWindow, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    (ex is TimeoutException or IOException or SocketException or InvalidOperationException or PlatformNotSupportedException))
                {
                    // Fake-TCP is an opportunistic alternative in auto mode; continue on UDP below.
                }
            }
        }

        ct.ThrowIfCancellationRequested();
        TimeSpan? finalRemaining = Remaining();
        if (finalRemaining is not null && finalRemaining <= TimeSpan.Zero)
            throw HandshakeTimeoutException(server, options.HandshakeTimeout);
        return await ConnectUdpAsync(server, psk, obfs, options, finalRemaining ?? Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
    }

    private static async ValueTask<(IRelayWireTransport Wire, Session Session)?> TryConnectUdpAsync(
        IPEndPoint server, byte[] psk, ObfsCodec? obfs, RelayStreamClientOptions options, TimeSpan handshakeTimeout, CancellationToken ct)
    {
        var socket = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        var wire = new UdpRelayWire(socket);
        try
        {
            socket.Connect(server);
            Session session = await HandshakeAsync(wire, server, psk, obfs, options, handshakeTimeout, ct).ConfigureAwait(false);
            return (wire, session);
        }
        catch (TimeoutException)
        {
            wire.Dispose();
            return null;
        }
        catch
        {
            wire.Dispose();
            throw;
        }
    }

    private static async ValueTask<(IRelayWireTransport Wire, Session Session)> ConnectUdpAsync(
        IPEndPoint server, byte[] psk, ObfsCodec? obfs, RelayStreamClientOptions options, TimeSpan handshakeTimeout, CancellationToken ct)
    {
        var socket = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        var wire = new UdpRelayWire(socket);
        try
        {
            socket.Connect(server);
            Session session = await HandshakeAsync(wire, server, psk, obfs, options, handshakeTimeout, ct).ConfigureAwait(false);
            return (wire, session);
        }
        catch
        {
            wire.Dispose();
            throw;
        }
    }

    private static async ValueTask<(IRelayWireTransport Wire, Session Session)> ConnectLookUdpAsync(
        IPEndPoint server, byte[] psk, RelayStreamClientOptions options, CancellationToken ct)
    {
        var socket = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        var udpWire = new UdpRelayWire(socket);
        QuicLookClientHandshake? look = null;
        try
        {
            socket.Connect(server);
            look = await LookHandshakeAsync(udpWire, server, psk, options, options.HandshakeTimeout, ct).ConfigureAwait(false);
            // The cover flight is best effort: the session is already established, and a lost cover
            // datagram only means the peer's loss detection has nothing to repair yet.
            try
            {
                foreach (byte[] cover in look.BuildSecondFlight())
                    udpWire.Send(cover);
            }
            catch (SocketException ex) when (IsTransientUdpError(ex.SocketErrorCode))
            {
            }
            Session session = look.DetachSession();
            var shaper = new QuicLookDataShaper(psk, client: true, shortHeaders: true);
            var wire = new QuicLookDataRelayWire(udpWire, shaper);
            look.Dispose();
            look = null;
            return (wire, session);
        }
        catch
        {
            look?.Dispose();
            udpWire.Dispose();
            throw;
        }
    }

    private static async ValueTask<QuicLookClientHandshake> LookHandshakeAsync(
        IRelayWireTransport wire, IPEndPoint server, byte[] psk, RelayStreamClientOptions options, TimeSpan handshakeTimeout, CancellationToken ct)
    {
        TimeProvider time = options.TimeProvider;
        var receiveBuffer = new byte[UdpBufferSize];
        var handshake = new QuicLookClientHandshake(psk, options.LookName!, OfferedCapabilities(options, wire.Carrier), QuicLookClientHandshake.DefaultDatagramSize, null, time);
        TimeSpan interval = TimeSpan.FromMilliseconds(300);
        TimeSpan maxInterval = TimeSpan.FromMilliseconds(2400);
        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using ITimer? overallTimer = handshakeTimeout == Timeout.InfiniteTimeSpan
            ? null
            : time.CreateTimer(CancelTimerCallback, overallCts, handshakeTimeout, Timeout.InfiniteTimeSpan);
        bool handedOver = false;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                overallCts.Token.ThrowIfCancellationRequested();
                foreach (byte[] initial in handshake.Resend())
                {
                    try { wire.Send(initial); }
                    catch (SocketException ex) when (IsTransientUdpError(ex.SocketErrorCode)) { }
                }

                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(overallCts.Token);
                using ITimer? attemptTimer = time.CreateTimer(CancelTimerCallback, attemptCts, interval, Timeout.InfiniteTimeSpan);
                try
                {
                    while (true)
                    {
                        int n = await wire.ReceiveAsync(receiveBuffer.AsMemory(), attemptCts.Token).ConfigureAwait(false);
                        if (n <= 0) continue;
                        QuicLookHandshakeStatus status = handshake.Receive(receiveBuffer.AsSpan(0, n));
                        if (status == QuicLookHandshakeStatus.Completed)
                        {
                            handedOver = true;
                            return handshake;
                        }
                        if (status == QuicLookHandshakeStatus.Failed)
                            throw new InvalidOperationException($"QUIC look handshake failed: {handshake.ErrorMessage ?? handshake.Error.ToString()}");
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && !overallCts.IsCancellationRequested)
                {
                }
                catch (SocketException ex) when (IsTransientUdpError(ex.SocketErrorCode) && !ct.IsCancellationRequested && !overallCts.IsCancellationRequested)
                {
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, time, attemptCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }
                catch (SocketException) when (!ct.IsCancellationRequested && attemptCts.IsCancellationRequested)
                {
                }

                ct.ThrowIfCancellationRequested();
                overallCts.Token.ThrowIfCancellationRequested();
                long doubled = Math.Min(interval.Ticks * 2, maxInterval.Ticks);
                interval = TimeSpan.FromTicks(doubled);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out after {handshakeTimeout} waiting for a QUIC look handshake response from {server}.");
        }
        finally
        {
            overallTimer?.Dispose();
            if (!handedOver) handshake.Dispose();
        }
    }

    private static void ValidateLookName(string name)
    {
        if (name.Length is 0 or > 253)
            throw new ArgumentException("LookName must be 1..253 characters of an ASCII host name.", nameof(name));
        if (IPAddress.TryParse(name, out _))
            throw new ArgumentException("LookName must be a DNS name, not an IP address.", nameof(name));
        string body = name.EndsWith('.') ? name[..^1] : name;
        if (body.Length == 0) throw new ArgumentException("LookName must be a DNS name, not a dot.", nameof(name));
        foreach (string label in body.Split('.'))
        {
            if (label.Length is 0 or > 63)
                throw new ArgumentException("LookName contains an empty or overlong label.", nameof(name));
            if (label[0] == '-' || label[^1] == '-')
                throw new ArgumentException("LookName labels must not start or end with a hyphen.", nameof(name));
            foreach (char c in label)
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-'))
                    throw new ArgumentException("LookName must contain only ASCII letters, digits, hyphens and dots.", nameof(name));
        }
    }
    private static async ValueTask<(IRelayWireTransport Wire, Session Session)> ConnectFakeTcpAsync(
        IPEndPoint server, byte[] psk, ObfsCodec? obfs, RelayStreamClientOptions options, TimeSpan window, CancellationToken ct)
    {
        DateTimeOffset started = options.TimeProvider.GetUtcNow();
        (Ipv4Address localAddress, ushort localPort) = ResolveFakeTcpLocalEndpoints(server);
        Ipv4Address serverAddress = Ipv4Address.FromIPAddress(server.Address);
        Span<byte> sequenceBytes = stackalloc byte[4];
        RandomNumberGenerator.Fill(sequenceBytes);
        uint initialSequenceNumber = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(sequenceBytes);

        TimeSpan dialTimeout = MinTimeout(options.FakeTcpConnectTimeout, window) ?? options.FakeTcpConnectTimeout;
        DatagramTcpConnection connection = DatagramTcpConnection.Dial(
            new Ipv4EndPoint(serverAddress, (ushort)server.Port),
            dialTimeout,
            initialSequenceNumber,
            new DatagramTcpConnectionOptions
            {
                LocalAddress = localAddress,
                LocalPort = localPort,
                TimeProvider = options.TimeProvider,
            });
        var wire = new FakeTcpRelayWire(connection);
        try
        {
            TimeSpan remaining = window;
            if (window != Timeout.InfiniteTimeSpan)
                remaining = window - (options.TimeProvider.GetUtcNow() - started);
            if (remaining <= TimeSpan.Zero && window != Timeout.InfiniteTimeSpan)
                throw HandshakeTimeoutException(server, window);
            Session session = await HandshakeAsync(wire, server, psk, obfs, options, remaining, ct).ConfigureAwait(false);
            return (wire, session);
        }
        catch
        {
            wire.Dispose();
            throw;
        }
    }

    private static (Ipv4Address LocalAddress, ushort LocalPort) ResolveFakeTcpLocalEndpoints(IPEndPoint server)
    {
        using var routeProbe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        routeProbe.Connect(server);
        if (routeProbe.LocalEndPoint is not IPEndPoint local || local.Address.AddressFamily != AddressFamily.InterNetwork)
            throw new InvalidOperationException("could not determine an IPv4 source address for the fake-TCP relay connection.");

        using var reservation = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        reservation.Bind(new IPEndPoint(local.Address, 0));
        ushort localPort = checked((ushort)((IPEndPoint)reservation.LocalEndPoint!).Port);
        return (Ipv4Address.FromIPAddress(local.Address), localPort);
    }

    private static TimeSpan? MinTimeout(TimeSpan? left, TimeSpan? right) =>
        left is null ? right : (right is null ? left : (left.Value < right.Value ? left.Value : right));

    private static TimeoutException HandshakeTimeoutException(IPEndPoint server, TimeSpan timeout) =>
        new($"Timed out after {timeout} waiting for a v2 relay handshake response from {server}.");

    internal void StartReceiving()
    {
        if (_l3Rail is not null)
        {
            _l3Rail.Start();
            _ = _l3Rail.Completion.ContinueWith(
                static (completed, state) =>
                {
                    Exception? failure = completed.Exception?.GetBaseException();
                    if (failure is not null) ((RelayStreamClient)state!).SignalFault(failure);
                },
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        _receiveTask = Task.Run(() => ReceiveLoopAsync(_wire, _activeWireStop.Token));
        if (_liveCarrier is not null)
        {
            RelayLiveCarrierController live = _liveCarrier;
            _liveStartTask = Task.Run(async () =>
            {
                try { await live.StartAsync().ConfigureAwait(false); }
                catch (Exception ex) { SignalFault(ex); }
            });
        }
        if (_upstream is not null) _tickTask = Task.Run(TickLoopAsync);
    }

    private async Task TickLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                try
                {
                    byte[] dueFields = _linkReports?.TakeDueFields() ?? Array.Empty<byte>();
                    if (dueFields.Length != 0)
                        SendLinkReportOnly(dueFields, _lastLinkPath);
                    _upstream!.Tick();
                }
                catch (ObjectDisposedException) { break; }
                catch (StreamWireException) { }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Opens a multiplexed TCP stream through the relay to <paramref name="host"/>:<paramref name="port"/>.
    /// The host is transmitted verbatim for the relay to resolve; no local DNS lookup is performed.
    /// The returned stream is owned by the caller and must be disposed.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="host"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="host"/> is empty, too long, or contains whitespace/control characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="port"/> is outside 1..65535.</exception>
    /// <exception cref="ObjectDisposedException">The client has been disposed.</exception>
    /// <exception cref="InvalidOperationException">The client is faulted or its receive loop has stopped.</exception>
    public async ValueTask<MuxStream> OpenTcpAsync(string host, int port, CancellationToken ct = default)
    {
        ValidateTarget(host, port);
        ThrowIfUnavailable();
        if (_mux is null)
            throw new InvalidOperationException("the connection negotiated upstream streams; use OpenStreamAsync instead");
        try
        {
            return await _mux.OpenAsync(host, port, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && IsUnavailable())
        {
            throw CreateUnavailableException(ex);
        }
    }

    /// <summary>
    /// Opens one reliable byte stream through the relay to <paramref name="host"/>:<paramref name="port"/> using
    /// whichever reliable stream protocol the connection negotiated. Target names are forwarded verbatim. The
    /// returned stream is owned by the caller and must be disposed.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The client has been disposed.</exception>
    /// <exception cref="InvalidOperationException">The client is unavailable or has reached its stream limit.</exception>
    public async ValueTask<Stream> OpenStreamAsync(string host, int port, CancellationToken ct = default)
    {
        ValidateTarget(host, port);
        ThrowIfUnavailable();
        if (_mux is not null) return await OpenTcpAsync(host, port, ct).ConfigureAwait(false);
        try
        {
            string address = FormatUpstreamAddress(host, port);
            StreamChannel channel = _upstream!.Open(address);
            return new StreamChannelStream(channel);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && IsUnavailable())
        {
            throw CreateUnavailableException(ex);
        }
    }

    /// <summary>
    /// Opens the reserved Layer 3 control stream when the relay advertised <see cref="L3VpnProtocol.Capability"/>.
    /// A relay without a configured Layer 3 gateway refuses the stream open. The returned TSMS/1 stream is
    /// owned by the caller. With <see cref="SupportsL3Datagrams"/> it carries only L3 control messages
    /// (Hello/HelloAck/Bye): whole raw IP packets travel through <see cref="L3DatagramChannel"/> on the
    /// shared datagram rail, never through this stream. This method remains available for legacy stream
    /// sessions and tests when the datagram capability was not negotiated. It requires the default TSMS/1
    /// stream layer; upstream streams do not expose the reserved Layer 3 stream.
    /// </summary>
    /// <exception cref="InvalidOperationException">The client is unavailable, the relay did not negotiate <see cref="L3VpnProtocol.Capability"/>, or the connection uses upstream streams.</exception>
    public async ValueTask<MuxStream> OpenL3VpnAsync(CancellationToken ct = default)
    {
        ThrowIfUnavailable();
        if (_mux is null)
            throw new InvalidOperationException("Layer 3 VPN streams require the TSMS/1 stream layer; they are not available when UseUpstreamStreams is enabled.");
        if (!SupportsL3Vpn)
            throw new InvalidOperationException($"relay did not negotiate the Layer 3 VPN capability (negotiated=0x{NegotiatedCapabilities:x}, required=0x{L3VpnProtocol.Capability:x})");
        try
        {
            return await _mux.OpenAsync(L3VpnProtocol.StreamHost, L3VpnProtocol.StreamPort, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && IsUnavailable())
        {
            throw CreateUnavailableException(ex);
        }
    }

    /// <summary>
    /// Sends one whole raw IP packet through the negotiated Layer 3 datagram rail. The packet is copied
    /// into a bounded outbound queue, waiting when that queue is full, then handed unchanged to the shared
    /// datagram sender (which alone fragments and protects it). Returns true once queued, or false if the
    /// packet channel closed before it could be queued. An empty or over-65575-byte packet is an
    /// <see cref="ArgumentOutOfRangeException"/>; calling without a negotiated rail is an
    /// <see cref="InvalidOperationException"/>; only caller cancellation throws
    /// <see cref="OperationCanceledException"/>. Queuing is not delivery confirmation.
    /// </summary>
    public async ValueTask<bool> SendRawIpAsync(ReadOnlyMemory<byte> packet, CancellationToken ct = default)
    {
        if (packet.Length is < 1 or > TunnelDatagramProtocol.MaxDatagramBytes)
            throw new ArgumentOutOfRangeException(nameof(packet), packet.Length, "A raw IP packet must contain 1..65575 bytes.");
        TunnelDatagramChannel rail = _l3Rail ?? throw new InvalidOperationException(
            $"relay did not negotiate the Layer 3 datagram capability (negotiated=0x{NegotiatedCapabilities:x}, required=0x{TunnelDatagramProtocol.Capability:x})");
        try
        {
            await rail.SendAsync(packet, ct).ConfigureAwait(false);
            return true;
        }
        catch (ObjectDisposedException) when (rail.IsClosed)
        {
            return false;
        }
    }

    /// <summary>
    /// Waits for the next whole raw IP packet from the negotiated Layer 3 datagram rail. Returns null
    /// once the packet channel is closed and every queued packet has been drained. Cancellation of
    /// <paramref name="ct"/> throws <see cref="OperationCanceledException"/>; calling without a negotiated
    /// rail throws <see cref="InvalidOperationException"/>.
    /// </summary>
    public ValueTask<byte[]?> ReceiveRawIpAsync(CancellationToken ct = default)
    {
        TunnelDatagramChannel rail = _l3Rail ?? throw new InvalidOperationException(
            $"relay did not negotiate the Layer 3 datagram capability (negotiated=0x{NegotiatedCapabilities:x}, required=0x{TunnelDatagramProtocol.Capability:x})");
        return rail.ReceiveAsync(ct);
    }

    private static string FormatUpstreamAddress(string host, int port)
    {
        if (host.StartsWith('[') && host.EndsWith(']')) return host + ":" + port;
        if (host.Contains(':')) return "[" + host + "]:" + port;
        return host + ":" + port;
    }

    /// <summary>
    /// Opens one associated UDP flow through the authenticated relay to <paramref name="host"/>:<paramref name="port"/>.
    /// The relay resolves the target and only replies from that exact endpoint are returned. The returned
    /// flow is owned by the caller and must be disposed.
    /// </summary>
    /// <exception cref="InvalidOperationException">The client is unavailable, has no flow capacity, or the relay did not negotiate <see cref="RelayDatagramProtocol.Capability"/>.</exception>
    /// <exception cref="RelayUdpOpenException">The relay explicitly rejected the target (for example not allowed, unreachable, or too many flows).</exception>
    /// <exception cref="TimeoutException">No OPEN_ACK arrived before <see cref="RelayUdpOptions.OpenTimeout"/>.</exception>
    /// <exception cref="ObjectDisposedException">The client was disposed.</exception>
    public async ValueTask<RelayUdpFlow> OpenUdpAsync(string host, int port, CancellationToken ct = default)
    {
        ValidateTarget(host, port);
        ThrowIfUnavailable();
        if (!SupportsRelayDatagram)
            throw new InvalidOperationException($"relay did not negotiate the UDP datagram capability (negotiated=0x{NegotiatedCapabilities:x}, required=0x{RelayDatagramProtocol.Capability:x})");
        try
        {
            return await _udp.OpenAsync(host, port, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && IsUnavailable())
        {
            throw CreateUnavailableException(ex);
        }
    }

    /// <summary>Stops the receive loop, fails live streams, and disposes the socket, session, and mux. Idempotent and safe to call concurrently.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            if (_disposeTask is null)
            {
                lock (_stateGate) Volatile.Write(ref _disposed, 1);
                // Graceful sends (RESET frames, UDP CLOSE frames) can wait behind a full carrier
                // send window. Run disposal off the caller thread so callers never block in that
                // wait and the watchdog below can abort the wire if the graceful path stalls.
                _disposeTask = Task.Run(DisposeCoreAsync);
            }
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        using var watchdogCancellation = new CancellationTokenSource();
        Task watchdog = AbortStalledSendAsync(watchdogCancellation.Token);
        try
        {
            try
            {
                if (_liveCarrier is not null)
                {
                    await _liveCarrier.DisposeAsync().ConfigureAwait(false);
                    await _liveStartTask.ConfigureAwait(false);
                }
            }
            catch (Exception) { }
            // Local streams fail immediately and best-effort RESET frames notify the relay while the
            // receive loop and socket are still usable. Only then is the socket torn down.
            try { if (_mux is not null) await _mux.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            try { _upstream?.Close(); } catch (Exception) { }
            try { await _udp.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            // Disposing the UDP client queues CLOSE frames for live flows on its background pump.
            // Let that pump drain while the carrier is still open; the watchdog aborts the wire if
            // a send stalls, so this wait is bounded.
            try { await _udp.ClosePumpCompletion.ConfigureAwait(false); } catch (Exception) { }
            try { _stop.Cancel(); } catch (ObjectDisposedException) { } catch (AggregateException) { }
            try { _activeWireStop.Cancel(); } catch (ObjectDisposedException) { }
            try { _wire.Dispose(); } catch (Exception) { }
            try { if (_l3Packets is not null) await _l3Packets.CloseAsync().ConfigureAwait(false); } catch (Exception) { }
            try { await _receiveTask.ConfigureAwait(false); } catch (Exception) { }
            Task[] retired;
            lock (_retiredReceiveGate) retired = _retiredReceiveTasks.ToArray();
            try { await Task.WhenAll(retired).ConfigureAwait(false); } catch (Exception) { }
            try { await _tickTask.ConfigureAwait(false); } catch (Exception) { }
            _session.Dispose();
            _activeWireStop.Dispose();
            _switchGate.Dispose();
        }
        finally
        {
            watchdogCancellation.Cancel();
            try { await watchdog.ConfigureAwait(false); } catch (Exception) { }
            _stop.Dispose();
        }
    }

    private async Task AbortStalledSendAsync(CancellationToken cancellationToken)
    {
        try { await Task.Delay(DisposeGracePeriodMilliseconds, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        // The graceful path is still inside a best-effort send. Abort the carrier so a blocked
        // reliable send wakes with a transport error and teardown can finish.
        try { _stop.Cancel(); } catch (ObjectDisposedException) { } catch (AggregateException) { }
        try { _activeWireStop.Cancel(); } catch (ObjectDisposedException) { }
        try { _wire.Dispose(); } catch (Exception) { }
    }

    private bool IsUnavailable()
    {
        lock (_stateGate) return _alive == 0 || _fault is not null || Volatile.Read(ref _disposed) != 0;
    }

    private void ThrowIfUnavailable()
    {
        ObjectDisposedException? disposed = null;
        InvalidOperationException? unavailable = null;
        lock (_stateGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                disposed = new ObjectDisposedException(nameof(RelayStreamClient));
            else if (_fault is { } fault)
                unavailable = new InvalidOperationException($"The relay stream client is faulted: {fault.Message}", fault);
            else if (_alive == 0)
                unavailable = new InvalidOperationException("The relay stream client is no longer running.");
        }
        if (disposed is not null) throw disposed;
        if (unavailable is not null) throw unavailable;
    }

    private Exception CreateUnavailableException(Exception original)
    {
        lock (_stateGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return new ObjectDisposedException(nameof(RelayStreamClient));
            if (_fault is { } fault) return new InvalidOperationException($"The relay stream client is faulted: {fault.Message}", fault);
            return new InvalidOperationException("The relay stream client is no longer running.", original);
        }
    }

    private void SendMuxPacket(ReadOnlyMemory<byte> packet)
    {
        if (_upstream is not null && _streamToken != 0)
        {
            _shortEnvelope.RecordSentToken(_streamToken);
            SendOuterFrame(RelayStreamFrameCodec.BuildStreamFrame(packet.Span, _streamToken));
            return;
        }
        SendOuterFrame(RelayStreamFrameCodec.BuildStreamFrame(packet.Span));
    }

    private void SendOuterFrame(byte[] frame) => SendOuterFrame(frame, 0);

    private void SendOuterFrame(byte[] frame, byte path)
    {
        // Sends are still allowed while DisposeAsync is stopping the mux (RESET frames), but not
        // after the receive loop has retired the state/socket.
        try
        {
            lock (_sendGate)
            {
                lock (_stateGate) { if (_alive == 0) return; }
                if (_linkReports is not null)
                {
                    byte[] fields = _linkReports.TakeFields();
                    if (fields.Length != 0) frame = TunnelFrameCodec.JoinFields(frame, fields);
                }
                SendSealedLocked(_session.Send(frame, path));
            }
        }
        catch (Exception ex)
        {
            SignalFault(ex);
            throw;
        }
    }

    private void SendSealedRailWire(byte[] sealedFrame)
    {
        // TunnelDatagramSender already sealed this wire datagram through the shared Session; the
        // carrier callback only serializes it with other Session sends, applies obfs, and sends it.
        try
        {
            lock (_sendGate)
            {
                lock (_stateGate) { if (_alive == 0) return; }
                SendSealedLocked(sealedFrame);
            }
        }
        catch (Exception ex)
        {
            SignalFault(ex);
            throw;
        }
    }

    private void SendLinkReportOnly(byte[] fields, byte path)
    {
        try
        {
            lock (_sendGate)
            {
                lock (_stateGate) { if (_alive == 0) return; }
                // These fields are already complete. Do not append a second trailer from TakeFields:
                // the frame parser accepts only one trailing field block.
                SendSealedLocked(_session.Send(TunnelFrameCodec.BuildNone(fields: fields), path));
            }
        }
        catch (Exception ex)
        {
            SignalFault(ex);
            throw;
        }
    }

    private void SendSealedLocked(byte[] sealedFrame)
    {
        IRelayWireTransport wire = _wire;
        byte[] wireData = _obfs is null ? sealedFrame : _obfs.WrapShort(sealedFrame);
        try
        {
            wire.Send(wireData);
            AddDeliveredBytes(wire.Carrier, sealedFrame.Length);
            Interlocked.Add(ref _outboundSinceMeasure, sealedFrame.Length);
        }
        catch (SocketException ex) when (wire.Carrier == CarrierKind.Udp && IsTransientUdpError(ex.SocketErrorCode))
        {
            // A stale ICMP unreachable indication is not a stream failure; TSMS/rail repairs retransmit.
        }
    }

    private void AddDeliveredBytes(CarrierKind carrier, int bytes)
    {
        if (carrier == CarrierKind.Udp) Interlocked.Add(ref _udpDeliveredBytes, bytes);
        else Interlocked.Add(ref _fakeDeliveredBytes, bytes);
    }

    private ulong TakeDeliveredBytes(CarrierKind carrier) => carrier == CarrierKind.Udp
        ? (ulong)Math.Max(0, Interlocked.Exchange(ref _udpDeliveredBytes, 0))
        : (ulong)Math.Max(0, Interlocked.Exchange(ref _fakeDeliveredBytes, 0));

    private void SignalFault(Exception fault)
    {
        lock (_stateGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _alive == 0 || _fault is not null) return;
            _fault = fault;
        }
        try { _stop.Cancel(); } catch (ObjectDisposedException) { } catch (AggregateException) { }
        try { _wire.Dispose(); } catch (ObjectDisposedException) { }
    }

    private async Task ReceiveLoopAsync(IRelayWireTransport wire, CancellationToken wireToken)
    {
        Exception? loopFault = null;
        var buffer = new byte[UdpBufferSize];
        try
        {
            while (!wireToken.IsCancellationRequested)
            {
                int n;
                try
                {
                    n = await wire.ReceiveAsync(buffer.AsMemory(), wireToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (wireToken.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException) when (wireToken.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException) when (wireToken.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException ex) when (wire.Carrier == CarrierKind.Udp && IsTransientUdpError(ex.SocketErrorCode))
                {
                    continue;
                }
                if (n <= 0) continue;

                ReadOnlySpan<byte> wirePayload = buffer.AsSpan(0, n);
                if (_obfs is not null)
                {
                    if (!_obfs.TryUnwrapShort(wirePayload, out byte[] unwrapped)) continue;
                    wirePayload = unwrapped;
                }

                SessionOpenResult opened = _session.Open(wirePayload);
                if (opened.Status != SessionOpenStatus.Ok || opened.Plaintext is null) continue;
                if (_linkReports is not null)
                {
                    _lastLinkPath = opened.Header.Path;
                    bool wantsReport = _linkReports.ObserveInbound(opened.Plaintext, opened.Header, wirePayload.Length);
                    if (wantsReport)
                    {
                        // An upstream link keepalive asks for the delivery state of this path
                        // even when the application has nothing to send back.
                        byte[] reportFields = _linkReports.TakeFieldsForPath(opened.Header.Path);
                        if (reportFields.Length != 0)
                            SendLinkReportOnly(reportFields, opened.Header.Path);
                    }
                }
                ParsedPlaintext parsed = _shortEnvelope.Parse(opened.Plaintext);
                if (!parsed.Success || parsed.Split is null) continue;
                if (parsed.Split.Type == RelayLiveCarrierProtocol.FrameType &&
                    RelayLiveCarrierProtocol.TryParse(parsed.Split.FrameBytes, out byte controlKind, out uint controlSequence))
                {
                    HandleLiveControl(controlKind, controlSequence);
                    continue;
                }
                lock (_dispatchGate)
                {
                    if (RelayDatagramProtocol.IsDatagramFrame(parsed.Split.FrameBytes))
                    {
                        if (SupportsRelayDatagram) _udp.HandleFrame(parsed.Split.FrameBytes);
                    }
                    else if (_l3Rail is not null && TunnelDatagramProtocol.IsRailFrame(parsed.Split.FrameBytes))
                    {
                        _l3Rail.RouteOpenedPlaintext(opened.Plaintext);
                    }
                    else if (ShortStreamEnvelope.TryGetShortStreamPayload(parsed, out ReadOnlySpan<byte> shortPayload))
                    {
                        if (_upstream is not null) _upstream.ReceivePacket(shortPayload);
                    }
                    else if (RelayStreamFrameCodec.TryGetStreamPayload(parsed.Split.FrameBytes, out ReadOnlySpan<byte> payload))
                    {
                        if (_upstream is not null) _upstream.ReceivePacket(payload);
                        else _mux!.ReceivePacket(payload);
                    }
                    AddDeliveredBytes(wire.Carrier, opened.Plaintext.Length);
                }
            }
        }
        catch (Exception) when (wireToken.IsCancellationRequested)
        {
            // Shutdown or a planned carrier retirement won the race with a socket/codec error.
        }
        catch (Exception ex)
        {
            loopFault = ex;
        }

        // A standby loop and a retired carrier may exit for any reason without faulting the client.
        if (!ReferenceEquals(_wire, wire)) return;

        Exception? terminal;
        lock (_stateGate)
        {
            terminal = _fault ?? loopFault;
            if (terminal is not null) _fault = terminal;
            _alive = 0;
        }

        try { _udp.FailAll(terminal); } catch (Exception) { }
        try { _upstream?.Close(); } catch (Exception) { }
        try { if (_mux is not null) await _mux.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        try { _stop.Cancel(); } catch (Exception) { }
        try { _activeWireStop.Cancel(); } catch (ObjectDisposedException) { }
        try { _wire.Dispose(); } catch (ObjectDisposedException) { }
        try { if (_l3Packets is not null) await _l3Packets.CloseAsync().ConfigureAwait(false); } catch (Exception) { }
        _session.Dispose();
        if (terminal is null) _completion.TrySetResult();
        else _completion.TrySetException(terminal);
        RaiseFaulted(terminal);
    }

    private void HandleLiveControl(byte kind, uint sequence)
    {
        if (kind == RelayLiveCarrierProtocol.PingReply)
        {
            lock (_pingGate)
            {
                if (sequence != _pingSequence) return;
                if (_pingFirstReplyTimestamp == 0) _pingFirstReplyTimestamp = _timeProvider.GetTimestamp();
                _pingReplies++;
                if (_pingReplies >= _pingSent) _pingReplySignal?.TrySetResult(true);
            }
        }
        else if (kind == RelayLiveCarrierProtocol.SwitchAck)
        {
            Volatile.Read(ref _switchAckSignal)?.TrySetResult(true);
        }
    }

    private void RetireReceiveTask(Task task)
    {
        if (task.IsCompleted) return;
        lock (_retiredReceiveGate) _retiredReceiveTasks.Add(task);
        _ = task.ContinueWith(
            static (completed, state) =>
            {
                var client = (RelayStreamClient)state!;
                lock (client._retiredReceiveGate) client._retiredReceiveTasks.Remove(completed);
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async ValueTask<IRelayWireTransport> CreateCarrierWireAsync(CarrierKind target, TimeSpan dialTimeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (target == CarrierKind.Udp)
        {
            var socket = new Socket(_remoteEndPoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.Connect(_remoteEndPoint);
                return new UdpRelayWire(socket);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        if (target != CarrierKind.FakeTcp)
            throw new ArgumentOutOfRangeException(nameof(target));
        if (!FakeTcpCapabilities.Probe().Supported)
            throw new PlatformNotSupportedException("fake-TCP carrier is unavailable: " + FakeTcpCapabilities.Probe().Detail);
        if (_remoteEndPoint.AddressFamily != AddressFamily.InterNetwork)
            throw new PlatformNotSupportedException("fake-TCP carrier requires an IPv4 relay endpoint.");
        (Ipv4Address localAddress, ushort localPort) = ResolveFakeTcpLocalEndpoints(_remoteEndPoint);
        Ipv4Address serverAddress = Ipv4Address.FromIPAddress(_remoteEndPoint.Address);
        Span<byte> sequenceBytes = stackalloc byte[4];
        RandomNumberGenerator.Fill(sequenceBytes);
        uint initialSequenceNumber = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(sequenceBytes);
        DatagramTcpConnection connection = DatagramTcpConnection.Dial(
            new Ipv4EndPoint(serverAddress, (ushort)_remoteEndPoint.Port),
            dialTimeout,
            initialSequenceNumber,
            new DatagramTcpConnectionOptions
            {
                LocalAddress = localAddress,
                LocalPort = localPort,
                TimeProvider = _timeProvider,
            });
        return new FakeTcpRelayWire(connection);
    }

    private void SendControlOnWire(IRelayWireTransport wire, byte[] plaintextFrame)
    {
        lock (_sendGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested) throw new ObjectDisposedException(nameof(RelayStreamClient));
            byte[] sealedFrame = _session.Send(plaintextFrame);
            byte[] wireData = _obfs is null ? sealedFrame : _obfs.WrapShort(sealedFrame);
            wire.Send(wireData);
        }
    }

    private async ValueTask<bool> SwitchCarrierAsync(CarrierKind target, CancellationToken ct)
    {
        await _switchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_wire.Carrier == target) return true;
            if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested) return false;

            IRelayWireTransport? candidate = null;
            CancellationTokenSource? candidateStop = null;
            Task? candidateLoop = null;
            try
            {
                candidate = await CreateCarrierWireAsync(target, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                candidateStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                CancellationToken candidateToken = candidateStop.Token;
                IRelayWireTransport candidateWire = candidate;
                candidateLoop = Task.Run(() => ReceiveLoopAsync(candidateWire, candidateToken), CancellationToken.None);
                var ackSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref _switchAckSignal, ackSignal);
                uint sequence = unchecked((uint)Interlocked.Increment(ref _controlSequence));
                DateTimeOffset deadline = _timeProvider.GetUtcNow().Add(TimeSpan.FromSeconds(3));
                bool acknowledged = false;
                while (!acknowledged && _timeProvider.GetUtcNow() < deadline && !ct.IsCancellationRequested)
                {
                    try { SendControlOnWire(candidateWire, RelayLiveCarrierProtocol.Build(RelayLiveCarrierProtocol.SwitchRequest, sequence)); }
                    catch (Exception) { break; }
                    using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    Task delay = Task.Delay(150, delayCts.Token);
                    Task completed = await Task.WhenAny(ackSignal.Task, delay).ConfigureAwait(false);
                    try { delayCts.Cancel(); } catch (ObjectDisposedException) { }
                    if (completed == ackSignal.Task && await ackSignal.Task.ConfigureAwait(false))
                    {
                        acknowledged = true;
                        break;
                    }
                }
                ct.ThrowIfCancellationRequested();
                if (!acknowledged) return false;

                IRelayWireTransport oldWire;
                CancellationTokenSource oldStop;
                lock (_sendGate)
                {
                    if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested) return false;
                    oldWire = _wire;
                    _wire = candidate;
                    candidate = null;
                    oldStop = _activeWireStop;
                    _activeWireStop = candidateStop;
                    candidateStop = null;
                }
                Task oldLoop = _receiveTask;
                _receiveTask = candidateLoop;
                candidateLoop = null;
                RetireReceiveTask(oldLoop);
                try { oldStop.Cancel(); } catch (ObjectDisposedException) { }
                oldStop.Dispose();
                try { oldWire.Dispose(); } catch (Exception) { }
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                Volatile.Write(ref _switchAckSignal, null);
                if (candidate is not null)
                {
                    try { candidate.Dispose(); } catch (Exception) { }
                }
                if (candidateStop is not null)
                {
                    try { candidateStop.Cancel(); } catch (ObjectDisposedException) { }
                }
                if (candidateLoop is not null)
                {
                    try { await candidateLoop.ConfigureAwait(false); } catch (Exception) { }
                }
                try { candidateStop?.Dispose(); } catch (Exception) { }
            }
        }
        finally
        {
            _switchGate.Release();
        }
    }

    private async ValueTask<RelayCarrierPingResult> MeasureCarrierAsync(CarrierKind carrier, CancellationToken ct)
    {
        IRelayWireTransport wire = _wire;
        // Recovery sampling may ask about the other carrier while Blocked. Reporting it as not
        // silent lets the coordinator request SwitchCarrierAsync, which performs the real wire
        // handshake and fails cleanly if that carrier is still unreachable.
        if (wire.Carrier != carrier) return new RelayCarrierPingResult(0, false, false);
        if (Interlocked.Exchange(ref _outboundSinceMeasure, 0) == 0)
            return new RelayCarrierPingResult(0, false, false);

        const int sent = 2;
        var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        uint sequence = unchecked((uint)Interlocked.Increment(ref _controlSequence));
        lock (_pingGate)
        {
            _pingSequence = sequence;
            _pingReplies = 0;
            _pingSent = sent;
            _pingFirstReplyTimestamp = 0;
            _pingStartTimestamp = _timeProvider.GetTimestamp();
            _pingReplySignal = signal;
        }
        try
        {
            for (int i = 0; i < sent; i++)
            {
                try { SendControlOnWire(wire, RelayLiveCarrierProtocol.Build(RelayLiveCarrierProtocol.PingRequest, sequence)); }
                catch (Exception) { }
            }
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
            Task delay = Task.Delay(250, timeoutCts.Token);
            await Task.WhenAny(signal.Task, delay).ConfigureAwait(false);
            try { timeoutCts.Cancel(); } catch (ObjectDisposedException) { }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) { }

        int replies;
        long rttNanoseconds = 0;
        lock (_pingGate)
        {
            replies = _pingReplies;
            if (_pingFirstReplyTimestamp != 0)
            {
                double seconds = _timeProvider.GetElapsedTime(_pingStartTimestamp, _pingFirstReplyTimestamp).TotalSeconds;
                rttNanoseconds = (long)(seconds * 1_000_000_000d);
            }
            if (ReferenceEquals(_pingReplySignal, signal)) _pingReplySignal = null;
        }
        return new RelayCarrierPingResult(rttNanoseconds, Lossy: replies < sent, Silent: replies == 0);
    }

    private async ValueTask<bool> ProbeFakeTcpReachabilityAsync(CancellationToken ct)
    {
        if (!FakeTcpCapabilities.Probe().Supported || _remoteEndPoint.AddressFamily != AddressFamily.InterNetwork) return false;
        DatagramTcpConnection? connection = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            (Ipv4Address localAddress, ushort localPort) = ResolveFakeTcpLocalEndpoints(_remoteEndPoint);
            Ipv4Address serverAddress = Ipv4Address.FromIPAddress(_remoteEndPoint.Address);
            Span<byte> sequenceBytes = stackalloc byte[4];
            RandomNumberGenerator.Fill(sequenceBytes);
            uint initialSequenceNumber = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(sequenceBytes);
            connection = await Task.Run(() => DatagramTcpConnection.Dial(
                new Ipv4EndPoint(serverAddress, (ushort)_remoteEndPoint.Port),
                TimeSpan.FromMilliseconds(500),
                initialSequenceNumber,
                new DatagramTcpConnectionOptions
                {
                    LocalAddress = localAddress,
                    LocalPort = localPort,
                    TimeProvider = _timeProvider,
                }), ct).ConfigureAwait(false);
            return connection.IsEstablished && !ct.IsCancellationRequested;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception) { return false; }
        finally
        {
            try { connection?.Dispose(); } catch (Exception) { }
        }
    }

    private void RaiseFaulted(Exception? fault)
    {
        Action<Exception?>? handlers = Faulted;
        if (handlers is null) return;
        foreach (Action<Exception?> handler in handlers.GetInvocationList())
        {
            try { handler(fault); } catch (Exception) { }
        }
    }

    private static void ValidateTarget(string? host, int port)
    {
        ArgumentNullException.ThrowIfNull(host);
        bool valid = host.Length is > 0 and <= 255;
        if (valid)
        {
            foreach (char c in host)
            {
                if (char.IsControl(c) || char.IsWhiteSpace(c)) { valid = false; break; }
            }
        }
        if (valid)
        {
            try
            {
                int byteCount = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetByteCount(host);
                valid = byteCount is > 0 and <= 255;
            }
            catch (System.Text.EncoderFallbackException)
            {
                valid = false;
            }
        }
        if (!valid)
            throw new ArgumentException("Host must be 1..255 UTF-8 bytes of valid text without control or whitespace characters.", nameof(host));
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), port, "Port must be between 1 and 65535.");
    }

    private static void ValidateOptions(RelayStreamClientOptions options)
    {
        if (options.TimeProvider is null) throw new ArgumentException("TimeProvider must not be null.", nameof(options));
        if (options.HandshakeInitialTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "HandshakeInitialTimeout must be positive.");
        if (options.HandshakeMaxTimeout < options.HandshakeInitialTimeout) throw new ArgumentOutOfRangeException(nameof(options), "HandshakeMaxTimeout must be at least HandshakeInitialTimeout.");
        if (options.HandshakeTimeout != Timeout.InfiniteTimeSpan && options.HandshakeTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "HandshakeTimeout must be positive or Timeout.InfiniteTimeSpan.");
        if (options.Carrier is not (CarrierSelectionMode.Auto or CarrierSelectionMode.Udp or CarrierSelectionMode.FakeTcp))
            throw new ArgumentOutOfRangeException(nameof(options), "Carrier must be auto, udp, or fake-tcp.");
        if (options.UdpFallbackDelay <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "UdpFallbackDelay must be positive.");
        if (options.FakeTcpConnectTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "FakeTcpConnectTimeout must be positive.");
        if (options.PostQuantum is not (PostQuantumPolicy.Disabled or PostQuantumPolicy.Opportunistic or PostQuantumPolicy.Required))
            throw new ArgumentOutOfRangeException(nameof(options), "PostQuantum must be off, auto, or require.");
        options.UdpOptions?.Validate();
        if (options.L3Datagrams is not null)
        {
            if (options.UseUpstreamStreams)
                throw new ArgumentException("L3 datagram rail requires the TSMS/1 control mux and cannot be combined with UseUpstreamStreams.", nameof(options));
            options.L3Datagrams.Validate();
        }
    }

    private static StreamMuxOptions BuildMuxOptions(RelayStreamClientOptions options)
    {
        StreamMuxOptions source = options.MuxOptions ?? new StreamMuxOptions();
        return new StreamMuxOptions
        {
            Role = StreamMuxRole.Client,
            MaxPacketBytes = source.MaxPacketBytes,
            WindowChunks = source.WindowChunks,
            MaxSendBufferBytes = source.MaxSendBufferBytes,
            MaxStreams = source.MaxStreams,
            MaxPendingAccepts = source.MaxPendingAccepts,
            RetransmitTimeout = source.RetransmitTimeout,
            MaxRetransmitTimeout = source.MaxRetransmitTimeout,
            TickInterval = source.TickInterval,
            OpenTimeout = source.OpenTimeout,
            TimeProvider = options.TimeProvider,
        };
    }

    private static async ValueTask<Session> HandshakeAsync(IRelayWireTransport wire, IPEndPoint server, byte[] psk, ObfsCodec? obfs, RelayStreamClientOptions options, TimeSpan handshakeTimeout, CancellationToken ct)
    {
        TimeProvider time = options.TimeProvider;
        var receiveBuffer = new byte[UdpBufferSize];
        TimeSpan interval = options.HandshakeInitialTimeout;
        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var deadline = new DeadlineState(overallCts);
        using ITimer? overallTimer = handshakeTimeout == Timeout.InfiniteTimeSpan
            ? null
            : time.CreateTimer(static state => ((DeadlineState)state!).Fire(), deadline, handshakeTimeout, Timeout.InfiniteTimeSpan);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                overallCts.Token.ThrowIfCancellationRequested();
                ulong advertisedCapabilities = PostQuantumNegotiation.AdvertisedCapabilities(
                    OfferedCapabilities(options, wire.Carrier, options.Carrier == CarrierSelectionMode.Auto && options.LookName is null), options.PostQuantum);
                var initiator = new HandshakeInitiator(psk, ProtocolConstants.Version, ProtocolConstants.Version, advertisedCapabilities, time, options.PostQuantum);
                byte[] init = initiator.CreateInit();
                try
                {
                    wire.Send(obfs is null ? init : obfs.Wrap(init));
                }
                catch (SocketException ex) when (wire.Carrier == CarrierKind.Udp && IsTransientUdpError(ex.SocketErrorCode))
                {
                }

                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(overallCts.Token);
                using ITimer? attemptTimer = time.CreateTimer(CancelTimerCallback, attemptCts, interval, Timeout.InfiniteTimeSpan);
                try
                {
                    while (true)
                    {
                        int n = await wire.ReceiveAsync(receiveBuffer.AsMemory(), attemptCts.Token).ConfigureAwait(false);
                        ReadOnlySpan<byte> response = receiveBuffer.AsSpan(0, n);
                        if (obfs is not null)
                        {
                            if (!obfs.TryUnwrap(response, out byte[] unwrapped)) continue;
                            response = unwrapped;
                        }
                        HandshakeInitiatorResult result = initiator.Finish(response);
                        if (result.Succeeded && result.Session is not null) return result.Session;
                        if (result.IsRefusal)
                        {
                            throw new InvalidOperationException(
                                $"handshake refused: peer versions {result.PeerMinVersion}..{result.PeerMaxVersion}, local {result.LocalMinVersion}..{result.LocalMaxVersion}");
                        }
                        if (result.Error == HandshakeError.PostQuantumRequired)
                        {
                            throw new InvalidOperationException("post-quantum key exchange is required by local policy but the relay did not negotiate CapPq");
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && !overallCts.IsCancellationRequested)
                {
                }
                catch (SocketException ex) when (wire.Carrier == CarrierKind.Udp && IsTransientUdpError(ex.SocketErrorCode) && !ct.IsCancellationRequested && !overallCts.IsCancellationRequested)
                {
                    // A stale ICMP unreachable error (for example before a UDP relay has bound) is
                    // consumed by this receive. Do not immediately issue another receive: Linux can
                    // keep reporting the pending error synchronously, which would spin the attempt
                    // without ever letting its timer or the overall deadline run. Wait for the attempt
                    // timer instead and then start the next retry with the normal backoff.
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, time, attemptCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }
                catch (SocketException) when (!ct.IsCancellationRequested && attemptCts.IsCancellationRequested)
                {
                }

                ct.ThrowIfCancellationRequested();
                overallCts.Token.ThrowIfCancellationRequested();
                long doubled = interval.Ticks > options.HandshakeMaxTimeout.Ticks / 2
                    ? options.HandshakeMaxTimeout.Ticks
                    : interval.Ticks * 2;
                interval = TimeSpan.FromTicks(Math.Min(doubled, options.HandshakeMaxTimeout.Ticks));
            }
        }
        catch (OperationCanceledException) when (deadline.Fired && !ct.IsCancellationRequested)
        {
            throw HandshakeTimeoutException(server, handshakeTimeout);
        }
        finally
        {
            overallTimer?.Dispose();
        }
    }

    private static void CancelTimerCallback(object? state)
    {
        try { ((CancellationTokenSource)state!).Cancel(); } catch (ObjectDisposedException) { }
    }

    private static async ValueTask CompletePostQuantumAsync(IRelayWireTransport wire, Session session, ObfsCodec? obfs, RelayStreamClientOptions options, CancellationToken ct)
    {
        TimeProvider time = options.TimeProvider;
        var driver = new PostQuantumInitiatorDriver(session);
        var buffer = new byte[UdpBufferSize];
        TimeSpan limit = options.HandshakeTimeout == Timeout.InfiniteTimeSpan
            ? PostQuantumInitiatorDriver.DefaultTimeout
            : MinTimeout(PostQuantumInitiatorDriver.DefaultTimeout, options.HandshakeTimeout) ?? PostQuantumInitiatorDriver.DefaultTimeout;
        TimeSpan tick = TimeSpan.FromMilliseconds(PostQuantumInitiatorDriver.DefaultTickMilliseconds);
        using var exchangeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var deadline = new DeadlineState(exchangeCts);
        using ITimer? deadlineTimer = time.CreateTimer(static state => ((DeadlineState)state!).Fire(), deadline, limit, Timeout.InfiniteTimeSpan);
        long tickTicks = Math.Max(1, (long)(tick.TotalSeconds * time.TimestampFrequency));
        long nextTick = time.GetTimestamp() + tickTicks;
        try
        {
            SendPostQuantumFlight(wire, obfs, driver.Start());
            while (!driver.IsComplete)
            {
                ct.ThrowIfCancellationRequested();
                exchangeCts.Token.ThrowIfCancellationRequested();
                if (driver.IsFailed)
                    throw new InvalidOperationException("post-quantum key exchange failed: " + driver.Failure);
                long remainingTicks = nextTick - time.GetTimestamp();
                if (remainingTicks <= 0)
                {
                    SendPostQuantumFlight(wire, obfs, driver.Tick());
                    nextTick = time.GetTimestamp() + tickTicks;
                    continue;
                }
                TimeSpan untilTick = TimeSpan.FromSeconds(remainingTicks / (double)time.TimestampFrequency);
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(exchangeCts.Token);
                using ITimer? attemptTimer = time.CreateTimer(CancelTimerCallback, attemptCts, untilTick, Timeout.InfiniteTimeSpan);
                int n;
                try
                {
                    n = await wire.ReceiveAsync(buffer.AsMemory(), attemptCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && !exchangeCts.IsCancellationRequested)
                {
                    continue;
                }
                catch (SocketException) when (!ct.IsCancellationRequested && !exchangeCts.IsCancellationRequested && attemptCts.IsCancellationRequested)
                {
                    continue;
                }
                catch (SocketException ex) when (wire.Carrier == CarrierKind.Udp && IsTransientUdpError(ex.SocketErrorCode) && !ct.IsCancellationRequested && !exchangeCts.IsCancellationRequested)
                {
                    // A consumed ICMP error is not a failed exchange; wait for the next tick or reply.
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, time, attemptCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                    continue;
                }
                if (n <= 0) continue;

                ReadOnlySpan<byte> response = buffer.AsSpan(0, n);
                if (obfs is not null)
                {
                    if (!obfs.TryUnwrapShort(response, out byte[] unwrapped)) continue;
                    response = unwrapped;
                }
                PostQuantumInboundResult result = driver.HandleWireDatagram(response);
                if (result.IsRejected)
                    throw new InvalidOperationException("post-quantum key exchange failed: " + result.Error);
                SendPostQuantumFlight(wire, obfs, result.Replies);
            }
        }
        catch (OperationCanceledException) when (deadline.Fired && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out after {limit} waiting for the post-quantum key exchange with the relay.");
        }
        finally
        {
            deadlineTimer?.Dispose();
        }
    }

    private static void SendPostQuantumFlight(IRelayWireTransport wire, ObfsCodec? obfs, IReadOnlyList<byte[]> datagrams)
    {
        foreach (byte[] datagram in datagrams)
        {
            try
            {
                wire.Send(obfs is null ? datagram : obfs.WrapShort(datagram));
            }
            catch (SocketException ex) when (wire.Carrier == CarrierKind.Udp && IsTransientUdpError(ex.SocketErrorCode))
            {
                // The exchange timer resends symbols, so a transient ICMP error is not fatal.
            }
        }
    }

    private static bool IsTransientUdpError(SocketError error) =>
        error is SocketError.ConnectionReset or SocketError.ConnectionRefused;

    private sealed class DeadlineState
    {
        private int _fired;

        public DeadlineState(CancellationTokenSource cts) => Cts = cts;

        public CancellationTokenSource Cts { get; }
        public bool Fired => Volatile.Read(ref _fired) != 0;

        public void Fire()
        {
            Volatile.Write(ref _fired, 1);
            try { Cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }
}
