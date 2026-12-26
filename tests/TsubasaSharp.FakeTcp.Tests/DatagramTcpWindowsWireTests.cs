using System.Net;
using System.Net.Sockets;
using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

/// <summary>
/// Drives the Windows raw/WinDivert transport through its mock seam (no driver or elevation
/// needed) together with the new unreliable datagram client. Inbound SYN-ACK/data packets are
/// queued the way WinDivert loopback offload delivers them: checksum fields zeroed while the
/// address flags claim valid checksums, so the raw socket's existing repair must make them
/// parseable before the datagram endpoint sees them.
/// </summary>
public sealed class DatagramTcpWindowsWireTests
{
    private sealed class MockWinDivertApi : IWinDivertApi
    {
        private readonly object _gate = new();
        private readonly Queue<(byte[] Packet, WinDivertAddress Address)> _incoming = new();
        private int _nextHandle = 0x100;
        private bool _shutdown;
        private int _lastError;

        public List<(byte[] Packet, WinDivertAddress Address)> Sends { get; } = new();
        public List<nint> Closes { get; } = new();
        public List<int> Shutdowns { get; } = new();
        public Action<byte[]>? OnSend { get; set; }
        public int LastError => Volatile.Read(ref _lastError);

        public nint Open(string filter, short priority, ulong flags)
        {
            lock (_gate)
                return new nint(_nextHandle++);
        }

        public bool Receive(nint handle, Span<byte> packet, out int received, out WinDivertAddress address)
        {
            lock (_gate)
            {
                while (_incoming.Count == 0 && !_shutdown)
                    Monitor.Wait(_gate);
                if (_incoming.Count == 0)
                {
                    Volatile.Write(ref _lastError, 232); // ERROR_NO_DATA
                    received = 0;
                    address = default;
                    return false;
                }
                (byte[] queued, WinDivertAddress queuedAddress) = _incoming.Dequeue();
                queued.CopyTo(packet);
                received = queued.Length;
                address = queuedAddress;
                return true;
            }
        }

        public bool Send(nint handle, ReadOnlySpan<byte> packet, out int sent, ref WinDivertAddress address)
        {
            byte[] copy = packet.ToArray();
            lock (_gate)
                Sends.Add((copy, address));
            sent = packet.Length;
            OnSend?.Invoke(copy);
            return true;
        }

        public bool Shutdown(nint handle, int how)
        {
            lock (_gate)
            {
                Shutdowns.Add(how);
                _shutdown = true;
                Monitor.PulseAll(_gate);
            }
            return true;
        }

        public bool Close(nint handle)
        {
            lock (_gate)
                Closes.Add(handle);
            return true;
        }

        public void Enqueue(byte[] packet, bool validChecksumFlags)
        {
            WinDivertAddress address = default;
            if (validChecksumFlags)
                address.FlagsAndLayer = WinDivertAddress.IpChecksumBit | WinDivertAddress.TcpChecksumBit;
            lock (_gate)
            {
                _incoming.Enqueue((packet.ToArray(), address));
                Monitor.PulseAll(_gate);
            }
        }

        public void EnqueueIpv6(byte[] packet, bool validChecksumFlags)
        {
            WinDivertAddress address = default;
            address.FlagsAndLayer = WinDivertAddress.Ipv6Bit |
                (validChecksumFlags ? WinDivertAddress.TcpChecksumBit : 0u);
            lock (_gate)
            {
                _incoming.Enqueue((packet.ToArray(), address));
                Monitor.PulseAll(_gate);
            }
        }

        public List<(byte[] Packet, WinDivertAddress Address)> SentSnapshot()
        {
            lock (_gate)
                return new List<(byte[] Packet, WinDivertAddress Address)>(Sends);
        }
    }

    private static byte[] ZeroChecksums(byte[] packet)
    {
        byte[] damaged = packet.ToArray();
        damaged[10] = 0;
        damaged[11] = 0;
        damaged[20 + 16] = 0;
        damaged[20 + 17] = 0;
        return damaged;
    }

    private static byte[] ZeroIpv6Checksums(byte[] packet)
    {
        byte[] damaged = packet.ToArray();
        // IPv6 has no header checksum; only the TCP checksum is offloaded/zeroed.
        damaged[40 + 16] = 0;
        damaged[40 + 17] = 0;
        return damaged;
    }

    private static ParsedIpv6TcpPacket Parse6(byte[] packet)
    {
        Assert.True(Ipv6Tcp.TryParse(packet, out ParsedIpv6TcpPacket parsed, out FakeTcpParseError error), error.ToString());
        return parsed;
    }

