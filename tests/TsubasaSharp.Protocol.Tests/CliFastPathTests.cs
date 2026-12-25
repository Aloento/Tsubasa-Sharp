using System.Text;
using TsubasaSharp.Cli;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliFastPathTests
{
    private static Session NewSession(bool initiator)
    {
        byte[] c2s = new byte[32]; byte[] s2c = new byte[32];
        Array.Fill(c2s, (byte)0x31); Array.Fill(s2c, (byte)0x72);
        return Session.CreateFromKeys(0x11223344, initiator, 2, 0, 0, c2s, s2c);
    }

    private static byte[] Pattern(int length, int seed = 5)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++) data[i] = (byte)(i * 17 + seed);
        return data;
    }

    [Fact]
    public void FrameWriters_MatchAllocatingBuilders_AndDataViewFindsPayload()
    {
        byte[] data = Pattern(1100);
        byte[] expectedData = TunnelFrameCodec.BuildData(data, 0x12345678);
        Span<byte> actualData = stackalloc byte[TunnelFrameCodec.DataHeaderSize + data.Length];
        int dataLength = TunnelFrameCodec.BuildDataInto(actualData, data, 0x12345678);
        Assert.Equal(expectedData, actualData[..dataLength].ToArray());
        Assert.True(TunnelFrameCodec.TryParseDataView(expectedData, out uint seq, out ReadOnlySpan<byte> view));
        Assert.Equal(0x12345678u, seq);
        Assert.Equal(data, view.ToArray());

        byte[] expectedFrag = TunnelFrameCodec.BuildFrag(7, 3, 11, 100, data.AsSpan(11, 50));
        Span<byte> actualFrag = stackalloc byte[TunnelFrameCodec.FragHeaderSize + 50];
        int fragLength = TunnelFrameCodec.BuildFragInto(actualFrag, 7, 3, 11, 100, data.AsSpan(11, 50));
        Assert.Equal(expectedFrag, actualFrag[..fragLength].ToArray());
        Assert.False(TunnelFrameCodec.TryParseDataView(expectedFrag, out _, out _));

        // Optional fields sit after the body; the zero-copy view still exposes only the payload.
        byte[] fields = new byte[] { 0x10, 0x03, 1, 2, 3 };
        byte[] withFields = TunnelFrameCodec.BuildData(data.AsSpan(0, 33), 9, 80, fields, wantReport: true);
        Assert.True(TunnelFrameCodec.TryParseDataView(withFields, out uint s2, out ReadOnlySpan<byte> v2));
        Assert.Equal(9u, s2);
        Assert.Equal(data.AsSpan(0, 33).ToArray(), v2.ToArray());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(1100)]
    [InlineData(TunnelDatagramSender.MaxDataPayload)]
    public void FastData_MatchesGenericWireBytes_AndRoundTrips(int length)
    {
        using var fastSession = NewSession(true);
        using var genericSession = NewSession(true);
        var fastWires = new List<byte[]>();
        var fast = new TunnelDatagramSender(fastSession, _ => { }, 0, 16, false, w => fastWires.Add(w.ToArray()));
        var genericWires = new List<byte[]>();
        var generic = new TunnelDatagramSender(genericSession, w => genericWires.Add(w));
        byte[] payload = Pattern(length);
        for (int i = 0; i < 3; i++)
        {
            fast.Send(payload);
            generic.Send(payload);
            Assert.Equal(genericWires[^1], fastWires[^1]);
        }

        using var receiverSession = NewSession(false);
        var receiver = new TunnelDatagramReceiver();
        foreach (byte[] wire in fastWires)
        {
            var received = new List<byte[]>();
            Assert.Equal(1, receiver.AcceptFast(receiverSession, wire, p => received.Add(p.ToArray())));
            Assert.Equal(payload, Assert.Single(received));
        }
    }

    [Fact]
    public void FastLargeDatagram_UsesSameFragmentWireBytes_AndReassembles()
    {
        using var fastSession = NewSession(true);
        using var genericSession = NewSession(true);
        var fastWires = new List<byte[]>();
        var genericWires = new List<byte[]>();
        var fast = new TunnelDatagramSender(fastSession, _ => { }, 0, 16, false, w => fastWires.Add(w.ToArray()));
        var generic = new TunnelDatagramSender(genericSession, w => genericWires.Add(w));
        byte[] payload = Pattern(9000, 9);
        fast.Send(payload);
        generic.Send(payload);
        Assert.Equal(genericWires.Count, fastWires.Count);
        Assert.True(fastWires.Count > 1);
        for (int i = 0; i < fastWires.Count; i++) Assert.Equal(genericWires[i], fastWires[i]);

        using var receiverSession = NewSession(false);
        var receiver = new TunnelDatagramReceiver();
        var received = new List<byte[]>();
        foreach (byte[] wire in fastWires) receiver.AcceptFast(receiverSession, wire, p => received.Add(p.ToArray()));
        Assert.Equal(payload, Assert.Single(received));
    }

    [Fact]
    public void FastReceiver_HandlesPaddedFieldsFrames_AndRejectsDuplicatesAndTamper()
    {
        using var sender = NewSession(true);
        using var receiverSession = NewSession(false);
        var receiver = new TunnelDatagramReceiver();
        byte[] payload = Encoding.UTF8.GetBytes("field trailer");
        byte[] frame = TunnelFrameCodec.BuildData(payload, 0, 64, new byte[] { 0x17, 0x02, 1, 2 });
        byte[] wire = sender.Send(frame);
        var received = new List<byte[]>();
        Assert.Equal(1, receiver.AcceptFast(receiverSession, wire, p => received.Add(p.ToArray())));
        Assert.Equal(payload, Assert.Single(received));
        Assert.Equal(0, receiver.AcceptFast(receiverSession, wire, p => received.Clear()));

        byte[] next = sender.Send(TunnelFrameCodec.BuildData(payload, 1));
        next[^1] ^= 0x80;
        Assert.Equal(0, receiver.AcceptFast(receiverSession, next, p => received.Clear()));
        Assert.Single(received);

        // The failed packet must not have consumed its counter in the replay window.
        byte[] valid = sender.Send(TunnelFrameCodec.BuildData(payload, 2)); // counter 2; counter 1 was tampered
        Assert.Equal(1, receiver.AcceptFast(receiverSession, valid, p => received.Add(p.ToArray())));
        Assert.Equal(2, received.Count);
    }

    [Fact]
    public void FastSenderAndReceiver_UnfragmentedSteadyState_AllocateZeroBytes()
    {
        using var senderSession = NewSession(true);
        using var receiverSession = NewSession(false);
        const int warm = 256;
        const int count = 4096;
        const int attempts = 3;
        byte[] payload = Pattern(1100);
        long sinkTotal = 0;
        var sender = new TunnelDatagramSender(senderSession, _ => { }, 0, 16, false, w => sinkTotal += w.Length);
        for (int i = 0; i < warm; i++) sender.Send(payload);
        long sendBytes = 0;
        int measuredSends = 0;
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            long beforeSend = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < count; i++) sender.Send(payload);
            sendBytes = GC.GetAllocatedBytesForCurrentThread() - beforeSend;
            measuredSends += count;
            if (sendBytes == 0) break;
        }
        // Tiered JIT can promote the send loop after the first warmup and charge a one-time allocation to this thread.
        // A clean full window is steady state; a real per-packet allocation would repeat in every attempt.
        Assert.Equal(0, sendBytes);
        Assert.Equal((long)(warm + measuredSends) * (ProtocolConstants.DataOverhead + TunnelFrameCodec.DataHeaderSize + payload.Length), sinkTotal);

        var wires = new List<byte[]>();
        using var wireSender = NewSession(true);
        var collector = new TunnelDatagramSender(wireSender, w => wires.Add(w));
        for (int i = 0; i < warm + count * attempts; i++) collector.Send(payload);
        var receiver = new TunnelDatagramReceiver();
        long payloadBytes = 0; TunnelMessageSink sink = p => payloadBytes += p.Length;
        for (int i = 0; i < warm; i++) receiver.AcceptFast(receiverSession, wires[i], sink);
        long recvBytes = 0;
        int measuredReceives = 0;
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            int start = warm + attempt * count;
            long beforeRecv = GC.GetAllocatedBytesForCurrentThread();
            for (int i = start; i < start + count; i++) receiver.AcceptFast(receiverSession, wires[i], sink);
            recvBytes = GC.GetAllocatedBytesForCurrentThread() - beforeRecv;
            measuredReceives += count;
            if (recvBytes == 0) break;
        }
        Assert.Equal(0, recvBytes);
        Assert.Equal((long)(warm + measuredReceives) * payload.Length, payloadBytes);
    }
}
