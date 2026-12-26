using System.Buffers.Binary;
using Xunit;

namespace TsubasaSharp.RelayPaths.Tests;

public sealed class ControllerTests
{
    private static readonly TimeSpan T0 = TimeSpan.FromSeconds(10);

    private static RelayWireField Declaration(RelayFieldTag tag, ushort version, params byte[] payload)
        => new(tag, RelayWireCodec.EncodeDeclarationValue(version, payload));

    private static RelayIncomingResult Feed(RelayFieldController controller, TimeSpan now, params RelayWireField[] fields)
        => controller.ProcessFields(FieldBlockCodec.Encode(fields), now);

    private static IReadOnlyList<RelayWireField> Fields(byte[] block)
    {
        IReadOnlyList<RelayWireField> fields = FieldBlockCodec.Decode(block, out bool complete);
        Assert.True(complete);
        return fields;
    }

    [Fact]
    public void DeclareChangesSerialRetriesAndMeasuresFirstAckRound()
    {
        var controller = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        Assert.True(controller.Declare(RelayFieldTag.Carry, [0x05], T0));
        Assert.Equal(1, controller.LocalDeclarationVersion(RelayFieldTag.Carry));
        Assert.True(controller.Due);

        IReadOnlyList<RelayWireField> sent = Fields(controller.Gather(0, T0, 1024, alone: true));
        Assert.Single(sent);
        Assert.Equal((byte)RelayFieldTag.Carry, sent[0].Tag);
        Assert.Equal([0, 1, 0x05], sent[0].Value);

        sent = Fields(controller.Gather(0, T0 + TimeSpan.FromMilliseconds(250), 1024, alone: true));
        Assert.Single(sent);
        RelayIncomingResult ack = Feed(controller, T0 + TimeSpan.FromMilliseconds(300),
            new RelayWireField(RelayFieldTag.SeenDeclarations, [0x12, 0x00, 0x01]));
        Assert.True(controller.IsDeclarationAcknowledged(RelayFieldTag.Carry));
        Assert.Equal(0, controller.MeasuredAckRoundNanoseconds); // a retried declaration does not teach the round
        Assert.False(controller.Due);
        Assert.False(controller.Declare(RelayFieldTag.Carry, [0x05], T0 + TimeSpan.FromMilliseconds(301)));
        Assert.Equal(1, controller.LocalDeclarationVersion(RelayFieldTag.Carry));

        Assert.True(controller.Declare(RelayFieldTag.Carry, [0x06], T0 + TimeSpan.FromMilliseconds(300)));
        Assert.Equal(2, controller.LocalDeclarationVersion(RelayFieldTag.Carry));
        sent = Fields(controller.Gather(0, T0 + TimeSpan.FromMilliseconds(300), 1024, alone: true));
        Assert.Equal([0, 2, 0x06], sent[0].Value);
        Feed(controller, T0 + TimeSpan.FromMilliseconds(320), new RelayWireField(RelayFieldTag.SeenDeclarations, [0x12, 0x00, 0x01]));
        Assert.False(controller.IsDeclarationAcknowledged(RelayFieldTag.Carry));
        Feed(controller, T0 + TimeSpan.FromMilliseconds(350), new RelayWireField(RelayFieldTag.SeenDeclarations, [0x12, 0x00, 0x02]));
        Assert.True(controller.IsDeclarationAcknowledged(RelayFieldTag.Carry));
        Assert.Equal(50_000_000, controller.MeasuredAckRoundNanoseconds);
        Assert.Equal(TimeSpan.FromMilliseconds(100), controller.Retell(1));
        Assert.Equal(TimeSpan.FromMilliseconds(200), controller.Retell(2));
        Assert.Equal(TimeSpan.FromMilliseconds(6400), controller.Retell(8));
    }

    [Fact]
    public void DeclareRejectsOversizeAndNonDeclarations()
    {
        var controller = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        Assert.False(controller.Declare(RelayFieldTag.Ports, new byte[254], T0));
        Assert.False(controller.HasPeerDeclaration(RelayFieldTag.Ports));
        Assert.Equal(0, controller.LocalDeclarationVersion(RelayFieldTag.Ports));
        Assert.True(controller.Declare(RelayFieldTag.Ports, new byte[253], T0));
        Assert.Equal(1, controller.LocalDeclarationVersion(RelayFieldTag.Ports));
        Assert.Throws<ArgumentException>(() => controller.Declare(RelayFieldTag.PathReport, [], T0));
        Assert.Throws<ArgumentException>(() => controller.IsDeclarationAcknowledged(RelayFieldTag.Hops));
        Assert.Throws<ArgumentException>(() => controller.PeerDeclarationVersion(RelayFieldTag.SeenDeclarations));
    }

