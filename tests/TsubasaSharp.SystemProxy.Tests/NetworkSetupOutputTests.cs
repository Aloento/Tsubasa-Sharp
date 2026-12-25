using TsubasaSharp.SystemProxy;

namespace TsubasaSharp.SystemProxy.Tests;

public sealed class NetworkSetupOutputTests
{
    [Fact]
    public void ParseEnabledServices_SkipsBannerBlankLinesAndDisabledServices()
    {
        const string output =
            "An asterisk (*) denotes that a network service is disabled.\n" +
            "Wi-Fi\n" +
            "\n" +
            "*Bluetooth PAN\n" +
            "USB 10/100/1000 LAN\n" +
            "  Thunderbolt Bridge  \n";

        Assert.Equal(
            ["Wi-Fi", "USB 10/100/1000 LAN", "Thunderbolt Bridge"],
            NetworkSetupOutput.ParseEnabledServices(output));
    }

    [Fact]
    public void ParseEnabledServices_OnlyBannerOrDisabledServices_ReturnsEmpty()
    {
        Assert.Empty(NetworkSetupOutput.ParseEnabledServices(string.Empty));
        Assert.Empty(NetworkSetupOutput.ParseEnabledServices("An asterisk (*) denotes that a network service is disabled.\n"));
        Assert.Empty(NetworkSetupOutput.ParseEnabledServices(
            "An asterisk (*) denotes that a network service is disabled.\n*Bluetooth PAN\n*Thunderbolt Bridge\n"));
    }

    [Fact]
    public void ParseEnabledServices_ServiceNamesWithSpacesArePreserved()
    {
        Assert.Equal(
            ["USB 10/100/1000 LAN", "iPhone USB"],
            NetworkSetupOutput.ParseEnabledServices(
                "An asterisk (*) denotes that a network service is disabled.\nUSB 10/100/1000 LAN\niPhone USB\n"));
    }

    [Theory]
    [InlineData("Enabled: Yes\nServer: proxy.example.test\nPort: 8080\nAuthenticated Proxy Enabled: 0\n", true, "proxy.example.test", 8080)]
    [InlineData("Enabled: No\nServer: \nPort: 0\nAuthenticated Proxy Enabled: 0\n", false, "", 0)]
    [InlineData("Enabled: yes\nServer: ::1\nPort: 3128\n", true, "::1", 3128)]
    [InlineData("Enabled: No\nServer: old.proxy.example.test\nPort: 65535\n", false, "old.proxy.example.test", 65535)]
    public void ParseProxy_ParsesEnabledServerAndPort(string output, bool enabled, string server, int port)
    {
        var parsed = NetworkSetupOutput.ParseProxy(output);

        Assert.Equal(MacTestData.Proxy(enabled, server, port), parsed);
    }

    [Fact]
    public void ParseProxy_IgnoresUnknownKeysAndWhitespace()
    {
        const string output =
            "Enabled: Yes\n" +
            "Server:   proxy.example.test  \n" +
            "Port: 8080\n" +
            "Authenticated Proxy Enabled: 1\n" +
            "Future Key: ignored: value\n";

        Assert.Equal(MacTestData.Proxy(true, "proxy.example.test", 8080), NetworkSetupOutput.ParseProxy(output));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Enabled: Yes\nServer: proxy.example.test\n")]
    [InlineData("Enabled: Yes\nPort: 8080\n")]
    [InlineData("Server: proxy.example.test\nPort: 8080\n")]
    [InlineData("Enabled: Maybe\nServer: proxy.example.test\nPort: 8080\n")]
    [InlineData("Enabled: Yes\nServer: proxy.example.test\nPort: 65536\n")]
    [InlineData("Enabled: Yes\nServer: proxy.example.test\nPort: -1\n")]
    [InlineData("Enabled: Yes\nServer: proxy.example.test\nPort: +80\n")]
    [InlineData("Enabled: Yes\nServer: proxy.example.test\nPort: 80.5\n")]
    [InlineData("Enabled: Yes\nServer: proxy.example.test\nPort: 4,000\n")]
    [InlineData("Enabled: Yes\nnot a key value line\nServer: proxy.example.test\nPort: 8080\n")]
    public void ParseProxy_MalformedOutput_ThrowsFormatException(string output)
    {
        Assert.Throws<FormatException>(() => NetworkSetupOutput.ParseProxy(output));
    }

    [Fact]
    public void ParseAutoProxy_ParsesUrlAndEnabledFlag_AndNullUrl()
    {
        Assert.Equal(
            MacTestData.Auto(true, "http://pac.example.test/proxy.pac"),
            NetworkSetupOutput.ParseAutoProxy("URL: http://pac.example.test/proxy.pac\nEnabled: Yes\n"));
        Assert.Equal(
            MacTestData.Auto(false),
            NetworkSetupOutput.ParseAutoProxy("URL: (null)\nEnabled: No\n"));
    }

    [Fact]
    public void ParseAutoProxy_KeepsColonsInsideUrl()
    {
        Assert.Equal(
            MacTestData.Auto(true, "http://pac.example.test:8080/proxy.pac?x=1:2"),
            NetworkSetupOutput.ParseAutoProxy("URL: http://pac.example.test:8080/proxy.pac?x=1:2\nEnabled: Yes\n"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Enabled: Yes\n")]
    [InlineData("URL: http://pac.example.test/proxy.pac\n")]
    [InlineData("URL: http://pac.example.test/proxy.pac\nEnabled: Maybe\n")]
    [InlineData("URL: http://pac.example.test/proxy.pac\nEnabled: Yes\nnot a key value line\n")]
    public void ParseAutoProxy_MalformedOutput_ThrowsFormatException(string output)
    {
        Assert.Throws<FormatException>(() => NetworkSetupOutput.ParseAutoProxy(output));
    }

    [Fact]
    public void ParseBypassDomains_EmptyMessages_ReturnEmptyArray()
    {
        Assert.Empty(NetworkSetupOutput.ParseBypassDomains(string.Empty));
        Assert.Empty(NetworkSetupOutput.ParseBypassDomains("There aren't any bypass domains set on Wi-Fi.\n"));
        Assert.Empty(NetworkSetupOutput.ParseBypassDomains("There aren\u2019t any bypass domains set on Wi-Fi.\n"));
        Assert.Empty(NetworkSetupOutput.ParseBypassDomains("There are no bypass domains set on Wi-Fi.\n"));
        Assert.Empty(NetworkSetupOutput.ParseBypassDomains("  \n  \n"));
    }

    [Fact]
    public void ParseBypassDomains_ReturnsTrimmedNonEmptyLinesInOrder()
    {
        Assert.Equal(
            ["localhost", "*.local", "169.254.0.0/16", "*.example.test"],
            NetworkSetupOutput.ParseBypassDomains("localhost\n*.local\n\n  169.254.0.0/16  \n*.example.test\n"));
    }
}
