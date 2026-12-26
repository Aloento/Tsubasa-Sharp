using System.Net.Sockets;

namespace TsubasaSharp.Client.Net;

/// <summary>
/// Platform TUN adapter boundary. Implementations only move complete IP packets in and out;
/// routing, DNS and parsing stay in this library. One call = one packet (datagram boundary).
/// </summary>
public interface ITunDevice : IAsyncDisposable
{
    /// <summary>
    /// Interface name reported by the platform after the device was opened. Linux and macOS may assign
    /// an ephemeral name; null means the implementation has no separate name to report.
    /// </summary>
    string? InterfaceName => null;

    /// <summary>
    /// Reads one complete IP packet into <paramref name="buffer"/> and returns its length.
    /// Returns 0 when the device is closed; returns -1 if the packet does not fit in the buffer
    /// (the pipeline counts that as malformed). Cancellation must throw
    /// <see cref="OperationCanceledException"/> promptly.
    /// </summary>
    ValueTask<int> ReadPacketAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);

    /// <summary>Writes one complete IP packet. Must not split or merge packets.</summary>
    ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default);
}

/// <summary>Writes complete IP packets to the TUN side (used for synthesized replies).</summary>
public interface IPacketWriter
{
    ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default);
}

/// <summary>
/// Packet sink handed to TCP terminators so they can emit packets outside of a Handle call
/// (for example timer-driven retransmissions). <see cref="TunPipeline"/> implements this.
/// </summary>
public interface ITcpPacketSink : IPacketWriter, IAsyncDisposable
{
}

/// <summary>Monotonic millisecond clock used by the NAT for idle expiry. Injectable for tests.</summary>
public interface IClock
{
    long NowMilliseconds { get; }
}

public sealed class SystemClock : IClock
{
    public static SystemClock Instance { get; } = new();

    private SystemClock()
    {
    }

    public long NowMilliseconds => Environment.TickCount64;
}

/// <summary>An upstream (NAT-side) datagram endpoint.</summary>
public readonly record struct DatagramEndpoint
{
    public DatagramEndpoint(IpAddress address, int port)
    {
        if ((uint)port > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(port));
        Address = address;
        Port = port;
    }

    public IpAddress Address { get; init; }
    public int Port { get; init; }

    public static DatagramEndpoint FromFlow(in FlowKey flow) => new(flow.DestinationAddress, flow.DestinationPort);
    public override string ToString() => $"{Address}:{Port}";
}

public enum DatagramStatus : byte
{
    Data = 0,
    /// <summary>ICMP-style unreachable for this session; the NAT maps it to ICMP unreachable if enabled.</summary>
    Unreachable = 1,
}

/// <summary>
/// A datagram received from an upstream transport. <see cref="LocalPort"/> echoes the local port
/// identity the NAT supplied to <see cref="IDatagramTransport.SendAsync"/> for that session.
/// </summary>
public readonly struct UpstreamDatagram
{
    public UpstreamDatagram(int localPort, DatagramEndpoint remote, ReadOnlyMemory<byte> payload, DatagramStatus status = DatagramStatus.Data)
    {
        if ((uint)localPort > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(localPort));
        LocalPort = localPort;
        Remote = remote;
        Payload = payload;
        Status = status;
    }

    public int LocalPort { get; }
    public DatagramEndpoint Remote { get; }
    public ReadOnlyMemory<byte> Payload { get; }
    public DatagramStatus Status { get; }
}

/// <summary>
/// Injectable upstream datagram transport used by UDP NAT. One instance serves one route
/// (direct or proxy); the NAT calls <see cref="SendAsync"/> with a NAT-allocated local port
/// identity and expects <see cref="ReceiveAsync"/> to return each reply with that same local
/// port and the remote endpoint. Implementations own their sockets and must honor cancellation.
/// The NAT takes ownership and disposes the transport.
/// </summary>
public interface IDatagramTransport : IAsyncDisposable
{
    ValueTask SendAsync(int localPort, DatagramEndpoint remote, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default);
    /// <summary>Returns the next reply, or null when the transport is closed/complete.</summary>
    ValueTask<UpstreamDatagram?> ReceiveAsync(CancellationToken cancellationToken = default);
    /// <summary>
    /// Releases any binding owned by the NAT for <paramref name="localPort"/>. Called when the NAT
    /// retires a session (idle expiry, capacity eviction, route change or failed first send).
    /// Implementations must be idempotent, must not wait for receive pumps, and must not call back
    /// into the NAT; unknown ports are a no-op.
    /// </summary>
    void Release(int localPort) { }
}