    [Fact]
    public void IncomingDeclarationsUseSerialComparisonAndSeenAlwaysNamesHighestStoredVersion()
    {
        var controller = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        RelayIncomingResult first = Feed(controller, T0, Declaration(RelayFieldTag.Carry, 1, 0x05));
        Assert.True(first.Fresh);
        Assert.False(first.Repeat);
        PeerDeclarationEvent declaration = Assert.IsType<PeerDeclarationEvent>(Assert.Single(first.Events));
        Assert.Equal(RelayFieldTag.Carry, declaration.Tag);
        Assert.Equal(1, declaration.Version);
        Assert.Equal([0x05], declaration.Payload);
        Assert.Equal(1, controller.PeerDeclarationVersion(RelayFieldTag.Carry));
        Assert.True(controller.HasPeerDeclaration(RelayFieldTag.Carry));

        IReadOnlyList<RelayWireField> seen = Fields(controller.Gather(0, T0, 1024, alone: false));
        Assert.Single(seen);
        Assert.Equal((byte)RelayFieldTag.SeenDeclarations, seen[0].Tag);
        Assert.Equal([0x12, 0x00, 0x01], seen[0].Value);
        Assert.Empty(controller.Gather(0, T0, 1024, alone: false));

        RelayIncomingResult repeat = Feed(controller, T0, Declaration(RelayFieldTag.Carry, 1, 0x05), Declaration(RelayFieldTag.Carry, 0, 0x04));
        Assert.False(repeat.Fresh);
        Assert.True(repeat.Repeat);
        Assert.Empty(repeat.Events);
        Assert.Equal(1, controller.PeerDeclarationVersion(RelayFieldTag.Carry));
        seen = Fields(controller.Gather(0, T0, 1024, alone: false));
        Assert.Equal([0x12, 0x00, 0x01], seen[0].Value);

        RelayIncomingResult newer = Feed(controller, T0, Declaration(RelayFieldTag.Carry, 2, 0x07));
        Assert.True(newer.Fresh);
        declaration = Assert.IsType<PeerDeclarationEvent>(Assert.Single(newer.Events));
        Assert.Equal(2, declaration.Version);
        Assert.Equal([0x07], declaration.Payload);
        Feed(controller, T0, Declaration(RelayFieldTag.Carry, 1, 0x05));
        seen = Fields(controller.Gather(0, T0, 1024, alone: false));
        Assert.Equal([0x12, 0x00, 0x02], seen[0].Value);
    }

    [Fact]
    public void IncomingSerialsCompareAsSigned16BitAndCanWrap()
    {
        var controller = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        Assert.True(Feed(controller, T0, Declaration(RelayFieldTag.Carry, 0x8000, 1)).Fresh);
        Assert.False(Feed(controller, T0, Declaration(RelayFieldTag.Carry, 0x0003, 2)).Fresh);
        Assert.Equal(0x8000, controller.PeerDeclarationVersion(RelayFieldTag.Carry));
        Assert.True(Feed(controller, T0, Declaration(RelayFieldTag.Carry, 0x8001, 3)).Fresh);
        Assert.Equal(0x8001, controller.PeerDeclarationVersion(RelayFieldTag.Carry));
        Assert.True(Feed(controller, T0, Declaration(RelayFieldTag.Carry, 0, 4)).Fresh);
        Assert.Equal(0, controller.PeerDeclarationVersion(RelayFieldTag.Carry));
        IReadOnlyList<RelayWireField> seen = Fields(controller.Gather(0, T0, 1024, alone: false));
        Assert.Equal([0x12, 0x00, 0x00], seen[0].Value);
    }

