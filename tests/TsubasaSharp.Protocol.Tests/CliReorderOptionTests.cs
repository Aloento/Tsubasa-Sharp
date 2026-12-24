using TsubasaSharp.Cli;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliReorderOptionTests
{
    private static RunOptions Parse(string command, params string[] extra)
    {
        var args = new List<string> { command, "--listen", "127.0.0.1:41000" };
        if (command == "client")
        {
            args.Add("--server");
            args.Add("127.0.0.1:42000");
        }
        else if (command == "server")
        {
            args.Add("--upstream");
            args.Add("127.0.0.1:42000");
        }
        args.Add("--password");
        args.Add("option-test-password");
        args.AddRange(extra);
        return CommandLine.Parse(args.ToArray());
    }

    [Fact]
    public void Reorder_DefaultOff_AndBareFlagUsesUpstreamDefaults()
    {
        RunOptions defaults = Parse("client");
        Assert.Null(defaults.Reorder);

        RunOptions enabled = Parse("client", "--reorder");
        Assert.NotNull(enabled.Reorder);
        Assert.Equal(256, enabled.Reorder!.Depth);
        Assert.Equal(TimeSpan.FromMilliseconds(40), enabled.Reorder.Hold);
        Assert.Equal(TimeSpan.FromMilliseconds(1000), enabled.Reorder.AcceptLate);

        RunOptions server = Parse("server", "--reorder");
        Assert.NotNull(server.Reorder);
        Assert.Equal(256, server.Reorder!.Depth);
    }

    [Fact]
    public void Reorder_InlineDepthHoldAndTuningFlagsAllEnable()
    {
        RunOptions depth = Parse("client", "--reorder=64");
        Assert.Equal(64, depth.Reorder!.Depth);
        Assert.Equal(TimeSpan.FromMilliseconds(40), depth.Reorder.Hold);

        RunOptions hold = Parse("client", "--reorder=25ms");
        Assert.Equal(256, hold.Reorder!.Depth);
        Assert.Equal(TimeSpan.FromMilliseconds(25), hold.Reorder.Hold);

        RunOptions combined = Parse("server", "--reorder-depth", "9", "--reorder-hold", "15ms", "--reorder-late", "0");
        Assert.Equal(9, combined.Reorder!.Depth);
        Assert.Equal(TimeSpan.FromMilliseconds(15), combined.Reorder.Hold);
        Assert.Equal(TimeSpan.Zero, combined.Reorder.AcceptLate);

        RunOptions flagsOnly = Parse("client", "--reorder-hold=100", "--reorder-late", "250");
        Assert.Equal(256, flagsOnly.Reorder!.Depth);
        Assert.Equal(TimeSpan.FromMilliseconds(100), flagsOnly.Reorder.Hold);
        Assert.Equal(TimeSpan.FromMilliseconds(250), flagsOnly.Reorder.AcceptLate);
    }

    [Theory]
    [InlineData("client", "--reorder=abc")]
    [InlineData("client", "--reorder=0")]
    [InlineData("client", "--reorder=1048577")]
    [InlineData("client", "--reorder-hold", "0")]
    [InlineData("client", "--reorder-late", "-1")]
    [InlineData("client", "--reorder-late", "600001")]
    [InlineData("relay", "--reorder")]
    public void Reorder_InvalidOrMisplacedOption_IsRejected(string command, params string[] extra)
    {
        Assert.Throws<CommandLineException>(() => Parse(command, extra));
    }

    [Fact]
    public void Help_DocumentsReorderAsOptIn()
    {
        using var general = new StringWriter();
        CommandLine.WriteGeneral(general);
        Assert.Contains("--reorder", general.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("has no reorder", general.ToString(), StringComparison.Ordinal);
        using var client = new StringWriter();
        CommandLine.WriteClient(client);
        Assert.Contains("--reorder", client.ToString(), StringComparison.Ordinal);
        using var server = new StringWriter();
        CommandLine.WriteServer(server);
        Assert.Contains("--reorder", server.ToString(), StringComparison.Ordinal);
    }
}
