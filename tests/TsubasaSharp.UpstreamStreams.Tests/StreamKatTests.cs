using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Xunit;

namespace TsubasaSharp.UpstreamStreams.Tests;

/// <summary>Byte vectors generated from upstream internal/stream internals (commit 808c8d6).</summary>
public sealed class StreamKatTests
{
    private static JsonElement Root => JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Vectors", "streams-kat.json"))).RootElement;

    private static byte[] Bytes(string hex) => Convert.FromHexString(hex);
    private static string Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    [Fact]
    public void Metadata_IsThePinnedUpstreamCommit()
    {
        JsonElement root = Root;
        Assert.Equal(1, root.GetProperty("schema").GetInt32());
        Assert.Equal("808c8d6b231d4e1fc29f75843717d72ce63227ff", root.GetProperty("upstreamCommit").GetString());
        Assert.Equal(18, root.GetProperty("uvarints").GetArrayLength());
        Assert.Equal(19, root.GetProperty("frames").GetArrayLength());
        Assert.Equal(9, root.GetProperty("packets").GetArrayLength());
        Assert.Equal(2, root.GetProperty("quirks").GetArrayLength());
        Assert.Equal(18, root.GetProperty("rejects").GetArrayLength());
    }

    [Fact]
    public void UvarintVectors_MatchGoBinaryUvarint()
    {
        foreach (JsonElement vector in Root.GetProperty("uvarints").EnumerateArray())
        {
            ulong value = vector.GetProperty("value").GetUInt64();
            byte[] expected = Bytes(vector.GetProperty("hex").GetString()!);
            Assert.Equal(expected, Uvarint.Encode(value));
            Assert.Equal(expected.Length, Uvarint.EncodedLength(value));
            Assert.True(Uvarint.TryRead(expected, out ulong decoded, out int consumed));
            Assert.Equal(value, decoded);
            Assert.Equal(expected.Length, consumed);
            byte[] withTrailing = [.. expected, 0xAA];
            Assert.True(Uvarint.TryRead(withTrailing, out decoded, out consumed));
            Assert.Equal(value, decoded);
            Assert.Equal(expected.Length, consumed);
        }
    }

    [Fact]
    public void FrameVectors_DecodeAndCanonicalReencode()
    {
        foreach (JsonElement vector in Root.GetProperty("frames").EnumerateArray())
        {
            string name = vector.GetProperty("name").GetString()!;
            // This historical fixture (commit 808c8d6) predates the latest-only wire: its REPAIR
            // vector is the removed two-half form. All other frame vectors remain relevant.
            if (name == "repair") continue;
            byte[] expected = Bytes(vector.GetProperty("hex").GetString()!);
            StreamFrame frame = StreamFrameCodec.Decode(expected);
            Assert.True(frame.Type.ToString() == vector.GetProperty("kind").GetString(), name + ": kind");
            Assert.Equal(expected, frame.Encode());
        }
    }

