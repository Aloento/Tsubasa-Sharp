using System.Text.Json;
using TsubasaSharp.Cli;
using TsubasaSharp.Tun.Runtime;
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
            stream.WriteReady("tsubasa0", "gvisor", true, "127.0.0.1:443");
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
        Assert.Equal("gvisor", ready.RootElement.GetProperty("netstack").GetString());
        Assert.True(ready.RootElement.GetProperty("ipv6").GetBoolean());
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
        Assert.Equal(TunNetstack.Gvisor, control.Netstack);

        Assert.Throws<CommandLineException>(() => TunCommand.Parse(["--profile", "profile.json", "--control=true"]));
    }
}
