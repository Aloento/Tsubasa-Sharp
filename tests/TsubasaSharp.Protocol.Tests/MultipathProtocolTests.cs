using System.Buffers.Binary;
using System.Net;
using System.Text;
using TsubasaSharp.Cli;

namespace TsubasaSharp.Protocol.Tests;

public sealed class MultipathProtocolTests
{
    private static readonly byte[] C2S = TestData.Fill(0x11, 32);
    private static readonly byte[] S2C = TestData.Fill(0x22, 32);

    private sealed class Clock
    {
        public Clock(long now = 1_000_000) => Now = now;
        public long Now;
        public long Read() => Now;
    }

    private sealed class Pair : IDisposable
    {
        public Pair(uint sid, ulong clientCaps = 0, ulong serverCaps = 0)
        {
            Client = Session.CreateFromKeys(sid, true, 2, clientCaps, serverCaps, C2S, S2C);
            Server = Session.CreateFromKeys(sid, false, 2, serverCaps, clientCaps, C2S, S2C);
        }
        public Session Client { get; }
        public Session Server { get; }
        public void Dispose() { Client.Dispose(); Server.Dispose(); }
    }

    private static Pair NewPair(uint sid = 0x12345678u, ulong clientCaps = 0, ulong serverCaps = 0) => new(sid, clientCaps, serverCaps);

    private static IPEndPoint Remote(int port) => new(IPAddress.Parse("203.0.113.5"), port);

    private static byte[] KeepaliveWith(params TunnelField[] fields) =>
        TunnelFrameCodec.BuildKeepalive(fields: FieldCodec.EncodeFields(fields));

    private static PathReport DecodeSingleReport(ParsedPlaintext parsed)
    {
        Assert.True(parsed.Success);
        Assert.NotNull(parsed.Split);
        FieldDecodeResult decoded = FieldCodec.DecodeFields(parsed.Split!.FieldsBytes);
        Assert.True(decoded.Complete);
        TunnelField field = Assert.Single(decoded.Fields, f => f.Tag == LinkFieldTags.Report);
        Assert.True(SessionFieldCodec.TryDecodeReport(field.Value, out PathReport report));
        return report;
    }

    private static void FeedReport(Session peerSession, MultipathSession receiver, byte path, ulong counter,
        ulong packets, ulong bytes, ulong receivedAt, uint hold, IPEndPoint? remote = null)
    {
        byte[] wire = peerSession.Send(KeepaliveWith(
            SessionFieldCodec.EncodeReport(new PathReport(path, counter, packets, bytes, receivedAt, hold))), path);
        SessionOpenResult opened = receiver.Session.Open(wire);
        Assert.True(opened.Success, opened.Status.ToString());
        receiver.ObserveInbound(opened.Plaintext!, opened.Header, wire.Length, remote);
    }

    private static void MeasureRtt(MultipathSession senderMp, Session peerSession, byte path, Clock clock, long rttMicros)
    {
        clock.Now += 1_000;
        SealedPathPacket probe = senderMp.Seal(TunnelFrameCodec.BuildKeepalive(), path: path);
        long sentAt = clock.Now;
        const uint hold = 1_234;
        clock.Now = sentAt + hold + rttMicros;
        FeedReport(peerSession, senderMp, path, probe.Header.ToCounter(), 1, 100, 0, hold);
    }

    [Fact]
    public void ReportCodec_MatchesWireLayout_AndRejectsTruncatedValue()
    {
        var report = new PathReport(
            3,
            0x0102030405060708,
            0x1112131415161718,
            0x2122232425262728,
            0x3132333435363738,
            0xA1A2A3A4);
        byte[] expected = TestData.Hex("03" +
            "0102030405060708" + "1112131415161718" + "2122232425262728" +
            "3132333435363738" + "a1a2a3a4");
        Assert.Equal(37, expected.Length);
        Assert.Equal(37, SessionFieldCodec.ReportValueSize);
        Assert.Equal(expected, SessionFieldCodec.EncodeReportValue(report));
        TunnelField field = SessionFieldCodec.EncodeReport(report);
        Assert.Equal(LinkFieldTags.Report, field.Tag);
        Assert.Equal(0x25, field.Value.Length);
        Assert.Equal(expected, field.Value);
        Assert.Equal(FieldCodec.EncodeField(0x01, expected), FieldCodec.EncodeField(field.Tag, field.Value));
        Assert.True(SessionFieldCodec.TryDecodeReport(expected, out PathReport decoded));
        Assert.Equal(report, decoded);
        Assert.False(SessionFieldCodec.TryDecodeReport(expected.AsSpan(0, 36), out _));
    }

