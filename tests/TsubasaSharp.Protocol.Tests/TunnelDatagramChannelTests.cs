using System.Collections.Concurrent;
using System.Diagnostics;
using TsubasaSharp.Crypto;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Protocol;
using Xunit;

namespace TsubasaSharp.Protocol.Tests;

public sealed class TunnelDatagramChannelTests
{
    private const int MaximumPacket = 65575;

    private static (Session Client, Session Server) NewSessions()
    {
        byte[] c2s = new byte[32];
        byte[] s2c = new byte[32];
        Array.Fill(c2s, (byte)0x41);
        Array.Fill(s2c, (byte)0x73);
        return (
            Session.CreateFromKeys(0x91A2B3C4, initiator: true, 2, 0, 0, c2s, s2c),
            Session.CreateFromKeys(0x91A2B3C4, initiator: false, 2, 0, 0, c2s, s2c));
    }

    private static byte[] Payload(int id, int length = 64)
    {
        byte[] data = new byte[length];
        data[0] = (byte)id;
        for (int i = 1; i < length; i++) data[i] = (byte)(i * 13 + id * 7);
        return data;
    }

    private static byte[] Pattern(int length, byte seed = 0x5A)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++) data[i] = (byte)(i * 37 + seed);
        return data;
    }

    private static async Task UntilAsync(Func<bool> condition, string what, int timeoutMs = 15000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Timed out waiting for " + what);
            await Task.Delay(5);
        }
    }

    private static byte[][] SortById(byte[][] messages) => messages.OrderBy(m => m[0]).ToArray();

    private sealed class RailHarness : IAsyncDisposable
    {
        private readonly Session _clientSession;
        private readonly Session _serverSession;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentQueue<byte[]> _clientToServer = new();
        private readonly ConcurrentQueue<byte[]> _serverToClient = new();
        private readonly long[] _counts = new long[128];
        private readonly Task _pump;
        private long _c2sFrames;
        private long _s2cFrames;
        private long _c2sDropped;
        private long _s2cDropped;
        private int _probeReplyOrdinal;

        public RailHarness(TunnelDatagramRailOptions clientOptions, TunnelDatagramRailOptions serverOptions)
        {
            (_clientSession, _serverSession) = NewSessions();
            ClientChannel = TunnelDatagramChannel.Create(_clientSession, _clientToServer.Enqueue, clientOptions, "client");
            ServerChannel = TunnelDatagramChannel.Create(_serverSession, _serverToClient.Enqueue, serverOptions, "server");
            ClientChannel.Start(_cts.Token);
            ServerChannel.Start(_cts.Token);
            _pump = Task.Run(PumpAsync);
        }

        public TunnelDatagramChannel ClientChannel { get; }
        public TunnelDatagramChannel ServerChannel { get; }
        public Func<byte[], TunnelFrame?, bool>? DropClientToServer { get; set; }
        public Func<byte[], TunnelFrame?, bool>? DropServerToClient { get; set; }
        public bool DeferClientToServer { get; set; }
        public ConcurrentQueue<byte[]> DeferredClientToServer { get; } = new();
        public long ClientToServerFrames => Interlocked.Read(ref _c2sFrames);
        public long ServerToClientFrames => Interlocked.Read(ref _s2cFrames);
        public long ClientToServerDropped => Interlocked.Read(ref _c2sDropped);
        public long ServerToClientDropped => Interlocked.Read(ref _s2cDropped);

        public long Seen(bool clientToServer, TunnelFrameType type) =>
            Interlocked.Read(ref _counts[(clientToServer ? 0 : 64) + ((int)type & 0x3F)]);

        public bool DropEverySecondServerProbe(byte[] plaintext, TunnelFrame? frame)
        {
            if (frame is null || frame.Type != (byte)TunnelFrameType.Probe) return false;
            int ordinal = Interlocked.Increment(ref _probeReplyOrdinal);
            return (ordinal & 1) == 0;
        }

        public void DeliverDeferredClientToServer(int index)
        {
            byte[][] snapshot = DeferredClientToServer.ToArray();
            ServerChannel.RouteOpenedPlaintext(snapshot[index]);
        }

        private async Task PumpAsync()
        {
            CancellationToken ct = _cts.Token;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    bool worked = false;
                    while (_clientToServer.TryDequeue(out byte[]? wire))
                    {
                        worked = true;
                        OpenAndRoute(wire, _serverSession, ServerChannel, clientToServer: true);
                    }
                    while (_serverToClient.TryDequeue(out byte[]? wire))
                    {
                        worked = true;
                        OpenAndRoute(wire, _clientSession, ClientChannel, clientToServer: false);
                    }
                    if (!worked) await Task.Delay(2, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
        }

        private void OpenAndRoute(byte[] wire, Session session, TunnelDatagramChannel target, bool clientToServer)
        {
            SessionOpenResult opened = session.Open(wire);
            if (opened.Status != SessionOpenStatus.Ok || opened.Plaintext is null) return;
            byte[] plaintext = opened.Plaintext;
            ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(plaintext);
            TunnelFrame? frame = parsed.Success ? parsed.Frame : null;
            byte type = frame?.Type ?? (byte)(plaintext[0] & TunnelFrameCodec.TypeBits);
            Interlocked.Increment(ref _counts[(clientToServer ? 0 : 64) + (type & 0x3F)]);
            if (clientToServer) Interlocked.Increment(ref _c2sFrames);
            else Interlocked.Increment(ref _s2cFrames);
            Func<byte[], TunnelFrame?, bool>? drop = clientToServer ? DropClientToServer : DropServerToClient;
            if (drop is not null && drop(plaintext, frame))
            {
                if (clientToServer) Interlocked.Increment(ref _c2sDropped);
                else Interlocked.Increment(ref _s2cDropped);
                return;
            }
            if (clientToServer && DeferClientToServer)
            {
                DeferredClientToServer.Enqueue(plaintext);
                return;
            }
            target.RouteOpenedPlaintext(plaintext);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { await _pump.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            await ClientChannel.DisposeAsync().ConfigureAwait(false);
            await ServerChannel.DisposeAsync().ConfigureAwait(false);
            _clientSession.Dispose();
            _serverSession.Dispose();
            _cts.Dispose();
        }
    }

    [Fact]
    public void Options_DefaultsAreZeroProtection_AndInvalidTuningIsRejected()
    {
        var options = new TunnelDatagramRailOptions();
        options.Validate();
        Assert.Equal(0, options.FecRepairs);
        Assert.Equal(16, options.FecGeneration);
        Assert.False(options.Harq);
        Assert.False(options.Adaptive);
        Assert.False(options.ContinuousAdaptive);
        Assert.Null(options.Reorder);
        Assert.Throws<ArgumentException>(() => (options with { ContinuousAdaptive = true, Adaptive = true }).Validate());
        Assert.Throws<ArgumentException>(() => (options with { ContinuousAdaptive = true, FecRepairs = 1 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (options with { ContinuousAdaptive = true, Harq = true }).Validate());
        (options with { ContinuousAdaptive = true }).Validate();
        Assert.Equal(256, options.InboundQueueCapacity);
        Assert.Equal(256, options.OutboundQueueCapacity);
        Assert.Throws<ArgumentOutOfRangeException>(() => (options with { FecRepairs = -1 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (options with { FecGeneration = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (options with { Harq = true }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (options with { InboundQueueCapacity = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (options with { OutboundQueueCapacity = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (options with { FlushInterval = TimeSpan.Zero }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (options with { AdaptiveProbeInterval = TimeSpan.Zero }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (options with { AdaptiveResponseSpacing = TimeSpan.FromMilliseconds(-1) }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (options with { Reorder = new ReorderConfig(0, TimeSpan.Zero, TimeSpan.Zero) }).Validate());
        (options with { Harq = true, FecRepairs = 1 }).Validate();
    }

    [Fact]
    public void Capability_IsPrivateBit35_AndRailClassificationIsExplicit()
    {
        Assert.Equal(1UL << 35, TunnelDatagramProtocol.Capability);
        Assert.Equal(0x800000000UL, TunnelDatagramProtocol.Capability);
        Assert.Equal(0UL, TunnelDatagramProtocol.Capability & ProtocolV2.CapTsm);
        Assert.Equal(0UL, TunnelDatagramProtocol.Capability & L3VpnProtocol.Capability);
        Assert.Equal(0UL, (ProtocolV2.CapTsm | RelayDatagramProtocol.Capability | L3VpnProtocol.Capability | TunnelDatagramProtocol.Capability) & 0xffffUL);
        Assert.NotEqual(TunnelDatagramProtocol.Capability, TunnelDatagramProtocol.Capability & L3VpnProtocol.Capability);
        Assert.Equal(MaximumPacket, TunnelDatagramProtocol.MaxDatagramBytes);
        Assert.Equal(MaximumPacket, TunnelDatagramChannel.MaxDatagramBytes);
        Assert.Equal(MaximumPacket, TunnelDatagramSender.MaxMessageBytes);
        foreach (TunnelFrameType type in new[]
                 {
                     TunnelFrameType.Data, TunnelFrameType.Frag, TunnelFrameType.FragExtended, TunnelFrameType.ProbeRequest,
                     TunnelFrameType.Probe, TunnelFrameType.AdaptiveFecSignal, TunnelFrameType.FecData, TunnelFrameType.FecRepair, TunnelFrameType.Nack,
                 })
        {
            Assert.True(TunnelDatagramProtocol.IsRailFrame(new[] { (byte)type }));
        }
        foreach (TunnelFrameType type in new[]
                 { TunnelFrameType.None, TunnelFrameType.Stream, TunnelFrameType.Keepalive, TunnelFrameType.Kem })
        {
            Assert.False(TunnelDatagramProtocol.IsRailFrame(new[] { (byte)type }));
        }
        Assert.False(TunnelDatagramProtocol.IsRailFrame(ReadOnlySpan<byte>.Empty));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sender_BothPaths_CarryIpv6MaximumWholePacket_WithBoundedWireSize(bool fastPath)
    {
        var (client, server) = NewSessions();
        using var _c = client;
        using var _s = server;
        byte[] packet = Pattern(MaximumPacket);
        var wires = new List<byte[]>();
        var sender = new TunnelDatagramSender(
            client,
            wire => wires.Add(wire),
            sendWireFast: fastPath ? wire => wires.Add(wire.ToArray()) : null);
        sender.Send(packet);
        Assert.True(wires.Count > 40);
        Assert.All(wires, wire => Assert.InRange(wire.Length, 1, TunnelDatagramSender.MaxWireDatagram));
        var receiver = new TunnelDatagramReceiver();
        var messages = new List<byte[]>();
        foreach (byte[] wire in wires) messages.AddRange(receiver.Accept(server, wire));
        byte[] complete = Assert.Single(messages);
        Assert.Equal(packet, complete);
        Assert.Throws<ArgumentOutOfRangeException>(() => sender.Send(new byte[MaximumPacket + 1]));
    }

    [Fact]
    public void ExtendedFragment_CodecRoundTrips32BitBounds_AndRejectsMalformedFrames()
    {
        byte[] data = Pattern(MaximumPacket);
        byte[] last = TunnelFrameCodec.BuildFragExtended(7, 99, 65000, (uint)MaximumPacket, data.AsSpan(65000));
        ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(last);
        Assert.True(parsed.Success);
        TunnelFrame frame = parsed.Frame!;
        Assert.True(frame.IsKnownType);
        Assert.Equal((byte)TunnelFrameType.FragExtended, frame.Type);
        Assert.Equal(7, frame.MessageId);
        Assert.Equal(99u, frame.Seq);
        Assert.Equal(65000u, frame.Offset32);
        Assert.Equal((uint)MaximumPacket, frame.Total32);
        Assert.Equal(575, frame.Data.Length);
        var reassembler = new FragmentReassembler();
        Assert.False(reassembler.TryPush(frame, out _));
        Assert.Equal(1, reassembler.Count);
        Assert.Equal(MaximumPacket, reassembler.BufferedBytes);
        for (uint offset = 0; offset < 65000; offset += 130)
        {
            uint length = Math.Min(130u, 65000 - offset);
            byte[] fragment = TunnelFrameCodec.BuildFragExtended(7, 99, offset, (uint)MaximumPacket, data.AsSpan((int)offset, (int)length));
            if (offset + length >= 65000)
            {
                Assert.True(reassembler.TryPush(TunnelFrameCodec.ParsePlaintext(fragment).Frame, out byte[]? complete));
                Assert.Equal(data, complete);
                Assert.Equal(0, reassembler.Count);
                Assert.Equal(0, reassembler.BufferedBytes);
                break;
            }
            Assert.False(reassembler.TryPush(TunnelFrameCodec.ParsePlaintext(fragment).Frame, out _));
        }
        Assert.False(reassembler.TryPush(new TunnelFrame
        {
            Type = (byte)TunnelFrameType.FragExtended,
            IsKnownType = true,
            MessageId = 8,
            Seq = 1,
            Offset32 = 65000,
            Total32 = (uint)MaximumPacket,
            Data = new byte[600],
        }, out _));
        Assert.Throws<ArgumentException>(() => TunnelFrameCodec.BuildFragExtended(1, 1, 0, 0, new byte[1]));
        Assert.Throws<ArgumentException>(() => TunnelFrameCodec.BuildFragExtended(1, 1, 9, 10, new byte[2]));
    }

    [Fact]
    public async Task FecRepairs_RecoverTwoDeliberatelyDroppedFrames()
    {
        var clientOptions = new TunnelDatagramRailOptions { FecRepairs = 2, FecGeneration = 4 };
        await using var harness = new RailHarness(clientOptions, new TunnelDatagramRailOptions());
        int dropped = 0;
        harness.DropClientToServer = (plaintext, frame) =>
        {
            if (frame is not null && frame.Type == (byte)TunnelFrameType.FecData && Interlocked.Increment(ref dropped) <= 2) return true;
            return false;
        };
        byte[][] sent = { Payload(1, 100), Payload(2, 240), Payload(3, 400), Payload(4, 90) };
        foreach (byte[] message in sent) Assert.True(await harness.ClientChannel.TrySendAsync(message));

        var received = new List<byte[]>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (received.Count < sent.Length)
        {
            byte[]? message = await harness.ServerChannel.ReceiveAsync(cts.Token);
            Assert.NotNull(message);
            received.Add(message!);
        }
        Assert.Equal(2, harness.ClientToServerDropped);
        Assert.Equal(4, harness.Seen(true, TunnelFrameType.FecData));
        Assert.Equal(2, harness.Seen(true, TunnelFrameType.FecRepair));
        Assert.True(harness.ServerChannel.Receiver.RecoveredSymbols >= 2);
        Assert.Equal(sent, SortById(received.ToArray()));
        Assert.True(harness.ClientChannel.Sender.FecEnabled);
        Assert.False(harness.ClientChannel.Sender.HarqEnabled);
        Assert.Equal(0, harness.Seen(false, TunnelFrameType.Nack));
        Assert.True(harness.ClientChannel.OutboundQueueLength == 0 && harness.ServerChannel.InboundQueueLength == 0);
    }

    [Fact]
    public async Task Harq_NackFromReceiver_ProducesFreshRepairAndRecoversShortfall()
    {
        var options = new TunnelDatagramRailOptions { FecRepairs = 1, FecGeneration = 16, Harq = true };
        await using var harness = new RailHarness(options, options);
        int dropped = 0;
        harness.DropClientToServer = (plaintext, frame) =>
        {
            return frame is not null && frame.Type == (byte)TunnelFrameType.FecData && Interlocked.Increment(ref dropped) <= 2;
        };
        byte[][] sent = { Payload(11, 80), Payload(12, 180), Payload(13, 300) };
        foreach (byte[] message in sent) Assert.True(await harness.ClientChannel.TrySendAsync(message));
        await UntilAsync(() => harness.Seen(true, TunnelFrameType.FecData) == 3, "three FECDATA frames to be emitted");
        harness.ClientChannel.Sender.Flush();
        await UntilAsync(() => harness.Seen(true, TunnelFrameType.FecRepair) >= 1, "initial FECREPAIR from Flush");

        var received = new List<byte[]>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (received.Count < sent.Length)
        {
            byte[]? message = await harness.ServerChannel.ReceiveAsync(cts.Token);
            Assert.NotNull(message);
            received.Add(message!);
        }
        Assert.Equal(sent, SortById(received.ToArray()));
        Assert.Equal(2, harness.ClientToServerDropped);
        Assert.True(harness.Seen(false, TunnelFrameType.Nack) >= 1);
        Assert.True(harness.Seen(true, TunnelFrameType.FecData) == 3);
        Assert.True(harness.Seen(true, TunnelFrameType.FecRepair) >= 2);
        Assert.True(harness.ClientChannel.Sender.HarqEnabled);
        Assert.True(harness.ServerChannel.Receiver.HarqEnabled);
        Assert.True(harness.ServerChannel.Receiver.RecoveredSymbols >= 2);
    }

    [Fact]
    public async Task ContinuousAdaptive_StartsFieldFecAndHarqImmediately_AndCarriesBothDirections()
    {
        var options = new TunnelDatagramRailOptions { ContinuousAdaptive = true };
        await using var harness = new RailHarness(options, options);
        Assert.True(harness.ClientChannel.Sender.ContinuousAdaptiveFecEnabled);
        Assert.True(harness.ServerChannel.Sender.ContinuousAdaptiveFecEnabled);
        Assert.Null(harness.ClientChannel.AdaptiveMonitor);
        Assert.True(harness.ClientChannel.Receiver.HarqEnabled);
        Assert.True(harness.ServerChannel.Receiver.HarqEnabled);
        Assert.NotNull(harness.ClientChannel.Sender.AdaptiveFecController);
        Assert.NotNull(harness.ServerChannel.Sender.AdaptiveFecController);

        byte[] first = Payload(71, 180);
        byte[] reply = Payload(72, 220);
        Assert.True(await harness.ClientChannel.TrySendAsync(first));
        byte[]? arrived = await harness.ServerChannel.ReceiveAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
        Assert.Equal(first, arrived);
        Assert.True(await harness.ServerChannel.TrySendAsync(reply));
        byte[]? returned = await harness.ClientChannel.ReceiveAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
        Assert.Equal(reply, returned);

        await UntilAsync(() => harness.ClientChannel.Sender.AdaptiveFecController!.HasAdapted &&
            harness.ServerChannel.Sender.AdaptiveFecController!.HasAdapted, "both directions to publish their first adaptive ask");
        Assert.True(harness.ClientChannel.Sender.FecEnabled);
        Assert.True(harness.ClientChannel.Sender.HarqEnabled);
        Assert.True(harness.ServerChannel.Sender.FecEnabled);
        Assert.True(harness.ServerChannel.Sender.HarqEnabled);
        Assert.True(harness.Seen(clientToServer: true, TunnelFrameType.FecData) >= 1);
        Assert.True(harness.Seen(clientToServer: false, TunnelFrameType.FecData) >= 1);
    }

    [Fact]
    public async Task Reorder_HoldsOutOfOrderFrames_AndReleasesInSequence()
    {
        var serverOptions = new TunnelDatagramRailOptions
        {
            Reorder = new ReorderConfig(Depth: 16, Hold: TimeSpan.FromMilliseconds(900), AcceptLate: TimeSpan.FromSeconds(1)),
        };
        await using var harness = new RailHarness(new TunnelDatagramRailOptions(), serverOptions);
        harness.DeferClientToServer = true;
        byte[][] sent = { Payload(21, 60), Payload(22, 70), Payload(23, 80) };
        foreach (byte[] message in sent) Assert.True(await harness.ClientChannel.TrySendAsync(message));
        await UntilAsync(() => harness.DeferredClientToServer.Count == 3, "three deferred DATA frames");

        harness.DeliverDeferredClientToServer(2); // message 23 (the newest) arrives first
        await UntilAsync(() => harness.ServerChannel.Receiver.ReorderPending == 1, "the newest frame to be held");
        Assert.False(harness.ServerChannel.TryReceive(out _));
        harness.DeliverDeferredClientToServer(1); // 22 arrives next, still missing 21
        await UntilAsync(() => harness.ServerChannel.Receiver.ReorderPending == 2, "second out-of-order frame to be held");
        Assert.False(harness.ServerChannel.TryReceive(out _));
        harness.DeliverDeferredClientToServer(0); // 21 closes the gap; all three release in order
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var received = new List<byte[]>();
        for (int i = 0; i < 3; i++)
        {
            byte[]? message = await harness.ServerChannel.ReceiveAsync(cts.Token);
            Assert.NotNull(message);
            received.Add(message!);
        }
        Assert.Equal(sent, received.ToArray());
        Assert.Equal(0, harness.ServerChannel.Receiver.ReorderPending);
        Assert.True(harness.ServerChannel.Receiver.ReorderEnabled);
    }

    [Fact]
    public async Task Adaptive_ProbeReplyLoss_RequestsPeerFecOnTheSameChannels()
    {
        var options = new TunnelDatagramRailOptions
        {
            Adaptive = true,
            AdaptiveProbeInterval = TimeSpan.FromMilliseconds(150),
            // The monitor paces one response probe per 50 ms tick, so a 400 ms timeout
            // cut both rounds short and made both directions look severe. 1500 ms is the
            // production response timeout and lets the server's own round finish cleanly.
            AdaptiveResponseTimeout = TimeSpan.FromMilliseconds(1500),
            AdaptiveResponseSpacing = TimeSpan.FromMilliseconds(5),
        };
        await using var harness = new RailHarness(options, options);
        harness.DropServerToClient = harness.DropEverySecondServerProbe;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await UntilAsync(() => harness.ClientChannel.AdaptiveMonitor!.Triggers >= 1, "client adaptive loss trigger");
        await UntilAsync(() => harness.ServerChannel.Sender.FecEnabled, "server adaptive FEC enablement");

        Assert.NotNull(harness.ClientChannel.AdaptiveMonitor);
        Assert.NotNull(harness.ServerChannel.AdaptiveMonitor);
        Assert.True(harness.ClientChannel.AdaptiveMonitor!.FecTriggered);
        Assert.True(harness.ServerChannel.Receiver.PeerRequestedFec);
        Assert.False(harness.ClientChannel.Receiver.PeerRequestedFec);
        Assert.True(harness.ServerChannel.Sender.FecEnabled);
        Assert.True(harness.ServerChannel.Sender.HarqEnabled);
        Assert.True(harness.ServerChannel.AdaptiveMonitor!.Triggers >= 1);
        Assert.False(harness.ClientChannel.Sender.FecEnabled);
        Assert.True(harness.Seen(false, TunnelFrameType.Probe) >= 16);
        Assert.True(harness.ServerToClientDropped >= 8);

        byte[] reply = Payload(31, 500);
        Assert.True(await harness.ServerChannel.TrySendAsync(reply, cts.Token));
        byte[]? got = await harness.ClientChannel.ReceiveAsync(cts.Token);
        Assert.Equal(reply, got);
        await UntilAsync(() => !harness.ClientChannel.AdaptiveMonitor!.SignalPending, "adaptive signal confirmation");
    }

    [Fact]
    public async Task InboundOverflow_IsBoundedAndCounted_DisposeDrainsThenReturnsNull()
    {
        await using var harness = new RailHarness(
            new TunnelDatagramRailOptions(),
            new TunnelDatagramRailOptions { InboundQueueCapacity = 2 });
        byte[][] sent = Enumerable.Range(1, 5).Select(i => Payload(i, 48)).ToArray();
        foreach (byte[] message in sent) Assert.True(await harness.ClientChannel.TrySendAsync(message));
        await UntilAsync(() => harness.ServerChannel.DroppedInboundDatagrams == 3 && harness.ServerChannel.InboundQueueLength == 2,
            "bounded inbound overflow");
        Assert.Equal(2, harness.ServerChannel.InboundQueueLength);
        Assert.Equal(3, harness.ServerChannel.DroppedInboundDatagrams);
        byte[]? first = await harness.ServerChannel.ReceiveAsync();
        byte[]? second = await harness.ServerChannel.ReceiveAsync();
        Assert.Equal(sent[0], first);
        Assert.Equal(sent[1], second);
        Assert.Equal(0, harness.ServerChannel.InboundQueueLength);
        await harness.ServerChannel.DisposeAsync();
        Assert.True(harness.ServerChannel.IsClosed);
        Assert.Null(await harness.ServerChannel.ReceiveAsync());
        await harness.ServerChannel.DisposeAsync();
        Assert.False(harness.ClientChannel.IsClosed);
    }

    [Fact]
    public async Task OutboundBackpressure_WaitsForCapacity_AndCancellationUnblocks()
    {
        var (client, _) = NewSessions();
        using var _c = client;
        var wires = new ConcurrentQueue<byte[]>();
        await using TunnelDatagramChannel channel = TunnelDatagramChannel.Create(
            client,
            wires.Enqueue,
            new TunnelDatagramRailOptions { OutboundQueueCapacity = 1 });
        Assert.True(await channel.TrySendAsync(Payload(1)));
        ValueTask pending = channel.SendAsync(Payload(2));
        Assert.False(pending.IsCompleted);
        Assert.Equal(1, channel.OutboundQueueLength);
        Task runner = channel.Start();
        await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await UntilAsync(() => wires.Count == 2, "two sealed wire datagrams");
        Assert.Equal(0, channel.OutboundQueueLength);
        Assert.False(runner.IsCompleted);
        Assert.Equal(0, channel.RejectedOutboundDatagrams);

        var (client2, _) = NewSessions();
        using var _c2 = client2;
        await using TunnelDatagramChannel cancelled = TunnelDatagramChannel.Create(
            client2,
            _ => { },
            new TunnelDatagramRailOptions { OutboundQueueCapacity = 1 });
        Assert.True(await cancelled.TrySendAsync(Payload(1)));
        using var cts = new CancellationTokenSource();
        ValueTask blocked = cancelled.SendAsync(Payload(2), cts.Token);
        Assert.False(blocked.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await blocked);
        Assert.Equal(1, cancelled.OutboundQueueLength);
    }

    [Fact]
    public async Task TrySend_RefusesFullAndClosed_DisposeIsIdempotent_ReceiveRespectsCancellation()
    {
        var (client, _) = NewSessions();
        using var _c = client;
        TunnelDatagramChannel channel = TunnelDatagramChannel.Create(
            client,
            _ => { },
            new TunnelDatagramRailOptions { OutboundQueueCapacity = 1 });
        Assert.True(await channel.TrySendAsync(Payload(1)));
        Assert.False(await channel.TrySendAsync(Payload(2)));
        Assert.Equal(1, channel.RejectedOutboundDatagrams);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = channel.SendAsync(ReadOnlyMemory<byte>.Empty); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = channel.TrySendAsync(new byte[MaximumPacket + 1]); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = channel.SendAsync(new byte[MaximumPacket + 1]); });
        await channel.DisposeAsync();
        Assert.True(channel.IsClosed);
        await channel.DisposeAsync();
        Assert.False(await channel.TrySendAsync(Payload(3)));
        Assert.Equal(2, channel.RejectedOutboundDatagrams);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await channel.SendAsync(Payload(4)));
        Assert.Null(await channel.ReceiveAsync());
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await channel.ReceiveAsync(cts.Token));
        Assert.Null(await channel.ReceiveAsync());
        Assert.False(channel.TryReceive(out _));
    }

    [Fact]
    public async Task PendingReceive_ReturnsNullWhenDisposed_StartCancellationStopsLoops()
    {
        var (client, _) = NewSessions();
        using var _c = client;
        await using TunnelDatagramChannel channel = TunnelDatagramChannel.Create(client, _ => { }, new TunnelDatagramRailOptions());
        ValueTask<byte[]?> pending = channel.ReceiveAsync();
        Assert.False(pending.IsCompleted);
        await channel.DisposeAsync();
        Assert.Null(await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(channel.Completion.IsCompleted);

        var (client2, _) = NewSessions();
        using var _c2 = client2;
        await using TunnelDatagramChannel second = TunnelDatagramChannel.Create(
            client2,
            _ => { },
            new TunnelDatagramRailOptions { FecRepairs = 1, Adaptive = true });
        using var cts = new CancellationTokenSource();
        Task first = second.Start(cts.Token);
        Assert.Same(first, second.Start());
        Assert.True(second.IsStarted);
        Assert.False(first.IsCompleted);
        cts.Cancel();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(second.IsClosed);
        Assert.Null(await second.ReceiveAsync());
    }

    [Fact]
    public async Task FullIpv6MaximumPacket_TraversesChannelWithFecAndLoss()
    {
        var clientOptions = new TunnelDatagramRailOptions { FecRepairs = 2, FecGeneration = 16 };
        await using var harness = new RailHarness(clientOptions, new TunnelDatagramRailOptions());
        int dropped = 0;
        harness.DropClientToServer = (plaintext, frame) =>
        {
            return frame is not null && frame.Type == (byte)TunnelFrameType.FecData && Interlocked.Increment(ref dropped) == 1;
        };
        byte[] packet = Pattern(MaximumPacket, 0x60);
        Assert.True(await harness.ClientChannel.TrySendAsync(packet));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        byte[]? received = await harness.ServerChannel.ReceiveAsync(cts.Token);
        Assert.NotNull(received);
        Assert.Equal(MaximumPacket, received!.Length);
        Assert.Equal(packet, received);
        Assert.Equal(1, harness.ClientToServerDropped);
        Assert.True(harness.Seen(true, TunnelFrameType.FecRepair) >= 2);
        Assert.True(harness.ServerChannel.Receiver.RecoveredSymbols >= 1);
    }
}
