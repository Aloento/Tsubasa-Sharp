using TsubasaSharp.Cli;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Protocol.Tests;

/// <summary>
/// End-to-end checks of the continuous (FieldFEC-declared) adaptive FEC hooks
/// between TunnelDatagramSender and TunnelDatagramReceiver. Policy arithmetic is
/// covered by AdaptiveFecPolicyTests; here the wire path is exercised.
/// </summary>
public sealed class CliContinuousAdaptiveFecTests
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
    public void ContinuousFec_IsExplicitOptIn_InitialAskKeepsWithHarq_RestSendsPlainData_AndDeclarationRidesNoneFrame()
    {
        var (client, server) = NewSessions();
        using var _c = client; using var _s = server;
        var wires = new List<byte[]>();
        var sender = new TunnelDatagramSender(client, w => wires.Add(w), sendWireFast: w => wires.Add(w.ToArray()));
        Assert.False(sender.ContinuousAdaptiveFecEnabled);
        Assert.False(sender.FecEnabled);
        Assert.Null(sender.AdaptiveFecController);
        Assert.False(sender.HarqEnabled);
        Assert.Empty(wires); // opting nothing in sends nothing; there is no default probe traffic

        var receiver = new TunnelDatagramReceiver(harq: true);
        Assert.True(receiver.HarqEnabled);
        Assert.False(receiver.PeerHarqAllowed); // peer has not declared HARQ yet

        var options = new FecAdaptiveOptions { MaxGeneration = 8, MaxRedundancy = 8, Harq = true };
        Assert.True(sender.EnableContinuousAdaptiveFec(options));
        Assert.False(sender.EnableContinuousAdaptiveFec(options)); // already configured
        Assert.True(sender.ContinuousAdaptiveFecEnabled);
        Assert.True(sender.FecEnabled);
        Assert.True(sender.HarqEnabled);
        sender.AttachAdaptivePeer(receiver);
        AdaptiveFecController controller = sender.AdaptiveFecController!;
        FecDeclaration initial = controller.CurrentDeclaration!.Value;
        Assert.True(initial.Keep); // no loss sample yet: the peer keeps its current redundancy
        Assert.True(initial.Harq);
        Assert.False(initial.Rest);
        Assert.Empty(wires);

        // A clean run of 3/target source packets earns Rest. The ask goes out on a
        // field-only None frame: rest-mode data frames carry no field trailer, so
        // otherwise the peer would never learn about rest or that it ended.
        TimeSpan t = TimeSpan.FromSeconds(1);
        Assert.True(sender.TickAdaptiveFec(t, FecLossSample.None, 3001, 3001, 0, 8, force: true));
        FecDeclaration rest = controller.CurrentDeclaration!.Value;
        Assert.True(rest.Rest);
        Assert.True(rest.Wide);
        Assert.False(rest.Keep);
        Assert.Equal(1, rest.Redundancy);
        byte[] declWire = Assert.Single(wires);
        Assert.Equal(0, receiver.AcceptFast(server, declWire, _ => { })); // no application payload
        Assert.Equal(rest, receiver.PeerFecDeclaration);
        Assert.True(receiver.PeerHarqAllowed); // peer declared Harq and local HARQ is on
        Assert.False(receiver.ReceivedFec);

        // The peer's calm ask is what puts OUR sender to rest; the two directions
        // adapt independently (our ask describes our inbound, not our egress).
        Assert.True(sender.ApplyPeerFecDeclaration(rest));
        Assert.True(controller.Sender.Resting);

        // In rest the sender emits plain DATA (no outer FEC). The receiver's fast
        // path delivers it unchanged and no FEC statistics are created.
        wires.Clear();
        sender.Send(Payload(200));
        sender.Flush();
        byte[] dataWire = Assert.Single(wires);
        var delivered = new List<byte[]>();
        Assert.Equal(1, receiver.AcceptFast(server, dataWire, p => delivered.Add(p.ToArray())));
        Assert.Equal(Payload(200), Assert.Single(delivered));
        Assert.False(receiver.ReceivedFec);

        // Inside the adapt interval and without loss the tick is a no-op...
        Assert.False(sender.TickAdaptiveFec(t + TimeSpan.FromMilliseconds(500), FecLossSample.None, 3001, 3001, 0, 8));
        // ...but one missing packet stirs the calm state and asks again at once.
        wires.Clear();
        Assert.True(sender.TickAdaptiveFec(t + TimeSpan.FromMilliseconds(600), FecLossSample.None, 3001, 3002, 0, 8));
        Assert.False(controller.CurrentDeclaration!.Value.Rest);
        Assert.True(controller.CurrentDeclaration!.Value.Keep); // no loss sample yet, just stirred
        byte[] wakeWire = Assert.Single(wires);
        Assert.Equal(0, receiver.AcceptFast(server, wakeWire, _ => { }));
        Assert.False(receiver.PeerFecDeclaration!.Value.Rest);

        // What the peer asks for changes this sender's egress: a nonzero redundancy
        // and its reported loss (spare rule) take effect only when not Keep.
        var peerAsk = new FecDeclaration(2, 30_000, FecDeclarationFlags.Harq, 1);
        Assert.True(sender.ApplyPeerFecDeclaration(peerAsk));
        Assert.Equal(peerAsk, controller.PeerDeclaration);
        Assert.Equal(2, controller.Sender.RepairCount);
        Assert.Equal(30_000, controller.Sender.EgressLossPpm);
        sender.Send(Payload(200)); // the next frame is outer FEC again
        byte[] fecAgain = wires[^1];
        using (Session observer = NewServerObserver())
            Assert.True(IsFecData(observer, fecAgain));
        Assert.Equal(1, receiver.AcceptFast(server, fecAgain, _ => { }));
    }

    private static Session NewServerObserver()
    {
        byte[] c2s = new byte[32]; byte[] s2c = new byte[32];
        Array.Fill(c2s, (byte)0x41); Array.Fill(s2c, (byte)0x73);
        return Session.CreateFromKeys(0x55667788, initiator: false, 2, 0, 0, c2s, s2c);
    }

    private static bool IsFecData(Session server, byte[] wire)
    {
        SessionOpenResult opened = server.Open(wire);
        return opened.Success && TunnelFrameCodec.ParsePlaintext(opened.Plaintext!).Frame!.Type == (byte)TunnelFrameType.FecData;
    }

    [Fact]
    public void Receiver_PeerHarqGate_BlocksNacksUntilPeerDeclaration_AndThenEmitsNacks()
    {
        var (client, server) = NewSessions();
        using var _c = client; using var _s = server;
        var wires = new List<byte[]>();
        // Fixed non-HARQ FEC: its outer frames carry no FieldFEC declaration.
        var sender = new TunnelDatagramSender(client, w => wires.Add(w), fecRepairs: 2, fecGeneration: 16);
        Assert.False(sender.ContinuousAdaptiveFecEnabled);
        TimeSpan now = TimeSpan.Zero;
        var receiver = new TunnelDatagramReceiver(harq: true, clock: () => now);
        Assert.True(receiver.HarqEnabled);
        Assert.False(receiver.PeerHarqAllowed);

        sender.Send(Payload(200)); // one FEC source, generation still open, no repair yet
        byte[] fecWire = Assert.Single(wires);
        Assert.Equal(1, receiver.AcceptFast(server, fecWire, _ => { })); // FEC source delivers its inner DATA
        Assert.True(receiver.ReceivedFec);
        Assert.False(receiver.PeerHarqAllowed);
        now = TimeSpan.FromMilliseconds(100); // settle elapsed; k is still unknown
        Assert.Empty(receiver.CollectDueNacks(now)); // peer never declared HARQ: no NACKs
        Assert.Empty(receiver.CollectNackFrames(now));

        // The peer declares FieldFEC Harq on a None frame (server -> client).
        var announced = new FecDeclaration(1, 0, FecDeclarationFlags.Harq, 1);
        byte[] declWire = server.Send(TunnelFrameCodec.BuildNone(0, FecFieldConfig.Build(announced)));
        Assert.Equal(0, receiver.AcceptFast(client, declWire, _ => { }));
        Assert.True(receiver.PeerHarqAllowed);
        Assert.Equal(announced, receiver.PeerFecDeclaration);

        IReadOnlyList<byte[]> frames = receiver.CollectNackFrames(now);
        byte[] nackFrame = Assert.Single(frames);
        ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(nackFrame);
        Assert.True(parsed.Success);
        Assert.Equal((byte)TunnelFrameType.Nack, parsed.Frame!.Type);
        Assert.Contains(new NackEntry(0, 1, 0), parsed.Frame.Nacks);

        // A non-HARQ local receiver never gains NACK capability from a peer field.
        var (client2, server2) = NewSessions();
        using var _c2 = client2; using var _s2 = server2;
        var plain = new TunnelDatagramReceiver(harq: false);
        byte[] ignoredWire = server2.Send(TunnelFrameCodec.BuildNone(0, FecFieldConfig.Build(announced)));
        plain.AcceptFast(client2, ignoredWire, _ => { });
        Assert.False(plain.HarqEnabled);
        Assert.False(plain.PeerHarqAllowed);
        Assert.Equal(announced, plain.PeerFecDeclaration); // declaration is still recorded

        // Fixed-FEC senders ignore peer declarations; only continuous control applies them.
        var fixedSender = new TunnelDatagramSender(client2, _ => { }, fecRepairs: 3, fecGeneration: 8);
        Assert.False(fixedSender.ApplyPeerFecDeclaration(announced));
        Assert.Null(fixedSender.AdaptiveFecController);
    }
}
