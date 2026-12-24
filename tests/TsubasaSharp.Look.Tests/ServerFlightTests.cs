using Xunit;

namespace TsubasaSharp.Look.Tests;

public sealed class ServerFlightTests
{
    private const byte RandomSeed = 0x42;

    [Fact]
    public void FullFlight_MatchesShapeExactly_AndCarriesReplyInFirstSuitableHandshake()
    {
        byte[] hello = TestTls.ServerHello(0x1301, 0x11ec, 1120);
        Assert.Equal(1210, hello.Length);
        LookServerHandshakeMaterial material = ShapeFactory.Material(hello);
        LookFirstFlightShape shape = ShapeFactory.BaseServerShape();
        Assert.True(LookServerFlightPlanner.TryCreate(shape, material, out LookServerFlightPlan? plan, out LookRejectReason reason, out string message));
        Assert.Equal(LookRejectReason.None, reason);
        Assert.Equal(string.Empty, message);
        Assert.NotNull(plan);
        Assert.Same(shape, plan!.Shape);
        Assert.Same(material, plan.Material);
        Assert.Equal(2, plan.ReplyDatagramIndex);
        Assert.Equal(0, plan.ReplyPacketIndex);
        Assert.Equal(1250, plan.ReplyPacketSize);
        Assert.Equal(6, plan.DatagramCount);
        Assert.Equal(6158, plan.TotalBytes);
        Assert.Equal(64, plan.PlannedReplyBodyLength);

        var builder = new LookServerFlightBuilder();
        var ledger = new AmplificationLedger();
        ledger.AccountReceived(2500);
        LookServerFlightResult result = builder.Build(shape, material, ledger, new SequenceRandom(RandomSeed));
        Assert.True(result.IsComplete);
        Assert.Equal(LookFlightStopReason.Complete, result.StopReason);
        Assert.True(result.ReplySent);
        Assert.Equal(6, result.Datagrams.Count);
        Assert.Equal(6, result.PlannedDatagrams);
        Assert.Equal(6, result.FirstUnsentDatagramIndex);
        Assert.Equal(6158, result.SentBytes);
        Assert.Equal(6158, result.PlannedBytes);
        Assert.Equal(new[] { 40, 1250, 1250, 1250, 1250, 1118 }, result.Datagrams.Select(d => d.Length).ToArray());
        Assert.Equal(6158, ledger.SentBytes);
        Assert.Equal(2500, ledger.ReceivedBytes);
        Assert.Equal(1342, ledger.RemainingBudget);

        LookServerFlightInspection inspection = LookServerFlightInspector.Inspect(result.Datagrams, ShapeFactory.ClientDcid);
        Assert.False(inspection.IsRetry);
        Assert.Equal(ShapeFactory.ServerScid, inspection.ServerSourceConnectionId);
        Assert.Equal(hello, inspection.ServerHelloStream);
        Assert.Equal(1210, inspection.HelloCryptoBytes);
        Assert.NotNull(inspection.ServerHello);
        Assert.Equal((ushort)0x1301, inspection.ServerHello!.Suite);
        Assert.Equal((ushort)0x11ec, inspection.ServerHello.Group);
        Assert.Equal(1120, inspection.ServerHello.KeyShareLength);
        Assert.Equal(1210, inspection.ServerHello.HelloLength);
        Assert.False(inspection.ServerHello.IsHelloRetryRequest);
        Assert.Equal(new[] { 40, 1250, 1250, 1250, 1250, 1118 }, inspection.Datagrams.Select(d => d.Size).ToArray());
        Assert.Equal(QuicPacketClass.Initial, inspection.Datagrams[0].Packets[0].Class);
        Assert.True(inspection.Datagrams[0].Packets[0].Acknowledges);
        Assert.Equal(QuicPacketClass.Initial, inspection.Datagrams[1].Packets[0].Class);
        Assert.False(inspection.Datagrams[1].Packets[0].Acknowledges);
        Assert.Equal(new[] { new CryptoRange(0, 1210) }, inspection.Datagrams[1].Packets[0].Crypto);
        Assert.Equal(QuicPacketClass.Handshake, inspection.Datagrams[2].Packets[0].Class);
        Assert.Equal(QuicPacketClass.Handshake, inspection.Datagrams[3].Packets[0].Class);
        Assert.Equal(QuicPacketClass.ShortHeader, inspection.Datagrams[4].Packets[0].Class);
        Assert.Equal(QuicPacketClass.Handshake, inspection.Datagrams[5].Packets[0].Class);

        LookShapeComparison comparison = LookShapeComparer.Compare(shape, new LookFirstFlightShape(inspection.Datagrams), clientBytes: 2500);
        Assert.True(comparison.DatagramCountMatch);
        Assert.True(comparison.ByteLengthsMatch);
        Assert.True(comparison.PacketClassesMatch);
        Assert.Equal(0L, comparison.QuadraticSizeDeviation);
        Assert.True(comparison.WithinThreeTimes);

        (QuicInitialKeys _, QuicInitialKeys serverKeys) = QuicInitialKeys.Derive(ShapeFactory.ClientDcid);
        long largest = -1;
        OpenedInitial first = TestWire.OpenInitial(serverKeys, result.Datagrams[0], ref largest);
        Assert.Equal(0UL, first.PacketNumber);
        Assert.Equal(40, first.PacketLength);
        Assert.Equal(new byte[] { 0x02, 0x01, 0x00, 0x00, 0x00 }, first.Payload);
        OpenedInitial second = TestWire.OpenInitial(serverKeys, result.Datagrams[1], ref largest);
        Assert.Equal(1UL, second.PacketNumber);
        Assert.Equal(1250, second.PacketLength);
        Assert.Equal(1215, second.Payload.Length);
        Assert.Equal(0, second.Payload[^1]);

        Assert.True(QuicHandshakePacket.TryOpen(ShapeFactory.HpKey, result.Datagrams[2], out uint replyPn, out byte[] replyBody));
        Assert.Equal(0u, replyPn);
        Assert.Equal(1229, replyBody.Length);
        Assert.Equal(material.ReplyBody, replyBody.Take(64).ToArray());
        Assert.True(QuicHandshakePacket.TryOpen(ShapeFactory.HpKey, result.Datagrams[3], out uint filler1Pn, out byte[] filler1Body));
        Assert.Equal(1u, filler1Pn);
        Assert.Equal(1229, filler1Body.Length);
        Assert.NotEqual(material.ReplyBody, filler1Body.Take(64).ToArray());
        Assert.Equal(0x40, result.Datagrams[4][0] & 0xc0);
        Assert.True(QuicHandshakePacket.TryOpen(ShapeFactory.HpKey, result.Datagrams[5], out uint filler2Pn, out byte[] filler2Body));
        Assert.Equal(2u, filler2Pn);
        Assert.Equal(1097, filler2Body.Length);
        Assert.NotEqual(material.ReplyBody, filler2Body.Take(64).ToArray());
    }

