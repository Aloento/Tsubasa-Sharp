using TsubasaSharp.Cli;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliAdaptiveFecTests
{
    private static (Session Client, Session Server) NewSessions()
    {
        byte[] c2s = new byte[32]; byte[] s2c = new byte[32];
        Array.Fill(c2s, (byte)0x41); Array.Fill(s2c, (byte)0x73);
        return (
            Session.CreateFromKeys(0x55667788, initiator: true, 2, 0, 0, c2s, s2c),
            Session.CreateFromKeys(0x55667788, initiator: false, 2, 0, 0, c2s, s2c));
    }

    private static Session NewObserver()
    {
        byte[] c2s = new byte[32]; byte[] s2c = new byte[32];
        Array.Fill(c2s, (byte)0x41); Array.Fill(s2c, (byte)0x73);
        return Session.CreateFromKeys(0x55667788, initiator: true, 2, 0, 0, c2s, s2c);
    }

    private static byte[] Payload(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++) data[i] = (byte)(i * 13 + 7);
        return data;
    }

    private static void FeedReplies(Session client, Session server, TunnelDatagramReceiver receiver, uint generation, int count, ushort peerReceived = 1)
    {
        for (int i = 0; i < count; i++)
        {
            byte[] probe = SizeProbeCodec.BuildProbe(generation, AdaptivePathMonitor.ProbeWireSize, AdaptivePathMonitor.ProbeWireSize - ProtocolConstants.DataOverhead, peerReceived);
            receiver.AcceptFast(client, server.Send(probe), _ => { });
        }
    }

    private static uint TakeNextRequest(Session server, TunnelDatagramReceiver serverReceiver, List<byte[]> wires)
    {
        byte[] requestWire = Assert.Single(wires);
        wires.Clear();
        serverReceiver.Accept(server, requestWire);
        return Assert.Single(serverReceiver.TakeProbeRequests()).Generation;
    }

    private static bool IsFecData(Session server, byte[] wire)
    {
        SessionOpenResult opened = server.Open(wire);
        return opened.Success && TunnelFrameCodec.ParsePlaintext(opened.Plaintext!).Frame!.Type == (byte)TunnelFrameType.FecData;
    }

    private static bool IsFecRepair(Session server, byte[] wire)
    {
        SessionOpenResult opened = server.Open(wire);
        return opened.Success && TunnelFrameCodec.ParsePlaintext(opened.Plaintext!).Frame!.Type == (byte)TunnelFrameType.FecRepair;
    }

    [Fact]
    public void CommandLine_DefaultsToAdaptiveForTunnelCommands_AndBasicDisablesIt()
    {
        string[] baseArgs = { "client", "--listen", "127.0.0.1:41001", "--server", "127.0.0.1:41002", "--password", "pw" };
        Assert.True(CommandLine.Parse(baseArgs).AdaptiveFec);
        Assert.True(CommandLine.Parse(new[] { "server", "--listen", "127.0.0.1:41001", "--upstream", "127.0.0.1:41002", "--password", "pw" }).AdaptiveFec);
        Assert.False(CommandLine.Parse(baseArgs.Append("--basic").ToArray()).AdaptiveFec);
        Assert.False(CommandLine.Parse(baseArgs.Append("--fec-repairs").Append("0").ToArray()).AdaptiveFec);
        Assert.False(CommandLine.Parse(baseArgs.Append("--fec=4").ToArray()).AdaptiveFec);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(baseArgs.Append("--basic=1").ToArray()));
        Assert.False(CommandLine.Parse(new[] { "relay", "--listen", "127.0.0.1:41001", "--password", "pw" }).AdaptiveFec);
    }

    [Fact]
    public void ZeroRepliesAreInconclusive_ThenTwoSevereRoundsRequestPeerFecAndPeerProtectsItsOwnEgress()
    {
        var (client, server) = NewSessions();
        using var _c = client; using var _s = server;
        var wires = new List<byte[]>();
        var sender = new TunnelDatagramSender(client, w => wires.Add(w), sendWireFast: w => wires.Add(w.ToArray()), adaptive: true);
        var clientReceiver = new TunnelDatagramReceiver();
        var serverReceiver = new TunnelDatagramReceiver();
        var monitor = new AdaptivePathMonitor(sender, clientReceiver, "client", TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1));
        monitor.Tick(TimeSpan.FromSeconds(1));
        Assert.Equal(1u, TakeNextRequest(server, serverReceiver, wires));
        Assert.Equal(1135, AdaptivePathMonitor.ProbeWireSize); // 28B tunnel overhead + 7B DATA header + 1100B payload
        monitor.Tick(TimeSpan.FromSeconds(2.0));
        Assert.False(sender.FecEnabled); // lost PROBEREQ is inconclusive
        Assert.Equal(1, monitor.CompletedRounds);
        monitor.Tick(TimeSpan.FromSeconds(2.2));
        uint second = TakeNextRequest(server, serverReceiver, wires);
        Assert.Equal(2u, second);
        FeedReplies(client, server, clientReceiver, second, 8);
        monitor.Tick(TimeSpan.FromSeconds(3.2));
        Assert.False(sender.FecEnabled); // first severe round only confirms a signal
        Assert.Equal(2, monitor.CompletedRounds);
        wires.Clear();
        monitor.Tick(TimeSpan.FromSeconds(3.4));
        uint third = TakeNextRequest(server, serverReceiver, wires);
        Assert.Equal(3u, third);
        FeedReplies(client, server, clientReceiver, third, 8);
        monitor.Tick(TimeSpan.FromSeconds(4.4));
        // Missing replies were on server->client. The client asks the server to protect
        // its egress; the client's own sender must stay basic.
        Assert.False(sender.FecEnabled);
        Assert.False(sender.HarqEnabled);
        Assert.True(monitor.FecTriggered);
        Assert.True(monitor.SignalPending);
        Assert.Equal(1, monitor.Triggers);
        Assert.Equal(3, monitor.CompletedRounds);
        byte[] signalWire = Assert.Single(wires);
        serverReceiver.Accept(server, signalWire);
        Assert.True(serverReceiver.PeerRequestedFec);
        Assert.False(serverReceiver.ReceivedFec);

        var serverWires = new List<byte[]>();
        var serverSender = new TunnelDatagramSender(server, w => serverWires.Add(w), sendWireFast: w => serverWires.Add(w.ToArray()), adaptive: true);
        var serverMonitor = new AdaptivePathMonitor(serverSender, serverReceiver, "server");
        serverMonitor.Tick(TimeSpan.FromSeconds(4.5));
        Assert.True(serverSender.FecEnabled);
        Assert.True(serverSender.HarqEnabled);
        Assert.Equal(1, serverMonitor.Triggers);
        Assert.Empty(serverWires);

        serverSender.Send(Payload(1100));
        serverSender.Flush();
        using (Session observer = NewObserver())
        {
            Assert.Contains(serverWires, wire => IsFecData(observer, wire));
        }
        using (Session observer = NewObserver())
        {
            Assert.Contains(serverWires, wire => IsFecRepair(observer, wire));
        }
        foreach (byte[] wire in serverWires) clientReceiver.AcceptFast(client, wire, _ => { });
        Assert.True(clientReceiver.ReceivedFec);
        monitor.Tick(TimeSpan.FromSeconds(4.6));
        Assert.False(monitor.SignalPending);
        Assert.False(sender.FecEnabled); // receiving peer FEC is not a loss measurement on our egress
        Assert.Equal(1, monitor.Triggers);
    }

    [Theory]
    [InlineData(8, true)]
    [InlineData(9, false)]
    public void SevereReplyRatio_MustRepeatConsecutively(int replyCount, bool expectRequest)
    {
        var (client, server) = NewSessions();
        using var _c = client; using var _s = server;
        var wires = new List<byte[]>();
        var sender = new TunnelDatagramSender(client, w => wires.Add(w), sendWireFast: w => wires.Add(w.ToArray()), adaptive: true);
        var clientReceiver = new TunnelDatagramReceiver();
        var serverReceiver = new TunnelDatagramReceiver();
        var monitor = new AdaptivePathMonitor(sender, clientReceiver, "client", TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1));
        monitor.Tick(TimeSpan.FromSeconds(1));
        uint first = TakeNextRequest(server, serverReceiver, wires);
        FeedReplies(client, server, clientReceiver, first, replyCount);
        monitor.Tick(TimeSpan.FromSeconds(2.0));
        Assert.False(sender.FecEnabled);
        Assert.Equal(1, monitor.CompletedRounds);
        monitor.Tick(TimeSpan.FromSeconds(2.2));
        uint second = TakeNextRequest(server, serverReceiver, wires);
        Assert.Equal(2u, second);
        FeedReplies(client, server, clientReceiver, second, replyCount);
        monitor.Tick(TimeSpan.FromSeconds(3.2));
        Assert.Equal(replyCount * 2, monitor.ProbeReplies);
        Assert.Equal(expectRequest, monitor.FecTriggered);
        Assert.Equal(expectRequest, monitor.SignalPending);
        Assert.Equal(expectRequest, monitor.Triggers == 1);
        Assert.False(sender.FecEnabled);
        Assert.Equal(expectRequest, wires.Any(w => w.Length > 0 && IsSignal(client: server, w)));
        Assert.Equal(2, monitor.CompletedRounds);
    }

    // Signal is a control frame; open it through the peer session to identify its type.
    private static bool IsSignal(Session client, byte[] wire)
    {
        SessionOpenResult opened = client.Open(wire);
        if (!opened.Success) return false;
        ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(opened.Plaintext!);
        return parsed.Success && parsed.Frame!.Type == (byte)TunnelFrameType.AdaptiveFecSignal;
    }

    [Fact]
    public void SingleSevereRoundFollowedByCleanDoesNotRequest()
    {
        var (client, server) = NewSessions();
        using var _c = client; using var _s = server;
        var wires = new List<byte[]>();
        var sender = new TunnelDatagramSender(client, w => wires.Add(w), sendWireFast: w => wires.Add(w.ToArray()), adaptive: true);
        var clientReceiver = new TunnelDatagramReceiver();
        var serverReceiver = new TunnelDatagramReceiver();
        var monitor = new AdaptivePathMonitor(sender, clientReceiver, "client", TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1));
        monitor.Tick(TimeSpan.FromSeconds(1));
        FeedReplies(client, server, clientReceiver, TakeNextRequest(server, serverReceiver, wires), 8);
        monitor.Tick(TimeSpan.FromSeconds(2.0));
        Assert.False(sender.FecEnabled);
        monitor.Tick(TimeSpan.FromSeconds(2.2));
        FeedReplies(client, server, clientReceiver, TakeNextRequest(server, serverReceiver, wires), 9);
        monitor.Tick(TimeSpan.FromSeconds(3.2));
        Assert.False(monitor.FecTriggered); // clean round clears the severe streak
        monitor.Tick(TimeSpan.FromSeconds(3.4));
        FeedReplies(client, server, clientReceiver, TakeNextRequest(server, serverReceiver, wires), 8);
        monitor.Tick(TimeSpan.FromSeconds(4.4));
        Assert.False(monitor.FecTriggered); // one severe round is not enough again
        monitor.Tick(TimeSpan.FromSeconds(4.6));
        FeedReplies(client, server, clientReceiver, TakeNextRequest(server, serverReceiver, wires), 9);
        monitor.Tick(TimeSpan.FromSeconds(5.6));
        Assert.False(monitor.FecTriggered);
        Assert.Equal(0, monitor.Triggers);
        Assert.Equal(4, monitor.CompletedRounds);
        Assert.Equal(8 + 9 + 8 + 9, monitor.ProbeReplies);
    }

    [Fact]
    public void AfterRequest_LatchStopsOwnDetection_AndSignalsRetryUntilPeerFecConfirmed()
    {
        var (client, server) = NewSessions();
        using var _c = client; using var _s = server;
        var wires = new List<byte[]>();
        var sender = new TunnelDatagramSender(client, w => wires.Add(w), sendWireFast: w => wires.Add(w.ToArray()), adaptive: true);
        var clientReceiver = new TunnelDatagramReceiver();
        var serverReceiver = new TunnelDatagramReceiver();
        var monitor = new AdaptivePathMonitor(sender, clientReceiver, "client", TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(750));
        monitor.Tick(TimeSpan.FromSeconds(1));
        FeedReplies(client, server, clientReceiver, TakeNextRequest(server, serverReceiver, wires), 8);
        monitor.Tick(TimeSpan.FromSeconds(1.75));
        Assert.False(monitor.FecTriggered);
        monitor.Tick(TimeSpan.FromSeconds(1.95));
        FeedReplies(client, server, clientReceiver, TakeNextRequest(server, serverReceiver, wires), 8);
        TimeSpan triggerAt = TimeSpan.FromSeconds(2.7);
        monitor.Tick(triggerAt);
        Assert.True(monitor.FecTriggered);
        Assert.True(monitor.SignalPending);
        Assert.False(sender.FecEnabled);
        Assert.Equal(1, monitor.Triggers);
        Assert.Equal(2, monitor.CompletedRounds);
        Assert.Equal(16, monitor.ProbeReplies);
        Assert.Single(wires);
        uint latchedGeneration = monitor.CurrentGeneration;

        // Two retries occur at 250 ms spacing while no peer FEC is observed.
        monitor.Tick(triggerAt + TimeSpan.FromMilliseconds(249));
        Assert.Single(wires);
        monitor.Tick(triggerAt + TimeSpan.FromMilliseconds(250));
        Assert.Equal(2, wires.Count);
        monitor.Tick(triggerAt + TimeSpan.FromMilliseconds(500));
        Assert.Equal(3, wires.Count);
        // Consume each retry in session sequence order; the first authentic signal
        // already latches the peer request, later copies are idempotent.
        foreach (byte[] signalWire in wires) serverReceiver.Accept(server, signalWire);
        Assert.True(serverReceiver.PeerRequestedFec);

        var serverWires = new List<byte[]>();
        var serverSender = new TunnelDatagramSender(server, w => serverWires.Add(w), sendWireFast: w => serverWires.Add(w.ToArray()), adaptive: true);
        var serverMonitor = new AdaptivePathMonitor(serverSender, serverReceiver, "server");
        serverMonitor.Tick(triggerAt + TimeSpan.FromMilliseconds(550));
        Assert.True(serverSender.FecEnabled);
        Assert.True(serverSender.HarqEnabled);
        serverSender.Send(Payload(1100));
        serverSender.Flush();
        foreach (byte[] wire in serverWires) clientReceiver.AcceptFast(client, wire, _ => { });
        Assert.True(clientReceiver.ReceivedFec);
        wires.Clear();
        monitor.Tick(triggerAt + TimeSpan.FromMilliseconds(600));
        Assert.False(monitor.SignalPending);
        Assert.False(sender.FecEnabled);

        // Simulate two hours of healthy replies. One-way latch: no new probes or
        // signals, no reverse activation, generation stayed fixed.
        for (int i = 1; i <= 144_000; i++)
        {
            TimeSpan now = triggerAt + TimeSpan.FromSeconds(1) + TimeSpan.FromMilliseconds(i * 50);
            if ((i & 31) == 0)
            {
                byte[] healthy = SizeProbeCodec.BuildProbe(latchedGeneration, AdaptivePathMonitor.ProbeWireSize, AdaptivePathMonitor.ProbeWireSize - ProtocolConstants.DataOverhead, 1);
                clientReceiver.AcceptFast(client, server.Send(healthy), _ => { });
            }
            monitor.Tick(now);
        }
        Assert.False(sender.FecEnabled);
        Assert.False(monitor.SignalPending);
        Assert.True(monitor.FecTriggered);
        Assert.Equal(1, monitor.Triggers);
        Assert.Equal(2, monitor.CompletedRounds);
        Assert.Equal(16, monitor.ProbeReplies);
        Assert.Equal(latchedGeneration, monitor.CurrentGeneration);
        Assert.Empty(wires);
        // Client egress remains basic; the protected peer egress is one-directional.
        sender.Send(Payload(321));
        sender.Flush();
        byte[] basicWire = Assert.Single(wires);
        SessionOpenResult opened = server.Open(basicWire);
        Assert.True(opened.Success);
        Assert.Equal((byte)TunnelFrameType.Data, TunnelFrameCodec.ParsePlaintext(opened.Plaintext!).Frame!.Type);
    }

    [Fact]
    public void PeerDirectionalSignal_EnablesOnlyThatPeersSender()
    {
        var (client, server) = NewSessions();
        using var _c = client; using var _s = server;
        var clientWires = new List<byte[]>();
        var clientSender = new TunnelDatagramSender(client, w => clientWires.Add(w), sendWireFast: w => clientWires.Add(w.ToArray()), adaptive: true);
        var clientReceiver = new TunnelDatagramReceiver();
        var serverReceiver = new TunnelDatagramReceiver();
        var clientMonitor = new AdaptivePathMonitor(clientSender, clientReceiver, "client", TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1));
        clientMonitor.Tick(TimeSpan.FromSeconds(1));
        FeedReplies(client, server, clientReceiver, TakeNextRequest(server, serverReceiver, clientWires), 8);
        clientMonitor.Tick(TimeSpan.FromSeconds(2.0));
        clientMonitor.Tick(TimeSpan.FromSeconds(2.2));
        FeedReplies(client, server, clientReceiver, TakeNextRequest(server, serverReceiver, clientWires), 8);
        clientMonitor.Tick(TimeSpan.FromSeconds(3.2));
        Assert.False(clientSender.FecEnabled);
        byte[] signal = Assert.Single(clientWires);
        clientWires.Clear();
        serverReceiver.Accept(server, signal);
        Assert.True(serverReceiver.PeerRequestedFec);
        Assert.False(serverReceiver.ReceivedFec);

        var serverWires = new List<byte[]>();
        var serverSender = new TunnelDatagramSender(server, w => serverWires.Add(w), sendWireFast: w => serverWires.Add(w.ToArray()), adaptive: true);
        var serverMonitor = new AdaptivePathMonitor(serverSender, serverReceiver, "server");
        serverMonitor.Tick(TimeSpan.FromSeconds(3.3));
        Assert.True(serverSender.FecEnabled);
        Assert.True(serverSender.HarqEnabled);
        Assert.Equal(1, serverMonitor.Triggers);
        Assert.False(clientSender.FecEnabled);
        Assert.Empty(serverWires);

        serverSender.Send(Payload(321));
        serverSender.Flush();
        var received = new List<byte[]>();
        foreach (byte[] wire in serverWires) received.AddRange(clientReceiver.Accept(client, wire));
        Assert.Equal(Payload(321), Assert.Single(received));
        Assert.True(clientReceiver.ReceivedFec);
        clientMonitor.Tick(TimeSpan.FromSeconds(3.4));
        Assert.False(clientMonitor.SignalPending);
        Assert.False(clientSender.FecEnabled); // peer FEC is not an incoming-loss signal
        // Client still sends plain DATA; only server's egress was protected.
        clientSender.Send(Payload(64));
        clientSender.Flush();
        Assert.Single(clientWires);
        Assert.Equal(Payload(64), Assert.Single(serverReceiver.Accept(server, clientWires[0])));
    }

    [Fact]
    public void LegacyProbeRepliesWithoutArrivalFeedback_AreInconclusive()
    {
        var (client, server) = NewSessions();
        using var _c = client; using var _s = server;
        var wires = new List<byte[]>();
        var sender = new TunnelDatagramSender(client, w => wires.Add(w), sendWireFast: w => wires.Add(w.ToArray()), adaptive: true);
        var clientReceiver = new TunnelDatagramReceiver();
        var serverReceiver = new TunnelDatagramReceiver();
        var monitor = new AdaptivePathMonitor(sender, clientReceiver, "client", TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1));
        monitor.Tick(TimeSpan.FromSeconds(1));
        uint first = TakeNextRequest(server, serverReceiver, wires);
        FeedReplies(client, server, clientReceiver, first, 8, peerReceived: 0);
        monitor.Tick(TimeSpan.FromSeconds(2.0));
        Assert.False(monitor.FecTriggered);
        monitor.Tick(TimeSpan.FromSeconds(2.2));
        uint second = TakeNextRequest(server, serverReceiver, wires);
        FeedReplies(client, server, clientReceiver, second, 8, peerReceived: 0);
        monitor.Tick(TimeSpan.FromSeconds(3.2));
        Assert.False(monitor.FecTriggered);
        Assert.Equal(0, monitor.Triggers);
        Assert.Equal(2, monitor.CompletedRounds);
        Assert.False(sender.FecEnabled);
    }

    [Fact]
    public void AnswersPeerProbeRequest_WithSizedAuthenticatedRepliesCarryingRequestArrivalCount()
    {
        var (client, server) = NewSessions();
        using var _c = client; using var _s = server;
        var wires = new List<byte[]>();
        var sender = new TunnelDatagramSender(server, w => wires.Add(w), sendWireFast: w => wires.Add(w.ToArray()), adaptive: true);
        var serverReceiver = new TunnelDatagramReceiver();
        var monitor = new AdaptivePathMonitor(sender, serverReceiver, "server");
        byte[] request = SizeProbeCodec.BuildProbeRequest(77, new[] { new SizeProbeSpec(AdaptivePathMonitor.ProbeWireSize, 4) });
        byte[] requestWire = client.Send(request);
        serverReceiver.Accept(server, requestWire);
        TimeSpan t = TimeSpan.FromSeconds(1);
        monitor.Tick(t);
        // One reply per 40 ms; Tick also starts this side's own small PROBEREQ.
        for (int i = 1; i <= 3; i++) monitor.Tick(t + TimeSpan.FromMilliseconds(i * AdaptivePathMonitor.DefaultResponseSpacingMs));
        byte[][] responses = wires.Where(w => w.Length == AdaptivePathMonitor.ProbeWireSize).ToArray();
        Assert.Equal(4, responses.Length);
        Assert.Equal(4, monitor.ResponseFramesSent);
        foreach (byte[] wire in responses)
        {
            Assert.Equal(AdaptivePathMonitor.ProbeWireSize, wire.Length);
            SessionOpenResult opened = client.Open(wire);
            Assert.True(opened.Success);
            ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(opened.Plaintext!);
            Assert.True(SizeProbeCodec.TryParseProbe(parsed.Split!.FrameBytes, out SizeProbeFrame? probe));
            Assert.Equal(77u, probe!.Value.Generation);
            Assert.Equal((ushort)AdaptivePathMonitor.ProbeWireSize, probe.Value.Size);
            Assert.Equal((ushort)1, probe.Value.ReceivedRequests);
        }
        Assert.False(sender.FecEnabled);
    }

    [Fact]
    public async Task AdaptiveFlushLoop_StaysPendingUntilCancellation()
    {
        var (client, _) = NewSessions();
        using var _c = client;
        var sender = new TunnelDatagramSender(client, _ => { }, adaptive: true);
        using var cts = new CancellationTokenSource();
        Task flush = sender.FlushLoopAsync(cts.Token);
        await Task.Delay(100);
        Assert.False(flush.IsCompleted);
        cts.Cancel();
        await flush.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(flush.IsCompletedSuccessfully);
    }

    [Fact]
    public void PacesPeerProbeRepliesToAvoidMicroburstLoss()
    {
        var (client, server) = NewSessions();
        using var _c = client; using var _s = server;
        var wires = new List<byte[]>();
        var sender = new TunnelDatagramSender(server, w => wires.Add(w), sendWireFast: w => wires.Add(w.ToArray()), adaptive: true);
        var serverReceiver = new TunnelDatagramReceiver();
        var monitor = new AdaptivePathMonitor(sender, serverReceiver, "server");
        byte[] requestWire = client.Send(SizeProbeCodec.BuildProbeRequest(88, new[] { new SizeProbeSpec(AdaptivePathMonitor.ProbeWireSize, 12) }));
        serverReceiver.Accept(server, requestWire);
        TimeSpan t = TimeSpan.FromSeconds(1);
        monitor.Tick(t);
        Assert.Equal(1, wires.Count(w => w.Length == AdaptivePathMonitor.ProbeWireSize));
        Assert.Equal(1, monitor.ResponseFramesSent);
        monitor.Tick(t + TimeSpan.FromMilliseconds(39));
        Assert.Equal(1, wires.Count(w => w.Length == AdaptivePathMonitor.ProbeWireSize));
        for (int i = 1; i <= 11; i++) monitor.Tick(t + TimeSpan.FromMilliseconds(i * AdaptivePathMonitor.DefaultResponseSpacingMs));
        Assert.Equal(12, wires.Count(w => w.Length == AdaptivePathMonitor.ProbeWireSize));
        Assert.Equal(12, monitor.ResponseFramesSent);
        monitor.Tick(t + TimeSpan.FromSeconds(2));
        Assert.Equal(12, wires.Count(w => w.Length == AdaptivePathMonitor.ProbeWireSize));
    }
    [Fact]
    public void TwoCleanRoundsPauseOwnProbes_ButPeerSignalCanStillEnableOurSender()
    {
        var (client, server) = NewSessions();
        using var _c = client; using var _s = server;
        var wires = new List<byte[]>();
        var sender = new TunnelDatagramSender(client, w => wires.Add(w), sendWireFast: w => wires.Add(w.ToArray()), adaptive: true);
        var clientReceiver = new TunnelDatagramReceiver();
        var serverReceiver = new TunnelDatagramReceiver();
        var monitor = new AdaptivePathMonitor(sender, clientReceiver, "client", TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1));
        monitor.Tick(TimeSpan.FromSeconds(1));
        FeedReplies(client, server, clientReceiver, TakeNextRequest(server, serverReceiver, wires), 9);
        monitor.Tick(TimeSpan.FromSeconds(2.0));
        Assert.False(monitor.HealthProbesPaused);
        monitor.Tick(TimeSpan.FromSeconds(2.2));
        FeedReplies(client, server, clientReceiver, TakeNextRequest(server, serverReceiver, wires), 9);
        monitor.Tick(TimeSpan.FromSeconds(3.2));
        Assert.True(monitor.HealthProbesPaused);
        Assert.False(monitor.FecTriggered);
        Assert.Equal(0, monitor.Triggers);
        Assert.Equal(2, monitor.CompletedRounds);
        Assert.Equal(18, monitor.ProbeReplies);
        Assert.False(sender.FecEnabled);
        wires.Clear();
        // Long healthy/busy intervals no longer create probe bursts on the wire.
        foreach (int ms in new[] { 3300, 3800, 4500, 6000, 9000 }) monitor.Tick(TimeSpan.FromMilliseconds(ms));
        Assert.Empty(wires);
        Assert.Equal(2, monitor.CompletedRounds);
        // Pausing probes is not a loss latch: a peer that measured loss from us
        // can still request FEC for our egress.
        byte[] signal = server.Send(new[] { (byte)TunnelFrameType.AdaptiveFecSignal });
        clientReceiver.Accept(client, signal);
        Assert.True(clientReceiver.PeerRequestedFec);
        monitor.Tick(TimeSpan.FromSeconds(9.1));
        Assert.True(sender.FecEnabled);
        Assert.True(sender.HarqEnabled);
        Assert.Equal(1, monitor.Triggers);
        Assert.False(monitor.HealthProbesPaused);
        Assert.Empty(wires);
    }
}
