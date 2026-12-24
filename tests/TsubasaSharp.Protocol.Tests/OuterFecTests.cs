using TsubasaSharp.Crypto;

namespace TsubasaSharp.Protocol.Tests;

public class OuterFecTests
{
    private static byte[] Psk() => TestData.Fill(0x5A, ProtocolConstants.KeySize);

    private static byte[] InnerData(int index, int payloadLength = 32, int padTo = 0)
    {
        byte[] payload = new byte[payloadLength];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(index * 31 + i * 7 + 3);
        return TunnelFrameCodec.BuildData(payload, (uint)index, padTo);
    }

    private static TunnelFrame ParseFrame(byte[] plaintext)
    {
        ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(plaintext);
        Assert.True(parsed.Success);
        return parsed.Frame!;
    }

    [Fact]
    public void MtuBudget_LeavesRoomForWrappedSourceAndRepair()
    {
        int innerBudget = OuterFecSender.MaxInnerFrameBytesForMtu(1200);
        Assert.Equal(1157, innerBudget);
        Assert.Equal(1150, innerBudget - TunnelFrameCodec.DataHeaderSize);
        Assert.Equal(1144, innerBudget - TunnelFrameCodec.FragHeaderSize);
        // Worst-case outer FECDATA and FECREPAIR wire sizes with v2 AEAD overhead.
        Assert.Equal(1192, ProtocolConstants.DataOverhead + OuterFecSender.FecDataHeaderSize + innerBudget);
        Assert.Equal(1200, ProtocolConstants.DataOverhead + OuterFecSender.FecRepairHeaderSize + 2 + innerBudget);
    }

    [Fact]
    public void MaxSizedInnerFrame_RepairIsExactly1200WireBytes()
    {
        using var pair = TestData.Handshake(Psk());
        using Session client = pair.Client!;
        using Session server = pair.Server!;
        var sender = new OuterFecSender(2, 1, OuterFecSender.MaxInnerFrameBytesForMtu());
        var receiver = new OuterFecReceiver();
        byte[] inner = new byte[OuterFecSender.MaxInnerFrameBytesForMtu()];
        Array.Fill(inner, (byte)0xA5);

        IReadOnlyList<byte[]> wrapped = sender.Wrap(inner);
        Assert.Single(wrapped);
        byte[] sourceWire = client.Send(wrapped[0]);
        Assert.Equal(1192, sourceWire.Length);
        SessionOpenResult sourceOpened = server.Open(sourceWire);
        Assert.Equal(SessionOpenStatus.Ok, sourceOpened.Status);
        // Drop the source on purpose: the repair must rebuild its 1157 bytes.
        _ = ParseFrame(sourceOpened.Plaintext!);

        IReadOnlyList<byte[]> repairs = sender.Flush();
        Assert.Single(repairs);
        byte[] repairWire = client.Send(repairs[0]);
        Assert.Equal(1200, repairWire.Length);
        SessionOpenResult repairOpened = server.Open(repairWire);
        Assert.Equal(SessionOpenStatus.Ok, repairOpened.Status);
        IReadOnlyList<byte[]> delivered = receiver.Accept(ParseFrame(repairOpened.Plaintext!));
        Assert.Single(delivered);
        Assert.Equal(inner, delivered[0]);
        Assert.Equal(1, receiver.RecoveredSymbols);
    }

