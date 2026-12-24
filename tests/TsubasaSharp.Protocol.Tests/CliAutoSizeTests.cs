using TsubasaSharp.Cli;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliAutoSizeTests
{
    private static Session NewSession(bool initiator, byte fill)
    {
        byte[] c2s = new byte[32]; byte[] s2c = new byte[32];
        Array.Fill(c2s, fill); Array.Fill(s2c, (byte)(fill + 1));
        return Session.CreateFromKeys(0x55667788, initiator, 2, 0, 0, c2s, s2c);
    }

    private static byte[] Pattern(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)(i * 13 + 7);
        return data;
    }

    [Fact]
    public void ApplyShape_SplitsOnlyInWindowFrames_AndRoundTrips()
    {
        using var senderSession = NewSession(true, 0x31);
        using var receiverSession = NewSession(false, 0x31);
        var wires = new List<byte[]>();
        var sender = new TunnelDatagramSender(senderSession, _ => { }, 0, 16, false, w => wires.Add(w.ToArray()));
        Assert.False(sender.ShapeEnabled);
        byte[] payload = Pattern(1100);
        sender.ApplyShape(new SizeWindow(897, 1200), 1200);
        Assert.True(sender.ShapeEnabled);
        sender.Send(payload);
        Assert.Equal(2, wires.Count);
        Assert.All(wires, w => Assert.InRange(w.Length, 1, 896));
        Assert.Equal(896, wires[0].Length);
        var receiver = new TunnelDatagramReceiver();
        var received = new List<byte[]>();
        foreach (byte[] w in wires) receiver.AcceptFast(receiverSession, w, p => received.Add(p.ToArray()));
        Assert.Equal(payload, Assert.Single(received));

        // 860 payload bytes produce wire 895: below the forbidden window, so one DATA frame.
        wires.Clear();
        sender.Send(Pattern(860));
        Assert.Equal(895, Assert.Single(wires).Length);

        sender.ApplyShape(default, 1200);
        Assert.False(sender.ShapeEnabled);
        wires.Clear();
        sender.Send(payload);
        Assert.Equal(1135, Assert.Single(wires).Length);
    }

    [Fact]
    public void Receiver_RoutesProbeRequestProbeAndSizesFields()
    {
        using var writer = NewSession(true, 0x42);
        using var readerSession = NewSession(false, 0x42);
        var receiver = new TunnelDatagramReceiver();
        uint? requestGeneration = null; SizeProbeSpec[]? specs = null;
        uint? probeGeneration = null; ushort? probeSize = null; SizeShapeField? shape = null;
        receiver.ProbeRequestReceived = (g, s) => { requestGeneration = g; specs = s; };
        receiver.ProbeReceived = (g, s) => { probeGeneration = g; probeSize = s; };
        receiver.ShapeReceived = f => shape = f;
        int delivered = 0;

        byte[] request = SizeProbeCodec.BuildProbeRequest(7, [new(1200, 2), new(512, 1)]);
        Assert.Equal(0, receiver.AcceptFast(readerSession, writer.Send(request), _ => delivered++));
        Assert.Equal(7u, requestGeneration);
        Assert.NotNull(specs);
        Assert.Equal(2, specs!.Length);
        Assert.Equal((ushort)1200, specs[0].Size);

        byte[] probe = SizeProbeCodec.BuildProbe(7, 1200, 1200 - 28);
        byte[] probeWire = writer.Send(probe);
        Assert.Equal(1200, probeWire.Length);
        Assert.Equal(0, receiver.AcceptFast(readerSession, probeWire, _ => delivered++));
        Assert.Equal(7u, probeGeneration);
        Assert.Equal((ushort)1200, probeSize);

        var declared = new SizeShapeField(3, new SizeWindow(897, 1200), 1200);
        byte[] fields = SizeProbeCodec.EncodeShapeField(declared);
        byte[] frame = TunnelFrameCodec.JoinFields([(byte)TunnelFrameType.None], fields);
        Assert.Equal(0, receiver.AcceptFast(readerSession, writer.Send(frame), _ => delivered++));
        Assert.Equal(declared, shape);
        Assert.Equal(0, delivered);
    }

    [Fact]
    public async Task BothPeers_CalibrateDropWindow_AndShapedTrafficUsesFragments()
    {
        using var clientSendSession = NewSession(true, 0x51);
        using var serverRecvSession = NewSession(false, 0x51);
        using var serverSendSession = NewSession(true, 0x61);
        using var clientRecvSession = NewSession(false, 0x61);
        int clientDelivered = 0, serverDelivered = 0;
        TunnelDatagramReceiver? serverReceiver = null;
        TunnelDatagramReceiver? clientReceiver = null;
        static bool Dropped(ReadOnlySpan<byte> wire) => wire.Length >= 1000; // simulated narrow drop window
        TunnelWireSink clientWire = w => { if (!Dropped(w)) serverReceiver!.AcceptFast(serverRecvSession, w, _ => Interlocked.Increment(ref serverDelivered)); };
        TunnelWireSink serverWire = w => { if (!Dropped(w)) clientReceiver!.AcceptFast(clientRecvSession, w, _ => Interlocked.Increment(ref clientDelivered)); };
        clientReceiver = new TunnelDatagramReceiver();
        serverReceiver = new TunnelDatagramReceiver();
        var clientSender = new TunnelDatagramSender(clientSendSession, w => { if (!Dropped(w)) serverReceiver.AcceptFast(serverRecvSession, w, _ => Interlocked.Increment(ref serverDelivered)); }, 0, 16, false, clientWire);
        var serverSender = new TunnelDatagramSender(serverSendSession, w => { if (!Dropped(w)) clientReceiver.AcceptFast(clientRecvSession, w, _ => Interlocked.Increment(ref clientDelivered)); }, 0, 16, false, serverWire);
        var clientCal = new PathSizeCalibrator(clientSender, "client");
        var serverCal = new PathSizeCalibrator(serverSender, "server");
        clientCal.Attach(clientReceiver);
        serverCal.Attach(serverReceiver);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task ct = clientCal.RunAsync(cts.Token);
        Task st = serverCal.RunAsync(cts.Token);
        try
        {
            long until = Environment.TickCount64 + 5000;
            while ((!clientSender.ShapeEnabled || !serverSender.ShapeEnabled) && Environment.TickCount64 < until)
                await Task.Delay(20);
            Assert.True(clientSender.ShapeEnabled, "client did not apply peer SIZES");
            Assert.True(serverSender.ShapeEnabled, "server did not apply peer SIZES");
            Assert.Equal(new SizeWindow(993, 1200), clientSender.ActiveShapeWindow);
            Assert.Equal(new SizeWindow(993, 1200), serverSender.ActiveShapeWindow);
            byte[] payload = Pattern(1100);
            clientSender.Send(payload);
            serverSender.Send(payload);
            serverSender.Send(payload); // duplicate-shaped app datagrams must also arrive
            Assert.Equal(1, serverDelivered);
            Assert.Equal(2, clientDelivered);
        }
        finally
        {
            cts.Cancel();
            try { await Task.WhenAll(ct, st); } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public void CommandLine_ParsesAutoSizeFlag()
    {
        RunOptions options = CommandLine.Parse(["client", "--listen", "127.0.0.1:41000", "--server", "127.0.0.1:41001", "--password", "local-test-value", "--auto-size"]);
        Assert.True(options.AutoSize);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["client", "--listen", "127.0.0.1:41000", "--server", "127.0.0.1:41001", "--password", "local-test-value", "--auto-size=1"]));
        Assert.False(CommandLine.Parse(["server", "--listen", "127.0.0.1:41000", "--upstream", "127.0.0.1:41001", "--password", "local-test-value"]).AutoSize);
    }
}
