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
    public async Task AdaptiveMonitor_NoReplies_EnablesFecAndHarqAfterDeadline()
    {
        var (client, server) = NewSessions();
        using var _c = client; using var _s = server;
        var wires = new List<byte[]>();
        var sender = new TunnelDatagramSender(client, w => wires.Add(w), sendWireFast: w => wires.Add(w.ToArray()), adaptive: true);
        var clientReceiver = new TunnelDatagramReceiver();
        var serverReceiver = new TunnelDatagramReceiver();
        var monitor = new AdaptivePathMonitor(sender, clientReceiver, "client", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1));
        monitor.Tick(TimeSpan.FromSeconds(1));
        Assert.False(sender.FecEnabled);
        byte[] requestWire = Assert.Single(wires);
        serverReceiver.Accept(server, requestWire);
        SizeProbeRequest request = Assert.Single(serverReceiver.TakeProbeRequests());
        Assert.Equal(1u, request.Generation);
        SizeProbeSpec spec = Assert.Single(request.Specs);
        Assert.Equal(AdaptivePathMonitor.ProbeWireSize, spec.Size);
        Assert.Equal(AdaptivePathMonitor.ProbeCount, spec.Count);
        monitor.Tick(TimeSpan.FromSeconds(1.5));
        Assert.False(sender.FecEnabled);
        monitor.Tick(TimeSpan.FromSeconds(2.0));
        Assert.False(sender.FecEnabled); // zero replies are inconclusive: the request itself may have been lost
        Assert.Equal(1, monitor.CompletedRounds);
        wires.Clear();
        monitor.Tick(TimeSpan.FromSeconds(2.2));
        serverReceiver.Accept(server, Assert.Single(wires));
        Assert.Equal(2u, Assert.Single(serverReceiver.TakeProbeRequests()).Generation);
        for (int i = 0; i < 12; i++)
        {
            byte[] probe = SizeProbeCodec.BuildProbe(2, AdaptivePathMonitor.ProbeWireSize, AdaptivePathMonitor.ProbeWireSize - ProtocolConstants.DataOverhead);
            clientReceiver.AcceptFast(client, server.Send(probe), _ => { });
        }
        monitor.Tick(TimeSpan.FromSeconds(3.3));
        Assert.True(sender.FecEnabled);
        Assert.True(sender.HarqEnabled);
        Assert.Equal(1, monitor.Triggers);
        Assert.Equal(2, monitor.CompletedRounds);
        wires.Clear();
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
    [InlineData(12, true)]
    [InlineData(13, false)]
    public async Task AdaptiveMonitor_ReplyRatioControlsTrigger(int replyCount, bool expectTrigger)
    {
        var (client, server) = NewSessions();
        using var _c = client; using var _s = server;
        var wires = new List<byte[]>();
        var sender = new TunnelDatagramSender(client, w => wires.Add(w), sendWireFast: w => wires.Add(w.ToArray()), adaptive: true);
        var clientReceiver = new TunnelDatagramReceiver();
        var serverReceiver = new TunnelDatagramReceiver();
        var monitor = new AdaptivePathMonitor(sender, clientReceiver, "client", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1));
        monitor.Tick(TimeSpan.FromSeconds(1));
        serverReceiver.Accept(server, Assert.Single(wires));
        uint generation = Assert.Single(serverReceiver.TakeProbeRequests()).Generation;
        for (int i = 0; i < replyCount; i++)
        {
            byte[] probe = SizeProbeCodec.BuildProbe(generation, AdaptivePathMonitor.ProbeWireSize, AdaptivePathMonitor.ProbeWireSize - ProtocolConstants.DataOverhead);
            byte[] replyWire = server.Send(probe);
            clientReceiver.AcceptFast(client, replyWire, _ => { });
        }
        monitor.Tick(TimeSpan.FromSeconds(2));
        Assert.Equal(replyCount, monitor.ProbeReplies);
        Assert.Equal(expectTrigger, sender.FecEnabled);
        Assert.Equal(expectTrigger, monitor.FecTriggered);
    }

    [Fact]
    public void AdaptiveTriggeredFec_ShrinksProtectedFramesAndRoundTripsThroughFecPath()
    {
        var (client, server) = NewSessions();
        using var _c = client; using var _s = server;
        var wires = new List<byte[]>();
        var sender = new TunnelDatagramSender(client, w => wires.Add(w), adaptive: true);
        var clientReceiver = new TunnelDatagramReceiver();
        var serverReceiver = new TunnelDatagramReceiver();
        var monitor = new AdaptivePathMonitor(sender, clientReceiver, "client", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1));
        monitor.Tick(TimeSpan.FromSeconds(1));
        serverReceiver.Accept(server, Assert.Single(wires));
        uint generation = Assert.Single(serverReceiver.TakeProbeRequests()).Generation;
        for (int i = 0; i < 12; i++)
        {
            byte[] probe = SizeProbeCodec.BuildProbe(generation, AdaptivePathMonitor.ProbeWireSize, AdaptivePathMonitor.ProbeWireSize - ProtocolConstants.DataOverhead);
            clientReceiver.AcceptFast(client, server.Send(probe), _ => { });
        }
        monitor.Tick(TimeSpan.FromSeconds(2));
        Assert.True(sender.FecEnabled);
        wires.Clear();
        byte[] payload = Payload(1100);
        sender.Send(payload);
        sender.Flush();
        Assert.NotEmpty(wires);
        // Default adaptive FEC payload cap is 1000 app bytes. A 1000-byte DATA
        // or a smaller FRAG plus wrappers/fields/repairs must stay within a 1056 wire-byte budget.
        Assert.All(wires, w => Assert.True(w.Length <= 1056, $"wire length {w.Length}"));
        var received = new List<byte[]>();
        foreach (byte[] wire in wires)
            received.AddRange(serverReceiver.Accept(server, wire));
        byte[] echoed = Assert.Single(received);
        Assert.Equal(payload, echoed);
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
        serverReceiver.Accept(server, Assert.Single(wires));
        uint generation = Assert.Single(serverReceiver.TakeProbeRequests()).Generation;
        // Trigger FEC/HARQ once with 12 of 16 replies (below the 80% threshold).
        for (int i = 0; i < 12; i++)
        {
            byte[] probe = SizeProbeCodec.BuildProbe(generation, AdaptivePathMonitor.ProbeWireSize, AdaptivePathMonitor.ProbeWireSize - ProtocolConstants.DataOverhead);
            clientReceiver.AcceptFast(client, server.Send(probe), _ => { });
        }
        TimeSpan triggerAt = TimeSpan.FromSeconds(2);
        monitor.Tick(triggerAt);
        Assert.True(sender.FecEnabled);
        Assert.True(sender.HarqEnabled);
        Assert.Equal(1, monitor.Triggers);
        Assert.Equal(1, monitor.CompletedRounds);
        Assert.Equal(12, monitor.ProbeReplies);
        uint latchedGeneration = monitor.CurrentGeneration;
        wires.Clear();
        // Even if the path becomes perfectly clean, the session stays latched.
        // Advance through two simulated hours of 50 ms ticks and inject healthy
        // replies for the old generation to prove they are ignored after the latch.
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
        Assert.Equal(1, monitor.CompletedRounds);
        Assert.Equal(12, monitor.ProbeReplies);
        Assert.Equal(latchedGeneration, monitor.CurrentGeneration);
        Assert.Empty(wires); // no new PROBEREQ/PROBE control traffic from this latched monitor
        // Application egress still uses the latched FEC/HARQ pipeline after the long run.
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
        monitor.Tick(TimeSpan.FromSeconds(1));
        // Tick also starts this side's own next probe round, so count only the sized replies.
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
}
