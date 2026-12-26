using TsubasaSharp.Cli;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CommandLinePostQuantumTests
{
    private const string SamplePassword = "pq-command-line-test-password-0123456789";

    private static string[] Arguments(string command, params string[] extra)
    {
        string[] core = command switch
        {
            "client" => ["client", "--listen", "127.0.0.1:41000", "--server", "127.0.0.1:42000", "--password", SamplePassword],
            "server" => ["server", "--listen", "127.0.0.1:42000", "--upstream", "127.0.0.1:42001", "--password", SamplePassword],
            "relay" => ["relay", "--listen", "127.0.0.1:42000", "--password", SamplePassword],
            "socks5" => ["socks5", "--listen", "127.0.0.1:41000", "--server", "127.0.0.1:42000", "--password", SamplePassword],
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        };
        return [.. core, .. extra];
    }

    [Fact]
    public void Parse_PostQuantumPolicyDefaultsToOpportunistic()
    {
        Assert.Equal(PostQuantumPolicy.Opportunistic, CommandLine.Parse(Arguments("client"), _ => null).PostQuantum);
        Assert.Equal(PostQuantumPolicy.Opportunistic, CommandLine.Parse(Arguments("server"), _ => null).PostQuantum);
        Assert.Equal(PostQuantumPolicy.Opportunistic, CommandLine.Parse(Arguments("relay"), _ => null).PostQuantum);
        Assert.Equal(PostQuantumPolicy.Opportunistic, CommandLine.Parse(Arguments("socks5"), _ => null).PostQuantum);
    }

    [Theory]
    [InlineData("off", PostQuantumPolicy.Disabled)]
    [InlineData("auto", PostQuantumPolicy.Opportunistic)]
    [InlineData("require", PostQuantumPolicy.Required)]
    public void Parse_PostQuantumPolicyOnEveryTunnelCommand(string text, PostQuantumPolicy expected)
    {
        foreach (string command in new[] { "client", "server", "relay", "socks5" })
        {
            Assert.Equal(expected, CommandLine.Parse(Arguments(command, "--pq", text), _ => null).PostQuantum);
            Assert.Equal(expected, CommandLine.Parse(Arguments(command, "--pq=" + text), _ => null).PostQuantum);
        }
    }

    [Fact]
    public void Parse_RejectsUnknownAndMisplacedPostQuantumPolicy()
    {
        CommandLineException unknown = Assert.Throws<CommandLineException>(() =>
            CommandLine.Parse(Arguments("client", "--pq", "always"), _ => null));
        Assert.Contains("--pq: expected off, auto or require, got 'always'", unknown.Message);
        CommandLineException misplaced = Assert.Throws<CommandLineException>(() =>
            CommandLine.Parse(new[] { "status", "--pq", "off" }, _ => null));
        Assert.Contains("--pq is only supported by client, server, relay and socks5", misplaced.Message);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(Arguments("client", "--pq"), _ => null));
    }

    [Fact]
    public void GeneralUsage_DocumentsPostQuantumPolicy()
    {
        using var writer = new StringWriter();
        CommandLine.WriteGeneral(writer);
        string text = writer.ToString();
        Assert.Contains("--pq off|auto|require", text);
    }
}
