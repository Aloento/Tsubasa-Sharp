using System.Net;
using System.Threading.Channels;
using VpnHood.Net.Packets;
using VpnHood.Net.Packets.Extensions;
using VpnHood.Net.TcpStack;

namespace TunStackSpike;

/// <summary>A TCP segment copied out of an IP packet the stack sent.</summary>
internal sealed record TcpSegment(
    IPAddress SourceAddress,
    IPAddress DestinationAddress,
    int SourcePort,
    int DestinationPort,
    uint SequenceNumber,
    uint AcknowledgmentNumber,
    ushort Window,
    bool Syn,
    bool Ack,
    bool Fin,
    bool Push,
    bool Reset,
    byte[] Payload,
    bool IpChecksumValid,
    bool TcpChecksumValid,
    int Length);

/// <summary>
/// The host side of an in-process virtual link. It builds TCP/IP packets as the
/// local kernel would, feeds them to <see cref="LocalTcpStack"/>, and captures
/// packets the stack emits. No socket, TUN device, driver or administrator right
/// is involved.
/// </summary>
internal sealed class MemoryTcpPeer : IDisposable
{
    private readonly LocalTcpStack _stack;
    private readonly Channel<byte[]> _outbound;
    private readonly IPAddress _clientAddress;
    private readonly IPAddress _serverAddress;
    private readonly int _clientPort;
    private readonly int _serverPort;

    /// <summary>Next sequence number this peer will send.</summary>
    public uint ClientNext { get; set; }

    /// <summary>Next sequence number this peer expects from the stack (its ACK number).</summary>
    public uint ServerNext { get; set; }

    public int ClientPort => _clientPort;
    public int ServerPort => _serverPort;
    public ChannelReader<byte[]> RawOutbound => _outbound.Reader;

    public MemoryTcpPeer(
        LocalTcpStack stack, IPAddress clientAddress, IPAddress serverAddress,
        int clientPort, int serverPort, bool attachSendHandler = true, Channel<byte[]>? outbound = null)
    {
        _stack = stack;
        _clientAddress = clientAddress;
        _serverAddress = serverAddress;
        _clientPort = clientPort;
        _serverPort = serverPort;
        _outbound = outbound ?? Channel.CreateUnbounded<byte[]>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

        if (attachSendHandler)
            _stack.OnPacketSend = Capture;
    }

    private void Capture(IpPacket packet)
    {
        try {
            _outbound.Writer.TryWrite(packet.Buffer.ToArray());
        }
        finally {
            // OnPacketSend transfers ownership to the callback.
            packet.Dispose();
        }
    }

    public void Send(
        bool syn = false, bool ack = false, bool fin = false, bool psh = false, bool rst = false,
        uint? sequence = null, uint? acknowledgment = null,
        byte[]? payload = null, byte[]? options = null, ushort window = 65535,
        int? sourcePort = null)
    {
        payload ??= [];
        options ??= [];
        var source = new IPEndPoint(_clientAddress, sourcePort ?? _clientPort);
        var destination = new IPEndPoint(_serverAddress, _serverPort);
        using var packet = PacketBuilder.BuildTcp(source, destination, options, payload);
        var tcp = packet.ExtractTcp();
        tcp.Synchronize = syn;
        tcp.Acknowledgment = ack;
        tcp.Finish = fin;
        tcp.Push = psh;
        tcp.Reset = rst;
        tcp.SequenceNumber = sequence ?? ClientNext;
        tcp.AcknowledgmentNumber = acknowledgment ?? ServerNext;
        tcp.WindowSize = window;
        packet.UpdateAllChecksums();
        _stack.ProcessIncoming(packet);
    }

    public void SendSyn(uint isn, byte[] options, int? sourcePort = null)
    {
        ClientNext = isn;
        Send(syn: true, sequence: isn, acknowledgment: 0, options: options, sourcePort: sourcePort);
        ClientNext = checked(isn + 1);
    }

    public void SendAck() => Send(ack: true);

    public void SendData(byte[] payload)
    {
        Send(ack: true, psh: true, payload: payload);
        ClientNext = checked(ClientNext + (uint)payload.Length);
    }

    public void SendFin()
    {
        Send(ack: true, fin: true);
        ClientNext = checked(ClientNext + 1);
    }

    public void SendSegment(uint sequence, byte[] payload)
        => Send(ack: true, psh: true, sequence: sequence, payload: payload);

    public async Task<TcpSegment> ReceiveAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        byte[] bytes;
        try {
            bytes = await _outbound.Reader.ReadAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
            throw new TimeoutException($"Timed out after {timeout.TotalMilliseconds:F0} ms waiting for the stack.");
        }

        using var packet = PacketBuilder.Parse(bytes);
        var tcp = packet.ExtractTcp();
        var ipChecksumValid = packet is not IpV4Packet ipv4 || ipv4.IsHeaderChecksumValid();
        var tcpChecksumValid = tcp.IsChecksumValid(packet.SourceAddressSpan, packet.DestinationAddressSpan);
        return new TcpSegment(
            packet.SourceAddress, packet.DestinationAddress,
            tcp.SourcePort, tcp.DestinationPort,
            tcp.SequenceNumber, tcp.AcknowledgmentNumber, tcp.WindowSize,
            tcp.Synchronize, tcp.Acknowledgment, tcp.Finish, tcp.Push, tcp.Reset,
            tcp.Payload.ToArray(), ipChecksumValid, tcpChecksumValid, bytes.Length);
    }

    public void Dispose() => _outbound.Writer.TryComplete();
}
