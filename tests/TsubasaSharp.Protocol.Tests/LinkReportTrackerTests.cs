namespace TsubasaSharp.Protocol.Tests;

public sealed class LinkReportTrackerTests
{
    private static DataPacketHeader Header(ulong number, byte path = 2, byte phase = 1) => new(phase, path, number);

    private static TunnelField[] ReportFields(byte[] encoded)
    {
        FieldDecodeResult decoded = FieldCodec.DecodeFields(encoded);
        Assert.True(decoded.Complete);
        return decoded.Fields.ToArray();
    }

    [Fact]
    public void ObserveInbound_ReportsNothingUntilThePeerAsks()
    {
        long now = 1_000_000;
        var tracker = new LinkReportTracker(() => now);
        byte[] data = TunnelFrameCodec.BuildData("hello"u8, seq: 1);

        Assert.False(tracker.ObserveInbound(data, Header(7), wireBytes: 100));
        Assert.Empty(tracker.TakeFields());
        Assert.Empty(tracker.TakeDueFields());

        now += 5_000;
        byte[] ask = TunnelFrameCodec.BuildNone(wantReport: true);
        Assert.True(tracker.ObserveInbound(ask, Header(8), wireBytes: 22));
        TunnelField[] fields = ReportFields(tracker.TakeFields());
        TunnelField field = Assert.Single(fields);
        Assert.Equal(LinkFieldTags.Report, field.Tag);
        Assert.True(SessionFieldCodec.TryDecodeReport(field.Value, out PathReport report));
        Assert.Equal((byte)2, report.Path);
        Assert.Equal(Header(8).ToCounter(), report.Counter);
        Assert.Equal(2UL, report.Packets);
        Assert.Equal(122UL, report.Bytes);
        // The report-carrying keepalive is itself the newest arrival on the path.
        Assert.Equal(1_005_000UL, report.ReceivedAtMicros);
        Assert.Equal(0u, report.HoldMicros);

        // Taking the report clears the debt for both paths and no timer is active yet.
        Assert.Empty(tracker.TakeFields());
        Assert.Empty(tracker.TakeDueFields());
    }

    [Fact]
    public void ObserveInbound_OnlyTheNewerVersionedDeclarationSetsTheReportingInterval()
    {
        long now = 10_000_000;
        var tracker = new LinkReportTracker(() => now);
        byte[] data = TunnelFrameCodec.BuildData("a"u8, seq: 1);

        byte[] first = TunnelFrameCodec.BuildNone(fields: FieldCodec.EncodeFields(
            [SessionFieldCodec.EncodeReportsWantedDeclaration(1, 250_000)]));
        Assert.False(tracker.ObserveInbound(first, Header(1), wireBytes: 50));
        // The first packet on a path always produces one timer-driven report.
        Assert.Single(ReportFields(tracker.TakeDueFields()));
        Assert.Empty(tracker.TakeDueFields());

        now += 1_000;
        Assert.False(tracker.ObserveInbound(data, Header(2), wireBytes: 30));
        byte[] older = TunnelFrameCodec.BuildNone(fields: FieldCodec.EncodeFields(
            [SessionFieldCodec.EncodeReportsWantedDeclaration(0, 1)]));
        byte[] newer = TunnelFrameCodec.BuildNone(fields: FieldCodec.EncodeFields(
            [SessionFieldCodec.EncodeReportsWantedDeclaration(2, 500_000)]));
        Assert.False(tracker.ObserveInbound(older, Header(3), wireBytes: 50));
        Assert.False(tracker.ObserveInbound(newer, Header(4), wireBytes: 50));
        Assert.Empty(tracker.TakeDueFields());

        // The newer declaration replaced 250 ms with 500 ms; the older one was ignored.
        now = 10_499_999;
        Assert.Empty(tracker.TakeDueFields());
        now += 1;
        PathReport report = Assert.Single(ReportFields(tracker.TakeDueFields()).Select(f =>
        {
            Assert.True(SessionFieldCodec.TryDecodeReport(f.Value, out PathReport decoded));
            return decoded;
        }));
        Assert.Equal(4UL, report.Packets);
        Assert.Equal(Header(4).ToCounter(), report.Counter);
    }

