using TsubasaSharp.Carrier;
using TsubasaSharp.Protocol;
using TsubasaSharp.Streams;

namespace TsubasaSharp.Client.Relay;

/// <summary>Options for <see cref="RelayStreamClient"/>. All timings are measured with <see cref="TimeProvider"/>.</summary>
public sealed class RelayStreamClientOptions
{
    /// <summary>Timeout of the first handshake attempt. Defaults to 250 ms.</summary>
    public TimeSpan HandshakeInitialTimeout { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Upper bound of the per-attempt handshake timeout after exponential doubling. Defaults to 5 seconds.</summary>
    public TimeSpan HandshakeMaxTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Overall deadline for completing the v2 handshake, including all attempts. Defaults to 30 seconds.
    /// <see cref="Timeout.InfiniteTimeSpan"/> disables the overall deadline; cancellation still stops retries.
    /// </summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Time source for handshake retry timers and the owned <see cref="StreamMux"/> timers. Defaults to <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Optional mux tuning. The client always forces <see cref="StreamMuxOptions.Role"/> to
    /// <see cref="StreamMuxRole.Client"/> and <see cref="StreamMuxOptions.TimeProvider"/> to <see cref="TimeProvider"/>.
    /// </summary>
    public StreamMuxOptions? MuxOptions { get; init; }

    /// <summary>Limits and timings for relay UDP datagram flows. Null uses the <see cref="RelayUdpOptions"/> defaults.</summary>
    public RelayUdpOptions? UdpOptions { get; init; }

    /// <summary>
    /// Carrier policy. <see cref="CarrierSelectionMode.Auto"/> (the default) tries UDP first, then fake-TCP when the
    /// capability probe succeeds (Linux x64/arm64 raw sockets with RST suppression, or Windows x64 with the WinDivert
    /// driver and an elevated process), and falls back to UDP until the overall handshake deadline. When both the
    /// client and relay negotiate the private live-carrier capability, auto also measures delivered bytes both ways
    /// per decision window, probes liveness with authenticated encrypted frames, and migrates the same session
    /// between UDP and fake-TCP on sustained evidence. Auto UDP handshakes with default stream options offer both
    /// CapStream and CapTsm; the relay selects the upstream stream protocol when it supports both.
    /// <see cref="CarrierSelectionMode.Udp"/> uses only UDP. <see cref="CarrierSelectionMode.FakeTcp"/>
    /// uses only fake-TCP and fails when the platform, privilege, or IPv4 endpoint requirement is not met.
    /// Fixed modes never migrate.
    /// </summary>
    public CarrierSelectionMode Carrier { get; init; } = CarrierSelectionMode.Auto;

    /// <summary>
    /// In <see cref="CarrierSelectionMode.Auto"/>, how long the initial UDP handshake may run before fake-TCP is tried.
    /// Defaults to 2 seconds. When fake-TCP is unavailable or not usable (for example, on Windows arm64, macOS, or with an IPv6
    /// relay endpoint), auto stays on UDP for the full <see cref="HandshakeTimeout"/> and this delay does not apply.
    /// </summary>
    public TimeSpan UdpFallbackDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Upper bound for one fake-TCP dial and its v2 handshake attempt, in explicit fake-TCP and auto modes. Defaults to
    /// 5 seconds. After an auto-mode fake-TCP failure the client returns to UDP for the remaining overall deadline.
    /// </summary>
    public TimeSpan FakeTcpConnectTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Opt-in whole-raw-IP datagram rail for a Layer 3 TUN session. Null (the default) does not offer
    /// <see cref="Protocol.TunnelDatagramProtocol.Capability"/> and leaves every other mode unchanged.
    /// A non-null value advertises the private capability bit and, only when the relay negotiates it,
    /// carries FECDATA/FECREPAIR/NACK/DATA/FRAG on the same encrypted Session and selected carrier
    /// (UDP or fake-TCP) using these FEC, HARQ, reorder, adaptive-probe and bounded-queue settings.
    /// The same settings apply on both carriers. This option requires the TSMS/1 control mux, so it
    /// cannot be combined with <see cref="UseUpstreamStreams"/>. On fake-TCP this opt-in is also the
    /// only mode that offers TSMS/1: the relay accepts it only when its gateway and L3 datagram
    /// handler are configured and the private capability bit is negotiated. Without that negotiated
    /// bit <see cref="RelayStreamClient.SupportsL3Datagrams"/> is false; raw IP is not moved onto a
    /// reliable TSMS stream, and the higher layer may choose its managed fallback.
    /// </summary>
    public TunnelDatagramRailOptions? L3Datagrams { get; init; }

    /// <summary>
    /// Post-quantum capability policy for the relay handshake. <see cref="PostQuantumPolicy.Opportunistic"/> (the default)
    /// advertises CapPq and runs the ML-KEM-768 exchange with relays that negotiate it. <see cref="PostQuantumPolicy.Disabled"/>
    /// withholds CapPq. <see cref="PostQuantumPolicy.Required"/> additionally fails the connection when the relay does not
    /// negotiate CapPq, before any application frame can be sent. QUIC look (<see cref="LookName"/>) is inherently
    /// hybrid post-quantum: it always negotiates CapPq and installs phase-1 keys, so it rejects Disabled and satisfies
    /// Required without a second exchange.
    /// </summary>
    public PostQuantumPolicy PostQuantum { get; init; } = PostQuantumPolicy.Opportunistic;

    /// <summary>
    /// Negotiates the upstream Tsubasa reliable stream layer (<see cref="ProtocolV2.CapStream"/>) instead of the
    /// TsubasaSharp TSMS/1 multiplexer (<see cref="ProtocolV2.CapTsm"/>). Defaults to false. In this mode the client
    /// offers CapStream and requires the relay to negotiate it; <see cref="RelayStreamClient.OpenStreamAsync"/> returns
    /// upstream stream channels presented as <see cref="System.IO.Stream"/>. On the unreliable fake-TCP carrier
    /// ordinary (non-<see cref="L3Datagrams"/>) mode always selects CapStream, regardless of this flag: TSMS/1
    /// is not carried as the default stream layer over an unreliable wire. UDP keeps its existing selection.
    /// </summary>
    public bool UseUpstreamStreams { get; init; }

    /// <summary>
    /// Offers <see cref="ProtocolV2.Cap312"/> (bit 15) together with the normal stream offer. The flag is
    /// optional: a relay that does not negotiate it falls back to the existing long header and long frame
    /// path. When negotiated, session headers use the short form, carrier shapers mask only that short
    /// header, and upstream-stream tokens are chosen non-zero so short STREAM frames can name them.
    /// Defaults to false, so existing callers never advertise the new wire format.
    /// </summary>
    public bool UseCap312 { get; init; }

    /// <summary>
    /// Server name for the QUIC look handshake (the SNI placed in the synthetic ClientHello and the
    /// ECH payload bound to the handshake). When set, the client establishes its relay session with
    /// the look handshake instead of the v2 handshake, shapes every data packet as a QUIC
    /// 1-RTT short-header packet, and uses only the UDP carrier (explicit fake-TCP is rejected and
    /// auto never leaves UDP). Cannot be combined with the <c>obfs</c> argument of ConnectAsync.
    /// </summary>
    public string? LookName { get; init; }
}
