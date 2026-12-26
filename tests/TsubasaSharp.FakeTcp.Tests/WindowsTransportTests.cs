using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

public sealed class WindowsTransportTests
{
    private sealed record OpenCall(nint Handle, string Filter, short Priority, ulong Flags);
    private sealed record SendCall(nint Handle, byte[] Packet, WinDivertAddress Address);
    private sealed record ReceiveCall(byte[] Packet, WinDivertAddress Address);

    private sealed class RecordingWinDivertApi : IWinDivertApi
    {
        private readonly object _gate = new();
        private readonly Queue<ReceiveCall> _incoming = new();
        private int _lastError;
        private int _nextHandle = 0x100;
        private bool _receiveShutdown;
        private int _receiveFailureError;

        public List<OpenCall> Opens { get; } = [];
        public List<SendCall> Sends { get; } = [];
        public List<nint> Closes { get; } = [];
        public List<int> Shutdowns { get; } = [];
        public int FailOpenAtCall { get; init; } = -1;
        public int OpenFailureError { get; init; }
        public bool FailClose { get; init; }
        public int LastError => Volatile.Read(ref _lastError);

        public void SetReceiveFailure(int error)
        {
            lock (_gate)
            {
                Volatile.Write(ref _receiveFailureError, error);
                Monitor.PulseAll(_gate);
            }
        }

        public void Enqueue(byte[] packet, bool validChecksumFlags = true)
        {
            lock (_gate)
            {
                WinDivertAddress address = default;
                if (validChecksumFlags)
                    address.FlagsAndLayer = WinDivertAddress.IpChecksumBit | WinDivertAddress.TcpChecksumBit;
                _incoming.Enqueue(new ReceiveCall(packet.ToArray(), address));
                Monitor.PulseAll(_gate);
            }
        }

        public void EnqueueIpv6(byte[] packet, bool validChecksumFlags = true)
        {
            lock (_gate)
            {
                WinDivertAddress address = default;
                address.FlagsAndLayer = WinDivertAddress.Ipv6Bit |
                    (validChecksumFlags ? WinDivertAddress.TcpChecksumBit : 0u);
                _incoming.Enqueue(new ReceiveCall(packet.ToArray(), address));
                Monitor.PulseAll(_gate);
            }
        }

        public nint Open(string filter, short priority, ulong flags)
        {
            lock (_gate)
            {
                int index = Opens.Count;
                nint handle = index == FailOpenAtCall ? WinDivertNative.InvalidHandleValue : new nint(_nextHandle++);
                Opens.Add(new OpenCall(handle, filter, priority, flags));
                if (index == FailOpenAtCall)
                {
                    Volatile.Write(ref _lastError, OpenFailureError);
                    return WinDivertNative.InvalidHandleValue;
                }
                return handle;
            }
        }

        public bool Receive(nint handle, Span<byte> packet, out int received, out WinDivertAddress address)
        {
            lock (_gate)
            {
                while (_incoming.Count == 0 && !_receiveShutdown && Volatile.Read(ref _receiveFailureError) == 0)
                    Monitor.Wait(_gate);
                if (Volatile.Read(ref _receiveFailureError) != 0)
                {
                    Volatile.Write(ref _lastError, _receiveFailureError);
                    received = 0;
                    address = default;
                    return false;
                }
                if (_receiveShutdown || _incoming.Count == 0)
                {
                    Volatile.Write(ref _lastError, 232); // ERROR_NO_DATA after receive shutdown.
                    received = 0;
                    address = default;
                    return false;
                }
                ReceiveCall queued = _incoming.Dequeue();
                queued.Packet.CopyTo(packet);
                received = queued.Packet.Length;
                address = queued.Address;
                return true;
            }
        }

        public bool Send(nint handle, ReadOnlySpan<byte> packet, out int sent, ref WinDivertAddress address)
        {
            lock (_gate)
            {
                Sends.Add(new SendCall(handle, packet.ToArray(), address));
                sent = packet.Length;
                return true;
            }
        }

        public bool Shutdown(nint handle, int how)
        {
            lock (_gate)
            {
                Shutdowns.Add(how);
                _receiveShutdown = true;
                Monitor.PulseAll(_gate);
                return true;
            }
        }

