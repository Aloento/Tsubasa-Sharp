using Xunit;

namespace TsubasaSharp.UpstreamStreams.Tests;

public sealed class PathLengthVanishDetectorTests
{
    private static PathPacketOutcome Sent(ulong pn, int bytes, bool delivered, long sentAt)
        => new(pn, bytes, sentAt, delivered);

    private static List<PathPacketOutcome> NarrowReport(int round, bool deliverMidLength = false)
    {
        List<PathPacketOutcome> outcomes = new();
        ulong pn = (ulong)(round * 100 + 1);
        long at = 10_000 + round * 100;
        for (int i = 0; i < 20; i++) outcomes.Add(Sent(pn++, 100, true, at++));
        for (int i = 0; i < 10; i++) outcomes.Add(Sent(pn++, 512, false, at++));
        outcomes.Add(Sent(pn++, 1024, true, at++));
        if (deliverMidLength) outcomes.Add(Sent(pn, 512, true, at));
        return outcomes;
    }

    private static List<PathPacketOutcome> SuffixReport(int round)
    {
        List<PathPacketOutcome> outcomes = new();
        ulong pn = (ulong)(round * 100 + 1);
        long at = 20_000 + round * 100;
        for (int i = 0; i < 20; i++) outcomes.Add(Sent(pn++, 96, true, at++));
        for (int i = 0; i < 4; i++) outcomes.Add(Sent(pn++, 1500, false, at++));
        for (int i = 0; i < 4; i++) outcomes.Add(Sent(pn++, 1800, false, at++));
        return outcomes;
    }

    [Fact]
    public void FindsNarrowDroppedLengthAfterThreeConsistentReports_AndResetsOnDelivery()
    {
        var detector = new PathLengthVanishDetector();
        Assert.Equal(0, detector.Observe(NarrowReport(0), 0));
        Assert.Equal(0, detector.Observe(NarrowReport(1), 0));
        Assert.Equal(512, detector.Observe(NarrowReport(2), 0));
        Assert.Equal(512, detector.LastVanishedLengthBytes);
        Assert.Equal(1, detector.EventCount);

        // A delivery at the suspected length clears the evidence; two more bad reports are not enough.
        Assert.Equal(0, detector.Observe(NarrowReport(3, deliverMidLength: true), 0));
        Assert.Equal(0, detector.Observe(NarrowReport(4), 0));
        Assert.Equal(0, detector.Observe(NarrowReport(5), 0));
        Assert.Equal(512, detector.Observe(NarrowReport(6), 0));
        Assert.Equal(2, detector.EventCount);
    }

    [Fact]
    public void MissingUpperTailReportsTheLowestLostCutoff()
    {
        var detector = new PathLengthVanishDetector();
        Assert.Equal(0, detector.Observe(SuffixReport(0), 0));
        Assert.Equal(0, detector.Observe(SuffixReport(1), 0));
        Assert.Equal(1500 / 32 * 32, detector.Observe(SuffixReport(2), 0));
        Assert.Equal(1, detector.EventCount);
    }

    [Fact]
    public void PacketsThatCouldHaveBeenInThePreviousReportDoNotCreateEvidence()
    {
        var detector = new PathLengthVanishDetector();
        for (int round = 0; round < 5; round++)
        {
            List<PathPacketOutcome> outcomes = new();
            ulong pn = (ulong)(round * 100 + 1);
            for (int i = 0; i < 20; i++) outcomes.Add(Sent(pn++, 100, true, 150 + i));
            for (int i = 0; i < 10; i++) outcomes.Add(Sent(pn++, 512, false, 50 + i));
            Assert.Equal(0, detector.Observe(outcomes, toldAtMilliseconds: 100));
        }

        for (int round = 0; round < 2; round++)
        {
            List<PathPacketOutcome> outcomes = new();
            ulong pn = (ulong)(1000 + round * 100 + 1);
            for (int i = 0; i < 20; i++) outcomes.Add(Sent(pn++, 100, true, 500 + i));
            for (int i = 0; i < 10; i++) outcomes.Add(Sent(pn++, 512, false, 500 + i));
            Assert.Equal(0, detector.Observe(outcomes, toldAtMilliseconds: 100));
        }

        List<PathPacketOutcome> final = new();
        for (int i = 0; i < 20; i++) final.Add(Sent((ulong)(2000 + i), 100, true, 600 + i));
        for (int i = 0; i < 10; i++) final.Add(Sent((ulong)(2100 + i), 512, false, 600 + i));
        Assert.Equal(512, detector.Observe(final, toldAtMilliseconds: 100));
    }

    [Fact]
    public void TotalOutageAndPartialDeliveryAreNotLengthFindings()
    {
        var detector = new PathLengthVanishDetector();
        for (int round = 0; round < 4; round++)
        {
            List<PathPacketOutcome> allLost = new()
            {
                Sent((ulong)(round * 10 + 1), 512, false, 10),
                Sent((ulong)(round * 10 + 2), 512, false, 11),
                Sent((ulong)(round * 10 + 3), 512, false, 12),
            };
            Assert.Equal(0, detector.Observe(allLost, 0));
            Assert.Equal(0, detector.Observe(NarrowReport(round, deliverMidLength: true), 0));
        }
        Assert.Equal(0, detector.EventCount);
    }

    [Fact]
    public void EstimatorExposesVanishedLengthInAckResultAndDiagnostics()
    {
        var estimator = new PathCongestionEstimator();
        int vanished = 0;
        for (int round = 0; round < 3; round++)
        {
            List<PathPacketOutcome> outcomes = NarrowReport(round);
            PathAckResult result = estimator.OnAck(50_000 + round * 100, new PathAckObservation
            {
                NewlyAckedPackets = 20,
                NewlyAckedBytes = 2000,
                LostPackets = 10,
                LostBytes = 5120,
                PacketOutcomes = outcomes,
                ToldAtMilliseconds = 0,
            });
            vanished = result.VanishedLengthBytes;
        }
        Assert.Equal(512, vanished);
        Assert.Equal(512, estimator.LatestVanishedLengthBytes);
        Assert.Equal(1, estimator.VanishedLengthEventCount);
    }

    [Fact]
    public void OverlongPacketsShareTheLastLengthBucket()
    {
        var detector = new PathLengthVanishDetector();
        int last = 0;
        for (int round = 0; round < 3; round++)
        {
            List<PathPacketOutcome> outcomes = new();
            ulong pn = (ulong)(round * 100 + 1);
            for (int i = 0; i < 20; i++) outcomes.Add(Sent(pn++, 100, true, 1000 + i));
            for (int i = 0; i < 10; i++) outcomes.Add(Sent(pn++, 4096, false, 1000 + i));
            last = detector.Observe(outcomes, 0);
        }
        Assert.Equal(63 * PathLengthVanishDetector.LengthStepBytes, last);
    }
}