    [Fact]
    public void MultipleNewDeclarationsInOneBlockQueueOneSeenEntryForHighestVersion()
    {
        var controller = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        RelayIncomingResult result = Feed(controller, T0,
            Declaration(RelayFieldTag.Ports, 1, 0x00, 0x50),
            Declaration(RelayFieldTag.Ports, 2, 0x00, 0x51));
        Assert.True(result.Fresh);
        Assert.Equal(2, result.Events.Count);
        Assert.Equal(2, controller.PeerDeclarationVersion(RelayFieldTag.Ports));
        IReadOnlyList<RelayWireField> seen = Fields(controller.Gather(0, T0, 1024, alone: false));
        Assert.Equal([0x13, 0x00, 0x02], seen[0].Value);
    }

    [Fact]
    public void ShortOrUnknownIncomingFieldsAreSkippedWithoutAckOrEvent()
    {
        var controller = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        RelayIncomingResult result = controller.ProcessFields(
            FieldBlockCodec.Encode([
                new RelayWireField(RelayFieldTag.Carry, [0x01]),
                new RelayWireField((byte)0x7E, [0x01, 0x02, 0x03]),
            ]), T0);
        Assert.False(result.Fresh);
        Assert.False(result.Repeat);
        Assert.Empty(result.Events);
        Assert.Equal(0, controller.PeerDeclarationVersion(RelayFieldTag.Carry));
        Assert.Empty(controller.Gather(0, T0, 1024, alone: false));
    }

    [Fact]
    public void GatherRespectsRoomSkipsFieldsAndPreservesOrderAndPendingSeen()
    {
        var controller = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        Assert.True(controller.Declare(RelayFieldTag.Carry, [0x01, 0x02], T0)); // 6-byte field
        Assert.True(controller.Declare(RelayFieldTag.Ports, [0x07], T0)); // 5-byte field
        Assert.Empty(controller.Gather(0, T0, 4, alone: true));
        IReadOnlyList<RelayWireField> onlyPorts = Fields(controller.Gather(0, T0, 5, alone: true));
        Assert.Equal(new byte[] { (byte)RelayFieldTag.Ports }, onlyPorts.Select(f => f.Tag).ToArray());
        IReadOnlyList<RelayWireField> onlyCarry = Fields(controller.Gather(0, T0, 6, alone: true));
        Assert.Equal(new byte[] { (byte)RelayFieldTag.Carry }, onlyCarry.Select(f => f.Tag).ToArray());
        IReadOnlyList<RelayWireField> both = Fields(controller.Gather(0, T0, 50, alone: true));
        Assert.Equal(new byte[] { (byte)RelayFieldTag.Carry, (byte)RelayFieldTag.Ports }, both.Select(f => f.Tag).ToArray());

        var incoming = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        Feed(incoming, T0, Declaration(RelayFieldTag.Carry, 1, 0x05));
        Assert.True(incoming.Declare(RelayFieldTag.Ports, [0x09], T0));
        Assert.Empty(incoming.Gather(0, T0, 4, alone: false));
        IReadOnlyList<RelayWireField> seenOnly = Fields(incoming.Gather(0, T0, 5, alone: false));
        Assert.Equal((byte)RelayFieldTag.SeenDeclarations, Assert.Single(seenOnly).Tag);
        IReadOnlyList<RelayWireField> declarationOnly = Fields(incoming.Gather(0, T0, 5, alone: false));
        Assert.Equal((byte)RelayFieldTag.Ports, Assert.Single(declarationOnly).Tag);
        Assert.Empty(incoming.Gather(0, T0, 0, alone: false));
        Assert.Empty(incoming.Gather(0, T0, -100, alone: false));
    }