        public bool Close(nint handle)
        {
            lock (_gate)
            {
                Closes.Add(handle);
                if (FailClose)
                {
                    Volatile.Write(ref _lastError, 6); // ERROR_INVALID_HANDLE.
                    return false;
                }
                return true;
            }
        }
    }

    [Fact]
    public void Filter_ScopesReceiveToLocalPortAndLeavesOutboundInjectionAlone()
    {
        string wildcard = WinDivertFilter.Build(4433);
        Assert.Equal("ip and tcp and (inbound or loopback) and tcp.DstPort == 4433", wildcard);

        string local = WinDivertFilter.Build(4433, Ipv4Address.Parse("127.0.0.1"));
        Assert.Equal("ip and tcp and (inbound or loopback) and tcp.DstPort == 4433 and ip.DstAddr == 127.0.0.1", local);
        Assert.Throws<ArgumentOutOfRangeException>(() => WinDivertFilter.Build(0));
    }

    [Fact]
    public void Address_Is80BytesAndInjectionMarksOutboundImpostor()
    {
        Assert.Equal(80, Unsafe.SizeOf<WinDivertAddress>());

        WinDivertAddress address = WinDivertAddress.ForOutboundInjection();
        Assert.Equal(0, address.Layer);
        Assert.True(address.IsOutbound);
        Assert.True(address.IsImpostor);
        Assert.False(address.IsLoopback);
        Assert.False(address.IsIpv6);
        Assert.Equal((1u << 17) | (1u << 19), address.FlagsAndLayer);
        Assert.False(address.HasValidIpChecksum);
        Assert.False(address.HasValidTcpChecksum);
    }

    [Fact]
    public void Filter6_ScopesReceiveToLocalPortAndIPv6Address()
    {
        Assert.Equal("ipv6 and tcp and (inbound or loopback) and tcp.DstPort == 4433", WinDivertFilter.Build6(4433));
        Ipv6Address local = Ipv6Address.Parse("2001:db8::1");
        Assert.Equal(
            "ipv6 and tcp and (inbound or loopback) and tcp.DstPort == 4433 and ipv6.DstAddr == 2001:db8::1",
            WinDivertFilter.Build6(4433, local));
        Assert.Throws<ArgumentOutOfRangeException>(() => WinDivertFilter.Build6(0));
    }

    [Fact]
    public void Address6_InjectionMarksIPv6AndTcpChecksumWithoutIPv4HeaderChecksum()
    {
        Assert.Equal(80, Unsafe.SizeOf<WinDivertAddress>());

        WinDivertAddress address = WinDivertAddress.ForOutboundInjection6();
        Assert.Equal(0, address.Layer);
        Assert.True(address.IsOutbound);
        Assert.True(address.IsImpostor);
        Assert.True(address.IsIpv6);
        Assert.False(address.IsLoopback);
        Assert.Equal((1u << 17) | (1u << 19) | (1u << 20) | (1u << 22), address.FlagsAndLayer);
        Assert.False(address.HasValidIpChecksum);
        Assert.True(address.HasValidTcpChecksum);

        // IPv4 injection keeps its original flags.
        Assert.Equal((1u << 17) | (1u << 19), WinDivertAddress.ForOutboundInjection().FlagsAndLayer);
    }