    [Fact]
    public async Task Dial_OverWindowsRawMock_RepairsInboundChecksums_Handshakes_RoundTrips_AndResets()
    {
        MockWinDivertApi api = new();
        DatagramTcpEndpoint server = new(
            TestHelpers.ServerIp,
            DatagramTcpTestKit.ServerPort,
            TestHelpers.ClientIp,
            DatagramTcpTestKit.ClientPort,
            DatagramTcpTestKit.ServerIsn,
            isServer: true);
        List<byte[]> datagramsAtServer = new();
        api.OnSend = packet =>
        {
            server.OnPacket(packet, out byte[]? reply, out byte[]? datagram);
            if (datagram is not null)
            {
                lock (datagramsAtServer)
                    datagramsAtServer.Add(datagram);
            }
            if (reply is not null)
                api.Enqueue(ZeroChecksums(reply), validChecksumFlags: true);
        };

        DatagramTcpConnectionOptions options = new()
        {
            LocalAddress = TestHelpers.ClientIp,
            LocalPort = DatagramTcpTestKit.ClientPort,
            HandshakeRetryInterval = TimeSpan.FromMilliseconds(50),
            SocketFactory = (port, address) => WindowsRawTcpSocket.Open(api, port, address),
        };
        Task<DatagramTcpConnection> dialing = Task.Run(() => DatagramTcpConnection.Dial(
            new Ipv4EndPoint(TestHelpers.ServerIp, DatagramTcpTestKit.ServerPort),
            TimeSpan.FromSeconds(5),
            DatagramTcpTestKit.ClientIsn,
            options));
        using DatagramTcpConnection connection = await dialing.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(connection.IsEstablished);
        Assert.True(server.Established);
        Assert.Equal(0, connection.Statistics.HandshakeRetransmissions);

        // SYN (sent) + ACK (only emitted after the inbound SYN-ACK was checksum-repaired and parsed).
        List<(byte[] Packet, WinDivertAddress Address)> sent = api.SentSnapshot();
        Assert.Equal(2, sent.Count);
        ParsedTcpPacket syn = DatagramTcpTestKit.Parse(sent[0].Packet);
        Assert.Equal(TcpFlags.Syn, syn.Flags);
        Assert.Equal(DatagramTcpTestKit.ClientIsn, syn.SequenceNumber);
        Assert.Equal(TestHelpers.ServerIp, syn.DestinationAddress);
        Assert.Equal((ushort)DatagramTcpTestKit.ServerPort, syn.DestinationPort);
        Assert.True(sent[0].Address.IsOutbound);
        Assert.True(sent[0].Address.IsImpostor);
        Assert.Equal(0, sent[0].Address.Layer);
        ParsedTcpPacket ack = DatagramTcpTestKit.Parse(sent[1].Packet);
        Assert.Equal(TcpFlags.Ack, ack.Flags);
        Assert.Equal(unchecked(DatagramTcpTestKit.ClientIsn + 1), ack.SequenceNumber);
        Assert.Equal(unchecked(DatagramTcpTestKit.ServerIsn + 1), ack.AcknowledgmentNumber);
        Assert.Equal(TestHelpers.ServerIp, ack.DestinationAddress);

        // One datagram = one PSH+ACK injection through the WinDivert send handle.
        byte[] payload = "windows-mock-datagram"u8.ToArray();
        Assert.Equal(payload.Length, connection.Send(payload));
        List<byte[]> receivedAtServer;
        lock (datagramsAtServer)
            receivedAtServer = new List<byte[]>(datagramsAtServer);
        Assert.Equal(payload, Assert.Single(receivedAtServer));
        Assert.Equal(unchecked(DatagramTcpTestKit.ClientIsn + 1 + (uint)payload.Length), server.ReceiveSequence);
        sent = api.SentSnapshot();
        Assert.Equal(3, sent.Count);
        ParsedTcpPacket data = DatagramTcpTestKit.Parse(sent[2].Packet);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, data.Flags);
        Assert.Equal(unchecked(DatagramTcpTestKit.ClientIsn + 1), data.SequenceNumber);
        Assert.Equal(payload, data.Payload.ToArray());