    [Fact]
    public void LocalEveryClampsAndOnlyShortensWhatWasAsked()
    {
        var controller = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        Assert.True(controller.WantReports(TimeSpan.Zero, T0));
        Assert.Equal(1, controller.LocalWantsReportsMicroseconds);
        IReadOnlyList<RelayWireField> fields = Fields(controller.Gather(0, T0, 1024, alone: true));
        RelayWireField field = Assert.Single(fields);
        Assert.Equal((byte)RelayFieldTag.Every, field.Tag);
        Assert.Equal([0x00, 0x01, 0x00, 0x00, 0x00, 0x01], field.Value);
        Assert.False(controller.WantReports(TimeSpan.FromMilliseconds(50), T0));
        Assert.Equal(1, controller.LocalWantsReportsMicroseconds);
        Assert.Equal(1, controller.LocalDeclarationVersion(RelayFieldTag.Every));

        var other = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        Assert.True(other.WantReports(TimeSpan.FromSeconds(10), T0));
        Assert.False(other.WantReports(TimeSpan.FromSeconds(20), T0));
        Assert.True(other.WantReports(TimeSpan.FromMilliseconds(500), T0));
        Assert.True(other.WantReports(TimeSpan.FromMilliseconds(250), T0));
        Assert.False(other.WantReports(TimeSpan.FromMilliseconds(500), T0));
        Assert.Equal(250_000, other.LocalWantsReportsMicroseconds);
        Assert.Equal(3, other.LocalDeclarationVersion(RelayFieldTag.Every));

        var huge = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        Assert.True(huge.WantReports(TimeSpan.FromDays(100), T0));
        Assert.Equal(uint.MaxValue, huge.LocalWantsReportsMicroseconds);
        Assert.True(huge.WantReports(TimeSpan.FromSeconds(-5), T0));
        Assert.Equal(1, huge.LocalWantsReportsMicroseconds);
    }

    [Fact]
    public void IncomingEveryUpdatesPeerIntervalOnlyForNewValidValue()
    {
        var controller = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        RelayIncomingResult result = Feed(controller, T0,
            Declaration(RelayFieldTag.Every, 2, RelayWireCodec.EncodeEveryMicroseconds(500_000)));
        Assert.Equal(500_000, controller.PeerWantsReportsMicroseconds);
        Assert.True(result.Fresh);
        PeerDeclarationEvent declaration = Assert.IsType<PeerDeclarationEvent>(Assert.Single(result.Events));
        Assert.Equal(RelayFieldTag.Every, declaration.Tag);
        Assert.Equal(2, declaration.Version);

        result = Feed(controller, T0, Declaration(RelayFieldTag.Every, 1, RelayWireCodec.EncodeEveryMicroseconds(999)));
        Assert.Equal(500_000, controller.PeerWantsReportsMicroseconds);
        Assert.True(result.Repeat);
        result = Feed(controller, T0, Declaration(RelayFieldTag.Every, 3, 1, 2, 3));
        Assert.Equal(500_000, controller.PeerWantsReportsMicroseconds);
        Assert.True(result.Fresh);
        Assert.Equal(3, controller.PeerDeclarationVersion(RelayFieldTag.Every));
        result = Feed(controller, T0, Declaration(RelayFieldTag.Every, 4, RelayWireCodec.EncodeEveryMicroseconds(0)));
        Assert.Equal(0, controller.PeerWantsReportsMicroseconds);
        Assert.True(result.Fresh);
    }

    private static void NegotiatePeerReports(RelayFieldController controller, uint microseconds, TimeSpan now)
    {
        RelayIncomingResult result = Feed(controller, now,
            Declaration(RelayFieldTag.Every, 1, RelayWireCodec.EncodeEveryMicroseconds(microseconds)));
        Assert.True(result.Fresh);
        IReadOnlyList<RelayWireField> drain = Fields(controller.Gather(0, now, 1024, alone: false));
        Assert.Equal((byte)RelayFieldTag.SeenDeclarations, Assert.Single(drain).Tag);
        Assert.Equal(microseconds, controller.PeerWantsReportsMicroseconds);
    }

