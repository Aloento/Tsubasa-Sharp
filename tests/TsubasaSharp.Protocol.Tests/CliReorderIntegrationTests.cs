using System.Text;
using TsubasaSharp.Cli;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliReorderIntegrationTests
{
    private static TimeSpan Ms(double milliseconds) => TimeSpan.FromMilliseconds(milliseconds);
    private static string[] Texts(IEnumerable<byte[]> messages) => messages.Select(Encoding.UTF8.GetString).ToArray();

    private static (Session Sender, Session Receiver) NewSessions()
    {
        byte[] c2s = new byte[32];
        byte[] s2c = new byte[32];
        Array.Fill(c2s, (byte)0x11);
        Array.Fill(s2c, (byte)0x22);
        return (
            Session.CreateFromKeys(1, initiator: true, version: 2, localCapabilities: 0, peerCapabilities: 0, c2s, s2c),
            Session.CreateFromKeys(1, initiator: false, version: 2, localCapabilities: 0, peerCapabilities: 0, c2s, s2c));
    }

    [Fact]
    public void Receiver_DirectData_ReordersReleaseDueAndAcceptsLateWithinWindow()
    {
        var (senderSession, receiverSession) = NewSessions();
        using var sender = senderSession;
        using var receiver = receiverSession;
        TimeSpan now = Ms(1000);
        var config = new ReorderConfig(8, Ms(20), Ms(200));
        var rx = new TunnelDatagramReceiver(reorder: config, clock: () => now);
        Assert.True(rx.ReorderEnabled);

        byte[] w0 = sender.Send(TunnelFrameCodec.BuildData("zero"u8, 0));
        byte[] w1 = sender.Send(TunnelFrameCodec.BuildData("one"u8, 1));
        byte[] w2 = sender.Send(TunnelFrameCodec.BuildData("two"u8, 2));
        Assert.Empty(rx.Accept(receiver, w1));
        Assert.Equal(1, rx.ReorderPending);
        Assert.Empty(rx.Accept(receiver, w2));
        Assert.Equal(2, rx.ReorderPending);
        Assert.Empty(rx.ReleaseDue(now + Ms(19)));
        Assert.Equal(new[] { "one", "two" }, Texts(rx.ReleaseDue(now + Ms(20))));
        Assert.Equal(0, rx.ReorderPending);
        Assert.Empty(rx.ReleaseDue(now + Ms(200)));

        now += Ms(20);
        Assert.Equal(new[] { "zero" }, Texts(rx.Accept(receiver, w0)));
        Assert.Empty(rx.Accept(receiver, w0));
        Assert.Equal(0, rx.ReorderPending);
    }

    [Fact]
    public void Receiver_ReassembledFragmentsUseCompletingFrameSeqForReorder()
    {
        var (senderSession, receiverSession) = NewSessions();
        using var sender = senderSession;
        using var receiver = receiverSession;
        TimeSpan now = Ms(1000);
        var rx = new TunnelDatagramReceiver(reorder: new ReorderConfig(8, Ms(20), Ms(200)), clock: () => now);

        byte[] message = Encoding.UTF8.GetBytes("FRAGMENTED-ZERO");
        const int cut = 5;
        byte[] fragA = TunnelFrameCodec.BuildFrag(7, 0, 0, (ushort)message.Length, message.AsSpan(0, cut));
        byte[] fragB = TunnelFrameCodec.BuildFrag(7, 0, cut, (ushort)message.Length, message.AsSpan(cut));
        byte[] wFragA = sender.Send(fragA);
        byte[] wFragB = sender.Send(fragB);
        byte[] w1 = sender.Send(TunnelFrameCodec.BuildData("one"u8, 1));
        byte[] w2 = sender.Send(TunnelFrameCodec.BuildData("two"u8, 2));

        Assert.Empty(rx.Accept(receiver, w1));
        Assert.Equal(1, rx.ReorderPending);
        Assert.Empty(rx.Accept(receiver, w2));
        Assert.Equal(2, rx.ReorderPending);
        // The final fragment arrives second; the reassembler completes it with seq 0.
        Assert.Empty(rx.Accept(receiver, wFragB));
        Assert.Equal(2, rx.ReorderPending);
        Assert.Equal(new[] { "FRAGMENTED-ZERO", "one", "two" }, Texts(rx.Accept(receiver, wFragA)));
        Assert.Equal(0, rx.ReorderPending);
    }

    [Fact]
    public void Receiver_OuterFecRecoveredInnerFramesAreReorderedByInnerSeq()
    {
        var (senderSession, receiverSession) = NewSessions();
        using var sender = senderSession;
        using var receiver = receiverSession;
        TimeSpan now = Ms(1000);
        var rx = new TunnelDatagramReceiver(reorder: new ReorderConfig(8, Ms(20), Ms(200)), clock: () => now);
        var fec = new OuterFecSender(generationSources: 3, repairCount: 2, maxInnerFrameBytes: 1157);

        IReadOnlyList<byte[]> wrappedSeq2 = fec.Wrap(TunnelFrameCodec.BuildData("two"u8, 2));
        IReadOnlyList<byte[]> wrappedSeq0 = fec.Wrap(TunnelFrameCodec.BuildData("zero"u8, 0));
        IReadOnlyList<byte[]> wrappedSeq1 = fec.Wrap(TunnelFrameCodec.BuildData("one"u8, 1));
        Assert.Single(wrappedSeq2);
        Assert.Single(wrappedSeq0);
        Assert.Equal(3, wrappedSeq1.Count);

        // Only both repairs and the source with idx=2 arrive. The decoder emits that
        // source (seq 1) followed by reconstructed idx=0 (seq 2), idx=1 (seq 0);
        // the receive reorder must turn that into zero, one, two.
        byte[] wRepair0 = sender.Send(wrappedSeq1[1]);
        byte[] wRepair1 = sender.Send(wrappedSeq1[2]);
        byte[] wSourceSeq1 = sender.Send(wrappedSeq1[0]);
        Assert.Empty(rx.Accept(receiver, wRepair0));
        Assert.Empty(rx.Accept(receiver, wRepair1));
        Assert.Equal(new[] { "zero", "one", "two" }, Texts(rx.Accept(receiver, wSourceSeq1)));
        Assert.Equal(2, rx.RecoveredSymbols);
        Assert.Equal(0, rx.ReorderPending);
    }

    [Fact]
    public void Receiver_WithoutReorderConfig_KeepsImmediateArrivalOrder()
    {
        var (senderSession, receiverSession) = NewSessions();
        using var sender = senderSession;
        using var receiver = receiverSession;
        var rx = new TunnelDatagramReceiver();
        Assert.False(rx.ReorderEnabled);
        byte[] w0 = sender.Send(TunnelFrameCodec.BuildData("zero"u8, 0));
        byte[] w1 = sender.Send(TunnelFrameCodec.BuildData("one"u8, 1));
        byte[] w2 = sender.Send(TunnelFrameCodec.BuildData("two"u8, 2));
        Assert.Equal(new[] { "one" }, Texts(rx.Accept(receiver, w1)));
        Assert.Equal(new[] { "two" }, Texts(rx.Accept(receiver, w2)));
        Assert.Empty(rx.ReleaseDue());
        Assert.Equal(new[] { "zero" }, Texts(rx.Accept(receiver, w0)));
        Assert.Equal(0, rx.ReorderPending);
    }
}