    [Fact]
    public void TakeDueFields_EmitsOncePerIntervalWhilePacketsArriveWithoutAnArrival()
    {
        long now = 20_000_000;
        var tracker = new LinkReportTracker(() => now);
        byte[] declaration = TunnelFrameCodec.BuildNone(fields: FieldCodec.EncodeFields(
            [SessionFieldCodec.EncodeReportsWantedDeclaration(1, 250_000)]));
        tracker.ObserveInbound(declaration, Header(1), wireBytes: 50);
        byte[] data = TunnelFrameCodec.BuildData("payload"u8, seq: 2);
        Assert.False(tracker.ObserveInbound(data, Header(10), wireBytes: 100));

        // The packet after the interval elapsed marks a report owed for the next outgoing frame.
        Assert.Single(ReportFields(tracker.TakeFields()));
        Assert.Empty(tracker.TakeFields());
        Assert.Empty(tracker.TakeDueFields());

        now += 100_000;
        Assert.False(tracker.ObserveInbound(data, Header(11), wireBytes: 120));
        Assert.Empty(tracker.TakeDueFields());
        Assert.Empty(tracker.TakeFields());

        now += 150_000; // 250 ms after the previous report, and the peer has stopped sending
        TunnelField[] due = ReportFields(tracker.TakeDueFields());
        TunnelField field = Assert.Single(due);
        Assert.True(SessionFieldCodec.TryDecodeReport(field.Value, out PathReport report));
        Assert.Equal((byte)2, report.Path);
        Assert.Equal(Header(11).ToCounter(), report.Counter);
        Assert.Equal(3UL, report.Packets);
        Assert.Equal(270UL, report.Bytes);
        Assert.Equal(20_100_000UL, report.ReceivedAtMicros);
        Assert.Equal(150_000u, report.HoldMicros);
        Assert.Empty(tracker.TakeDueFields());

        // No packets arrived since the last report: the interval alone does not send repeats.
        now += 1_000_000;
        Assert.Empty(tracker.TakeDueFields());
    }

    [Fact]
    public void TakeFields_IncludesAnOwedReportForEveryPathAndHighestCounterStaysMonotonic()
    {
        long now = 1_000;
        var tracker = new LinkReportTracker(() => now);
        byte[] data = TunnelFrameCodec.BuildData("z"u8, seq: 3);
        byte[] ask = TunnelFrameCodec.BuildNone(wantReport: true);

        tracker.ObserveInbound(data, Header(10, path: 2), wireBytes: 40);
        now = 2_000;
        Assert.True(tracker.ObserveInbound(ask, Header(4, path: 2), wireBytes: 20)); // lower counter, later arrival
        now = 3_000;
        tracker.ObserveInbound(data, Header(1, path: 5), wireBytes: 50);
        tracker.ObserveInbound(ask, Header(2, path: 5), wireBytes: 20);

        TunnelField[] fields = ReportFields(tracker.TakeFields());
        Assert.Equal(2, fields.Length);
        var reports = new Dictionary<byte, PathReport>();
        foreach (TunnelField field in fields)
        {
            Assert.True(SessionFieldCodec.TryDecodeReport(field.Value, out PathReport report));
            reports.Add(report.Path, report);
        }
        Assert.Equal(Header(10, path: 2).ToCounter(), reports[2].Counter);
        Assert.Equal(1_000UL, reports[2].ReceivedAtMicros);
        Assert.Equal(2_000u, reports[2].HoldMicros);
        Assert.Equal(2UL, reports[2].Packets);
        Assert.Equal(Header(2, path: 5).ToCounter(), reports[5].Counter);
        Assert.Equal(3_000UL, reports[5].ReceivedAtMicros);
        Assert.Equal(2UL, reports[5].Packets);
        Assert.Equal(70UL, reports[5].Bytes);

        // An immediate per-path answer is emitted whenever that path has packets, owed or not,
        // and reports the current hold for the highest arrival without creating more packets.
        now = 10_000;
        TunnelField pathField = Assert.Single(ReportFields(tracker.TakeFieldsForPath(5)));
        Assert.True(SessionFieldCodec.TryDecodeReport(pathField.Value, out PathReport refreshed));
        Assert.Equal(2UL, refreshed.Packets);
        Assert.Equal(70UL, refreshed.Bytes);
        Assert.Equal(3_000UL, refreshed.ReceivedAtMicros);
        Assert.Equal(7_000u, refreshed.HoldMicros);
        Assert.Empty(tracker.TakeFieldsForPath(99));
        Assert.Empty(tracker.TakeFields());
    }
}