    [Fact]
    public void ExplicitPeriodicByteAndTimeThresholdsControlReports()
    {
        var controller = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        var t = TimeSpan.FromSeconds(20);
        NegotiatePeerReports(controller, 5_000, t);
        controller.RecordArrival(2, new RelayCounter(0, 2, 5), 100, RelayWireConstants.FrameTypeKeepalive, false, t);
        Assert.Equal(1 << 2, controller.ReportsOwedMask);
        IReadOnlyList<RelayWireField> fields = Fields(controller.Gather(2, t, 1024, alone: false));
        RelayWireField field = Assert.Single(fields);
        Assert.Equal((byte)RelayFieldTag.PathReport, field.Tag);
        Assert.True(RelayWireCodec.TryReadPathReport(field.Value, out PathReport report));
        Assert.Equal(new PathReport(2, new RelayCounter(0, 2, 5).Raw, 1, 100, 20_000_000, 0), report);
        Assert.Equal(0, controller.ReportsOwedMask);
        RelayPathSnapshot snapshot = controller.Paths.Snapshot(2);
        Assert.Equal(t, snapshot.ToldAt);
        Assert.Equal(1UL, snapshot.ToldPackets);
        Assert.Equal(100UL, snapshot.ToldBytes);

        controller.RecordArrival(2, new RelayCounter(0, 2, 6), 5000, RelayWireConstants.FrameTypeKeepalive, false, t + TimeSpan.FromMilliseconds(4));
        Assert.Equal(0, controller.ReportsOwedMask); // interval has not elapsed, though bytes are large
        controller.RecordArrival(2, new RelayCounter(0, 2, 7), 100, RelayWireConstants.FrameTypeKeepalive, false, t + TimeSpan.FromMilliseconds(6));
        Assert.Equal(1 << 2, controller.ReportsOwedMask); // 5100 untold bytes, interval elapsed
        field = Assert.Single(Fields(controller.Gather(2, t + TimeSpan.FromMilliseconds(6), 1024, alone: false)));
        Assert.True(RelayWireCodec.TryReadPathReport(field.Value, out report));
        Assert.Equal(new PathReport(2, new RelayCounter(0, 2, 7).Raw, 3, 5200, 20_006_000, 0), report);

        TimeSpan t3 = t + TimeSpan.FromMilliseconds(256);
        controller.RecordArrival(2, new RelayCounter(0, 2, 8), 10, RelayWireConstants.FrameTypeKeepalive, false, t3);
        Assert.Equal(1 << 2, controller.ReportsOwedMask); // 250 ms fallback with only 10 untold bytes
        field = Assert.Single(Fields(controller.Gather(2, t3, 1024, alone: false)));
        Assert.True(RelayWireCodec.TryReadPathReport(field.Value, out report));
        Assert.Equal(new PathReport(2, new RelayCounter(0, 2, 8).Raw, 4, 5210, 20_256_000, 0), report);

        TimeSpan t4 = t3 + TimeSpan.FromMilliseconds(100);
        controller.RecordArrival(2, new RelayCounter(0, 2, 3), 20, RelayWireConstants.FrameTypeKeepalive, true, t4);
        field = Assert.Single(Fields(controller.Gather(2, t4, 1024, alone: false)));
        Assert.True(RelayWireCodec.TryReadPathReport(field.Value, out report));
        Assert.Equal(new PathReport(2, new RelayCounter(0, 2, 8).Raw, 5, 5230, 20_256_000, 100_000), report);
        Assert.Equal(new RelayCounter(0, 2, 8).Raw, controller.Paths.Snapshot(2).High);

        TimeSpan t5 = t4 + TimeSpan.FromSeconds(1);
        controller.RecordArrival(2, new RelayCounter(0, 2, 9), 5000, RelayWireConstants.FrameTypeNone, false, t5);
        Assert.Equal(0, controller.ReportsOwedMask); // fields-only datagram never triggers periodic report
        controller.RecordArrival(2, new RelayCounter(0, 2, 10), 10, RelayWireConstants.FrameTypeKeepalive, false, t5 + TimeSpan.FromMilliseconds(1));
        Assert.Equal(1 << 2, controller.ReportsOwedMask); // keepalive does
        controller.RecordArrival(2, new RelayCounter(0, 2, 11), 1, RelayWireConstants.FrameTypeNone, true, t5 + TimeSpan.FromSeconds(2));
        Assert.Equal(1 << 2, controller.ReportsOwedMask); // explicit want always does
    }