    [Fact]
    public void FrameVectors_HaveExpectedFields()
    {
        Dictionary<string, StreamFrame> frames = Root.GetProperty("frames").EnumerateArray()
            .Where(v => v.GetProperty("name").GetString() != "repair")
            .ToDictionary(v => v.GetProperty("name").GetString()!, v => StreamFrameCodec.Decode(Bytes(v.GetProperty("hex").GetString()!)));

        var stream = Assert.IsType<StreamDataFrame>(frames["stream-basic-fin"]);
        Assert.Equal(7UL, stream.StreamId);
        Assert.Equal(300UL, stream.Offset);
        Assert.True(stream.Fin);
        Assert.Equal("hello", Encoding.ASCII.GetString(stream.Data.Span));
        var emptyFin = Assert.IsType<StreamDataFrame>(frames["stream-zero-length-fin"]);
        Assert.True(emptyFin.Fin);
        Assert.Empty(emptyFin.Data.ToArray());
        var large = Assert.IsType<StreamDataFrame>(frames["stream-large-offset-open"]);
        Assert.Equal(1_000_000UL, large.StreamId);
        Assert.Equal((1UL << 40) + 5, large.Offset);
        Assert.False(large.Fin);
        Assert.Equal(new byte[] { 0, 1, 2, 255 }, large.Data.ToArray());

        Assert.Equal(new MaxDataFrame(7, 123456789), frames["maxdata-stream"]);
        Assert.Equal(new MaxDataFrame(0, 33554432), frames["maxdata-connection"]);
        Assert.Equal(new ResetFrame(9, 3), frames["reset-target"]);
        Assert.Equal(new OpenFrame(1, "127.0.0.1:8080"), frames["open-echo-address"]);
        Assert.Equal(new OpenFrame(3, ""), frames["open-empty-address"]);
        Assert.Equal(new PingFrame(), frames["ping"]);
        Assert.Equal(new AckFrequencyFrame(1, 8, 5000), frames["ackfreq"]);
        var datagram = Assert.IsType<DatagramFrame>(frames["datagram"]);
        Assert.Equal(5UL, datagram.StreamId);
        Assert.Equal(new byte[] { 0x64, 0x67, 0x72, 0x61, 0x6d }, datagram.Data.ToArray());
        Assert.Equal(new MemberFrame(3, 12), frames["member"]);
        Assert.Equal(new WindowsFrame(1 << 20, 4 << 20), frames["windows"]);
        Assert.Equal(new GoneFrame(), frames["gone"]);

        var tallyMixed = Assert.IsType<TallyFrame>(frames["tally-mixed"]);
        Assert.Equal(40UL, tallyMixed.Largest);
        Assert.Equal(30UL, tallyMixed.Settled);
        Assert.Equal(28UL, tallyMixed.Next);
        Assert.True(tallyMixed.More);
        Assert.Equal(new[] { new TallyStripe(20, false, 5, 1), new TallyStripe(33, true, 0, 0) }, tallyMixed.Stripes);
        var tallyWhole = Assert.IsType<TallyFrame>(frames["tally-all-whole"]);
        Assert.Equal(100UL, tallyWhole.Largest);
        Assert.Equal(90UL, tallyWhole.Settled);
        Assert.Equal(99UL, tallyWhole.Next);
        Assert.False(tallyWhole.More);
        Assert.Equal(3, tallyWhole.Stripes.Count);
        Assert.All(tallyWhole.Stripes, s => Assert.True(s.Whole));
        var tallyBoundary = Assert.IsType<TallyFrame>(frames["tally-count-boundary"]);
        Assert.Equal(new TallyStripe(10, false, 256, 1024), Assert.Single(tallyBoundary.Stripes));
        var tallyEmpty = Assert.IsType<TallyFrame>(frames["tally-empty"]);
        Assert.Equal(0UL, tallyEmpty.Largest);
        Assert.Equal(0UL, tallyEmpty.Settled);
        Assert.Equal(0UL, tallyEmpty.Next);
        Assert.Empty(tallyEmpty.Stripes);
        Assert.False(tallyEmpty.More);
    }

    [Fact]
    public void PacketVectors_DecodeAndCanonicalReencode()
    {
        foreach (JsonElement vector in Root.GetProperty("packets").EnumerateArray())
        {
            string name = vector.GetProperty("name").GetString()!;
            // The old multi-frame packet embeds the removed REPAIR frame; whole-symbol packet
            // construction and decoding are covered by StreamConnectionWholeSymbolTests instead.
            if (name == "own-multi-frame") continue;
            byte[] expected = Bytes(vector.GetProperty("hex").GetString()!);
            StreamPacket packet = StreamPacket.Parse(expected);
            Assert.True(packet.PacketNumber == vector.GetProperty("packetNumber").GetUInt64(), name + ": pn");
            Assert.True(packet.Below == vector.GetProperty("below").GetUInt64(), name + ": below");
            Assert.True(packet.ReportFrames.Count == vector.GetProperty("reportFrames").GetInt32(), name + ": report count");
            string[] types = vector.GetProperty("frameTypes").EnumerateArray().Select(e => e.GetString()!).ToArray();
            string[] actual = packet.ReportFrames.Concat(packet.Frames).Select(f => f.Type.ToString()).ToArray();
            Assert.True(types.SequenceEqual(actual), name + ": frame types");
            if (name == "zero-report-prefix-own")
            {
                // Upstream's canonical builder omits an empty report part; the vector deliberately keeps it.
                Assert.Equal("040206", Hex(packet.Encode()));
            }
            else
            {
                Assert.Equal(expected, packet.Encode());
            }
        }
    }

