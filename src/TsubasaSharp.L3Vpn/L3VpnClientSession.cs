using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.L3Vpn;

/// <summary>
/// Client side of a negotiated TSLV/1 session. The caller owns the underlying transport (for example the
/// relay MuxStream obtained from the reserved Layer 3 VPN target); this session reads and writes complete
/// raw IP packets and never owns the TUN device. In datagram mode the hello/ack control handshake stays
/// on the reliable stream while every raw IP packet uses an <see cref="IL3VpnDatagramChannel"/>.
/// </summary>
public sealed class L3VpnClientSession
{
    private readonly L3VpnFrameReader _reader;
    private readonly L3VpnFrameWriter _writer;
    private readonly IL3VpnDatagramChannel? _packets;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly IPAddress _ipv4;
    private readonly IPAddress? _ipv6;
    private int _closed;

    private L3VpnClientSession(L3VpnFrameReader reader, L3VpnFrameWriter writer, L3VpnHelloAck ack, IL3VpnDatagramChannel? packets)
    {
        _reader = reader;
        _writer = writer;
        _packets = packets;
        _ipv4 = ack.IPv4;
        _ipv6 = ack.IPv6;
        Mtu = ack.Mtu;
        MaxPacketBytes = ack.MaxPacketBytes;
    }

    public IPAddress IPv4Address => _ipv4;
    public IPAddress? IPv6Address => _ipv6;
    /// <summary>True only when the server acknowledged the offered IPv6 identity.</summary>
    public bool Ipv6Negotiated => _ipv6 is not null;
    public int Mtu { get; }
    public int MaxPacketBytes { get; }

    /// <summary>
    /// Performs the hello/ack handshake. A refusal throws <see cref="L3VpnRejectedException"/>.
    /// In <see cref="L3VpnIpv6Mode.Auto"/> the IPv6 identity is offered as optional and the server
    /// may acknowledge without it; <see cref="L3VpnIpv6Mode.Require"/> fails when IPv6 is denied.
    /// </summary>
    public static ValueTask<L3VpnClientSession> ConnectAsync(Stream stream, L3VpnClientOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return ConnectCoreAsync(stream, null, options, cancellationToken);
    }

    /// <summary>
    /// Performs the hello/ack handshake on <paramref name="controlStream"/> and then exchanges every raw
    /// IP packet as a whole datagram through <paramref name="packets"/>. The reliable control stream is
    /// used only for the handshake and the best-effort bye, never for packet payloads.
    /// A refusal throws <see cref="L3VpnRejectedException"/>; IPv6 auto/require semantics match the
    /// stream overload.
    /// </summary>
    public static ValueTask<L3VpnClientSession> ConnectAsync(Stream controlStream, IL3VpnDatagramChannel packets, L3VpnClientOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(controlStream);
        ArgumentNullException.ThrowIfNull(packets);
        return ConnectCoreAsync(controlStream, packets, options, cancellationToken);
    }