    [Fact]
    public void ReportNewestUsesFullCounterAndPacketsBytesIncludeOvertakenArrivals()
    {
        var controller = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        controller.RecordArrival(4, new RelayCounter(0, 4, 100), 50, RelayWireConstants.FrameTypeKeepalive, true, T0);
        controller.RecordArrival(4, new RelayCounter(0, 4, 3), 70, RelayWireConstants.FrameTypeKeepalive, false, T0 + TimeSpan.FromSeconds(1));
        controller.RecordArrival(4, new RelayCounter(1, 4, 0), 80, RelayWireConstants.FrameTypeKeepalive, false, T0 + TimeSpan.FromSeconds(2));
        controller.RecordArrival(4, new RelayCounter(0, 4, 101), 90, RelayWireConstants.FrameTypeKeepalive, false, T0 + TimeSpan.FromSeconds(3));
        RelayPathSnapshot snapshot = controller.Paths.Snapshot(4);
        Assert.Equal(new RelayCounter(1, 4, 0).Raw, snapshot.High);
        Assert.Equal(T0 + TimeSpan.FromSeconds(2), snapshot.HighAt);
        Assert.Equal(4UL, snapshot.Packets);
        Assert.Equal(290UL, snapshot.Bytes);
        RelayWireField field = Assert.Single(Fields(controller.Gather(4, T0 + TimeSpan.FromSeconds(4), 1024, alone: false)));
        Assert.True(RelayWireCodec.TryReadPathReport(field.Value, out PathReport report));
        Assert.Equal(new RelayCounter(1, 4, 0).Raw, report.Counter);
        Assert.Equal(4UL, report.Packets);
        Assert.Equal(290UL, report.Bytes);
        TimeSpan epoch = controller.Epoch;
        Assert.Equal((ulong)((T0 + TimeSpan.FromSeconds(2) - epoch).Ticks / 10), report.ReceivedAtMicroseconds);
        Assert.Equal(2_000_000u, report.HeldMicroseconds);
        Assert.Equal(0, controller.ReportsOwedMask);
    }

    [Fact]
    public void ReportsPreferTransmittingPathThenLowestOwedAndRequireFullRoom()
    {
        var controller = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        controller.RecordArrival(1, new RelayCounter(0, 1, 1), 100, RelayWireConstants.FrameTypeKeepalive, true, T0);
        controller.RecordArrival(3, new RelayCounter(0, 3, 2), 200, RelayWireConstants.FrameTypeKeepalive, true, T0);
        Assert.Equal((1 << 1) | (1 << 3), controller.ReportsOwedMask);
        Assert.Empty(controller.Gather(3, T0, 38, alone: false));
        Assert.Equal((1 << 1) | (1 << 3), controller.ReportsOwedMask);
        RelayWireField preferred = Assert.Single(Fields(controller.Gather(3, T0, 39, alone: false)));
        Assert.True(RelayWireCodec.TryReadPathReport(preferred.Value, out PathReport report));
        Assert.Equal(3, report.Path);
        Assert.Equal(1 << 1, controller.ReportsOwedMask);
        RelayWireField lowest = Assert.Single(Fields(controller.Gather(7, T0, 39, alone: false)));
        Assert.True(RelayWireCodec.TryReadPathReport(lowest.Value, out report));
        Assert.Equal(1, report.Path);
        Assert.Equal(0, controller.ReportsOwedMask);
        Assert.Empty(controller.Gather(7, T0, 1024, alone: false));
        Assert.Throws<ArgumentOutOfRangeException>(() => controller.RecordArrival(16, new RelayCounter(0, 1, 1), 10, 3, true, T0));
        Assert.Throws<ArgumentException>(() => controller.RecordArrival(1, new RelayCounter(0, 2, 1), 10, 3, true, T0));
    }

    [Fact]
    public void ReportsAreNeverOwedUntilRequestedUnlessExplicit()
    {
        var controller = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        controller.RecordArrival(0, new RelayCounter(0, 0, 0), 10000, RelayWireConstants.FrameTypeKeepalive, false, T0);
        Assert.Equal(0, controller.ReportsOwedMask);
        controller.RecordArrival(0, new RelayCounter(0, 0, 1), 10, RelayWireConstants.FrameTypeKeepalive, true, T0 + TimeSpan.FromSeconds(1));
        Assert.Equal(1, controller.ReportsOwedMask);
        Assert.Single(Fields(controller.Gather(0, T0 + TimeSpan.FromSeconds(1), 1024, alone: false)));
        Assert.Equal(0, controller.ReportsOwedMask);
    }