    [Fact]
    public void QuirkVectors_MatchUpstreamLenientParsing()
    {
        Dictionary<string, string> quirks = Root.GetProperty("quirks").EnumerateArray()
            .ToDictionary(v => v.GetProperty("name").GetString()!, v => v.GetProperty("hex").GetString()!);

        StreamPacket overlong = StreamPacket.Parse(Bytes(quirks["noncanonical-pn-varint"]));
        Assert.Equal(1UL, overlong.PacketNumber);
        Assert.Equal(0UL, overlong.Below);
        Assert.IsType<PingFrame>(Assert.Single(overlong.Frames));
        Assert.Equal("010006", Hex(overlong.Encode()));

        StreamPacket flags = StreamPacket.Parse(Bytes(quirks["stream-unknown-flag-bits"]));
        var stream = Assert.IsType<StreamDataFrame>(Assert.Single(flags.Frames));
        Assert.True(stream.Fin);
        Assert.Equal(7UL, stream.StreamId);
        Assert.Equal(300UL, stream.Offset);
        Assert.Equal("xyz", Encoding.ASCII.GetString(stream.Data.Span));
        Assert.NotEqual(quirks["stream-unknown-flag-bits"], Hex(flags.Encode()));
    }

    [Fact]
    public void RejectVectors_ThrowTheUpstreamError()
    {
        foreach (JsonElement vector in Root.GetProperty("rejects").EnumerateArray())
        {
            string name = vector.GetProperty("name").GetString()!;
            if (name == "repair-seed-truncated") continue;
            string expectedError = vector.GetProperty("error").GetString()!;
            byte[] bytes = Bytes(vector.GetProperty("hex").GetString()!);
            StreamWireException error = Assert.Throws<StreamWireException>(() => StreamPacket.Parse(bytes));
            Assert.True(expectedError == error.Message, name + ": " + error.Message);
        }
    }

    [Fact]
    public void WholeRepairDeclaredLengthClampsAt65536LikeUpstream()
    {
        byte[] bytes = new byte[2 + 1 + 3 + 4 + 3 + 65536];
        int i = 0;
        bytes[i++] = 1; // pn
        bytes[i++] = 0; // below
        bytes[i++] = (byte)StreamFrameType.WholeRepair;
        bytes[i++] = 1; // first
        bytes[i++] = 2; // span
        bytes[i++] = 3; // k
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(i), 0x11223344); i += 4;
        bytes[i++] = 0x81; bytes[i++] = 0x80; bytes[i++] = 0x04; // declared 65537
        Array.Fill(bytes, (byte)0xAB, i, 65536);
        StreamPacket packet = StreamPacket.Parse(bytes);
        var repair = Assert.IsType<WholeRepairFrame>(Assert.Single(packet.Frames));
        Assert.Equal(65536, repair.Coded.Length);
        Assert.Equal(0xAB, repair.Coded.Span[0]);
        byte[] canonical = packet.Encode();
        Assert.Equal(bytes.Length, canonical.Length);
        Assert.Equal(new byte[] { 0x80, 0x80, 0x04 }, canonical.AsSpan(10, 3).ToArray());
    }

    [Fact]
    public void TallyEncoder_RejectsCountsOutsideUpstreamBounds()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TallyFrame(10, 10, 10, new[] { new TallyStripe(5, false, 257, 0) }).Encode());
        Assert.Throws<ArgumentOutOfRangeException>(() => new TallyFrame(10, 10, 10, new[] { new TallyStripe(5, false, 1, 1025) }).Encode());
        Assert.Throws<ArgumentOutOfRangeException>(() => new TallyFrame(10, 10, 10, Enumerable.Range(1, 33).Select(n => TallyStripe.WholeStripe((ulong)n)).ToArray()).Encode());
    }

    [Fact]
    public void OuterStreamFrame_LayoutAndPadding()
    {
        byte[] packet = [0x04, 0x00, 0x06];
        byte[] frame = OuterStreamFrame.Encode(0x01020304, packet);
        Assert.Equal(0x0F, frame[0]);
        Assert.Equal(new byte[] { 0x0F, 0x00, 0x03, 0x01, 0x02, 0x03, 0x04, 0x04, 0x00, 0x06 }, frame);
        byte[] padded = [.. frame, 0, 0, 0];
        Assert.True(OuterStreamFrame.TryDecode(padded, out uint token, out ReadOnlySpan<byte> decoded));
        Assert.Equal(0x01020304u, token);
        Assert.Equal(packet, decoded.ToArray());
        Assert.False(OuterStreamFrame.TryDecode(frame.AsSpan(0, frame.Length - 1), out _, out _));
        Assert.False(OuterStreamFrame.TryDecode([.. frame[..1], 0x0E, .. frame[2..]], out _, out _));
    }
}