    private static async ValueTask<L3VpnClientSession> ConnectCoreAsync(Stream stream, IL3VpnDatagramChannel? packets, L3VpnClientOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        var reader = new L3VpnFrameReader(stream);
        var writer = new L3VpnFrameWriter(stream);
        bool optional = options.Ipv6Mode == L3VpnIpv6Mode.Auto && options.IPv6Address is not null;
        byte[] helloPayload = L3VpnWire.EncodeHello(options.IPv4Address, options.IPv6Address, options.Mtu, optional);
        await writer.WriteAsync(L3VpnFrameType.Hello, helloPayload, cancellationToken).ConfigureAwait(false);
        L3VpnFrame? response = await reader.ReadAsync(L3VpnProtocol.MaxPacketBytes, cancellationToken).ConfigureAwait(false);
        if (response is null) throw new EndOfStreamException("The Layer 3 VPN server closed the stream during the handshake.");
        L3VpnFrame frame = response.Value;
        if (frame.Type == L3VpnFrameType.Reject)
        {
            if (!L3VpnWire.TryDecodeReject(frame.Payload, out L3VpnRejectCode code, out string message, out string? rejectError))
                throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, rejectError ?? "The reject frame is invalid.");
            throw new L3VpnRejectedException(code, message);
        }
        if (frame.Type != L3VpnFrameType.HelloAck)
            throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, "The server did not acknowledge the hello.");
        if (!L3VpnWire.TryDecodeHelloAck(frame.Payload, out L3VpnHelloAck ack, out string? error))
            throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, error ?? "The hello acknowledgement is invalid.");
        if (!ack.IPv4.Equals(options.IPv4Address))
            throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, "The acknowledged IPv4 address does not match the declared client identity.");
        if (ack.IPv6 is not null)
        {
            if (options.IPv6Address is null || options.Ipv6Mode == L3VpnIpv6Mode.Disabled || !ack.IPv6.Equals(options.IPv6Address))
                throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, "The acknowledged IPv6 address does not match the declared client identity.");
        }
        else if (options.Ipv6Mode == L3VpnIpv6Mode.Require)
        {
            throw new L3VpnProtocolException(L3VpnRejectCode.AddressNotAllowed, "The server did not grant the required IPv6 identity.");
        }
        if (ack.Mtu < L3VpnProtocol.MinMtu || ack.Mtu > options.Mtu)
            throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, "The negotiated MTU is invalid for this client.");
        if (ack.MaxPacketBytes is < L3VpnProtocol.MinPacketBytes or > L3VpnProtocol.MaxPacketBytes)
            throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, "The negotiated packet limit is invalid.");
        return new L3VpnClientSession(reader, writer, ack, packets);
    }

    /// <summary>
    /// Sends one raw IPv4/IPv6 packet after validating its source identity, destination shape and size.
    /// Returns false for a locally rejected packet (spoofed source, multicast destination, oversize, or
    /// a session that already received bye). Transport errors propagate.
    /// </summary>
    public async ValueTask<bool> SendPacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        if (packet.Length == 0 || packet.Length > MaxPacketBytes) return false;
        if (!L3VpnPacketCodec.TryParse(packet.Span, out L3VpnPacket parsed, out _)) return false;
        IPAddress? expected = parsed.AddressFamily == AddressFamily.InterNetwork ? _ipv4 : _ipv6;
        if (expected is null || !parsed.Source.Equals(expected)) return false;
        if (!L3VpnPacketCodec.IsUnicast(parsed.Destination)) return false;

        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _closed) != 0) return false;
            if (_packets is not null)
                return await _packets.TrySendAsync(packet, cancellationToken).ConfigureAwait(false);
            await _writer.WriteAsync(L3VpnFrameType.Packet, packet, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>
    /// Reads the next complete IP packet. Returns null after a bye or clean end of stream. A server
    /// reject after the handshake throws <see cref="L3VpnRejectedException"/>; malformed or misaddressed
    /// packets throw <see cref="L3VpnProtocolException"/>. Only one reader may call this at a time.
    /// </summary>
    public async ValueTask<byte[]?> ReadPacketAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _closed) != 0) return null;
        if (_packets is not null)
        {
            while (true)
            {
                byte[]? payload = await _packets.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                if (payload is null)
                {
                    Volatile.Write(ref _closed, 1);
                    return null;
                }
                if (payload.Length == 0 || payload.Length > MaxPacketBytes)
                    throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, "The server sent a packet with an invalid length.");
                if (!L3VpnPacketCodec.TryParse(payload, out L3VpnPacket datagramPacket, out string? datagramError))
                    throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, datagramError ?? "The server sent a malformed IP packet.");
                bool datagramOwned = datagramPacket.Destination.Equals(_ipv4) || (_ipv6 is not null && datagramPacket.Destination.Equals(_ipv6));
                if (!datagramOwned || !L3VpnPacketCodec.IsUnicast(datagramPacket.Source))
                    throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, "The server sent a packet that does not match the client identity.");
                return payload;
            }
        }
        while (true)
        {
            L3VpnFrame? next = await _reader.ReadAsync(MaxPacketBytes, cancellationToken).ConfigureAwait(false);
            if (next is null)
            {
                Volatile.Write(ref _closed, 1);
                return null;
            }
            L3VpnFrame frame = next.Value;
            if (frame.Type == L3VpnFrameType.Bye)
            {
                Volatile.Write(ref _closed, 1);
                return null;
            }
            if (frame.Type == L3VpnFrameType.Reject)
            {
                Volatile.Write(ref _closed, 1);
                if (!L3VpnWire.TryDecodeReject(frame.Payload, out L3VpnRejectCode code, out string message, out string? rejectError))
                    throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, rejectError ?? "The reject frame is invalid.");
                throw new L3VpnRejectedException(code, message);
            }
            if (frame.Type != L3VpnFrameType.Packet)
                throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, "The server sent an unexpected frame type.");
            if (!L3VpnPacketCodec.TryParse(frame.Payload, out L3VpnPacket parsed, out string? parseError))
                throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, parseError ?? "The server sent a malformed IP packet.");
            bool owned = parsed.Destination.Equals(_ipv4) || (_ipv6 is not null && parsed.Destination.Equals(_ipv6));
            if (!owned || !L3VpnPacketCodec.IsUnicast(parsed.Source))
                throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, "The server sent a packet that does not match the client identity.");
            return frame.Payload;
        }
    }

    /// <summary>Sends a best-effort bye frame. Does not own or dispose the underlying stream.</summary>
    public async ValueTask CloseAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _closed) != 0) return;
        try
        {
            await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (Interlocked.Exchange(ref _closed, 1) != 0) return;
                await _writer.WriteAsync(L3VpnFrameType.Bye, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _sendGate.Release();
            }
        }
        catch (Exception)
        {
            // The peer may already have closed; closing is best effort and the caller still owns the stream.
        }
        finally
        {
            if (_packets is not null)
            {
                try { await _packets.CloseAsync().ConfigureAwait(false); } catch (Exception) { }
            }
        }
    }
}
