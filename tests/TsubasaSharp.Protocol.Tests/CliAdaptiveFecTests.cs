using System.Buffers.Binary;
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

    private static byte[] Payload(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++) data[i] = (byte)(i * 13 + 7);
        return data;
    }

    private static void FeedReplies(Session client, Session server, TunnelDatagramReceiver receiver, uint generation, int count)
    {
        for (int i = 0; i < count; i++)
        {
            byte[] probe = SizeProbeCodec.BuildProbe(generation, AdaptivePathMonitor.ProbeWireSize, AdaptivePathMonitor.ProbeWireSize - ProtocolConstants.DataOverhead);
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
    public void AdaptiveMonitor_ZeroRepliesAreInconclusive_ThenTwoSevereRoundsEnableFec()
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
        Assert.True(sender.FecEnabled);
        Assert.True(sender.HarqEnabled);
        Assert.Equal(1, monitor.Triggers);
        Assert.Equal(3, monitor.CompletedRounds);
        sender.Send(Payload(1100));
        sender.Flush();
        Assert.Contains(wires, wire =>
        {
            SessionOpenResult opened = server.Open(wire);
            return opened.Success && TunnelFrameCodec.ParsePlaintext(opened.Plaintext!).Frame!.Type == (byte)TunnelFrameType.FecData;
        });
        Assert.Contains(wires, wire =>
        {
            SessionOpenResult opened = server.Open(wire);
            return opened.Success && TunnelFrameCodec.ParsePlaintext(opened.Plaintext!).Frame!.Type == (byte)TunnelFrameType.FecRepair;
        });
    }

    [Theory]
    [InlineData(8, true)]
    [InlineData(9, false)]
    public void AdaptiveMonitor_SevereDeliveryMustRepeatConsecutively(int replyCount, bool expectTrigger)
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
        Assert.Equal(expectTrigger, sender.FecEnabled);
        Assert.Equal(expectTrigger, monitor.FecTriggered);
        Assert.Equal(2, monitor.CompletedRounds);
    }

    [Fact]
    public void AdaptiveMonitor_SingleSevereRoundFollowedByCleanDoesNotTrigger()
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
        Assert.False(sender.FecEnabled); // clean round clears the severe streak
        monitor.Tick(TimeSpan.FromSeconds(3.4));
        FeedReplies(client, server, clientReceiver, TakeNextRequest(server, serverReceiver, wires), 8);
        monitor.Tick(TimeSpan.FromSeconds(4.4));
        Assert.False(sender.FecEnabled); // one severe round is not enough again
        monitor.Tick(TimeSpan.FromSeconds(4.6));
        FeedReplies(client, server, clientReceiver, TakeNextRequest(server, serverReceiver, wires), 9);
        monitor.Tick(TimeSpan.FromSeconds(5.6));
        Assert.False(sender.FecEnabled);
        Assert.Equal(0, monitor.Triggers);
        Assert.Equal(4, monitor.CompletedRounds);
        Assert.Equal(8 + 9 + 8 + 9, monitor.ProbeReplies);
    }

    [Fact]
    public void AdaptiveMonitor_AfterTrigger_IsOneWayLatchedAndStopsOwnDetection()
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
        Assert.False(sender.FecEnabled);
        monitor.Tick(TimeSpan.FromSeconds(1.95));
        FeedReplies(client, server, clientReceiver, TakeNextRequest(server, serverReceiver, wires), 8);
        TimeSpan triggerAt = TimeSpan.FromSeconds(2.7);
        monitor.Tick(triggerAt);
        Assert.True(sender.FecEnabled);
        Assert.True(sender.HarqEnabled);
        Assert.Equal(1, monitor.Triggers);
        Assert.Equal(2, monitor.CompletedRounds);
        Assert.Equal(16, monitor.ProbeReplies);
        uint latchedGeneration = monitor.CurrentGeneration;
        wires.Clear();
        for (int i = 1; i <= 144_000; i++)
        {
            TimeSpan now = triggerAt + TimeSpan.FromMilliseconds(i * 50);
            if ((i & 31) == 0)
            {
                byte[] healthy = SizeProbeCodec.BuildProbe(latchedGeneration, AdaptivePathMonitor.ProbeWireSize, AdaptivePathMonitor.ProbeWireSize - ProtocolConstants.DataOverhead);
                clientReceiver.AcceptFast(client, server.Send(healthy), _ => { });
            }
            monitor.Tick(now);
        }
        Assert.True(sender.FecEnabled);
        Assert.True(sender.HarqEnabled);
        Assert.True(monitor.FecTriggered);
        Assert.Equal(1, monitor.Triggers);
        Assert.Equal(2, monitor.CompletedRounds);
        Assert.Equal(16, monitor.ProbeReplies);
        Assert.Equal(latchedGeneration, monitor.CurrentGeneration);
        Assert.Empty(wires);
        sender.Send(Payload(1100));
        sender.Flush();
        var openedFrames = new List<byte>();
        foreach (byte[] wire in wires)
        {
            SessionOpenResult opened = server.Open(wire);
            Assert.True(opened.Success);
            openedFrames.Add(TunnelFrameCodec.ParsePlaintext(opened.Plaintext!).Frame!.Type);
        }
        Assert.Contains((byte)TunnelFrameType.FecData, openedFrames);
        Assert.Contains((byte)TunnelFrameType.FecRepair, openedFrames);
    }

    [Fact]
    public void AdaptiveMonitor_AnswersPeerProbeRequest_WithSizedAuthenticatedProbes()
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
    public void AdaptiveMonitor_PacesPeerProbeRepliesToAvoidMicroburstLoss()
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
    public void AdaptiveMonitor_EnablesSenderWhenPeerAlreadySendsFec()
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
        Assert.True(clientSender.FecEnabled);
        clientWires.Clear();
        clientSender.Send(Payload(1100));
        clientSender.Flush();
        Assert.NotEmpty(clientWires);
        foreach (byte[] wire in clientWires) serverReceiver.Accept(server, wire);
        Assert.True(serverReceiver.ReceivedFec);
        var serverWires = new List<byte[]>();
        var serverSender = new TunnelDatagramSender(server, w => serverWires.Add(w), adaptive: true);
        var serverMonitor = new AdaptivePathMonitor(serverSender, serverReceiver, "server");
        serverMonitor.Tick(TimeSpan.FromSeconds(3.3));
        Assert.True(serverSender.FecEnabled);
        Assert.True(serverSender.HarqEnabled);
        Assert.Equal(1, serverMonitor.Triggers);
        Assert.Empty(serverWires);
        serverSender.Send(Payload(321));
        serverSender.Flush();
        var received = new List<byte[]>();
        foreach (byte[] wire in serverWires) received.AddRange(clientReceiver.Accept(client, wire));
        Assert.Equal(Payload(321), Assert.Single(received));
    }
}