    [Fact]
    public void SeenHopsAndDeclarationCodecs_MatchWireLayout()
    {
        var seen = new[]
        {
            new SeenEntry(0x12, 0x0102),
            new SeenEntry(0x13, 0xFFFE),
            new SeenEntry(0x14, 0x0000),
        };
        byte[] seenValue = TestData.Hex("120102" + "13fffe" + "140000");
        Assert.Equal(seenValue, SessionFieldCodec.EncodeSeenValue(seen));
        TunnelField seenField = SessionFieldCodec.EncodeSeen(seen);
        Assert.Equal(FieldCodec.EncodeField(0x02, seenValue), FieldCodec.EncodeField(seenField.Tag, seenField.Value));
        Assert.Equal(seen, SessionFieldCodec.DecodeSeen(seenValue));

        TunnelField wanted = SessionFieldCodec.EncodeHopsWanted();
        Assert.Equal(0x03, wanted.Tag);
        Assert.Empty(wanted.Value);
        Assert.Equal(TestData.Hex("0300"), FieldCodec.EncodeField(wanted.Tag, wanted.Value));

        var hop = new HopReport(7, 0x1234, 0x5678, 0x9ABCDEF0, 0x1357, 0x2468);
        byte[] hopValue = TestData.Hex("07" + "1234" + "5678" + "9abcdef0" + "1357" + "2468");
        Assert.Equal(13, hopValue.Length);
        Assert.Equal(13, SessionFieldCodec.HopSize);
        Assert.Equal(hopValue, SessionFieldCodec.EncodeHopsValue(new[] { hop }));
        IReadOnlyList<HopReport> hops = SessionFieldCodec.DecodeHops(hopValue);
        Assert.Equal(hop, Assert.Single(hops));

        TunnelField carry = SessionFieldCodec.EncodeCarryDeclaration(0x0102, 5);
        Assert.Equal(0x12, carry.Tag);
        Assert.Equal(TestData.Hex("010205"), carry.Value);
        Assert.Equal(TestData.Hex("1203010205"), FieldCodec.EncodeField(carry.Tag, carry.Value));

        TunnelField ports = SessionFieldCodec.EncodePortsDeclaration(1, new ushort[] { 443, 8443 });
        Assert.Equal(0x13, ports.Tag);
        Assert.Equal(TestData.Hex("000101bb20fb"), ports.Value);
        Assert.Equal(TestData.Hex("1306000101bb20fb"), FieldCodec.EncodeField(ports.Tag, ports.Value));

        TunnelField reportsWanted = SessionFieldCodec.EncodeReportsWantedDeclaration(2, 250_000);
        Assert.Equal(0x17, reportsWanted.Tag);
        Assert.Equal(TestData.Hex("00020003d090"), reportsWanted.Value);
        Assert.Equal(TestData.Hex("170600020003d090"), FieldCodec.EncodeField(reportsWanted.Tag, reportsWanted.Value));

        TunnelField placement = SessionFieldCodec.EncodeInPlaceOfDeclaration(1, new byte[] { 0xAA, 0xBB });
        Assert.Equal(0x16, placement.Tag);
        Assert.Equal(TestData.Hex("0001aabb"), placement.Value);
        Assert.Equal(TestData.Hex("16040001aabb"), FieldCodec.EncodeField(placement.Tag, placement.Value));

        Assert.True(SessionFieldCodec.TryDecodeVersioned(new byte[] { 0, 0, 9, 8 }, out ushort version, out byte[] payload));
        Assert.Equal(0, version);
        Assert.Equal(new byte[] { 9, 8 }, payload);
        Assert.False(SessionFieldCodec.TryDecodeVersioned(new byte[] { 1 }, out _, out _));
        Assert.True(SessionFieldCodec.IsNewerVersion(0, ushort.MaxValue));
        Assert.False(SessionFieldCodec.IsNewerVersion(ushort.MaxValue, 0));
        Assert.True(SessionFieldCodec.IsNewerVersion(5, 4));
        Assert.False(SessionFieldCodec.IsNewerVersion(4, 5));
        Assert.False(SessionFieldCodec.IsNewerVersion(5, 5));
        Assert.False(SessionFieldCodec.IsNewerVersion(0x8000, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SessionFieldCodec.EncodeVersioned(LinkFieldTags.Report, 1, Array.Empty<byte>()));
        Assert.Throws<ArgumentException>(() =>
            SessionFieldCodec.EncodeVersioned(LinkFieldTags.CarryDeclaration, 1, new byte[254]));
        Assert.Throws<ArgumentOutOfRangeException>(() => SessionFieldCodec.EncodePortsValue(Array.Empty<ushort>()));
        Assert.Throws<ArgumentOutOfRangeException>(() => SessionFieldCodec.EncodePortsValue(new ushort[65]));
    }

    [Fact]
    public void DeclarationState_TracksVersionsSeenEchoAndBudget()
    {
        var sender = new SessionDeclarationState();
        var peer = new SessionDeclarationState();
        Assert.True(sender.SetOutgoing(LinkFieldTags.CarryDeclaration, new byte[] { 2 }));
        Assert.False(sender.SetOutgoing(LinkFieldTags.CarryDeclaration, new byte[] { 2 }));
        Assert.True(sender.TryGetOutgoingState(LinkFieldTags.CarryDeclaration, out ushort v1, out bool ack1, out bool sent1));
        Assert.Equal(1, v1);
        Assert.False(ack1);
        Assert.False(sent1);
        Assert.True(sender.SetOutgoing(LinkFieldTags.CarryDeclaration, new byte[] { 3 }));
        Assert.True(sender.TryGetOutgoingState(LinkFieldTags.CarryDeclaration, out ushort v2, out _, out _));
        Assert.Equal(2, v2);
        Assert.Throws<ArgumentOutOfRangeException>(() => sender.SetOutgoing(LinkFieldTags.Report, new byte[] { 1 }));
        Assert.Throws<ArgumentException>(() => sender.SetOutgoing(LinkFieldTags.CarryDeclaration, new byte[254]));

        var fit = new List<TunnelField>();
        Assert.Equal(0, sender.AppendPendingFields(fit, 4));
        Assert.Empty(fit);
        Assert.Equal(5, sender.AppendPendingFields(fit, 5));
        TunnelField declaration = Assert.Single(fit);
        Assert.Equal(LinkFieldTags.CarryDeclaration, declaration.Tag);
        Assert.Equal(TestData.Hex("000203"), declaration.Value);
        Assert.True(sender.TryGetOutgoingState(LinkFieldTags.CarryDeclaration, out _, out _, out bool sent));
        Assert.True(sent);

        Assert.True(peer.ObserveDeclaration(declaration.Tag, declaration.Value, out PeerDeclaration? accepted));
        Assert.Equal(2, accepted!.Value.Version);
        Assert.Equal(new byte[] { 3 }, accepted.Value.Value);
        Assert.False(peer.ObserveDeclaration(declaration.Tag, declaration.Value, out _));
        Assert.Equal(new[] { new SeenEntry(LinkFieldTags.CarryDeclaration, 2) }, peer.PendingSeen);
        var tooSmall = new List<TunnelField>();
        Assert.Equal(0, peer.AppendPendingFields(tooSmall, 4));
        Assert.Empty(tooSmall);
        Assert.True(peer.HasPendingSeen);

        var echoes = new List<TunnelField>();
        Assert.Equal(5, peer.AppendPendingFields(echoes, 128));
        TunnelField echo = Assert.Single(echoes);
        Assert.Equal(LinkFieldTags.Seen, echo.Tag);
        IReadOnlyList<SeenEntry> seenEntries = SessionFieldCodec.DecodeSeen(echo.Value);
        Assert.Equal(new SeenEntry(LinkFieldTags.CarryDeclaration, 2), Assert.Single(seenEntries));
        Assert.Equal(1, sender.AcknowledgeSeen(seenEntries));
        Assert.False(sender.HasPendingDeclaration);
        Assert.True(sender.TryGetOutgoingState(LinkFieldTags.CarryDeclaration, out _, out bool ack, out _));
        Assert.True(ack);

        Assert.True(sender.SetOutgoing(LinkFieldTags.CarryDeclaration, new byte[] { 4 }));
        Assert.Equal(0, sender.AcknowledgeSeen(new[] { new SeenEntry(LinkFieldTags.CarryDeclaration, 2) }));
        Assert.True(sender.HasPendingDeclaration);
        var again = new List<TunnelField>();
        sender.AppendPendingFields(again, 128);
        Assert.Equal(TestData.Hex("000203"), declaration.Value);
        Assert.Equal(TestData.Hex("000304"), Assert.Single(again).Value);
        Assert.Equal(1, sender.AcknowledgeSeen(new[] { new SeenEntry(LinkFieldTags.CarryDeclaration, 3) }));
        Assert.False(sender.HasPendingDeclaration);
    }

    [Fact]
    public void DeclarationState_VersionWrapsThroughZeroAfterUInt16Max()
    {
        var state = new SessionDeclarationState();
        Assert.True(state.SetOutgoing(LinkFieldTags.CarryDeclaration, new byte[] { 0 }));
        for (int i = 1; i <= 65534; i++)
        {
            byte[] value = { (byte)(i & 0xFF), (byte)(i >> 8) };
            Assert.True(state.SetOutgoing(LinkFieldTags.CarryDeclaration, value));
        }
        Assert.True(state.TryGetOutgoing(LinkFieldTags.CarryDeclaration, out ushort version, out _));
        Assert.Equal(ushort.MaxValue, version);
        Assert.True(state.SetOutgoing(LinkFieldTags.CarryDeclaration, new byte[] { 0xFF, 0xFF, 1 }));
        Assert.True(state.TryGetOutgoingState(LinkFieldTags.CarryDeclaration, out version, out bool acknowledged, out _));
        Assert.Equal(0, version);
        Assert.False(acknowledged);
        Assert.Equal(1, state.AcknowledgeSeen(new[] { new SeenEntry(LinkFieldTags.CarryDeclaration, 0) }));
        Assert.True(state.SetOutgoing(LinkFieldTags.CarryDeclaration, new byte[] { 1 }));
        Assert.True(state.TryGetOutgoingState(LinkFieldTags.CarryDeclaration, out version, out acknowledged, out _));
        Assert.Equal(1, version);
        Assert.False(acknowledged);
        Assert.Equal(1, state.AcknowledgeSeen(new[] { new SeenEntry(LinkFieldTags.CarryDeclaration, 1) }));
        Assert.False(state.HasPendingDeclaration);
    }

    [Fact]
    public void Seal_PathZeroBaseline_HasNoFieldsAndOpensWithPlainSession()
    {
        using Pair pair = NewPair();
        var clock = new Clock();
        var mp = new MultipathSession(pair.Client, new MultipathOptions { LocalPathCount = 1 }, clock.Read);
        SealedPathPacket packet = mp.Seal(TunnelFrameCodec.BuildData("hello"u8.ToArray(), 7));
        Assert.False(packet.HasFields);
        Assert.Equal(0, packet.Path);
        Assert.Equal(0, packet.Header.Path);
        Assert.Equal(0UL, packet.Header.Number);
        Assert.Equal(DataCounter.Pack(0, 0, 0), BinaryPrimitives.ReadUInt64BigEndian(packet.Wire.AsSpan(4, 8)));
        SessionOpenResult opened = pair.Server.Open(packet.Wire);
        Assert.True(opened.Success);
        ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(opened.Plaintext!);
        Assert.True(parsed.Success);
        Assert.False(parsed.Split!.HasFields);
        Assert.Equal("hello"u8.ToArray(), TunnelFrameCodec.TryParseDataView(opened.Plaintext!, out _, out ReadOnlySpan<byte> payload) ? payload.ToArray() : Array.Empty<byte>());
    }

    [Fact]
    public void Seal_PathBitsAndWantFlag_ProduceReportWithExactCountersAndRtt()
    {
        using Pair pair = NewPair();
        var clientClock = new Clock(1_000_000);
        var serverClock = new Clock(5_000_000);
        var clientMp = new MultipathSession(pair.Client, new MultipathOptions { LocalPathCount = 2 }, clientClock.Read);
        var serverMp = new MultipathSession(pair.Server, new MultipathOptions { LocalPathCount = 0 }, serverClock.Read);
        var endpoint = Remote(40_000);

        SealedPathPacket first = clientMp.Seal(TunnelFrameCodec.BuildData("hello"u8.ToArray(), 0), path: 1);
        ulong rawFirst = BinaryPrimitives.ReadUInt64BigEndian(first.Wire.AsSpan(4, 8));
        Assert.Equal(1, (byte)((rawFirst >> 56) & 0x7F));
        Assert.Equal(0UL, rawFirst & DataCounter.NumberMask);
        Assert.Equal(1, first.Header.Path);
        Assert.Equal(0UL, first.Header.Number);
        Assert.False(first.HasFields);
        SessionOpenResult openedFirst = pair.Server.Open(first.Wire);
        Assert.True(openedFirst.Success);
        serverMp.ObserveInbound(openedFirst.Plaintext!, openedFirst.Header, first.Wire.Length, endpoint);
        PathStatus afterFirst = serverMp.Snapshot(1);
        Assert.True(afterFirst.RemoteOpen);
        Assert.Equal(endpoint, afterFirst.RemoteEndpoint);
        Assert.Equal(1UL, afterFirst.PacketsReceived);
        Assert.Equal((ulong)first.Wire.Length, afterFirst.BytesReceived);
        Assert.Equal(first.Header.ToCounter(), afterFirst.HighestCounter);
        Assert.Equal(-1, afterFirst.RttMicros);

        clientClock.Now += 1_500;
        SealedPathPacket second = clientMp.Seal(TunnelFrameCodec.BuildKeepalive(), wantsReport: true, path: 1);
        Assert.True(second.HasFields);
        Assert.Equal(1UL, second.Header.Number);
        Assert.Equal(1, second.Header.Path);
        SessionOpenResult openedSecond = pair.Server.Open(second.Wire);
        Assert.True(openedSecond.Success);
        serverMp.ObserveInbound(openedSecond.Plaintext!, openedSecond.Header, second.Wire.Length, endpoint);
        Assert.True(serverMp.Snapshot(1).ReportOwed);
        Assert.Equal(0, serverMp.LocalPathCount);

        serverClock.Now += 3_000;
        IReadOnlyList<SealedPathPacket> output = serverMp.CollectOutgoing();
        SealedPathPacket reportPacket = Assert.Single(output);
        Assert.Equal(1, reportPacket.Path);
        Assert.True(reportPacket.HasFields);
        SessionOpenResult reportOpened = pair.Client.Open(reportPacket.Wire);
        Assert.True(reportOpened.Success);
        PathReport report = DecodeSingleReport(TunnelFrameCodec.ParsePlaintext(reportOpened.Plaintext!));
        Assert.Equal(1, report.Path);
        Assert.Equal(second.Header.ToCounter(), report.Counter);
        Assert.Equal(2UL, report.Packets);
        Assert.Equal((ulong)(first.Wire.Length + second.Wire.Length), report.Bytes);
        Assert.Equal(3_000u, report.HoldMicros);

        clientClock.Now = 1_001_500 + 3_000 + 20_000;
        var serverEndpoint = Remote(50_000);
        clientMp.ObserveInbound(reportOpened.Plaintext!, reportOpened.Header, reportPacket.Wire.Length, serverEndpoint);
        PathStatus clientPath = clientMp.Snapshot(1);
        Assert.Equal(20_000, clientPath.RttMicros);
        Assert.Equal(2UL, clientPath.PeerReportedPackets);
        Assert.Equal(report.Counter, clientPath.PeerReportedCounter);
        Assert.Equal((ulong)(first.Wire.Length + second.Wire.Length), clientPath.PeerReportedBytes);
        Assert.Equal(1, clientMp.ReportsReceived);
        Assert.True(clientPath.RemoteOpen);
        Assert.Equal(serverEndpoint, clientPath.RemoteEndpoint);
    }

    [Fact]
    public void Roam_OnlyNewestCounterMovesEndpoint_AndResetsMeasurements()
    {
        using Pair pair = NewPair();
        var clock = new Clock();
        var clientMp = new MultipathSession(pair.Client, new MultipathOptions { LocalPathCount = 1 }, clock.Read);
        var serverMp = new MultipathSession(pair.Server, new MultipathOptions { LocalPathCount = 1 }, clock.Read);
        var endpointA = Remote(41_000);
        var endpointB = Remote(41_001);
        var endpointC = Remote(41_002);
        var serverEndpoint = Remote(42_000);

        SealedPathPacket p0 = clientMp.Seal(TunnelFrameCodec.BuildKeepalive(), path: 0);
        SessionOpenResult opened = pair.Server.Open(p0.Wire);
        Assert.True(opened.Success);
        serverMp.ObserveInbound(opened.Plaintext!, opened.Header, p0.Wire.Length, endpointA);
        Assert.Equal(endpointA, serverMp.Snapshot(0).RemoteEndpoint);
        Assert.Equal(0, serverMp.Snapshot(0).AddressGeneration);

        SealedPathPacket probe = serverMp.Seal(TunnelFrameCodec.BuildKeepalive(), wantsReport: true, path: 0);
        long serverSendTime = clock.Now;
        clock.Now = serverSendTime + 10_000;
        SessionOpenResult probeOpened = pair.Client.Open(probe.Wire);
        Assert.True(probeOpened.Success);
        clientMp.ObserveInbound(probeOpened.Plaintext!, probeOpened.Header, probe.Wire.Length, serverEndpoint);
        Assert.True(clientMp.Snapshot(0).ReportOwed);
        clock.Now += 2_000;
        SealedPathPacket clientReport = Assert.Single(clientMp.CollectOutgoing());
        clock.Now = serverSendTime + 30_000;
        SessionOpenResult reportOpened = pair.Server.Open(clientReport.Wire);
        Assert.True(reportOpened.Success);
        serverMp.ObserveInbound(reportOpened.Plaintext!, reportOpened.Header, clientReport.Wire.Length, endpointA);
        Assert.Equal(28_000, serverMp.Snapshot(0).RttMicros);
        Assert.True(serverMp.ReportsReceived >= 1);
        Assert.Equal(endpointA, serverMp.Snapshot(0).RemoteEndpoint);

        clock.Now += 5_000;
        SealedPathPacket older = clientMp.Seal(TunnelFrameCodec.BuildKeepalive(), path: 0);
        clock.Now += 100;
        SealedPathPacket newer = clientMp.Seal(TunnelFrameCodec.BuildKeepalive(), path: 0);
        SessionOpenResult newerOpened = pair.Server.Open(newer.Wire);
        Assert.True(newerOpened.Success);
        serverMp.ObserveInbound(newerOpened.Plaintext!, newerOpened.Header, newer.Wire.Length, endpointB);
        PathStatus afterMove = serverMp.Snapshot(0);
        Assert.Equal(endpointB, afterMove.RemoteEndpoint);
        Assert.Equal(1, afterMove.AddressGeneration);
        Assert.Equal(-1, afterMove.RttMicros);
        Assert.Equal(0, afterMove.Loss);
        Assert.False(afterMove.IsDead);
        Assert.Equal(newer.Header.ToCounter(), afterMove.HighestCounter);
        ulong packetsBeforeOld = afterMove.PacketsReceived;

        SessionOpenResult olderOpened = pair.Server.Open(older.Wire);
        Assert.True(olderOpened.Success);
        serverMp.ObserveInbound(olderOpened.Plaintext!, olderOpened.Header, older.Wire.Length, endpointC);
        PathStatus afterOld = serverMp.Snapshot(0);
        Assert.Equal(endpointB, afterOld.RemoteEndpoint);
        Assert.Equal(1, afterOld.AddressGeneration);
        Assert.Equal(newer.Header.ToCounter(), afterOld.HighestCounter);
        Assert.Equal(packetsBeforeOld + 1, afterOld.PacketsReceived);
        Assert.True(afterOld.PacketsReceived >= 2);
    }

    [Fact]
    public void Scheduler_RoundRobinPreferredLowestRttAndCarryLimit()
    {
        using Pair pair = NewPair();
        var clock = new Clock();
        var mp = new MultipathSession(pair.Client, new MultipathOptions { LocalPathCount = 3 }, clock.Read);
        int[] roundRobin = Enumerable.Range(0, 7)
            .Select(_ => (int)mp.Seal(TunnelFrameCodec.BuildKeepalive()).Path).ToArray();
        Assert.Equal(new[] { 0, 1, 2, 0, 1, 2, 0 }, roundRobin);

        mp.PreferredPath = 2;
        Assert.All(Enumerable.Range(0, 3), _ => Assert.Equal(2, mp.Seal(TunnelFrameCodec.BuildKeepalive()).Path));
        mp.PreferredPath = 7;
        int fallback = mp.Seal(TunnelFrameCodec.BuildKeepalive()).Path;
        Assert.InRange(fallback, 0, 2);
        Assert.Throws<ArgumentOutOfRangeException>(() => mp.PreferredPath = 16);
        mp.PreferredPath = null;

        var measured = new MultipathSession(pair.Client, new MultipathOptions { LocalPathCount = 3, Schedule = PathScheduleMode.LowestRtt }, clock.Read);
        // This second tracker shares the session send state only for path-local counters;
        // all report packets are sealed by the peer session and opened by the shared session.
        MeasureRtt(measured, pair.Server, 0, clock, 30_000);
        MeasureRtt(measured, pair.Server, 1, clock, 10_000);
        MeasureRtt(measured, pair.Server, 2, clock, 20_000);
        Assert.Equal(30_000, measured.Snapshot(0).RttMicros);
        Assert.Equal(10_000, measured.Snapshot(1).RttMicros);
        Assert.Equal(20_000, measured.Snapshot(2).RttMicros);
        Assert.All(Enumerable.Range(0, 4), _ => Assert.Equal(1, measured.Seal(TunnelFrameCodec.BuildKeepalive()).Path));
        measured.PreferredPath = 0;
        Assert.Equal(0, measured.Seal(TunnelFrameCodec.BuildKeepalive()).Path);
        measured.PreferredPath = null;

        byte[] carry = pair.Server.Send(KeepaliveWith(SessionFieldCodec.EncodeCarryDeclaration(1, 1)), 0);
        SessionOpenResult carryOpened = pair.Client.Open(carry);
        Assert.True(carryOpened.Success);
        measured.ObserveInbound(carryOpened.Plaintext!, carryOpened.Header, carry.Length, Remote(43_000));
        Assert.Equal(1, measured.PeerCarryLimit);
        Assert.All(Enumerable.Range(0, 4), _ => Assert.Equal(1, measured.Seal(TunnelFrameCodec.BuildKeepalive()).Path));

        var fresh = new MultipathSession(pair.Client, new MultipathOptions { LocalPathCount = 2, Schedule = PathScheduleMode.LowestRtt }, clock.Read);
        int[] unknown = Enumerable.Range(0, 4).Select(_ => (int)fresh.Seal(TunnelFrameCodec.BuildKeepalive(), fieldRoom: 0).Path).ToArray();
        Assert.Equal(new[] { 0, 1, 0, 1 }, unknown);
    }

    [Fact]
    public void Scheduler_SkipsDeadPathAfterRepeatedLossReports()
    {
        using Pair pair = NewPair();
        var clock = new Clock();
        var mp = new MultipathSession(pair.Client, new MultipathOptions { LocalPathCount = 2 }, clock.Read);
        for (int i = 0; i < 10; i++) mp.Seal(TunnelFrameCodec.BuildKeepalive(), path: 0);
        FeedReport(pair.Server, mp, 0, 0, 0, 0, 0, 0);
        Assert.False(mp.Snapshot(0).IsDead);
        Assert.Equal(1.0, mp.Snapshot(0).Loss, 6);
        for (int i = 0; i < 10; i++) mp.Seal(TunnelFrameCodec.BuildKeepalive(), path: 0);
        FeedReport(pair.Server, mp, 0, 0, 0, 0, 0, 0);
        Assert.True(mp.Snapshot(0).IsDead);
        Assert.Equal(1.0, mp.Snapshot(0).Loss, 6);
        int[] auto = Enumerable.Range(0, 5).Select(_ => (int)mp.Seal(TunnelFrameCodec.BuildKeepalive()).Path).ToArray();
        Assert.All(auto, p => Assert.Equal(1, p));
        Assert.Equal(0, mp.Seal(TunnelFrameCodec.BuildKeepalive(), path: 0).Path);
    }

    [Fact]
    public void ReportInterval_IsRequestedForNonNoneFramesAndOnCadence()
    {
        using Pair pair = NewPair();
        var clock = new Clock();
        var mp = new MultipathSession(pair.Client, new MultipathOptions
        {
            LocalPathCount = 1,
            ProbeIntervalMicros = 5_000_000,
            KeepaliveIdleMicros = 10_000_000,
        }, clock.Read);
        var endpoint = Remote(44_000);

        byte[] declarationWire = pair.Server.Send(KeepaliveWith(
            SessionFieldCodec.EncodeReportsWantedDeclaration(1, 250_000)), 0);
        SessionOpenResult opened = pair.Client.Open(declarationWire);
        Assert.True(opened.Success);
        mp.ObserveInbound(opened.Plaintext!, opened.Header, declarationWire.Length, endpoint);
        Assert.Equal(250_000u, mp.PeerReportIntervalMicros);
        Assert.True(mp.Snapshot(0).ReportOwed);

        SealedPathPacket firstReportPacket = Assert.Single(mp.CollectOutgoing());
        SessionOpenResult decoded = pair.Server.Open(firstReportPacket.Wire);
        Assert.True(decoded.Success);
        Assert.True(DecodeSingleReport(TunnelFrameCodec.ParsePlaintext(decoded.Plaintext!)).Packets >= 1);
        Assert.Empty(mp.CollectOutgoing());

        clock.Now += 249_999;
        SessionOpenResult earlier = pair.Client.Open(pair.Server.Send(TunnelFrameCodec.BuildKeepalive(), 0));
        Assert.True(earlier.Success);
        mp.ObserveInbound(earlier.Plaintext!, earlier.Header, 0, endpoint);
        Assert.False(mp.Snapshot(0).ReportOwed);
        Assert.Empty(mp.CollectOutgoing());

        clock.Now += 1;
        SessionOpenResult due = pair.Client.Open(pair.Server.Send(TunnelFrameCodec.BuildKeepalive(), 0));
        Assert.True(due.Success);
        mp.ObserveInbound(due.Plaintext!, due.Header, 0, endpoint);
        Assert.True(mp.Snapshot(0).ReportOwed);
        SealedPathPacket secondReportPacket = Assert.Single(mp.CollectOutgoing());
        Assert.True(pair.Server.Open(secondReportPacket.Wire).Success);
        Assert.Empty(mp.CollectOutgoing());

        clock.Now += 250_000;
        SessionOpenResult none = pair.Client.Open(pair.Server.Send(TunnelFrameCodec.BuildNone(), 0));
        Assert.True(none.Success);
        mp.ObserveInbound(none.Plaintext!, none.Header, 0, endpoint);
        Assert.False(mp.Snapshot(0).ReportOwed);
        Assert.Empty(mp.CollectOutgoing());

        SessionOpenResult nonNone = pair.Client.Open(pair.Server.Send(TunnelFrameCodec.BuildKeepalive(), 0));
        Assert.True(nonNone.Success);
        mp.ObserveInbound(nonNone.Plaintext!, nonNone.Header, 0, endpoint);
        Assert.True(mp.Snapshot(0).ReportOwed);
        Assert.Single(mp.CollectOutgoing());
    }

    [Fact]
    public void CarryAndPorts_ServerAnnouncesPortsOnlyAfterClientCarry()
    {
        using Pair pair = NewPair();
        var clock = new Clock();
        var serverMp = new MultipathSession(pair.Server, new MultipathOptions
        {
            LocalPathCount = 0,
            ListenPorts = new ushort[] { 4433, 8443 },
            DeclareReportIntervalMicros = 250_000,
        }, clock.Read);
        Assert.False(serverMp.Declarations.TryGetOutgoing(LinkFieldTags.PortsDeclaration, out _, out _));

        var clientMp = new MultipathSession(pair.Client, new MultipathOptions
        {
            LocalPathCount = 1,
            CarryPaths = 2,
            DeclareReportIntervalMicros = 250_000,
        }, clock.Read);
        var clientEndpoint = Remote(45_000);
        SealedPathPacket hello = clientMp.Seal(TunnelFrameCodec.BuildKeepalive(), path: 0);
        SessionOpenResult opened = pair.Server.Open(hello.Wire);
        Assert.True(opened.Success);
        ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(opened.Plaintext!);
        Assert.True(parsed.Success);
        FieldDecodeResult decoded = FieldCodec.DecodeFields(parsed.Split!.FieldsBytes);
        Assert.True(decoded.Complete);
        Assert.Equal(2, decoded.Fields.Count);
        Assert.Equal(LinkFieldTags.CarryDeclaration, decoded.Fields[0].Tag);
        Assert.Equal(TestData.Hex("000102"), decoded.Fields[0].Value);
        Assert.Equal(LinkFieldTags.ReportsWantedDeclaration, decoded.Fields[1].Tag);
        Assert.Equal(TestData.Hex("00010003d090"), decoded.Fields[1].Value);
        serverMp.ObserveInbound(opened.Plaintext!, opened.Header, hello.Wire.Length, clientEndpoint);
        Assert.Equal(2, serverMp.PeerCarryLimit);
        Assert.True(serverMp.Declarations.TryGetOutgoing(LinkFieldTags.PortsDeclaration, out ushort portVersion, out _));
        Assert.Equal(1, portVersion);
        Assert.True(serverMp.Declarations.HasPendingSeen);

        IReadOnlyList<SealedPathPacket> replies = serverMp.CollectOutgoing(force: true);
        Assert.NotEmpty(replies);
        foreach (SealedPathPacket reply in replies)
        {
            SessionOpenResult replyOpened = pair.Client.Open(reply.Wire);
            Assert.True(replyOpened.Success);
            clientMp.ObserveInbound(replyOpened.Plaintext!, replyOpened.Header, reply.Wire.Length, Remote(46_000));
        }
        Assert.Equal(new ushort[] { 4433, 8443 }, clientMp.PeerPorts.ToArray());
        Assert.Equal(250_000u, clientMp.PeerReportIntervalMicros);
        Assert.Equal(0, clientMp.PeerCarryLimit);
        Assert.True(clientMp.Declarations.TryGetOutgoingState(LinkFieldTags.CarryDeclaration, out ushort carryVersion, out bool carryAck, out _));
        Assert.Equal(1, carryVersion);
        Assert.True(carryAck);
        Assert.True(clientMp.Declarations.TryGetOutgoingState(LinkFieldTags.ReportsWantedDeclaration, out _, out bool reportsAck, out _));
        Assert.True(reportsAck);

        SealedPathPacket echo = clientMp.Seal(TunnelFrameCodec.BuildKeepalive(), path: 0);
        SessionOpenResult echoOpened = pair.Server.Open(echo.Wire);
        Assert.True(echoOpened.Success);
        serverMp.ObserveInbound(echoOpened.Plaintext!, echoOpened.Header, echo.Wire.Length, clientEndpoint);
        Assert.True(serverMp.Declarations.TryGetOutgoingState(LinkFieldTags.PortsDeclaration, out _, out bool portsAck, out _));
        Assert.True(portsAck);
        Assert.True(serverMp.Declarations.TryGetOutgoingState(LinkFieldTags.ReportsWantedDeclaration, out _, out bool serverReportsAck, out _));
        Assert.True(serverReportsAck);
    }

    [Fact]
    public void Hops_RequestGatedByPeerCapability_ProviderAnswersOnlyWhenCapabilitiesAdvertised()
    {
        using Pair capable = NewPair(0x20000001, clientCaps: 0, serverCaps: TsubasaCapabilities.Hops);
        var clock = new Clock();
        var clientMp = new MultipathSession(capable.Client, new MultipathOptions { LocalPathCount = 1 }, clock.Read);
        var serverMp = new MultipathSession(capable.Server, new MultipathOptions
        {
            LocalPathCount = 0,
            HopsProvider = () => new[]
            {
                new HopReport(0, 12, 0x1000, 50_000, 1, 2),
                new HopReport(1, 30, 0x2000, 25_000, 3, 4),
            },
        }, clock.Read);
        Assert.True(capable.Client.PeerAnnounced(TsubasaCapabilities.Hops));
        Assert.True(clientMp.RequestHops());
        SealedPathPacket ask = clientMp.Seal(TunnelFrameCodec.BuildKeepalive(), path: 0);
        SessionOpenResult askOpened = capable.Server.Open(ask.Wire);
        Assert.True(askOpened.Success);
        ParsedPlaintext askParsed = TunnelFrameCodec.ParsePlaintext(askOpened.Plaintext!);
        Assert.True(askParsed.Success);
        FieldDecodeResult askFields = FieldCodec.DecodeFields(askParsed.Split!.FieldsBytes);
        Assert.Contains(askFields.Fields, f => f.Tag == LinkFieldTags.HopsWanted && f.Value.Length == 0);
        serverMp.ObserveInbound(askOpened.Plaintext!, askOpened.Header, ask.Wire.Length, Remote(47_000));
        SealedPathPacket answer = Assert.Single(serverMp.CollectOutgoing(force: true));
        SessionOpenResult answerOpened = capable.Client.Open(answer.Wire);
        Assert.True(answerOpened.Success);
        ParsedPlaintext answerParsed = TunnelFrameCodec.ParsePlaintext(answerOpened.Plaintext!);
        Assert.True(answerParsed.Success);
        FieldDecodeResult answerFields = FieldCodec.DecodeFields(answerParsed.Split!.FieldsBytes);
        Assert.Contains(answerFields.Fields, f => f.Tag == LinkFieldTags.Hops);
        clientMp.ObserveInbound(answerOpened.Plaintext!, answerOpened.Header, answer.Wire.Length, Remote(48_000));
        Assert.Equal(1, clientMp.HopsReceived);
        Assert.Equal(2, clientMp.LastHops.Count);
        Assert.Equal(12, clientMp.LastHops[0].RttMilliseconds);
        Assert.Equal(30, clientMp.LastHops[1].RttMilliseconds);
        Assert.Equal(0, clientMp.LastHopsReceivedMicros);

        using Pair plain = NewPair(0x20000002);
        var plainMp = new MultipathSession(plain.Client, new MultipathOptions { LocalPathCount = 1 }, clock.Read);
        Assert.False(plainMp.RequestHops());
        SealedPathPacket noAsk = plainMp.Seal(TunnelFrameCodec.BuildKeepalive(), path: 0);
        SessionOpenResult noAskOpened = plain.Server.Open(noAsk.Wire);
        Assert.True(noAskOpened.Success);
        ParsedPlaintext noAskParsed = TunnelFrameCodec.ParsePlaintext(noAskOpened.Plaintext!);
        Assert.True(noAskParsed.Success);
        Assert.False(noAskParsed.Split!.HasFields);
    }

    [Fact]
    public void HopsFields_ChunkAtNineteenReportsPerField()
    {
        var hops = Enumerable.Range(0, 40)
            .Select(i => new HopReport((byte)i, (ushort)(100 + i), (ushort)(i * 11), (uint)(1000 + i), (ushort)i, (ushort)(i + 1)))
            .ToArray();
        IReadOnlyList<TunnelField> fields = SessionFieldCodec.EncodeHopsFields(hops);
        Assert.Equal(3, fields.Count);
        Assert.Equal(19 * 13, fields[0].Value.Length);
        Assert.Equal(19 * 13, fields[1].Value.Length);
        Assert.Equal(2 * 13, fields[2].Value.Length);
        var decoded = new List<HopReport>();
        foreach (TunnelField field in fields)
        {
            Assert.Equal(LinkFieldTags.Hops, field.Tag);
            decoded.AddRange(SessionFieldCodec.DecodeHops(field.Value));
        }
        Assert.Equal(hops, decoded);
        Assert.Equal(19, SessionFieldCodec.MaxHopsPerField);
    }

    [Fact]
    public void Seal_MergesExistingFieldsTrailerWithoutDuplication()
    {
        using Pair pair = NewPair();
        var clock = new Clock();
        var mp = new MultipathSession(pair.Client, new MultipathOptions { LocalPathCount = 1 }, clock.Read);
        byte[] raw = pair.Server.Send(KeepaliveWith(), 0);
        SessionOpenResult opened = pair.Client.Open(raw);
        Assert.True(opened.Success);
        mp.ObserveInbound(opened.Plaintext!, opened.Header, raw.Length, Remote(49_000));
        Assert.False(mp.Snapshot(0).ReportOwed);

        byte[] wantFrame = TunnelFrameCodec.BuildKeepalive(wantReport: true);
        byte[] want = pair.Server.Send(wantFrame, 0);
        SessionOpenResult wantOpened = pair.Client.Open(want);
        Assert.True(wantOpened.Success);
        mp.ObserveInbound(wantOpened.Plaintext!, wantOpened.Header, want.Length, Remote(49_000));
        Assert.True(mp.Snapshot(0).ReportOwed);

        byte[] fecFields = FecFieldConfig.Build(1, harq: true, keep: true);
        TunnelField[] originalFec = FieldCodec.DecodeFields(fecFields).Fields.ToArray();
        SealedPathPacket packet = mp.Seal(TunnelFrameCodec.BuildKeepalive(fields: fecFields), path: 0, fieldRoom: 255);
        SessionOpenResult mergedOpened = pair.Server.Open(packet.Wire);
        Assert.True(mergedOpened.Success);
        Assert.Equal(FrameParseError.None, TunnelFrameCodec.TrySplitPlaintext(mergedOpened.Plaintext!, out PlaintextSplit? split));
        Assert.NotNull(split);
        FieldDecodeResult mergedFields = FieldCodec.DecodeFields(split!.FieldsBytes);
        Assert.True(mergedFields.Complete);
        Assert.Equal(2, mergedFields.Fields.Count);
        Assert.Equal(LinkFieldTags.FecDeclaration, mergedFields.Fields[0].Tag);
        Assert.Equal(Assert.Single(originalFec).Value, mergedFields.Fields[0].Value);
        Assert.Equal(LinkFieldTags.Report, mergedFields.Fields[1].Tag);
        Assert.True(SessionFieldCodec.TryDecodeReport(mergedFields.Fields[1].Value, out PathReport report));
        Assert.Equal(0, report.Path);
        Assert.Equal(wantOpened.Header.ToCounter(), report.Counter);
    }

    [Fact]
    public void Mobility_PlacementVerification_AndInPlaceOfDeclarationRoundtrip()
    {
        using Pair oldPair = NewPair(0x11112222u);
        using Pair newPair = NewPair(0x33334444u);
        var clock = new Clock();
        var clientMp = new MultipathSession(newPair.Client, new MultipathOptions { LocalPathCount = 1 }, clock.Read);
        var serverMp = new MultipathSession(newPair.Server, new MultipathOptions { LocalPathCount = 0 }, clock.Read);
        uint newSessionId = newPair.Client.SessionId;
        byte[] placement = SessionMobility.BuildPlacePayload(oldPair.Client, newSessionId);
        Assert.True(SessionMobility.TryReadOldSessionId(placement, out uint oldId, out DataPacketHeader header));
        Assert.Equal(oldPair.Client.SessionId, oldId);
        Assert.Equal(0, header.Path);

        Assert.True(clientMp.SetInPlaceOf(placement));
        Assert.False(clientMp.SetInPlaceOf(placement));
        SealedPathPacket packet = clientMp.Seal(TunnelFrameCodec.BuildKeepalive(), path: 0);
        SessionOpenResult opened = newPair.Server.Open(packet.Wire);
        Assert.True(opened.Success);
        serverMp.ObserveInbound(opened.Plaintext!, opened.Header, packet.Wire.Length, Remote(50_000));
        IReadOnlyList<byte[]> pending = serverMp.TakePendingPlacements();
        byte[] received = Assert.Single(pending);
        Assert.Equal(placement, received);
        Assert.Empty(serverMp.TakePendingPlacements());

        Assert.True(SessionMobility.TryVerifyPlacement(oldPair.Server, received, newSessionId, out PlacementFailure failure));
        Assert.Equal(PlacementFailure.None, failure);
        Assert.False(SessionMobility.TryVerifyPlacement(oldPair.Server, received, newSessionId, out failure));
        Assert.Equal(PlacementFailure.OldSessionAuthenticationFailed, failure);

        Assert.Throws<ArgumentOutOfRangeException>(() => SessionMobility.BuildPlacePayload(oldPair.Client, 0));
        Assert.Throws<ArgumentException>(() => SessionMobility.BuildPlacePayload(oldPair.Client, oldPair.Client.SessionId));
    }

    [Fact]
    public void Mobility_RejectsMalformedTamperedAndMismatchedPlacements()
    {
        using (Pair oldPair = NewPair(0x11110001u))
        using (Pair otherPair = NewPair(0x11110002u))
        {
            byte[] valid = SessionMobility.BuildPlacePayload(oldPair.Client, 0x22220001u);
            Assert.False(SessionMobility.TryReadOldSessionId(valid.AsSpan(0, 10), out _, out _));
            Assert.False(SessionMobility.TryVerifyPlacement(oldPair.Server, valid.AsSpan(0, 10), 0x22220001u, out PlacementFailure shortFailure));
            Assert.Equal(PlacementFailure.Malformed, shortFailure);

            byte[] tampered = (byte[])valid.Clone();
            tampered[^1] ^= 0x01;
            Assert.False(SessionMobility.TryVerifyPlacement(oldPair.Server, tampered, 0x22220001u, out PlacementFailure tamperFailure));
            Assert.Equal(PlacementFailure.OldSessionAuthenticationFailed, tamperFailure);

            byte[] keepalive = oldPair.Client.Send(TunnelFrameCodec.BuildKeepalive(), 0);
            Assert.False(SessionMobility.TryVerifyPlacement(oldPair.Server, keepalive, 0x22220001u, out PlacementFailure keepFailure));
            Assert.Equal(PlacementFailure.NotKeepMoved, keepFailure);

            Assert.False(SessionMobility.TryVerifyPlacement(oldPair.Server, valid, 0x22220002u, out PlacementFailure mismatchFailure));
            Assert.Equal(PlacementFailure.NewSessionMismatch, mismatchFailure);

            byte[] validAgain = SessionMobility.BuildPlacePayload(oldPair.Client, 0x22220003u);
            Assert.False(SessionMobility.TryVerifyPlacement(otherPair.Server, validAgain, 0x22220003u, out PlacementFailure wrongOldFailure));
            Assert.Equal(PlacementFailure.OldSessionAuthenticationFailed, wrongOldFailure);

            Assert.False(SessionMobility.TryVerifyPlacement(oldPair.Server, validAgain, 0, out PlacementFailure zeroFailure));
            Assert.Equal(PlacementFailure.NewSessionMismatch, zeroFailure);

            Assert.True(SessionMobility.TryVerifyPlacement(oldPair.Server, validAgain, 0x22220003u, out PlacementFailure okFailure));
            Assert.Equal(PlacementFailure.None, okFailure);
        }
    }

    [Fact]
    public void CliOptions_ParseMultipathFlagsAndRejectInvalidScopes()
    {
        string[] baseClient = { "client", "--listen", "127.0.0.1:41001", "--server", "127.0.0.1:41002", "--password", "pw" };
        RunOptions defaults = CommandLine.Parse(baseClient);
        Assert.Equal(1, defaults.Paths);
        Assert.Null(defaults.Carry);
        RunOptions parsed = CommandLine.Parse(baseClient.Concat(new[] { "--paths", "3", "--carry=2" }).ToArray());
        Assert.Equal(3, parsed.Paths);
        Assert.Equal(2, parsed.Carry);
        RunOptions oneSocketCarry = CommandLine.Parse(baseClient.Concat(new[] { "--carry", "0" }).ToArray());
        Assert.Equal(1, oneSocketCarry.Paths);
        Assert.Equal(0, oneSocketCarry.Carry);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(baseClient.Concat(new[] { "--paths", "0" }).ToArray()));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(baseClient.Concat(new[] { "--paths", "17" }).ToArray()));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(baseClient.Concat(new[] { "--carry", "17" }).ToArray()));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(baseClient.Concat(new[] { "--carry", "-1" }).ToArray()));
        string[] server = { "server", "--listen", "127.0.0.1:41001", "--upstream", "127.0.0.1:41002", "--password", "pw" };
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(server.Concat(new[] { "--paths", "2" }).ToArray()));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(server.Concat(new[] { "--carry", "2" }).ToArray()));
    }

    [Fact]
    public void CliSenderReceiver_MultipathCarriesAndPortsRoundtrip()
    {
        using Pair pair = NewPair();
        var clock = new Clock();
        var clientMp = new MultipathSession(pair.Client, new MultipathOptions
        {
            LocalPathCount = 2,
            CarryPaths = 2,
            DeclareReportIntervalMicros = 250_000,
        }, clock.Read);
        var serverMp = new MultipathSession(pair.Server, new MultipathOptions
        {
            LocalPathCount = 0,
            ListenPorts = new ushort[] { 4433 },
            DeclareReportIntervalMicros = 250_000,
        }, clock.Read);
        var sent = new List<(byte[] Wire, byte Path)>();
        var sender = new TunnelDatagramSender(
            pair.Client,
            _ => throw new InvalidOperationException("pathless sink must not be used in multipath mode"),
            multipath: clientMp,
            sendWireWithPath: (wire, path) => sent.Add((wire, path)));
        var serverReceiver = new TunnelDatagramReceiver(multipath: serverMp);
        var received = new List<byte[]>();
        for (int i = 0; i < 6; i++)
        {
            byte[] payload = System.Text.Encoding.UTF8.GetBytes($"payload-{i}");
            sender.Send(payload);
            (byte[] wire, byte path) = sent[^1];
            int count = serverReceiver.AcceptFast(pair.Server, wire, p => received.Add(p.ToArray()), Remote(51_000 + path));
            Assert.Equal(1, count);
        }
        Assert.Equal(new[] { 0, 1, 0, 1, 0, 1 }, sent.Select(s => (int)s.Path).ToArray());
        Assert.Equal(Enumerable.Range(0, 6).Select(i => $"payload-{i}").ToArray(),
            received.Select(Encoding.UTF8.GetString).ToArray());
        Assert.Equal(2, serverMp.PeerCarryLimit);
        Assert.True(serverMp.Declarations.TryGetOutgoing(LinkFieldTags.PortsDeclaration, out _, out _));
        Assert.Equal(Remote(51_000), serverMp.RemoteEndpoint(0));
        Assert.Equal(Remote(51_001), serverMp.RemoteEndpoint(1));
        Assert.Equal(3UL, serverMp.Snapshot(0).PacketsReceived);
        Assert.Equal(3UL, serverMp.Snapshot(1).PacketsReceived);

        var clientReceiver = new TunnelDatagramReceiver(multipath: clientMp);
        var clientMessages = new List<byte[]>();
        foreach (SealedPathPacket reply in serverMp.CollectOutgoing(force: true))
        {
            clientReceiver.AcceptFast(pair.Client, reply.Wire, p => clientMessages.Add(p.ToArray()), Remote(52_000 + reply.Path));
        }
        Assert.Equal(new ushort[] { 4433 }, clientMp.PeerPorts.ToArray());
        Assert.Empty(clientMessages);

        SealedPathPacket carryReply = serverMp.Seal(TunnelFrameCodec.BuildData("reply"u8.ToArray(), 0), path: 0);
        int replyCount = clientReceiver.AcceptFast(pair.Client, carryReply.Wire, p => clientMessages.Add(p.ToArray()), Remote(52_000));
        Assert.Equal(1, replyCount);
        Assert.Equal("reply"u8.ToArray(), Assert.Single(clientMessages));
    }

    [Fact]
    public void CliSender_WithMultipathAndFec_DeliversWithinMtu()
    {
        using Pair pair = NewPair();
        var clock = new Clock();
        var clientMp = new MultipathSession(pair.Client, new MultipathOptions { LocalPathCount = 2 }, clock.Read);
        var serverMp = new MultipathSession(pair.Server, new MultipathOptions { LocalPathCount = 0 }, clock.Read);
        var sent = new List<(byte[] Wire, byte Path)>();
        var sender = new TunnelDatagramSender(
            pair.Client,
            _ => throw new InvalidOperationException("pathless sink must not be used in multipath mode"),
            1,
            4,
            false,
            null,
            false,
            clientMp,
            (wire, path) => sent.Add((wire, path)));
        byte[] payload = TestData.Fill(0x5A, 1000);
        sender.Send(payload);
        sender.Flush();
        Assert.NotEmpty(sent);
        Assert.All(sent, s => Assert.InRange(s.Wire.Length, 1, TunnelDatagramSender.MaxWireDatagram));
        Assert.Contains(sent, s => s.Path == 0);

        var receiver = new TunnelDatagramReceiver(multipath: serverMp);
        var received = new List<byte[]>();
        foreach ((byte[] wire, byte path) in sent)
            receiver.AcceptFast(pair.Server, wire, p => received.Add(p.ToArray()), Remote(53_000 + path));
        Assert.Equal(payload, Assert.Single(received));
    }

    [Fact]
    public void CliSender_MultipathWithoutFec_ReservesFieldsWithinMtuAndReassembles()
    {
        using Pair pair = NewPair();
        var clock = new Clock();
        var clientMp = new MultipathSession(pair.Client, new MultipathOptions
        {
            LocalPathCount = 2,
            CarryPaths = 2,
            DeclareReportIntervalMicros = 250_000,
        }, clock.Read);
        var serverMp = new MultipathSession(pair.Server, new MultipathOptions
        {
            LocalPathCount = 0,
            ListenPorts = new ushort[] { 4433 },
            DeclareReportIntervalMicros = 250_000,
        }, clock.Read);
        var sent = new List<(byte[] Wire, byte Path)>();
        var sender = new TunnelDatagramSender(
            pair.Client,
            _ => throw new InvalidOperationException("pathless sink must not be used in multipath mode"),
            multipath: clientMp,
            sendWireWithPath: (wire, path) => sent.Add((wire, path)));
        byte[] payload = TestData.Fill(0xA5, TunnelDatagramSender.MaxDataPayload);
        sender.Send(payload);
        sender.Flush();
        Assert.True(sent.Count >= 2);
        Assert.All(sent, s => Assert.InRange(s.Wire.Length, 1, TunnelDatagramSender.MaxWireDatagram));
        var receiver = new TunnelDatagramReceiver(multipath: serverMp);
        var received = new List<byte[]>();
        foreach ((byte[] wire, byte path) in sent)
            receiver.AcceptFast(pair.Server, wire, p => received.Add(p.ToArray()), Remote(54_000 + path));
        Assert.Equal(payload, Assert.Single(received));
        Assert.Equal(2, serverMp.PeerCarryLimit);
        Assert.True(serverMp.Declarations.TryGetOutgoing(LinkFieldTags.PortsDeclaration, out _, out _));
    }
}