    [Fact]
    public async Task Socket_OpensPrioritySeparatedHandles_ReceivesScopedPackets_AndInjectsOutbound()
    {
        var api = new RecordingWinDivertApi();
        Ipv4Address localAddress = Ipv4Address.Parse("127.0.0.1");
        var received = new TaskCompletionSource<(Ipv4Address Source, ushort Port, byte[] Raw)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new ManualResetEventSlim();
        nint receiveHandle;
        nint sendHandle;
        byte[] goodPacket;
        byte[] outboundPacket;

        using (WindowsRawTcpSocket socket = WindowsRawTcpSocket.Open(api, 4433, localAddress))
        {
            Assert.Collection(api.Opens,
                receive =>
                {
                    Assert.Equal(WinDivertFilter.Build(4433, localAddress), receive.Filter);
                    Assert.Equal(WindowsRawTcpSocket.ReceivePriority, receive.Priority);
                    Assert.Equal(WinDivertNative.FlagReceiveOnly, receive.Flags);
                },
                send =>
                {
                    Assert.Equal("false", send.Filter);
                    Assert.Equal(WindowsRawTcpSocket.SendPriority, send.Priority);
                    Assert.Equal(WinDivertNative.FlagSendOnly, send.Flags);
                });
            Assert.True(api.Opens[1].Priority > api.Opens[0].Priority);
            receiveHandle = api.Opens[0].Handle;
            sendHandle = api.Opens[1].Handle;

            socket.Start((source, sourcePort, raw) =>
            {
                received.TrySetResult((source, sourcePort, raw.ToArray()));
            }, closed.Set);

            byte[] wrongAddress = TestHelpers.BuildPacket(TcpFlags.Ack, 1, 2, srcPort: 40000, dstPort: 4433,
                source: TestHelpers.ClientIp, destination: Ipv4Address.Parse("127.0.0.2"));
            byte[] wrongPort = TestHelpers.BuildPacket(TcpFlags.Ack, 3, 4, srcPort: 40000, dstPort: 4434,
                source: TestHelpers.ClientIp, destination: localAddress);
            goodPacket = TestHelpers.BuildPacket(TcpFlags.Ack | TcpFlags.Psh, 5, 6, "hello"u8, srcPort: 50000, dstPort: 4433,
                source: TestHelpers.ClientIp, destination: localAddress);
            api.Enqueue(wrongAddress);
            api.Enqueue(wrongPort);
            api.Enqueue(goodPacket);

            (Ipv4Address Source, ushort Port, byte[] Raw) packet = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TestHelpers.ClientIp, packet.Source);
            Assert.Equal((ushort)50000, packet.Port);
            Assert.Equal(goodPacket, packet.Raw);

            outboundPacket = TestHelpers.BuildPacket(TcpFlags.Ack, 7, 8, "reply"u8, srcPort: 4433, dstPort: 50000,
                source: localAddress, destination: TestHelpers.ClientIp);
            socket.Send(outboundPacket, TestHelpers.ClientIp);
            SendCall sent = Assert.Single(api.Sends);
            Assert.Equal(sendHandle, sent.Handle);
            Assert.Equal(outboundPacket, sent.Packet);
            Assert.True(sent.Address.IsOutbound);
            Assert.True(sent.Address.IsImpostor);
            Assert.Equal(0, sent.Address.Layer);
            Assert.True(api.Closes.Count == 0);
        }

