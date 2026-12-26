using System.Buffers.Binary;
using Xunit;

namespace TsubasaSharp.Transport.Tests;

public sealed class FecAndFrameTests
{
    [Fact]
    public void FecReceiver_RecoversDroppedSource_FromInitialRepairs()
    {
        DateTime t0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var sender = new FecSender(4, 2, TimeSpan.FromMilliseconds(25), harqEnabled: true);
        byte[][] payloads = Enumerable.Range(0, 4).Select(i => new byte[] { (byte)i, (byte)(i + 10), (byte)(i + 20) }).ToArray();
        var repairs = new List<FecRepairItem>();
        uint generation = 0;
        for (int i = 0; i < payloads.Length; i++)
        {
            List<FecRepairItem> more = sender.AddSource(payloads[i], t0, out uint g, out int index);
            Assert.Equal(0u, g);
            Assert.Equal(i, index);
            repairs.AddRange(more);
        }
        Assert.Equal(1, sender.NextGeneration);
        Assert.Equal(2, repairs.Count);
        foreach (FecRepairItem item in repairs)
        {
            Assert.Equal(generation, item.Generation);
            Assert.Equal((ushort)4, item.K);
            Assert.Equal(repairs[0].E, item.E);
            Assert.Equal(item.E, item.Coded.Length);
        }
        Assert.NotEqual(repairs[0].Seed, repairs[1].Seed);

        var receiver = new FecReceiver(harqEnabled: true);
        var delivered = new List<byte[]>();
        receiver.HandleSource(generation, 0, payloads[0], t0, delivered.Add);
        receiver.HandleSource(generation, 2, payloads[2], t0, delivered.Add);
        receiver.HandleSource(generation, 3, payloads[3], t0, delivered.Add);
        Assert.Equal(0, receiver.Recovered);
        receiver.HandleRepair(generation, repairs[0].K, repairs[0].E, repairs[0].Seed, repairs[0].Coded, t0, delivered.Add);
        Assert.Equal(1, receiver.Recovered);
        Assert.Contains(delivered, p => p.SequenceEqual(payloads[1]));
        Assert.Equal(4, delivered.Count);
        receiver.HandleSource(generation, 1, payloads[1], t0, delivered.Add);
        Assert.Equal(4, delivered.Count);
    }

    [Fact]
    public void FecSender_AnswerNack_RepliesWithFreshRepairsThatRecoverTheMissingSource()
    {
        DateTime t0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var sender = new FecSender(4, 0, TimeSpan.FromMilliseconds(25), harqEnabled: true);
        byte[][] payloads = Enumerable.Range(0, 4).Select(i => new byte[] { (byte)(i + 1), (byte)(i + 20), (byte)(i + 30) }).ToArray();
        List<FecRepairItem> initial = new();
        for (int i = 0; i < payloads.Length; i++) initial.AddRange(sender.AddSource(payloads[i], t0, out _, out _));
        Assert.Empty(initial);
        List<FecRepairItem> asked = sender.AnswerNack(new[] { new NackEntry(0, 3, 0) }, t0);
        Assert.NotEmpty(asked);
        Assert.All(asked, r => Assert.Equal(4, r.K));
        Assert.All(asked, r => Assert.True(r.Ordinal >= 0));

        var receiver = new FecReceiver(harqEnabled: true);
        var delivered = new List<byte[]>();
        receiver.HandleSource(0, 0, payloads[0], t0, delivered.Add);
        receiver.HandleSource(0, 1, payloads[1], t0, delivered.Add);
        receiver.HandleSource(0, 2, payloads[2], t0, delivered.Add);
        foreach (FecRepairItem item in asked)
        {
            receiver.HandleRepair(item.Generation, item.K, item.E, item.Seed, item.Coded, t0, delivered.Add);
            if (receiver.Recovered > 0) break;
        }
        Assert.Equal(1, receiver.Recovered);
        Assert.Contains(delivered, p => p.SequenceEqual(payloads[3]));
    }

    [Fact]
    public void ShortInnerData_IsReconstructedAgainstPeerAnchor_AndFecFramesRoundTrip()
    {
        var payload = new byte[] { 0x45, 0x00, 0x00, 0x1C, 1, 2, 3, 4, 5, 6, 7, 8 };
        uint anchor = 0x01000000;
        byte[] shortData = FrameCodec.BuildData(anchor + 2, payload, shortForm: true);
        Assert.Equal(0x14, shortData[0]);
        Assert.Equal(0x00, shortData[1]);
        Assert.Equal(0x00, shortData[2]);
        Assert.Equal(0x02, shortData[3]);
        Assert.True(FrameCodec.TryParse(shortData, wantsReport: false, shortAllowed: true, dataAnchor: anchor, fecAnchor: 0, out ParsedFrame? shortParsed));
        Assert.NotNull(shortParsed);
        Assert.Equal(anchor + 2, shortParsed!.Seq);
        Assert.Equal(payload, shortParsed.Data);
        Assert.Equal(anchor, PacketLayer.ReconstructLowBits(0x01000003, 0, 24));
        Assert.Equal(anchor - 2, PacketLayer.ReconstructLowBits(anchor + 0x10, 0xFFFFFE, 24));

        byte[] longData = FrameCodec.BuildData(anchor + 2, payload, shortForm: false);
        Assert.Equal(0x01, longData[0]);
        Assert.True(FrameCodec.TryParse(longData, false, shortAllowed: false, 0, 0, out ParsedFrame? longParsed));
        Assert.Equal(anchor + 2, longParsed!.Seq);
        Assert.Equal(payload, longParsed.Data);

        byte[] fecFrame = FrameCodec.BuildFecData(0x12345, 7, shortData, shortForm: true);
        Assert.True(FrameCodec.TryParse(fecFrame, false, shortAllowed: true, 0, 0x12300, out ParsedFrame? fecParsed));
        Assert.Equal(0x12345u, fecParsed!.FecGeneration);
        Assert.Equal(7, fecParsed.FecIndex);
        Assert.Equal(shortData, fecParsed.Data);
        Assert.True(FrameCodec.TryParse(fecParsed.Data, false, shortAllowed: true, anchor, 0, out ParsedFrame? innerParsed));
        Assert.Equal(anchor + 2, innerParsed!.Seq);
        Assert.Equal(payload, innerParsed.Data);
    }
}