    [Fact]
    public void AskingForHopsWaitsForRetellAndIsClearedByReply()
    {
        var controller = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        Assert.True(controller.AskHops(T0));
        Assert.True(controller.HopsOutstanding);
        Assert.False(controller.AskHops(T0 + TimeSpan.FromMilliseconds(199)));
        IReadOnlyList<RelayWireField> fields = Fields(controller.Gather(0, T0, 1024, alone: false));
        Assert.Equal((byte)RelayFieldTag.WantHops, Assert.Single(fields).Tag);
        Assert.Empty(fields[0].Value);
        Assert.Empty(controller.Gather(0, T0, 1024, alone: false));
        Assert.True(controller.HopsOutstanding);
        Assert.True(controller.AskHops(T0 + TimeSpan.FromMilliseconds(200)));
        Assert.Single(Fields(controller.Gather(0, T0 + TimeSpan.FromMilliseconds(200), 1024, alone: false)));

        var hops = new[]
        {
            new HopStatus(0, TimeSpan.FromMilliseconds(10), 0.01, 1000, 4, 8),
            new HopStatus(2, TimeSpan.FromMilliseconds(30), 0.02, 2000, 5, 9),
        };
        byte[] encoded = RelayWireCodec.EncodeHops(hops);
        RelayIncomingResult result = Feed(controller, T0 + TimeSpan.FromMilliseconds(300), new RelayWireField(RelayFieldTag.Hops, encoded));
        HopsReportedEvent delivered = Assert.IsType<HopsReportedEvent>(Assert.Single(result.Events));
        Assert.Equal(RelayWireCodec.DecodeHops(encoded), delivered.Hops);
        Assert.Equal(2, delivered.Hops.Count);
        Assert.Equal(0, delivered.Hops[0].Hop);
        Assert.Equal(2, delivered.Hops[1].Hop);
        Assert.False(controller.HopsOutstanding);
        Assert.True(controller.AskHops(T0 + TimeSpan.FromMilliseconds(300)));
        Assert.Empty(Fields(controller.Gather(0, T0 + TimeSpan.FromMilliseconds(300), 1, alone: false))); // no room for the question
        Assert.True(controller.Due);
    }

    [Fact]
    public void WantHopsAnswersFromProviderCappedAtNineteenAndRepliesImmediately()
    {
        var controller = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        var many = Enumerable.Range(0, 25).Select(i => new HopStatus(i, TimeSpan.FromMilliseconds(i), 0, 1000 * i, i, i + 1)).ToArray();
        controller.HopsFrom = () => many;
        RelayIncomingResult result = Feed(controller, T0, new RelayWireField(RelayFieldTag.WantHops, ReadOnlySpan<byte>.Empty));
        Assert.True(result.Fresh);
        Assert.False(result.Repeat);
        IReadOnlyList<RelayWireField> fields = Fields(controller.Gather(0, T0, 1024, alone: false));
        RelayWireField reply = Assert.Single(fields);
        Assert.Equal((byte)RelayFieldTag.Hops, reply.Tag);
        IReadOnlyList<HopStatus> decoded = RelayWireCodec.DecodeHops(reply.Value);
        Assert.Equal(19, decoded.Count);
        Assert.Equal(many[..19], decoded);
        Assert.Empty(controller.Gather(0, T0, 1024, alone: false));

        controller.HopsFrom = () => [many[0]];
        Feed(controller, T0, new RelayWireField(RelayFieldTag.WantHops, ReadOnlySpan<byte>.Empty));
        reply = Assert.Single(Fields(controller.Gather(0, T0, 1024, alone: false)));
        Assert.Equal([many[0]], RelayWireCodec.DecodeHops(reply.Value));

        controller.HopsFrom = null;
        Feed(controller, T0, new RelayWireField((byte)RelayFieldTag.WantHops, [0xAA, 0xBB]));
        reply = Assert.Single(Fields(controller.Gather(0, T0, 1024, alone: false)));
        Assert.Equal((byte)RelayFieldTag.Hops, reply.Tag);
        Assert.Empty(reply.Value);
    }