    [Fact]
    public void FullGeneration_LostSourceIsRebuiltFromRepair_AndDeliveredOnce()
    {
        using var pair = TestData.Handshake(Psk());
        using Session client = pair.Client!;
        using Session server = pair.Server!;
        var sender = new OuterFecSender(generationSources: 4, repairCount: 2);
        var receiver = new OuterFecReceiver();
        var expected = new List<byte[]>();
        var delivered = new List<byte[]>();

        for (int i = 0; i < 4; i++)
        {
            byte[] inner = InnerData(i);
            expected.Add(inner);
            IReadOnlyList<byte[]> outer = sender.Wrap(inner);
            Assert.Equal(i == 3 ? 3 : 1, outer.Count);
            for (int j = 0; j < outer.Count; j++)
            {
                byte[] wire = client.Send(outer[j]);
                Assert.InRange(wire.Length, 1, 1200);
                SessionOpenResult opened = server.Open(wire);
                Assert.Equal(SessionOpenStatus.Ok, opened.Status);
                TunnelFrame frame = ParseFrame(opened.Plaintext!);
                if (frame.Type == (byte)TunnelFrameType.FecData && frame.FecIdx == 1) continue; // simulate loss
                delivered.AddRange(receiver.Accept(frame));
            }
        }

        Assert.Equal(4, delivered.Count);
        Assert.Equal(4, delivered.Distinct(ByteArrayComparer.Instance).Count());
        Assert.Equal(expected.OrderBy(x => Convert.ToHexString(x)), delivered.OrderBy(x => Convert.ToHexString(x)));
        Assert.Equal(1, receiver.RecoveredSymbols);
        Assert.Equal(4, receiver.DeliveredSymbols);
        Assert.Equal(1, sender.GenerationsSealed);
        Assert.Equal(2, sender.RepairsSent);
    }

    [Fact]
    public void PartialGeneration_FlushRecoversTwoMissingSources_FromOneRepairDelivery()
    {
        using var pair = TestData.Handshake(Psk());
        using Session client = pair.Client!;
        using Session server = pair.Server!;
        var sender = new OuterFecSender(generationSources: 8, repairCount: 3);
        var receiver = new OuterFecReceiver();
        var expected = new List<byte[]>();
        var delivered = new List<byte[]>();
        var repairs = new List<TunnelFrame>();

        for (int i = 0; i < 4; i++)
        {
            byte[] inner = InnerData(i, payloadLength: i == 1 ? 1 : 47, padTo: 64); // padded inner frames
            expected.Add(inner);
            IReadOnlyList<byte[]> outer = sender.Wrap(inner);
            Assert.Single(outer);
            SessionOpenResult opened = server.Open(client.Send(outer[0]));
            Assert.Equal(SessionOpenStatus.Ok, opened.Status);
            TunnelFrame frame = ParseFrame(opened.Plaintext!);
            Assert.Equal((byte)TunnelFrameType.FecData, frame.Type);
            if (i == 1 || i == 3) continue; // lose source indices 1 and 3
            delivered.AddRange(receiver.Accept(frame));
        }
        Assert.Equal(2, delivered.Count);

        foreach (byte[] outer in sender.Flush())
        {
            SessionOpenResult opened = server.Open(client.Send(outer));
            Assert.Equal(SessionOpenStatus.Ok, opened.Status);
            TunnelFrame frame = ParseFrame(opened.Plaintext!);
            Assert.Equal((byte)TunnelFrameType.FecRepair, frame.Type);
            repairs.Add(frame);
            delivered.AddRange(receiver.Accept(frame));
        }

        Assert.Equal(3, repairs.Count);
        Assert.Equal(new ushort[] { 4, 4, 4 }, repairs.Select(r => r.FecK).ToArray());
        Assert.Equal(new ushort[] { 66, 66, 66 }, repairs.Select(r => r.FecE).ToArray());
        Assert.Equal(4, delivered.Count);
        Assert.Equal(expected.OrderBy(x => Convert.ToHexString(x)), delivered.OrderBy(x => Convert.ToHexString(x)));
        Assert.Equal(2, receiver.RecoveredSymbols);
    }

