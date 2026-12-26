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
}
