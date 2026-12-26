using System.Net;
using System.Text;

namespace TsubasaSharp.Socks5.Tests;

public sealed class Socks5RobustnessTests
{
    private static byte[] AuthFrame(string username, string passphrase)
    {
        byte[] user = Encoding.UTF8.GetBytes(username);
        byte[] pass = Encoding.UTF8.GetBytes(passphrase);
        var frame = new byte[3 + user.Length + pass.Length];
        frame[0] = 0x01;
        frame[1] = (byte)user.Length;
        user.CopyTo(frame.AsSpan(2));
        frame[2 + user.Length] = (byte)pass.Length;
        pass.CopyTo(frame.AsSpan(3 + user.Length));
        return frame;
    }

    private static async Task<byte[]> ReadAuthReplyAsync(Socks5TestClient client, CancellationToken ct)
    {
        var reply = new byte[2];
        await client.ReceiveExactAsync(reply, ct);
        return reply;
    }

    [Fact]
    public async Task RequiredCredentialsAuthenticateThenPreserveDomainVerbatim()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        await using var host = await MixedTestServer.StartAsync(
            connector.Connector, proxyUsername: "alice", proxyPassphrase: "correct horse");
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        Assert.Equal(new byte[] { 0x05, 0x02 }, await client.GreetAsync(new byte[] { 0x00, 0x02 }, ct));
        await client.SendAsync(AuthFrame("alice", "correct horse"), ct);
        Assert.Equal(new byte[] { 0x01, 0x00 }, await ReadAuthReplyAsync(client, ct));

        Socks5Reply reply = await client.RequestAsync(
            Socks5Wire.DomainRequest(0x01, "service.internal", 8443), ct);
        Assert.Equal(Socks5Reply.Success, reply);
        Assert.Equal(new Socks5Target(0x03, "service.internal", 8443), Assert.Single(connector.Targets));
        client.ShutdownSend();
        await connector.Remotes[0].Disposed.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    [Fact]
    public async Task WrongPassphraseFailsAuthenticationWithoutCallingConnector()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        await using var host = await MixedTestServer.StartAsync(
            connector.Connector, proxyUsername: "alice", proxyPassphrase: "correct horse");
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        Assert.Equal(new byte[] { 0x05, 0x02 }, await client.GreetAsync(new byte[] { 0x02 }, ct));
        await client.SendAsync(AuthFrame("alice", "wrong"), ct);
        Assert.Equal(new byte[] { 0x01, 0x01 }, await ReadAuthReplyAsync(client, ct));

        var extra = new byte[1];
        Assert.Equal(0, await client.ReceiveAsync(extra, ct));
        Assert.Equal(0, connector.Calls);
    }

    [Fact]
    public async Task AuthRequiredServerRejectsNoAuthenticationGreeting()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        await using var host = await MixedTestServer.StartAsync(
            connector.Connector, proxyUsername: "alice", proxyPassphrase: "correct horse");
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        Assert.Equal(new byte[] { 0x05, 0xFF }, await client.GreetAsync(new byte[] { 0x00 }, ct));
        var extra = new byte[1];
        Assert.Equal(0, await client.ReceiveAsync(extra, ct));
        Assert.Equal(0, connector.Calls);
    }

    [Fact]
    public async Task MalformedAuthenticationVersionFailsWithAuthFailureReply()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var host = await MixedTestServer.StartAsync(
            new RecordingConnector().Connector, proxyUsername: "alice", proxyPassphrase: "correct horse");
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        Assert.Equal(new byte[] { 0x05, 0x02 }, await client.GreetAsync(new byte[] { 0x02 }, ct));
        byte[] valid = AuthFrame("alice", "correct horse");
        valid[0] = 0x05;
        await client.SendAsync(valid, ct);
        Assert.Equal(new byte[] { 0x01, 0x01 }, await ReadAuthReplyAsync(client, ct));
    }

    [Fact]
    public async Task NoAuthRemainsDefaultWhenCredentialsAreNotConfigured()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        await using var host = await MixedTestServer.StartAsync(connector.Connector);
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        Assert.Equal(new byte[] { 0x05, 0x00 }, await client.GreetAsync(new byte[] { 0x02, 0x00 }, ct));
        Socks5Reply reply = await client.RequestAsync(Socks5Wire.Ipv4Request(0x01, IPAddress.Loopback, 80), ct);
        Assert.Equal(Socks5Reply.Success, reply);
        Assert.Equal(1, connector.Calls);
    }

    [Fact]
    public async Task CredentialsWithoutBothValuesAreRejectedByStart()
    {
        await using var missingPassphrase = new MixedProxyServer(
            new IPEndPoint(IPAddress.Loopback, 0), new RecordingConnector().Connector)
        {
            ProxyUsername = "alice",
        };
        await Assert.ThrowsAsync<ArgumentException>(() => missingPassphrase.StartAsync());

        await using var httpOnly = new MixedProxyServer(
            new IPEndPoint(IPAddress.Loopback, 0), new RecordingConnector().Connector)
        {
            ProtocolMode = ProxyProtocolMode.HttpOnly,
            ProxyUsername = "alice",
            ProxyPassphrase = "correct horse",
        };
        await Assert.ThrowsAsync<ArgumentException>(() => httpOnly.StartAsync());
    }
}