    [Fact]
    public void GatherEmitsLatestOrderWithSeenThenDeclarationsThenHopFieldsThenReports()
    {
        var controller = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        Assert.True(controller.Declare(RelayFieldTag.Carry, [0x05], T0));
        Assert.True(controller.WantReports(TimeSpan.FromMilliseconds(100), T0));
        controller.HopsFrom = () => [new HopStatus(0, TimeSpan.FromMilliseconds(10), 0, 0, 0, 0)];
        RelayIncomingResult incoming = Feed(controller, T0,
            Declaration(RelayFieldTag.Carry, 1, 0x05),
            Declaration(RelayFieldTag.Every, 1, RelayWireCodec.EncodeEveryMicroseconds(100_000)),
            new RelayWireField(RelayFieldTag.WantHops, ReadOnlySpan<byte>.Empty));
        Assert.True(incoming.Fresh);
        Assert.True(controller.AskHops(T0));
        controller.RecordArrival(0, new RelayCounter(0, 0, 0), 123, RelayWireConstants.FrameTypeKeepalive, true, T0);

        byte[] gathered = controller.Gather(0, T0, 1024, alone: false);
        IReadOnlyList<RelayWireField> fields = Fields(gathered);
        Assert.Equal(
            new byte[]
            {
                (byte)RelayFieldTag.SeenDeclarations, (byte)RelayFieldTag.Carry, (byte)RelayFieldTag.Every,
                (byte)RelayFieldTag.WantHops, (byte)RelayFieldTag.Hops, (byte)RelayFieldTag.PathReport,
            },
            fields.Select(f => f.Tag).ToArray());
        Assert.Equal([0x12, 0x00, 0x01, 0x17, 0x00, 0x01], fields[0].Value);
        Assert.Single(RelayWireCodec.DecodeHops(fields[4].Value));
        Assert.True(RelayWireCodec.TryReadPathReport(fields[5].Value, out PathReport report));
        Assert.Equal(new PathReport(0, 0, 1, 123, 10_000_000, 0), report);
        IReadOnlyList<RelayWireField> rest = Fields(controller.Gather(0, T0, 1024, alone: false));
        Assert.Equal(new byte[] { (byte)RelayFieldTag.Carry, (byte)RelayFieldTag.Every }, rest.Select(f => f.Tag).ToArray());
    }

    [Fact]
    public void SeenAcknowledgesEachLocalVersionExactlyAndDueClearsWhenAllAcked()
    {
        var controller = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        Assert.True(controller.Declare(RelayFieldTag.Carry, [1], T0));
        Assert.True(controller.Declare(RelayFieldTag.Ports, [2], T0));
        Assert.True(controller.Due);
        Feed(controller, T0, new RelayWireField(RelayFieldTag.SeenDeclarations, [0x12, 0, 1, 0x99, 0, 1, 0x12, 0, 3]));
        Assert.True(controller.IsDeclarationAcknowledged(RelayFieldTag.Carry));
        Assert.False(controller.IsDeclarationAcknowledged(RelayFieldTag.Ports));
        Assert.True(controller.Due);
        IReadOnlyList<RelayWireField> fields = Fields(controller.Gather(0, T0, 1024, alone: true));
        Assert.Equal((byte)RelayFieldTag.Ports, Assert.Single(fields).Tag);
        Feed(controller, T0, new RelayWireField(RelayFieldTag.SeenDeclarations, [0x13, 0, 0]));
        Assert.False(controller.IsDeclarationAcknowledged(RelayFieldTag.Ports));
        Assert.True(controller.Due);
        RelayIncomingResult result = Feed(controller, T0, new RelayWireField(RelayFieldTag.SeenDeclarations, [0x13, 0, 1]));
        Assert.True(controller.IsDeclarationAcknowledged(RelayFieldTag.Ports));
        Assert.False(controller.Due);
        Assert.Empty(result.Events);
        Assert.Empty(controller.Gather(0, T0, 1024, alone: true));
    }

    [Fact]
    public void IncomingPathReportEventsFilterInvalidPathAndAllowTrailingData()
    {
        var controller = new RelayFieldController(TimeSpan.FromMilliseconds(100));
        byte[] value = RelayWireCodec.EncodePathReport(new PathReport(2, 99, 3, 400, 500, 6));
        RelayIncomingResult result = Feed(controller, T0, new RelayWireField(RelayFieldTag.PathReport, [.. value, 0xAA]));
        PathReportReceivedEvent received = Assert.IsType<PathReportReceivedEvent>(Assert.Single(result.Events));
        Assert.Equal(new PathReport(2, 99, 3, 400, 500, 6), received.Report);
        byte[] invalidPath = RelayWireCodec.EncodePathReport(new PathReport(16, 0, 0, 0, 0, 0));
        result = Feed(controller, T0, new RelayWireField(RelayFieldTag.PathReport, invalidPath));
        Assert.Empty(result.Events);
        result = Feed(controller, T0, new RelayWireField(RelayFieldTag.PathReport, value.AsSpan(0, 36)));
        Assert.Empty(result.Events);
    }
}