    [Fact]
    public void TwoFullGenerations_KeepLossesIndependent_AndRejectDuplicates()
    {
        using var pair = TestData.Handshake(Psk());
        using Session client = pair.Client!;
        using Session server = pair.Server!;
        var sender = new OuterFecSender(generationSources: 3, repairCount: 1);
        var receiver = new OuterFecReceiver();
        var expected = new List<byte[]>();
        var delivered = new List<byte[]>();
        var queuedByGeneration = new Dictionary<uint, List<TunnelFrame>>();
        var dropped = new HashSet<(uint, int)> { (0, 0), (1, 2) };

        for (int i = 0; i < 6; i++)
        {
            byte[] inner = InnerData(i, payloadLength: 20 + i * 13);
            expected.Add(inner);
            foreach (byte[] outer in sender.Wrap(inner))
            {
                SessionOpenResult opened = server.Open(client.Send(outer));
                Assert.Equal(SessionOpenStatus.Ok, opened.Status);
                TunnelFrame frame = ParseFrame(opened.Plaintext!);
                queuedByGeneration.TryAdd(frame.FecGen, new List<TunnelFrame>());
                queuedByGeneration[frame.FecGen].Add(frame);
            }
        }
        Assert.Equal(2, sender.GenerationsSealed);
        Assert.Equal(2, queuedByGeneration.Count);
        Assert.Equal(4, queuedByGeneration[1].Count); // 3 FECDATA + 1 FECREPAIR

        // Replay datagrams in an order where repairs precede some sources and duplicate messages are common.
        foreach (uint gen in new uint[] { 0, 1 })
        {
            List<TunnelFrame> frames = queuedByGeneration[gen];
            for (int index = frames.Count - 1; index >= 0; index--)
            {
                TunnelFrame frame = frames[index];
                if (frame.Type == (byte)TunnelFrameType.FecData && dropped.Contains((gen, frame.FecIdx))) continue;
                delivered.AddRange(receiver.Accept(frame));
                delivered.AddRange(receiver.Accept(frame)); // duplicate outer datagram must be inert
            }
        }

        Assert.Equal(6, delivered.Count);
        Assert.Equal(6, delivered.Distinct(ByteArrayComparer.Instance).Count());
        Assert.Equal(expected.OrderBy(x => Convert.ToHexString(x)), delivered.OrderBy(x => Convert.ToHexString(x)));
        Assert.Equal(2, receiver.RecoveredSymbols);
    }

    [Fact]
    public void InvalidOuterFrames_AreIgnored_AndFlushWithoutPendingIsEmpty()
    {
        var sender = new OuterFecSender(4, 2);
        Assert.Empty(sender.Flush());
        Assert.Equal(0, sender.GenerationsSealed);
        var receiver = new OuterFecReceiver();
        Assert.Empty(receiver.Accept(new TunnelFrame { Type = (byte)TunnelFrameType.FecData, FecGen = 7, FecIdx = ushort.MaxValue, Data = new byte[3] }));
        Assert.Empty(receiver.Accept(new TunnelFrame { Type = (byte)TunnelFrameType.FecRepair, FecGen = 7, FecK = 1, FecE = 99, FecSeed = 1, Data = new byte[2] }));
        Assert.Empty(receiver.Accept(new TunnelFrame { Type = (byte)TunnelFrameType.Data, Data = new byte[4] }));
        Assert.Empty(receiver.Accept(new TunnelFrame { Type = (byte)TunnelFrameType.FecRepair, FecGen = 7, FecK = 0, FecE = 0, FecSeed = 1, Data = Array.Empty<byte>() }));
    }

    [Fact]
    public void RepairCountAboveSourceCount_OnlyEmitsUsefulEquations()
    {
        var sender = new OuterFecSender(generationSources: 4, repairCount: 4);
        IReadOnlyList<byte[]> outer = sender.Wrap(InnerData(0));
        Assert.Single(outer);
        IReadOnlyList<byte[]> repairs = sender.Flush();
        Assert.Single(repairs);
        TunnelFrame frame = ParseFrame(repairs[0]);
        Assert.Equal((ushort)1, frame.FecK);
        Assert.Equal(1, sender.RepairsSent);
    }

    private sealed class ByteArrayComparer : IEqualityComparer<byte[]>
    {
        public static readonly ByteArrayComparer Instance = new();
        public bool Equals(byte[]? x, byte[]? y) => x == null ? y == null : y != null && x.AsSpan().SequenceEqual(y);
        public int GetHashCode(byte[] obj) => obj.Length == 0 ? 0 : HashCode.Combine(obj.Length, obj[0], obj[^1]);
    }
}
