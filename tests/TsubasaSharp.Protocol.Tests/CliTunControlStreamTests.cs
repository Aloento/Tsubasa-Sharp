using System.Text.Json;
using TsubasaSharp.Cli;
using TsubasaSharp.Client.Net;
using TsubasaSharp.Tun.Runtime;
using TsubasaSharp.TunnelHost;
using Xunit;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliTunControlStreamTests
{
    [Fact]
    public void ReadyStatsStopped_AreVersionedJsonLines()
    {
        var writer = new StringWriter();
        using (var stream = new TunControlStream(writer))
        {
            stream.WriteReady("tsubasa0", true, "127.0.0.1:443", true, "l3-datagram", "auto", 1420);
            stream.WriteStats(123456789, 2, 7, 1024, 2048);
            stream.WriteStopped();
        }

        string[] lines = writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);

        using JsonDocument ready = JsonDocument.Parse(lines[0]);
        Assert.Equal(1, ready.RootElement.GetProperty("v").GetInt32());
        Assert.Equal("ready", ready.RootElement.GetProperty("event").GetString());
        Assert.Equal("tun", ready.RootElement.GetProperty("command").GetString());
        Assert.Equal("tsubasa0", ready.RootElement.GetProperty("interface").GetString());
        Assert.True(ready.RootElement.GetProperty("ipv6").GetBoolean());
        Assert.Equal("auto", ready.RootElement.GetProperty("ipv6Mode").GetString());
        Assert.Equal(1420, ready.RootElement.GetProperty("mtu").GetInt32());
        Assert.True(ready.RootElement.GetProperty("l3").GetBoolean());
        Assert.Equal("l3-datagram", ready.RootElement.GetProperty("backend").GetString());
        Assert.Equal("127.0.0.1:443", ready.RootElement.GetProperty("server").GetString());

        using JsonDocument stats = JsonDocument.Parse(lines[1]);
        Assert.Equal(1, stats.RootElement.GetProperty("v").GetInt32());
        Assert.Equal("stats", stats.RootElement.GetProperty("event").GetString());
        Assert.Equal(123456789, stats.RootElement.GetProperty("timestampMs").GetInt64());
        Assert.Equal(2, stats.RootElement.GetProperty("activeConnections").GetInt64());
        Assert.Equal(7, stats.RootElement.GetProperty("totalConnections").GetInt64());
        Assert.Equal(1024, stats.RootElement.GetProperty("bytesUp").GetInt64());
        Assert.Equal(2048, stats.RootElement.GetProperty("bytesDown").GetInt64());

        using JsonDocument stopped = JsonDocument.Parse(lines[2]);
        Assert.Equal(1, stopped.RootElement.GetProperty("v").GetInt32());
        Assert.Equal("stopped", stopped.RootElement.GetProperty("event").GetString());
    }

    [Fact]
    public void Ready_ReportsDeniedIpv6AndLocalTerminationFallbackTruthfully()
    {
        var writer = new StringWriter();
        using (var stream = new TunControlStream(writer))
        {
            stream.WriteReady("tsubasa0", false, "192.0.2.1:443", false, "local-termination", "auto", 1400);
        }

        using JsonDocument ready = JsonDocument.Parse(writer.ToString());
        Assert.False(ready.RootElement.GetProperty("ipv6").GetBoolean());
        Assert.False(ready.RootElement.GetProperty("l3").GetBoolean());
        Assert.Equal("local-termination", ready.RootElement.GetProperty("backend").GetString());
        Assert.Equal("auto", ready.RootElement.GetProperty("ipv6Mode").GetString());
        Assert.Equal(1400, ready.RootElement.GetProperty("mtu").GetInt32());
    }

    [Fact]
    public void ReadControlStats_UsesLayer3ByteCountersOrManagedPipelineCounters()
    {
        var layer3 = new TunnelHostSnapshot
        {
            IsLayer3 = true,
            DataPlane = new TunDataPlaneSnapshot
            {
                L3Vpn = new L3VpnTunnelSnapshot { BytesToRelay = 111, BytesFromRelay = 222, PacketsToRelay = 9 },
            },
        };
        Assert.Equal((0L, 0L, 111L, 222L), TunCommand.ReadControlStats(layer3));

        var local = new TunnelHostSnapshot
        {
            IsLayer3 = false,
            DataPlane = new TunDataPlaneSnapshot
            {
                Pipeline = new PipelineSnapshot { BytesIn = 333, BytesOut = 444 },
                TcpFlow = new TunTcpFlowSnapshot { Active = 5, Handled = 8 },
            },
        };
        Assert.Equal((5L, 8L, 333L, 444L), TunCommand.ReadControlStats(local));
    }

    [Fact]
    public void DisposedStream_DoesNotWriteAfterDispose()
    {
        var writer = new StringWriter();
        var stream = new TunControlStream(writer);
        stream.Dispose();
        stream.WriteStopped();
        Assert.Equal(string.Empty, writer.ToString());
    }

    [Fact]
    public void Parse_ControlFlag_IsBooleanAndRejectsInlineValue()
    {
        TunCliOptions defaults = TunCommand.Parse(["--profile", "profile.json"]);
        Assert.False(defaults.Control);

        TunCliOptions control = TunCommand.Parse(["--profile", "profile.json", "--control"]);
        Assert.True(control.Control);
        Assert.Equal(TsubasaSharp.L3Vpn.L3VpnIpv6Mode.Auto, control.Ipv6Mode);

        Assert.Throws<CommandLineException>(() => TunCommand.Parse(["--profile", "profile.json", "--control=true"]));
    }
}