    [Fact]
    public void HelloAcrossTwoExplicitInitialRanges_FitsExactlyAtBudget()
    {
        byte[] hello = TestTls.ServerHello();
        Assert.Equal(122, hello.Length);
        LookServerHandshakeMaterial material = ShapeFactory.Material(hello);
        var shape = new LookFirstFlightShape([
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, false, new CryptoRange(0, 60))]),
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, false, new CryptoRange(60, 62))]),
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Handshake, 1250)]),
        ]);
        Assert.True(LookServerFlightPlanner.TryCreate(shape, material, out LookServerFlightPlan? plan, out _, out _));
        Assert.Equal(2, plan!.ReplyDatagramIndex);
        var ledger = new AmplificationLedger();
        ledger.AccountReceived(1250); // budget 3750 == planned total
        LookServerFlightResult result = new LookServerFlightBuilder().Build(plan, ledger, new SequenceRandom(RandomSeed));
        Assert.True(result.IsComplete);
        Assert.Equal(3750, result.SentBytes);
        Assert.Equal(0, ledger.RemainingBudget);
        Assert.Equal(3, result.Datagrams.Count);

        LookServerFlightInspection inspection = LookServerFlightInspector.Inspect(result.Datagrams, ShapeFactory.ClientDcid);
        Assert.Equal(hello, inspection.ServerHelloStream);
        Assert.Equal(122, inspection.HelloCryptoBytes);
        Assert.NotNull(inspection.ServerHello);
        Assert.Equal(122, inspection.ServerHello!.HelloLength);
        Assert.Equal(new[] { new CryptoRange(0, 60) }, inspection.Datagrams[0].Packets[0].Crypto);
        Assert.Equal(new[] { new CryptoRange(60, 62) }, inspection.Datagrams[1].Packets[0].Crypto);

        var tooLittle = new AmplificationLedger();
        tooLittle.AccountReceived(1249); // budget 3747 < 3750
        LookServerFlightResult truncated = new LookServerFlightBuilder().Build(plan, tooLittle, new SequenceRandom(RandomSeed));
        Assert.False(truncated.IsComplete);
        Assert.False(truncated.ReplySent);
        Assert.Equal(2, truncated.Datagrams.Count);
        Assert.Equal(2500, truncated.SentBytes);
        Assert.Equal(1247, tooLittle.RemainingBudget);
        Assert.Equal(2, truncated.FirstUnsentDatagramIndex);
    }

    [Fact]
    public void CoalescedPackets_PreserveClassesZeroPaddingAndReplySlot()
    {
        byte[] hello = TestTls.ServerHello();
        var clientScid = new byte[] { 0xb1, 0xb2, 0xb3, 0xb4, 0xb5, 0xb6, 0xb7, 0xb8 };
        LookServerHandshakeMaterial material = ShapeFactory.Material(hello) with { ClientSourceConnectionId = clientScid };
        var shape = new LookFirstFlightShape([
            new LookDatagramShape(1250, [
                LookPacketShape.Of(QuicPacketClass.Initial, 300, true, new CryptoRange(0, 122)),
                LookPacketShape.Of(QuicPacketClass.Handshake, 700),
                LookPacketShape.Of(QuicPacketClass.ZeroPadding, 250),
            ]),
            new LookDatagramShape(1250, [
                LookPacketShape.Of(QuicPacketClass.Handshake, 1000),
                LookPacketShape.Of(QuicPacketClass.ShortHeader, 250),
            ]),
        ]);
        Assert.True(LookServerFlightPlanner.TryCreate(shape, material, out LookServerFlightPlan? plan, out LookRejectReason reason, out _));
        Assert.Equal(LookRejectReason.None, reason);
        Assert.Equal(0, plan!.ReplyDatagramIndex);
        Assert.Equal(1, plan.ReplyPacketIndex);
        Assert.Equal(700, plan.ReplyPacketSize);

        var ledger = new AmplificationLedger();
        ledger.AccountReceived(2500);
        LookServerFlightResult result = new LookServerFlightBuilder().Build(plan, ledger, new SequenceRandom(RandomSeed));
        Assert.True(result.IsComplete);
        Assert.True(result.ReplySent);
        Assert.Equal(2500, result.SentBytes);
        byte[] d0 = result.Datagrams[0];
        byte[] d1 = result.Datagrams[1];
        Assert.Equal(1250, d0.Length);
        Assert.Equal(1250, d1.Length);

        (QuicInitialKeys _, QuicInitialKeys serverKeys) = QuicInitialKeys.Derive(ShapeFactory.ClientDcid);
        long largest = -1;
        OpenedInitial initial = TestWire.OpenInitial(serverKeys, d0, ref largest);
        Assert.Equal(0UL, initial.PacketNumber);
        Assert.Equal(300, initial.PacketLength);
        Assert.Equal(257, initial.Payload.Length);
        var ranges = new List<CryptoRange>();
        var data = new List<(int Offset, byte[] Data)>();
        Assert.True(QuicFrameParser.TryParse(initial.Payload, ranges, data, out bool acknowledges));
        Assert.True(acknowledges);
        Assert.Equal(new[] { new CryptoRange(0, 122) }, ranges);
        Assert.Single(data);
        Assert.Equal(hello, data[0].Data);
        int framesLength = 5 + QuicFrames.CryptoFrameSize(0, 122);
        Assert.Equal(131, framesLength);
        Assert.All(initial.Payload.Skip(framesLength), b => Assert.Equal((byte)0, b));

        Assert.True(QuicHandshakePacket.TryOpen(material.HandshakeProtectionKey, d0.AsSpan(300, 700), out uint replyPn, out byte[] replyBody));
        Assert.Equal(0u, replyPn);
        Assert.Equal(671, replyBody.Length);
        Assert.Equal(material.ReplyBody, replyBody.Take(64).ToArray());
        Assert.All(d0.AsSpan(1000, 250).ToArray(), b => Assert.Equal((byte)0, b));

        Assert.True(QuicHandshakePacket.TryOpen(material.HandshakeProtectionKey, d1.AsSpan(0, 1000), out uint fillerPn, out byte[] fillerBody));
        Assert.Equal(1u, fillerPn);
        Assert.Equal(971, fillerBody.Length);
        Assert.Equal(0x40, d1[1000] & 0xc0);

        LookServerFlightInspection inspection = LookServerFlightInspector.Inspect(result.Datagrams, ShapeFactory.ClientDcid);
        Assert.False(inspection.IsRetry);
        Assert.Equal(hello, inspection.ServerHelloStream);
        Assert.Equal(122, inspection.HelloCryptoBytes);
        Assert.Equal(3, inspection.Datagrams[0].Packets.Count);
        Assert.Equal(QuicPacketClass.Initial, inspection.Datagrams[0].Packets[0].Class);
        Assert.Equal(300, inspection.Datagrams[0].Packets[0].Size);
        Assert.Equal(QuicPacketClass.Handshake, inspection.Datagrams[0].Packets[1].Class);
        Assert.Equal(700, inspection.Datagrams[0].Packets[1].Size);
        Assert.Equal(QuicPacketClass.ZeroPadding, inspection.Datagrams[0].Packets[2].Class);
        Assert.Equal(250, inspection.Datagrams[0].Packets[2].Size);
        Assert.Equal(2, inspection.Datagrams[1].Packets.Count);
        Assert.Equal(QuicPacketClass.Handshake, inspection.Datagrams[1].Packets[0].Class);
        Assert.Equal(QuicPacketClass.ShortHeader, inspection.Datagrams[1].Packets[1].Class);
        LookShapeComparison comparison = LookShapeComparer.Compare(shape, new LookFirstFlightShape(inspection.Datagrams));
        Assert.True(comparison.ByteLengthsMatch);
        Assert.True(comparison.PacketClassesMatch);
        Assert.Equal(0L, comparison.QuadraticSizeDeviation);
    }

    [Fact]
    public void FirstSuitableHandshake_IsSelected_SmallerHandshakesAreFiller()
    {
        LookServerHandshakeMaterial material = ShapeFactory.Material(TestTls.ServerHello());
        var shape = new LookFirstFlightShape([
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, acknowledges: true, new CryptoRange(0, 0))]),
            new LookDatagramShape(80, [LookPacketShape.Of(QuicPacketClass.Handshake, 80)]),
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Handshake, 1250)]),
            new LookDatagramShape(100, [LookPacketShape.Of(QuicPacketClass.Handshake, 100)]),
        ]);
        Assert.True(LookServerFlightPlanner.TryCreate(shape, material, out LookServerFlightPlan? plan, out _, out _));
        Assert.Equal(2, plan!.ReplyDatagramIndex);
        Assert.Equal(0, plan.ReplyPacketIndex);
        var ledger = new AmplificationLedger();
        ledger.AccountReceived(1000);
        LookServerFlightResult result = new LookServerFlightBuilder().Build(plan, ledger, new SequenceRandom(RandomSeed));
        Assert.True(result.IsComplete);
        Assert.True(result.ReplySent);
        Assert.True(QuicHandshakePacket.TryOpen(material.HandshakeProtectionKey, result.Datagrams[1], out uint smallPn, out byte[] smallBody));
        Assert.Equal(1u, smallPn);
        Assert.Equal(59, smallBody.Length);
        Assert.NotEqual(material.ReplyBody, smallBody.Take(64).ToArray());
        Assert.True(QuicHandshakePacket.TryOpen(material.HandshakeProtectionKey, result.Datagrams[2], out uint replyPn, out byte[] replyBody));
        Assert.Equal(0u, replyPn);
        Assert.Equal(material.ReplyBody, replyBody.Take(64).ToArray());
        Assert.True(QuicHandshakePacket.TryOpen(material.HandshakeProtectionKey, result.Datagrams[3], out uint lastPn, out _));
        Assert.Equal(2u, lastPn);
    }

    [Fact]
    public void LedgerTruncatesAtDatagramBoundaries_AndNeverSendsMoreThanThreeTimes()
    {
        byte[] hello = TestTls.ServerHello(0x1301, 0x11ec, 1120);
        LookServerHandshakeMaterial material = ShapeFactory.Material(hello);
        LookFirstFlightShape shape = ShapeFactory.BaseServerShape();
        LookServerFlightResult full = new LookServerFlightBuilder().Build(shape, material, ReceivedLedger(2500), new SequenceRandom(0x55));
        Assert.True(full.IsComplete);
        Assert.Equal(6158, full.SentBytes);

        var ledger1000 = ReceivedLedger(1000);
        LookServerFlightResult r1000 = new LookServerFlightBuilder().Build(shape, material, ledger1000, new SequenceRandom(0x55));
        Assert.False(r1000.IsComplete);
        Assert.True(r1000.ReplySent);
        Assert.Equal(LookFlightStopReason.AmplificationBudgetExhausted, r1000.StopReason);
        Assert.Equal(3, r1000.Datagrams.Count);
        Assert.Equal(3, r1000.FirstUnsentDatagramIndex);
        Assert.Equal(2540, r1000.SentBytes);
        Assert.Equal(6158, r1000.PlannedBytes);
        Assert.Equal(6, r1000.PlannedDatagrams);
        Assert.Equal(2540, ledger1000.SentBytes);
        Assert.Equal(460, ledger1000.RemainingBudget);
        for (int i = 0; i < 3; i++)
            Assert.Equal(full.Datagrams[i], r1000.Datagrams[i]);

        var ledger2000 = ReceivedLedger(2000);
        LookServerFlightResult r2000 = new LookServerFlightBuilder().Build(shape, material, ledger2000, new SequenceRandom(0x55));
        Assert.False(r2000.IsComplete);
        Assert.True(r2000.ReplySent);
        Assert.Equal(5, r2000.Datagrams.Count);
        Assert.Equal(5, r2000.FirstUnsentDatagramIndex);
        Assert.Equal(5040, r2000.SentBytes);
        Assert.Equal(960, ledger2000.RemainingBudget);
        for (int i = 0; i < 5; i++)
            Assert.Equal(full.Datagrams[i], r2000.Datagrams[i]);

        var ledger2052 = ReceivedLedger(2052);
        LookServerFlightResult r2052 = new LookServerFlightBuilder().Build(shape, material, ledger2052, new SequenceRandom(0x55));
        Assert.False(r2052.IsComplete);
        Assert.Equal(5, r2052.Datagrams.Count);
        Assert.Equal(1116, ledger2052.RemainingBudget);
        Assert.Equal(6156L, ledger2052.ReceivedBytes * AmplificationLedger.AmplificationFactor);

        var ledger2053 = ReceivedLedger(2053);
        LookServerFlightResult r2053 = new LookServerFlightBuilder().Build(shape, material, ledger2053, new SequenceRandom(0x55));
        Assert.True(r2053.IsComplete);
        Assert.Equal(LookFlightStopReason.Complete, r2053.StopReason);
        Assert.Equal(6158, ledger2053.SentBytes);
        Assert.Equal(1, ledger2053.RemainingBudget);

        var ledger0 = new AmplificationLedger();
        LookServerFlightResult r0 = new LookServerFlightBuilder().Build(shape, material, ledger0, new SequenceRandom(0x55));
        Assert.False(r0.IsComplete);
        Assert.False(r0.ReplySent);
        Assert.Empty(r0.Datagrams);
        Assert.Equal(0, r0.FirstUnsentDatagramIndex);
        Assert.Equal(0, r0.SentBytes);
        Assert.Equal(LookFlightStopReason.AmplificationBudgetExhausted, r0.StopReason);

        var ledger13 = ReceivedLedger(13);
        LookServerFlightResult r13 = new LookServerFlightBuilder().Build(shape, material, ledger13, new SequenceRandom(0x55));
        Assert.Empty(r13.Datagrams);
        Assert.Equal(39, ledger13.RemainingBudget);
        var ledger14 = ReceivedLedger(14);
        LookServerFlightResult r14 = new LookServerFlightBuilder().Build(shape, material, ledger14, new SequenceRandom(0x55));
        Assert.Single(r14.Datagrams);
        Assert.Equal(40, r14.SentBytes);
        Assert.False(r14.ReplySent);
        Assert.Equal(1, r14.FirstUnsentDatagramIndex);
        Assert.Equal(2, ledger14.RemainingBudget);
    }

    [Fact]
    public void RandomContent_ChangesOnlyWhereFillerIsAllowed()
    {
        byte[] hello = TestTls.ServerHello(0x1301, 0x11ec, 1120);
        LookServerHandshakeMaterial material = ShapeFactory.Material(hello);
        LookFirstFlightShape shape = ShapeFactory.BaseServerShape();
        LookServerFlightResult a = new LookServerFlightBuilder().Build(shape, material, ReceivedLedger(2500), new SequenceRandom(0x21));
        LookServerFlightResult b = new LookServerFlightBuilder().Build(shape, material, ReceivedLedger(2500), new SequenceRandom(0x22));
        Assert.Equal(a.Datagrams[0], b.Datagrams[0]);
        Assert.Equal(a.Datagrams[1], b.Datagrams[1]);
        Assert.NotEqual(a.Datagrams[2], b.Datagrams[2]);
        Assert.NotEqual(a.Datagrams[3], b.Datagrams[3]);
        Assert.NotEqual(a.Datagrams[4], b.Datagrams[4]);
        Assert.NotEqual(a.Datagrams[5], b.Datagrams[5]);
        Assert.True(QuicHandshakePacket.TryOpen(material.HandshakeProtectionKey, a.Datagrams[2], out _, out byte[] aBody));
        Assert.True(QuicHandshakePacket.TryOpen(material.HandshakeProtectionKey, b.Datagrams[2], out _, out byte[] bBody));
        Assert.Equal(material.ReplyBody, aBody.Take(64).ToArray());
        Assert.Equal(material.ReplyBody, bBody.Take(64).ToArray());
        Assert.Equal(0x40, a.Datagrams[4][0] & 0xc0);
        Assert.Equal(0x40, b.Datagrams[4][0] & 0xc0);
    }

    [Fact]
    public void InterfaceAndDefaultBuilder_ProduceCompleteFlight()
    {
        byte[] hello = TestTls.ServerHello(0x1301, 0x11ec, 1120);
        LookServerHandshakeMaterial material = ShapeFactory.Material(hello);
        LookFirstFlightShape shape = ShapeFactory.BaseServerShape();
        IServerFirstFlightBuilder viaInterface = new LookServerFlightBuilder(new SequenceRandom(0x21));
        var ledger = ReceivedLedger(2500);
        IReadOnlyList<byte[]> datagrams = viaInterface.Build(shape, material, ledger);
        Assert.Equal(6, datagrams.Count);
        Assert.Equal(6158, datagrams.Sum(d => d.Length));
        Assert.Equal(6158, ledger.SentBytes);

        var defaultLedger = ReceivedLedger(2500);
        LookServerFlightResult byDefault = new LookServerFlightBuilder().Build(shape, material, defaultLedger);
        Assert.True(byDefault.IsComplete);
        Assert.Equal(6158, byDefault.SentBytes);
    }

    [Fact]
    public void Planner_RejectsCapacityViolations()
    {
        LookServerHandshakeMaterial material = ShapeFactory.Material(TestTls.ServerHello(0x1301, 0x11ec, 1120)); // 1210-byte hello
        AssertPlanRejected(ShapeFactory.MinimalSample(), material, LookRejectReason.InitialCapacityInsufficient);

        LookServerHandshakeMaterial small = ShapeFactory.Material(TestTls.ServerHello());
        var tinyInitial = new LookFirstFlightShape([
            new LookDatagramShape(10, [LookPacketShape.Of(QuicPacketClass.Initial, 10, acknowledges: true, new CryptoRange(0, 0))]),
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Handshake, 1250)]),
        ]);
        AssertPlanRejected(tinyInitial, small, LookRejectReason.InitialCapacityInsufficient);

        var handshakeTooSmall = new LookFirstFlightShape([
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, acknowledges: true, new CryptoRange(0, 0))]),
            new LookDatagramShape(36, [LookPacketShape.Of(QuicPacketClass.Handshake, 36)]),
        ]);
        AssertPlanRejected(handshakeTooSmall, small, LookRejectReason.HandshakeTooSmall);
    }

    [Fact]
    public void Planner_RejectsHelloCryptoMismatches()
    {
        LookServerHandshakeMaterial material = ShapeFactory.Material(TestTls.ServerHello()); // 122-byte hello
        var missingCrypto = new LookFirstFlightShape([
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, acknowledges: true)]),
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Handshake, 1250)]),
        ]);
        AssertPlanRejected(missingCrypto, material, LookRejectReason.HelloCryptoIncomplete);

        var gap = new LookFirstFlightShape([
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, false, new CryptoRange(0, 60))]),
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, false, new CryptoRange(70, 52))]),
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Handshake, 1250)]),
        ]);
        AssertPlanRejected(gap, material, LookRejectReason.HelloCryptoNotContiguous);

        var pastEnd = new LookFirstFlightShape([
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, false, new CryptoRange(0, 61))]),
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, false, new CryptoRange(61, 62))]),
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Handshake, 1250)]),
        ]);
        AssertPlanRejected(pastEnd, material, LookRejectReason.HelloCryptoPastEnd);

        var incomplete = new LookFirstFlightShape([
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, false, new CryptoRange(0, 60))]),
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Handshake, 1250)]),
        ]);
        AssertPlanRejected(incomplete, material, LookRejectReason.HelloCryptoIncomplete);

        var sentinelPlusRange = new LookFirstFlightShape([
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, false, new CryptoRange(0, 0), new CryptoRange(0, 1))]),
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Handshake, 1250)]),
        ]);
        AssertPlanRejected(sentinelPlusRange, material, LookRejectReason.HelloCryptoNotContiguous);

        var twoSentinels = new LookFirstFlightShape([
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, false, new CryptoRange(0, 0))]),
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, false, new CryptoRange(0, 0))]),
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Handshake, 1250)]),
        ]);
        AssertPlanRejected(twoSentinels, material, LookRejectReason.HelloCryptoNotContiguous);
    }

    [Fact]
    public void Planner_RejectsMissingCarrierAndStructuralViolations()
    {
        LookServerHandshakeMaterial material = ShapeFactory.Material(TestTls.ServerHello()); // reply 64; handshake body = size - 21 = 59
        var noCarrier = new LookFirstFlightShape([
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, acknowledges: true, new CryptoRange(0, 0))]),
            new LookDatagramShape(80, [LookPacketShape.Of(QuicPacketClass.Handshake, 80)]),
            new LookDatagramShape(80, [LookPacketShape.Of(QuicPacketClass.Handshake, 80)]),
        ]);
        AssertPlanRejected(noCarrier, material, LookRejectReason.NoHandshakeCarrier);

        LookFirstFlightShape tooMany = new(Enumerable.Range(0, 17)
            .Select(_ => new LookDatagramShape(10, [LookPacketShape.Of(QuicPacketClass.ShortHeader, 10)]))
            .ToArray());
        AssertPlanRejected(tooMany, material, LookRejectReason.TooManyDatagrams);

        var unknown = new LookFirstFlightShape([
            new LookDatagramShape(20, [
                LookPacketShape.Of(QuicPacketClass.ShortHeader, 10),
                LookPacketShape.Of((QuicPacketClass)99, 10),
            ]),
        ]);
        AssertPlanRejected(unknown, material, LookRejectReason.UnknownPacketClass);

        var tooLong = new LookFirstFlightShape([
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, acknowledges: true, new CryptoRange(0, 0))]),
            new LookDatagramShape(20000, [LookPacketShape.Of(QuicPacketClass.Handshake, 20000)]),
        ]);
        AssertPlanRejected(tooLong, material, LookRejectReason.InvalidPacketSize);
    }

    [Fact]
    public void MaterialValidation_AndNullArguments_ThrowArgumentException()
    {
        byte[] hello = TestTls.ServerHello();
        LookServerHandshakeMaterial material = ShapeFactory.Material(hello);
        LookFirstFlightShape shape = ShapeFactory.MinimalSample();

        foreach (LookServerHandshakeMaterial invalid in new[] {
            material with { ServerHello = new byte[] { 0x01, 0x00, 0x00, 0x01, 0x00 } },
            material with { ServerHello = hello[..^1] },
            material with { ReplyBody = new byte[15] },
            material with { ReplyBody = new byte[65536] },
            material with { ClientDestinationConnectionId = new byte[7] },
            material with { ClientDestinationConnectionId = new byte[21] },
            material with { ClientSourceConnectionId = new byte[21] },
            material with { ServerSourceConnectionId = new byte[21] },
            material with { HandshakeProtectionKey = new byte[15] },
        })
        {
            Assert.Throws<ArgumentException>(() => LookServerFlightPlanner.TryCreate(shape, invalid, out _, out _, out _));
            Assert.Throws<ArgumentException>(() => new LookServerFlightBuilder().Build(shape, invalid, ReceivedLedger(1000)));
        }

        Assert.Throws<ArgumentNullException>(() => LookServerFlightPlanner.TryCreate(null!, material, out _, out _, out _));
        Assert.Throws<ArgumentNullException>(() => LookServerFlightPlanner.TryCreate(shape, null!, out _, out _, out _));
        Assert.Throws<ArgumentNullException>(() => new LookServerFlightBuilder().Build(shape, material, (IAmplificationLedger)null!));
        Assert.Throws<ArgumentNullException>(() => new LookServerFlightBuilder().Build(shape, material, ReceivedLedger(1000), null!));
        Assert.Throws<ArgumentNullException>(() => new LookServerFlightBuilder().Build((LookServerFlightPlan)null!, ReceivedLedger(1000)));
    }

    private static AmplificationLedger ReceivedLedger(int receivedBytes)
    {
        var ledger = new AmplificationLedger();
        ledger.AccountReceived(receivedBytes);
        return ledger;
    }

    private static void AssertPlanRejected(LookFirstFlightShape shape, LookServerHandshakeMaterial material, LookRejectReason expected)
    {
        Assert.False(LookServerFlightPlanner.TryCreate(shape, material, out LookServerFlightPlan? plan, out LookRejectReason reason, out string message));
        Assert.Null(plan);
        Assert.Equal(expected, reason);
        Assert.False(string.IsNullOrWhiteSpace(message));
        LookShapeRejectedException error = Assert.Throws<LookShapeRejectedException>(() =>
        {
            _ = new LookServerFlightBuilder().Build(shape, material, ReceivedLedger(1000));
        });
        Assert.Equal(expected, error.Reason);
        Assert.Equal(message, error.Message);
    }
}
