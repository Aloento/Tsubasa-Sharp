using TsubasaSharp.L3Vpn;

namespace TsubasaSharp.Cli;

/// <summary>
/// Handles one authenticated Layer 3 session opened over a relay peer that negotiated
/// <see cref="TunnelDatagramProtocol.Capability"/>. <paramref name="controlStream"/> is the reserved
/// TSMS/1 control stream for this session (Hello/HelloAck/Bye only); <paramref name="packets"/> is the
/// bounded whole-raw-IP datagram channel bound to the same authenticated Session and selected carrier
/// (outer DATA/FRAG/FECDATA/FECREPAIR/NACK/probe frames are handled by the relay rail and never pass
/// through TSMS). The handler owns the returned task and typically calls
/// <see cref="L3VpnGateway.RunSessionAsync(Stream, IL3VpnDatagramChannel, CancellationToken)"/>.
/// Returning, faulting or cancellation ends this Layer 3 session and closes the packet channel;
/// the relay then disposes the control stream.
/// </summary>
public delegate Task RelayL3DatagramSessionHandler(Stream controlStream, IL3VpnDatagramChannel packets, CancellationToken ct);
