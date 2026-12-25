using System.Net;

namespace TsubasaSharp.TunnelHost.Tests;

internal sealed record RecordedTunnelProcess(string FileName, string[] Arguments)
{
    public string[] Command => [FileName, .. Arguments];
    public string Render() => string.Join(" ", Command);
}

internal sealed class FakeTunnelProcessRunner : ITunnelProcessRunner
{
    public Func<string, IReadOnlyList<string>, TunnelProcessResult>? Handler { get; set; }
    public List<RecordedTunnelProcess> Calls { get; } = new();

    public ValueTask<TunnelProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls.Add(new RecordedTunnelProcess(fileName, arguments.ToArray()));
        Func<string, IReadOnlyList<string>, TunnelProcessResult> handler = Handler ?? throw new InvalidOperationException("No fake process handler is configured.");
        return ValueTask.FromResult(handler(fileName, arguments));
    }

    public static TunnelProcessResult Ok(string standardOutput = "") => new(0, standardOutput, string.Empty);
}

internal static class TestPlatformRequests
{
    public static TunnelPlatformRequest Create(string interfaceName = "tsubasa0") => new()
    {
        InterfaceName = interfaceName,
        TunnelAddress = IPAddress.Parse("10.111.222.1"),
        PrefixLength = 30,
        Mtu = 1400,
        DnsServers = [IPAddress.Parse("192.0.2.53")],
        BypassAddresses = [IPAddress.Parse("192.0.2.53"), IPAddress.Parse("203.0.113.10")],
    };

    public static TunnelPlatformRequest CreateIpv6(string interfaceName = "tsubasa0") => new()
    {
        InterfaceName = interfaceName,
        TunnelAddress = IPAddress.Parse("10.111.222.1"),
        PrefixLength = 30,
        EnableIpv6 = true,
        Ipv6TunnelAddress = IPAddress.Parse("fd00:111:222::1"),
        Ipv6PrefixLength = 126,
        Mtu = 1400,
        DnsServers = [IPAddress.Parse("192.0.2.53"), IPAddress.Parse("2001:db8::53")],
        BypassAddresses =
        [
            IPAddress.Parse("192.0.2.53"), IPAddress.Parse("203.0.113.10"),
            IPAddress.Parse("2001:db8::53"), IPAddress.Parse("2001:db8:1::10"),
        ],
    };

    public static void AssertCommands(FakeTunnelProcessRunner runner, params string[] expected)
    {
        string[] actual = runner.Calls.Select(static call => call.Render()).ToArray();
        if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
            throw new Xunit.Sdk.XunitException("Process commands differed.\nExpected:\n" + string.Join("\n", expected) + "\nActual:\n" + string.Join("\n", actual));
    }
}