        // A server datagram injected with zeroed checksums is repaired by the Windows raw socket.
        byte[] echo = "repaired-echo"u8.ToArray();
        Assert.True(server.TrySend(echo, out byte[]? echoPacket));
        ParsedTcpPacket serverData = DatagramTcpTestKit.Parse(echoPacket!);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, serverData.Flags);
        Assert.Equal(echo, serverData.Payload.ToArray());
        api.Enqueue(ZeroChecksums(echoPacket!), validChecksumFlags: true);
        byte[] delivered = await connection.ReceiveAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(echo, delivered);
        Assert.Equal(unchecked(DatagramTcpTestKit.ServerIsn + 1 + (uint)echo.Length), connection.ReceiveSequence);

        // Close injects an RST+ACK through the same send handle, then shuts down and closes both handles.
        connection.Close();
        Assert.True(server.ClosedByReset);
        sent = api.SentSnapshot();
        Assert.Equal(4, sent.Count);
        ParsedTcpPacket reset = DatagramTcpTestKit.Parse(sent[^1].Packet);
        Assert.Equal(TcpFlags.Rst | TcpFlags.Ack, reset.Flags);
        Assert.Equal(unchecked(DatagramTcpTestKit.ClientIsn + 1 + (uint)payload.Length), reset.SequenceNumber);
        Assert.Equal(unchecked(DatagramTcpTestKit.ServerIsn + 1 + (uint)echo.Length), reset.AcknowledgmentNumber);
        Assert.Single(api.Shutdowns);
        Assert.Equal(2, api.Closes.Count);
        connection.Dispose(); // idempotent after Close: no extra RST or handle churn
        Assert.Equal(4, api.SentSnapshot().Count);
        Assert.Equal(2, api.Closes.Count);
    }

    [Fact]
    public async Task Dial6_OverWindowsRawMock_RepairsInboundChecksums_Handshakes_RoundTrips_AndResets()
    {
        MockWinDivertApi api = new();
        DatagramTcpEndpoint server = new(
            TestHelpers.ServerIp6,
            DatagramTcpTestKit.ServerPort,
            TestHelpers.ClientIp6,
            DatagramTcpTestKit.ClientPort,
            DatagramTcpTestKit.ServerIsn,
            isServer: true);
        List<byte[]> datagramsAtServer = new();
        api.OnSend = packet =>
        {
            server.OnPacket(packet, out byte[]? reply, out byte[]? datagram);
            if (datagram is not null)
            {
                lock (datagramsAtServer)
                    datagramsAtServer.Add(datagram);
            }
            if (reply is not null)
                api.EnqueueIpv6(ZeroIpv6Checksums(reply), validChecksumFlags: true);
        };

        DatagramTcpConnectionOptions options = new()
        {
            LocalIPAddress = TestHelpers.ClientIp6.ToIPAddress(),
            LocalPort = DatagramTcpTestKit.ClientPort,
            HandshakeRetryInterval = TimeSpan.FromMilliseconds(50),
            SocketFactory6 = (port, address) => WindowsRawTcpSocket.Open6(api, port, address),
        };
        Task<DatagramTcpConnection> dialing = Task.Run(() => DatagramTcpConnection.Dial(
            new Ipv6EndPoint(TestHelpers.ServerIp6, DatagramTcpTestKit.ServerPort),
            TimeSpan.FromSeconds(5),
            DatagramTcpTestKit.ClientIsn,
            options));
        using DatagramTcpConnection connection = await dialing.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(connection.IsEstablished);
        Assert.True(server.Established);
        Assert.Equal(0, connection.Statistics.HandshakeRetransmissions);
        Assert.Equal(new Ipv6EndPoint(TestHelpers.ClientIp6, DatagramTcpTestKit.ClientPort), connection.LocalIpv6EndPoint);
        Assert.Equal(new Ipv6EndPoint(TestHelpers.ServerIp6, DatagramTcpTestKit.ServerPort), connection.RemoteIpv6EndPoint);

        // SYN (sent) + ACK (only emitted after the inbound SYN-ACK was checksum-repaired and parsed).
        List<(byte[] Packet, WinDivertAddress Address)> sent = api.SentSnapshot();
        Assert.Equal(2, sent.Count);
        ParsedIpv6TcpPacket syn = Parse6(sent[0].Packet);
        Assert.Equal(TcpFlags.Syn, syn.Flags);
        Assert.Equal(DatagramTcpTestKit.ClientIsn, syn.SequenceNumber);
        Assert.Equal(TestHelpers.ClientIp6, syn.SourceAddress);
        Assert.Equal(TestHelpers.ServerIp6, syn.DestinationAddress);
        Assert.Equal((ushort)DatagramTcpTestKit.ServerPort, syn.DestinationPort);
        Assert.True(sent[0].Address.IsOutbound);
        Assert.True(sent[0].Address.IsImpostor);
        Assert.True(sent[0].Address.IsIpv6);
        Assert.True(sent[0].Address.HasValidTcpChecksum);
        Assert.False(sent[0].Address.HasValidIpChecksum);
        Assert.Equal(0, sent[0].Address.Layer);
        ParsedIpv6TcpPacket ack = Parse6(sent[1].Packet);
        Assert.Equal(TcpFlags.Ack, ack.Flags);
        Assert.Equal(unchecked(DatagramTcpTestKit.ClientIsn + 1), ack.SequenceNumber);
        Assert.Equal(unchecked(DatagramTcpTestKit.ServerIsn + 1), ack.AcknowledgmentNumber);
        Assert.Equal(TestHelpers.ClientIp6, ack.SourceAddress);
        Assert.Equal(TestHelpers.ServerIp6, ack.DestinationAddress);

        // One datagram = one PSH+ACK injection through the WinDivert send handle.
        byte[] payload = "windows-ipv6-mock-datagram"u8.ToArray();
        Assert.Equal(payload.Length, connection.Send(payload));
        List<byte[]> receivedAtServer;
        lock (datagramsAtServer)
            receivedAtServer = new List<byte[]>(datagramsAtServer);
        Assert.Equal(payload, Assert.Single(receivedAtServer));
        Assert.Equal(unchecked(DatagramTcpTestKit.ClientIsn + 1 + (uint)payload.Length), server.ReceiveSequence);
        sent = api.SentSnapshot();
        Assert.Equal(3, sent.Count);
        ParsedIpv6TcpPacket data = Parse6(sent[2].Packet);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, data.Flags);
        Assert.Equal(unchecked(DatagramTcpTestKit.ClientIsn + 1), data.SequenceNumber);
        Assert.Equal(payload, data.Payload.ToArray());
        Assert.Equal(TestHelpers.ClientIp6, data.SourceAddress);
        Assert.Equal(TestHelpers.ServerIp6, data.DestinationAddress);

        // A server datagram injected with its TCP checksum zeroed is repaired by the IPv6 raw socket.
        byte[] echo = "repaired-ipv6-echo"u8.ToArray();
        Assert.True(server.TrySend(echo, out byte[]? echoPacket));
        ParsedIpv6TcpPacket serverData = Parse6(echoPacket!);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, serverData.Flags);
        Assert.Equal(echo, serverData.Payload.ToArray());
        Assert.Equal(TestHelpers.ServerIp6, serverData.SourceAddress);
        Assert.Equal(TestHelpers.ClientIp6, serverData.DestinationAddress);
        api.EnqueueIpv6(ZeroIpv6Checksums(echoPacket!), validChecksumFlags: true);
        byte[] delivered = await connection.ReceiveAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(echo, delivered);
        Assert.Equal(unchecked(DatagramTcpTestKit.ServerIsn + 1 + (uint)echo.Length), connection.ReceiveSequence);

        // Close injects an RST+ACK through the same IPv6 send handle, then shuts down and closes both handles.
        connection.Close();
        Assert.True(server.ClosedByReset);
        sent = api.SentSnapshot();
        Assert.Equal(4, sent.Count);
        Assert.All(sent, call =>
        {
            Assert.True(call.Address.IsOutbound);
            Assert.True(call.Address.IsImpostor);
            Assert.True(call.Address.IsIpv6);
            Assert.True(call.Address.HasValidTcpChecksum);
            Assert.False(call.Address.HasValidIpChecksum);
        });
        ParsedIpv6TcpPacket reset = Parse6(sent[^1].Packet);
        Assert.Equal(TcpFlags.Rst | TcpFlags.Ack, reset.Flags);
        Assert.Equal(unchecked(DatagramTcpTestKit.ClientIsn + 1 + (uint)payload.Length), reset.SequenceNumber);
        Assert.Equal(unchecked(DatagramTcpTestKit.ServerIsn + 1 + (uint)echo.Length), reset.AcknowledgmentNumber);
        Assert.Single(api.Shutdowns);
        Assert.Equal(2, api.Closes.Count);
        connection.Dispose(); // idempotent after Close: no extra RST or handle churn
        Assert.Equal(4, api.SentSnapshot().Count);
        Assert.Equal(2, api.Closes.Count);
    }
}
