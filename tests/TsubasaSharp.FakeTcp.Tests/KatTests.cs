using System.Text.Json;
using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

/// <summary>
/// Replays the byte-level known-answer vectors produced by the upstream Go oracle
/// (benchmarks/oracle-upstream/faketcp/faketcp_kat_generator_test.go) against the managed implementation.
/// </summary>
public sealed class KatTests
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static KatFile Load()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Vectors", "faketcp-kat.json");
        Assert.True(File.Exists(path), "missing KAT vector file: " + path);
        KatFile? kat = JsonSerializer.Deserialize<KatFile>(File.ReadAllText(path), JsonOptions);
        Assert.NotNull(kat);
        return kat;
    }

    private sealed class KatFile
    {
        public int Schema { get; set; }
        public string Description { get; set; } = string.Empty;
        public string UpstreamModule { get; set; } = string.Empty;
        public string UpstreamCommit { get; set; } = string.Empty;
        public string Generator { get; set; } = string.Empty;
        public string GeneratedAtUtc { get; set; } = string.Empty;
        public List<ChecksumVector> Checksums { get; set; } = [];
        public List<TcpChecksumVector> TcpChecksums { get; set; } = [];
        public List<UdpChecksumVector> UdpChecksums { get; set; } = [];
        public List<PacketVector> Packets { get; set; } = [];
        public List<ScenarioVector> Scenarios { get; set; } = [];
        public List<WindowVector> WindowVectors { get; set; } = [];
    }

    private sealed class ChecksumVector
    {
        public string Name { get; set; } = string.Empty;
        public string DataHex { get; set; } = string.Empty;
        public int Checksum { get; set; }
    }

    private sealed class TcpChecksumVector
    {
        public string Name { get; set; } = string.Empty;
        public string SrcIp { get; set; } = string.Empty;
        public string DstIp { get; set; } = string.Empty;
        public string SegmentHex { get; set; } = string.Empty;
        public int Checksum { get; set; }
    }

    private sealed class UdpChecksumVector
    {
        public string Name { get; set; } = string.Empty;
        public string SrcIp { get; set; } = string.Empty;
        public string DstIp { get; set; } = string.Empty;
        public string DatagramHex { get; set; } = string.Empty;
        public int Checksum { get; set; }
    }

    private sealed class PacketVector
    {
        public string Name { get; set; } = string.Empty;
        public string Hex { get; set; } = string.Empty;
        public string SrcIp { get; set; } = string.Empty;
        public string DstIp { get; set; } = string.Empty;
        public int SrcPort { get; set; }
        public int DstPort { get; set; }
        public uint Seq { get; set; }
        public uint Ack { get; set; }
        public int Flags { get; set; }
        public int Window { get; set; }
        public int Checksum { get; set; }
        public int Id { get; set; }
        public int Ttl { get; set; }
        public string OptionsHex { get; set; } = string.Empty;
        public string PayloadHex { get; set; } = string.Empty;
        public int TotalLength { get; set; }
    }

    private sealed class FlowVector
    {
        public string Ip { get; set; } = string.Empty;
        public int Port { get; set; }
        public uint Isn { get; set; }
    }

    private sealed class StepVector
    {
        public string Actor { get; set; } = string.Empty;
        public string Op { get; set; } = string.Empty;
        public string? InputHex { get; set; }
        public string? PayloadHex { get; set; }
        public List<string> SendHex { get; set; } = [];
        public List<string> DeliverHex { get; set; } = [];
        public string State { get; set; } = string.Empty;
        public bool Established { get; set; }
    }

    private sealed class ScenarioVector
    {
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public FlowVector Client { get; set; } = new();
        public FlowVector Server { get; set; } = new();
        public List<StepVector> Steps { get; set; } = [];
    }

    private sealed class WindowVector
    {
        public string Name { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public List<int> Stages { get; set; } = [];
        public int PayloadSize { get; set; }
        public string SealPayloadHex { get; set; } = string.Empty;
        public List<string> SealHex { get; set; } = [];
    }

    [Fact]
    public void Metadata_PinsUpstreamOracleAndVectorCoverage()
    {
        KatFile kat = Load();
        Assert.Equal(1, kat.Schema);
        Assert.Equal("github.com/AFK-in-RL/tsubasa", kat.UpstreamModule);
        Assert.Equal("808c8d6b231d4e1fc29f75843717d72ce63227ff", kat.UpstreamCommit);
        Assert.Equal("benchmarks/oracle-upstream/faketcp/faketcp_kat_generator_test.go", kat.Generator);
        Assert.Equal(34, kat.Checksums.Count);
        Assert.True(kat.TcpChecksums.Count >= 7);
        Assert.True(kat.UdpChecksums.Count >= 8);
        Assert.Equal(6, kat.Packets.Count);
        Assert.Equal(new[]
        {
            "handshake-data-ordering", "syn-retransmission", "rst-established-window", "rst-syn-sent",
            "rst-syn-rcvd", "no-options-peer", "reset-api", "pre-handshake-guards",
        }, kat.Scenarios.Select(s => s.Name).ToArray());
        Assert.Equal(69, kat.Scenarios.Sum(s => s.Steps.Count));
        Assert.Equal(2, kat.WindowVectors.Count);
        Assert.All(kat.WindowVectors, v => Assert.Equal(3, v.SealHex.Count));
    }

    [Fact]
    public void InternetChecksumVectors_MatchUpstream()
    {
        KatFile kat = Load();
        foreach (ChecksumVector vector in kat.Checksums)
        {
            ushort actual = Ipv4Tcp.InternetChecksum(Convert.FromHexString(vector.DataHex));
            Assert.True((ushort)vector.Checksum == actual, $"{vector.Name}: expected 0x{vector.Checksum:X4}, got 0x{actual:X4}");
        }
    }

    [Fact]
    public void TcpChecksumVectors_MatchUpstream()
    {
        KatFile kat = Load();
        foreach (TcpChecksumVector vector in kat.TcpChecksums)
        {
            Ipv4Address source = Ipv4Address.Parse(vector.SrcIp);
            Ipv4Address destination = Ipv4Address.Parse(vector.DstIp);
            byte[] segment = Convert.FromHexString(vector.SegmentHex);
            ushort expected = (ushort)vector.Checksum;
            ushort actual = Ipv4Tcp.TcpChecksum(source, destination, segment);
            Assert.True(expected == actual, $"{vector.Name}: expected 0x{expected:X4}, got 0x{actual:X4}");
            segment[16] = (byte)(expected >> 8);
            segment[17] = (byte)expected;
            Assert.True(Ipv4Tcp.VerifyTcpChecksum(source, destination, segment), vector.Name);
            segment[^1] ^= 0x01;
            Assert.False(Ipv4Tcp.VerifyTcpChecksum(source, destination, segment), vector.Name + " corruption");
        }
    }

    [Fact]
    public void UdpChecksumVectors_MatchUpstream()
    {
        KatFile kat = Load();
        foreach (UdpChecksumVector vector in kat.UdpChecksums)
        {
            Ipv4Address source = Ipv4Address.Parse(vector.SrcIp);
            Ipv4Address destination = Ipv4Address.Parse(vector.DstIp);
            byte[] datagram = Convert.FromHexString(vector.DatagramHex);
            Assert.Equal(0, datagram[6]);
            Assert.Equal(0, datagram[7]);
            ushort expected = (ushort)vector.Checksum;
            ushort actual = Ipv4Tcp.UdpChecksum(source, destination, datagram);
            Assert.True(expected == actual, $"{vector.Name}: expected 0x{expected:X4}, got 0x{actual:X4}");
            datagram[6] = (byte)(expected >> 8);
            datagram[7] = (byte)expected;
            Assert.True(Ipv4Tcp.VerifyUdpChecksum(source, destination, datagram), vector.Name);
            datagram[0] ^= 0x01;
            Assert.False(Ipv4Tcp.VerifyUdpChecksum(source, destination, datagram), vector.Name + " corruption");
        }
    }

    [Fact]
    public void PacketVectors_MatchUpstreamBytesAndFields()
    {
        KatFile kat = Load();
        Assert.Equal(6, kat.Packets.Count);
        foreach (PacketVector vector in kat.Packets)
        {
            byte[] expectedBytes = Convert.FromHexString(vector.Hex);
            Assert.True(Ipv4Tcp.TryParse(expectedBytes, out ParsedTcpPacket parsed, out FakeTcpParseError error), $"{vector.Name}: {error}");
            Assert.Equal(Ipv4Address.Parse(vector.SrcIp), parsed.SourceAddress);
            Assert.Equal(Ipv4Address.Parse(vector.DstIp), parsed.DestinationAddress);
            Assert.Equal((ushort)vector.SrcPort, parsed.SourcePort);
            Assert.Equal((ushort)vector.DstPort, parsed.DestinationPort);
            Assert.Equal(vector.Seq, parsed.SequenceNumber);
            Assert.Equal(vector.Ack, parsed.AcknowledgmentNumber);
            Assert.Equal((TcpFlags)vector.Flags, parsed.Flags);
            Assert.Equal((ushort)vector.Window, parsed.Window);
            Assert.Equal((ushort)vector.Checksum, parsed.Checksum);
            Assert.Equal((ushort)vector.Id, parsed.Identification);
            Assert.Equal((byte)vector.Ttl, parsed.TimeToLive);
            Assert.Equal(vector.TotalLength, parsed.TotalLength);
            Assert.Equal(Ipv4Tcp.HeaderOverhead + Convert.FromHexString(vector.OptionsHex).Length + Convert.FromHexString(vector.PayloadHex).Length, parsed.TotalLength);
            Assert.Equal(vector.OptionsHex, TestHelpers.ToHex(parsed.Options));
            Assert.Equal(vector.PayloadHex, TestHelpers.ToHex(parsed.Payload));

            byte[] rebuilt = Ipv4Tcp.Build(new TcpPacketSpec
            {
                SourceAddress = parsed.SourceAddress,
                DestinationAddress = parsed.DestinationAddress,
                SourcePort = parsed.SourcePort,
                DestinationPort = parsed.DestinationPort,
                SequenceNumber = parsed.SequenceNumber,
                AcknowledgmentNumber = parsed.AcknowledgmentNumber,
                Flags = parsed.Flags,
                Window = parsed.Window,
                Identification = parsed.Identification,
                TimeToLive = parsed.TimeToLive,
                Options = parsed.Options,
                Payload = parsed.Payload,
            });
            Assert.Equal(vector.Hex, TestHelpers.ToHex(rebuilt));
            Assert.Equal(expectedBytes, rebuilt);
        }
    }
}