        Assert.True(closed.IsSet);
        Assert.Equal(new[] { receiveHandle, sendHandle }, api.Closes);
        Assert.Single(api.Shutdowns);
        Assert.Equal(WinDivertNative.ShutdownReceive, api.Shutdowns[0]);
    }

    [Fact]
    public async Task Socket_CompletesMissingChecksumsFlaggedByWinDivert_AndDeliversTheRepairedPacket()
    {
        var api = new RecordingWinDivertApi();
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] packet = TestHelpers.BuildPacket(TcpFlags.Ack | TcpFlags.Psh, 11, 12, "offload"u8,
            srcPort: 50000, dstPort: 4433, source: Ipv4Address.Parse("10.0.0.2"), destination: Ipv4Address.Parse("10.0.0.3"));
        byte[] offloaded = packet.ToArray();
        offloaded[10] = 0;
        offloaded[11] = 0;
        offloaded[20 + 16] = 0;
        offloaded[20 + 17] = 0;

        using (WindowsRawTcpSocket socket = WindowsRawTcpSocket.Open(api, 4433))
        {
            socket.Start((_, _, raw) => received.TrySetResult(raw.ToArray()), () => { });
            api.Enqueue(offloaded, validChecksumFlags: false);
            byte[] delivered = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(Ipv4Tcp.TryParse(delivered, out _, out FakeTcpParseError error), error.ToString());
            Assert.Equal(packet, delivered);
        }
    }

    [Fact]
    public async Task Socket_RepairsMissingChecksumsEvenWhenWinDivertFlagsClaimTheyAreValid()
    {
        var api = new RecordingWinDivertApi();
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] packet = TestHelpers.BuildPacket(TcpFlags.Ack | TcpFlags.Psh, 21, 22, "loopback-offload"u8,
            srcPort: 50000, dstPort: 4433, source: Ipv4Address.Parse("127.0.0.1"), destination: Ipv4Address.Parse("127.0.0.1"));
        byte[] offloaded = packet.ToArray();
        offloaded[10] = 0;
        offloaded[11] = 0;
        offloaded[20 + 16] = 0;
        offloaded[20 + 17] = 0;

        using (WindowsRawTcpSocket socket = WindowsRawTcpSocket.Open(api, 4433))
        {
            socket.Start((_, _, raw) => received.TrySetResult(raw.ToArray()), () => { });
            api.Enqueue(offloaded, validChecksumFlags: true);
            byte[] delivered = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(Ipv4Tcp.TryParse(delivered, out _, out FakeTcpParseError error), error.ToString());
            Assert.Equal(packet, delivered);
        }
    }

    [Fact]
    public async Task Socket6_OpensIPv6Handles_ReceivesScopedPackets_AndInjectsWithIPv6Flags()
    {
        var api = new RecordingWinDivertApi();
        Ipv6Address localAddress = Ipv6Address.Parse("2001:db8::3");
        Ipv6Address remoteAddress = Ipv6Address.Parse("2001:db8::2");
        var received = new TaskCompletionSource<(Ipv6Address Source, ushort Port, byte[] Raw)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new ManualResetEventSlim();
        nint receiveHandle;
        nint sendHandle;
        byte[] outboundPacket;

        using (WindowsRawTcpSocket socket = WindowsRawTcpSocket.Open6(api, 4433, localAddress))
        {
            IRawTcpSocket6 socket6 = socket;
            Assert.Collection(api.Opens,
                receive =>
                {
                    Assert.Equal(WinDivertFilter.Build6(4433, localAddress), receive.Filter);
                    Assert.Equal(WindowsRawTcpSocket.ReceivePriority, receive.Priority);
                    Assert.Equal(WinDivertNative.FlagReceiveOnly, receive.Flags);
                },
                send =>
                {
                    Assert.Equal("false", send.Filter);
                    Assert.Equal(WindowsRawTcpSocket.SendPriority, send.Priority);
                    Assert.Equal(WinDivertNative.FlagSendOnly, send.Flags);
                });
            Assert.True(api.Opens[1].Priority > api.Opens[0].Priority);
            receiveHandle = api.Opens[0].Handle;
            sendHandle = api.Opens[1].Handle;

            // The IPv4 entry points refuse an IPv6 socket without consuming its start slot.
            Assert.Throws<InvalidOperationException>(() => socket.Start((_, _, _) => { }, closed.Set));
            socket6.Start((source, sourcePort, raw) => received.TrySetResult((source, sourcePort, raw.ToArray())), closed.Set);

            byte[] wrongAddress = TestHelpers.BuildIpv6Packet(TcpFlags.Ack, 1, 2, srcPort: 40000, dstPort: 4433,
                source: remoteAddress, destination: Ipv6Address.Parse("2001:db8::4"));
            byte[] wrongPort = TestHelpers.BuildIpv6Packet(TcpFlags.Ack, 3, 4, srcPort: 40000, dstPort: 4434,
                source: remoteAddress, destination: localAddress);
            byte[] wrongFamily = TestHelpers.BuildPacket(TcpFlags.Ack, 3, 4, srcPort: 40000, dstPort: 4433,
                source: TestHelpers.ClientIp, destination: Ipv4Address.Parse("127.0.0.1"));
            byte[] goodPacket = TestHelpers.BuildIpv6Packet(TcpFlags.Ack | TcpFlags.Psh, 5, 6, "hello-ipv6"u8,
                srcPort: 50000, dstPort: 4433, source: remoteAddress, destination: localAddress);
            api.EnqueueIpv6(wrongAddress);
            api.EnqueueIpv6(wrongPort);
            api.Enqueue(wrongFamily, validChecksumFlags: false);
            api.EnqueueIpv6(goodPacket);

            (Ipv6Address Source, ushort Port, byte[] Raw) packet = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(remoteAddress, packet.Source);
            Assert.Equal((ushort)50000, packet.Port);
            Assert.Equal(goodPacket, packet.Raw);

            outboundPacket = TestHelpers.BuildIpv6Packet(TcpFlags.Ack, 7, 8, "reply-ipv6"u8,
                srcPort: 4433, dstPort: 50000, source: localAddress, destination: remoteAddress);
            Assert.Throws<InvalidOperationException>(() => socket.Send(outboundPacket, TestHelpers.ClientIp));
            socket6.Send(outboundPacket, remoteAddress);
            SendCall sent = Assert.Single(api.Sends);
            Assert.Equal(sendHandle, sent.Handle);
            Assert.Equal(outboundPacket, sent.Packet);
            Assert.True(sent.Address.IsOutbound);
            Assert.True(sent.Address.IsImpostor);
            Assert.True(sent.Address.IsIpv6);
            Assert.True(sent.Address.HasValidTcpChecksum);
            Assert.False(sent.Address.HasValidIpChecksum);
            Assert.Equal(0, sent.Address.Layer);
            Assert.Equal(WinDivertAddress.ForOutboundInjection6().FlagsAndLayer, sent.Address.FlagsAndLayer);
            Assert.True(api.Closes.Count == 0);
        }

        Assert.True(closed.IsSet);
        Assert.Equal(new[] { receiveHandle, sendHandle }, api.Closes);
        Assert.Single(api.Shutdowns);
        Assert.Equal(WinDivertNative.ShutdownReceive, api.Shutdowns[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Socket6_RepairsMissingTcpChecksumsAndDeliversTheRepairedPacket(bool flagsClaimValid)
    {
        var api = new RecordingWinDivertApi();
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] packet = TestHelpers.BuildIpv6Packet(TcpFlags.Ack | TcpFlags.Psh, 11, 12, "offload-ipv6"u8,
            srcPort: 50000, dstPort: 4433, source: Ipv6Address.Parse("2001:db8::2"), destination: Ipv6Address.Parse("2001:db8::3"));
        byte[] offloaded = packet.ToArray();
        offloaded[40 + 16] = 0; // IPv6 has no header checksum; only the TCP checksum is offloaded.
        offloaded[40 + 17] = 0;

        using (WindowsRawTcpSocket socket = WindowsRawTcpSocket.Open6(api, 4433))
        {
            ((IRawTcpSocket6)socket).Start((_, _, raw) => received.TrySetResult(raw.ToArray()), () => { });
            api.EnqueueIpv6(offloaded, validChecksumFlags: flagsClaimValid);
            byte[] delivered = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(Ipv6Tcp.TryParse(delivered, out ParsedIpv6TcpPacket _, out FakeTcpParseError error), error.ToString());
            Assert.Equal(packet, delivered);
        }
    }

    [Fact]
    public async Task Socket6_ReceivesLargestStandardIPv6Packet_AndRepairsItsChecksum()
    {
        var api = new RecordingWinDivertApi();
        Ipv6Address source = Ipv6Address.Parse("2001:db8::2");
        Ipv6Address destination = Ipv6Address.Parse("2001:db8::3");
        byte[] packet = new byte[Ipv6Tcp.Ipv6HeaderLength + ushort.MaxValue];
        packet[0] = 0x60;
        packet[6] = 6;
        packet[7] = 64;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4, 2), ushort.MaxValue);
        source.WriteTo(packet.AsSpan(8, 16));
        destination.WriteTo(packet.AsSpan(24, 16));
        Span<byte> tcp = packet.AsSpan(Ipv6Tcp.Ipv6HeaderLength);
        BinaryPrimitives.WriteUInt16BigEndian(tcp[0..2], 50000);
        BinaryPrimitives.WriteUInt16BigEndian(tcp[2..4], 4433);
        tcp[12] = 0x50;
        tcp[13] = (byte)(TcpFlags.Ack | TcpFlags.Psh);
        for (int i = Ipv6Tcp.TcpHeaderLength; i < tcp.Length; i++)
            tcp[i] = (byte)(i * 31 + 7);
        BinaryPrimitives.WriteUInt16BigEndian(tcp[16..18], Ipv6Tcp.TcpChecksum(source, destination, tcp));
        Assert.True(Ipv6Tcp.TryParse(packet, out ParsedIpv6TcpPacket parsed, out FakeTcpParseError parseError), parseError.ToString());
        Assert.Equal(ushort.MaxValue - Ipv6Tcp.TcpHeaderLength, parsed.Payload.Length);

        byte[] offloaded = (byte[])packet.Clone();
        offloaded[Ipv6Tcp.Ipv6HeaderLength + 16] = 0;
        offloaded[Ipv6Tcp.Ipv6HeaderLength + 17] = 0;
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (WindowsRawTcpSocket socket = WindowsRawTcpSocket.Open6(api, 4433, destination))
        {
            ((IRawTcpSocket6)socket).Start((_, _, raw) => received.TrySetResult(raw.ToArray()), () => { });
            api.EnqueueIpv6(offloaded, validChecksumFlags: false);
            byte[] delivered = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(packet, delivered);
            Assert.Equal(65575, delivered.Length);
        }
    }

    [Fact]
    public void Socket6_RejectsMalformedSendLengthsAndWrongVersion()
    {
        var api = new RecordingWinDivertApi();
        Ipv6Address destination = Ipv6Address.Parse("2001:db8::2");
        using WindowsRawTcpSocket socket = WindowsRawTcpSocket.Open6(api, 4433);
        Assert.Throws<ArgumentOutOfRangeException>(() => ((IRawTcpSocket6)socket).Send(new byte[59], destination));
        Assert.Throws<ArgumentException>(() => ((IRawTcpSocket6)socket).Send(new byte[60], destination));
        Assert.Throws<ArgumentException>(() => ((IRawTcpSocket6)socket).Send(new byte[] { 0x40 }.Concat(new byte[59]).ToArray(), destination));
        Assert.Empty(api.Sends);
    }

    [Fact]
    public void Open_WhenSendHandleFails_ClosesReceiveHandleAndExplainsAdministratorRequirement()
    {
        var api = new RecordingWinDivertApi { FailOpenAtCall = 1, OpenFailureError = 5 };

        IOException error = Assert.Throws<IOException>(() =>
        {
            _ = WindowsRawTcpSocket.Open(api, 4433);
        });

        Assert.Contains("WinDivertOpen", error.Message);
        Assert.Contains("access denied", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Administrator", error.Message);
        Assert.Contains("WinDivert.dll", error.Message);
        Assert.Contains("WinDivert64.sys", error.Message);
        Assert.Equal(2, api.Opens.Count);
        Assert.Equal(new[] { api.Opens[0].Handle }, api.Closes);
    }

    [Fact]
    public void ReceiveFailure_SetsReceiveError_ClosesBothHandles_AndSignalsClosed()
    {
        var api = new RecordingWinDivertApi();
        api.SetReceiveFailure(5);
        using var closed = new ManualResetEventSlim();
        WindowsRawTcpSocket socket = WindowsRawTcpSocket.Open(api, 4433);
        socket.Start((_, _, _) => { }, closed.Set);

        Assert.True(closed.Wait(TimeSpan.FromSeconds(5)));
        IOException error = Assert.IsType<IOException>(socket.ReceiveError);
        Assert.Contains("WinDivertRecv", error.Message);
        Assert.Contains("5", error.Message);
        Assert.True(socket.IsClosed);
        Assert.Equal(2, api.Closes.Count);
        Assert.Null(socket.CleanupError);

        socket.Dispose();
        Assert.Equal(2, api.Closes.Count);
    }

    [Fact]
    public void CleanupFailure_IsExposedAfterClose()
    {
        var api = new RecordingWinDivertApi { FailClose = true };
        WindowsRawTcpSocket socket = WindowsRawTcpSocket.Open(api, 4433);
        socket.Dispose();

        IOException error = Assert.IsType<IOException>(socket.CleanupError);
        Assert.Contains("WinDivertClose", error.Message);
        Assert.Equal(2, api.Closes.Count);
    }

    [Fact]
    public async Task Socket_RealWinDivert_DeliversLoopbackResetFromAnotherRawEndpoint()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;
        if (!FakeTcpCapabilities.Probe().Supported)
            return;

        static int ReserveLoopbackPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        int senderPort = ReserveLoopbackPort();
        int receiverPort = ReserveLoopbackPort();
        while (receiverPort == senderPort)
            receiverPort = ReserveLoopbackPort();
        Ipv4Address loopback = Ipv4Address.Parse("127.0.0.1");
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        using WindowsRawTcpSocket receiver = WindowsRawTcpSocket.Open((ushort)receiverPort, loopback);
        receiver.Start((_, _, raw) => received.TrySetResult(raw.ToArray()), () => { });
        using WindowsRawTcpSocket sender = WindowsRawTcpSocket.Open((ushort)senderPort, loopback);
        byte[] reset = TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, 13, 0, srcPort: (ushort)senderPort,
            dstPort: (ushort)receiverPort, source: loopback, destination: loopback);
        sender.Send(reset, loopback);

        byte[] delivered = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Ipv4Tcp.TryParse(delivered, out ParsedTcpPacket parsed, out FakeTcpParseError error), error.ToString());
        Assert.Equal((TcpFlags.Rst | TcpFlags.Ack), parsed.Flags);
        Assert.Equal((ushort)senderPort, parsed.SourcePort);
        Assert.Equal((ushort)receiverPort, parsed.DestinationPort);
    }

    [Fact]
    public void CapabilityProbe_WindowsX64Failure_ReportsWinDivertReason()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        FakeTcpCapability capability = FakeTcpCapabilities.Probe();
        if (capability.Supported)
            return;

        Assert.Contains("WinDivert", capability.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Socket6_RealWinDivert_DeliversLoopbackResetFromAnotherRawEndpoint()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;
        if (!FakeTcpCapabilities.Probe(AddressFamily.InterNetworkV6).Supported)
            return;

        static int ReserveLoopbackPort6()
        {
            var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        int senderPort = ReserveLoopbackPort6();
        int receiverPort = ReserveLoopbackPort6();
        while (receiverPort == senderPort)
            receiverPort = ReserveLoopbackPort6();
        Ipv6Address loopback = Ipv6Address.FromIPAddress(IPAddress.IPv6Loopback);
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        using WindowsRawTcpSocket receiver = WindowsRawTcpSocket.Open6((ushort)receiverPort, loopback);
        ((IRawTcpSocket6)receiver).Start((_, _, raw) => received.TrySetResult(raw.ToArray()), () => { });
        using WindowsRawTcpSocket sender = WindowsRawTcpSocket.Open6((ushort)senderPort, loopback);
        byte[] reset = TestHelpers.BuildIpv6Packet(TcpFlags.Rst | TcpFlags.Ack, 13, 0, srcPort: (ushort)senderPort,
            dstPort: (ushort)receiverPort, source: loopback, destination: loopback);
        ((IRawTcpSocket6)sender).Send(reset, loopback);

        byte[] delivered = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Ipv6Tcp.TryParse(delivered, out ParsedIpv6TcpPacket parsed, out FakeTcpParseError error), error.ToString());
        Assert.Equal(TcpFlags.Rst | TcpFlags.Ack, parsed.Flags);
        Assert.Equal((ushort)senderPort, parsed.SourcePort);
        Assert.Equal((ushort)receiverPort, parsed.DestinationPort);
        Assert.Equal(loopback, parsed.SourceAddress);
        Assert.Equal(loopback, parsed.DestinationAddress);
    }

    [Fact]
    public void CapabilityProbe_Ipv6_WindowsX64Failure_ReportsAddressFamilyAndWinDivertReason()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return;

        FakeTcpCapability capability = FakeTcpCapabilities.Probe(AddressFamily.InterNetworkV6);
        Assert.Equal(AddressFamily.InterNetworkV6, capability.AddressFamily);
        if (capability.Supported)
            return;

        Assert.Contains("WinDivert", capability.Detail, StringComparison.OrdinalIgnoreCase);
    }
}
