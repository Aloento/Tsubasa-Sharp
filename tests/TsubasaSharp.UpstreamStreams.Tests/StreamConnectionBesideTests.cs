using Xunit;

namespace TsubasaSharp.UpstreamStreams.Tests;

public sealed class StreamConnectionBesideTests
{
    private sealed class TestClock { public long Now; }

    private static StreamConnection Create(TestClock clock, List<byte[]> sent) =>
        new(new StreamConnectionOptions { Reads312 = true, NowMilliseconds = () => clock.Now },
            packet => sent.Add(packet.ToArray()));

    private static void Report(StreamConnection connection, ulong largest, ulong settled, ulong next) =>
        connection.ReceivePacket(StreamPacket.ReportOnly(
            new TallyFrame(largest, settled, next, Array.Empty<TallyStripe>())).Encode());

    [Fact]
    public async Task WaitedSmallReplyUsesBriefStripeWhileBusyStreamStaysOrdinary()
    {
        TestClock clock = new();
        List<byte[]> sent = new();
        StreamConnection connection = Create(clock, sent);
        StreamChannel bulk = connection.Open("bulk");
        StreamChannel reply = connection.Open("reply");

        await bulk.WriteAsync(new byte[16 * 1024]);
        ulong last = connection.LastSentPacketNumber;
        clock.Now = 150;
        Report(connection, last, last + 1, last + 1);
        Assert.True(connection.BdpBytes > 0);
        Assert.InRange(connection.SmoothedRoundTripMilliseconds, 149, 151);
        sent.Clear();

        // The reply stream has sent no data, while the bulk stream established the
        // path's recent volume. Its small answer is therefore eligible for beside.
        await reply.WriteAsync(new byte[200]);
        Assert.NotEmpty(sent);
        StreamPacket replyPacket = sent.Select(packet => StreamPacket.Parse(packet))
            .Single(packet => packet.Frames.OfType<StreamDataFrame>().Any(frame => frame.StreamId == reply.Id));
        StreamDataFrame replyData = replyPacket.Frames.OfType<StreamDataFrame>().Single(frame => frame.StreamId == reply.Id);
        Assert.Equal(200, replyData.Data.Length);
        MemberFrame replyMember = Assert.Single(replyPacket.Frames.OfType<MemberFrame>());
        Assert.True(replyMember.Brief);
        Assert.Equal(0UL, replyMember.Offset);
        Assert.Equal(0UL, replyMember.Index);

        // The beside stripe's deadline is min(opened + srtt/8, last send + 2 ms).
        sent.Clear();
        clock.Now = 151;
        connection.Tick();
        clock.Now = 152;
        connection.Tick();
        sent.Clear();
        clock.Now = 153;
        await reply.WriteAsync(new byte[] { 9 });
        StreamPacket secondReply = sent.Select(packet => StreamPacket.Parse(packet))
            .Single(packet => packet.Frames.OfType<StreamDataFrame>().Any(frame => frame.StreamId == reply.Id));
        MemberFrame secondMember = Assert.Single(secondReply.Frames.OfType<MemberFrame>());
        Assert.True(secondMember.Brief);
        Assert.Equal(0UL, secondMember.Offset); // a fresh beside stripe after the deadline
        Assert.Equal(0UL, secondMember.Index);

        // The bulk flow is no sooner (its recent send volume equals the path's busiest),
        // so despite its lower unanswered volume it remains on an ordinary stripe.
        sent.Clear();
        await bulk.WriteAsync(new byte[200]);
        StreamPacket bulkPacket = sent.Select(packet => StreamPacket.Parse(packet))
            .Single(packet => packet.Frames.OfType<StreamDataFrame>().Any(frame => frame.StreamId == bulk.Id));
        MemberFrame bulkMember = Assert.Single(bulkPacket.Frames.OfType<MemberFrame>());
        Assert.False(bulkMember.Brief);
        Assert.Equal(0x0B, bulkMember.Encode()[0]); // plain long MEMBER, not the compact brief flag
    }
}
