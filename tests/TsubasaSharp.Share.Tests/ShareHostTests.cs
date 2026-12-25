namespace TsubasaSharp.Share.Tests;

public sealed class ShareHostTests
{
    [Theory]
    [InlineData("::1", "::1")]
    [InlineData("[::1]", "::1")]
    [InlineData("2001:0DB8:0000:0000:0000:0000:0000:0001", "2001:db8::1")]
    [InlineData("[2001:DB8::1]", "2001:db8::1")]
    [InlineData("::ffff:192.0.2.128", "::ffff:192.0.2.128")]
    [InlineData("::", "::")]
    [InlineData("192.0.2.10", "192.0.2.10")]
    [InlineData("0.0.0.0", "0.0.0.0")]
    [InlineData("255.255.255.255", "255.255.255.255")]
    [InlineData("Example.COM", "example.com")]
    [InlineData("vpn.example.com", "vpn.example.com")]
    [InlineData("localhost", "localhost")]
    [InlineData("bücher.example", "xn--bcher-kva.example")]
    [InlineData("BÜCHER.Example", "xn--bcher-kva.example")]
    [InlineData("例え.テスト", "xn--r8jz45g.xn--zckzah")]
    [InlineData("a-b.c-d.example", "a-b.c-d.example")]
    public void TryNormalize_AcceptsAndCanonicalizes(string input, string expected)
    {
        Assert.True(ShareHost.TryNormalize(input, out string normalized), input);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("exa mple.com")]
    [InlineData(" example.com")]
    [InlineData("example.com ")]
    [InlineData("-bad.example")]
    [InlineData("bad-.example")]
    [InlineData("a..b")]
    [InlineData(".example.com")]
    [InlineData("example.com.")]
    [InlineData("under_score.example")]
    [InlineData("exa%6dple.com")]
    [InlineData("example.com/path")]
    [InlineData("user@host")]
    [InlineData("host:80")]
    [InlineData("example.com:443")]
    [InlineData("[example.com]")]
    [InlineData("[::1")]
    [InlineData("::1]")]
    [InlineData("[2001:db8::1]x")]
    [InlineData("fe80::1%eth0")]
    [InlineData("[fe80::1%25eth0]")]
    [InlineData("192.168.001.1")]
    [InlineData("127.1")]
    [InlineData("1.2.3")]
    [InlineData("1.2.3.4.5")]
    [InlineData("256.1.1.1")]
    [InlineData("192.168.1.256")]
    [InlineData("123")]
    [InlineData("example.123")]
    [InlineData("2001:db8::1::2")]
    [InlineData("gggg::1")]
    [InlineData("exa\u0000mple.com")]
    [InlineData("exa\u202Emple.com")]
    [InlineData("exa\tmple.com")]
    public void TryNormalize_RejectsMalformedHosts(string? input)
    {
        Assert.False(ShareHost.TryNormalize(input, out string normalized), input ?? "<null>");
        Assert.Equal(string.Empty, normalized);
    }

    [Fact]
    public void TryNormalize_Accepts253CharHostname_AndRejects254()
    {
        string max = string.Join('.', new string('a', 63), new string('b', 63), new string('c', 63), new string('d', 61));
        Assert.Equal(253, max.Length);
        Assert.True(ShareHost.TryNormalize(max, out string normalized));
        Assert.Equal(max, normalized);

        string tooLong = string.Join('.', new string('a', 63), new string('b', 63), new string('c', 63), new string('d', 62));
        Assert.Equal(254, tooLong.Length);
        Assert.False(ShareHost.TryNormalize(tooLong, out _));
    }

    [Fact]
    public void TryNormalize_RejectsOverlongLabel_AndAccepts63CharLabel()
    {
        Assert.False(ShareHost.TryNormalize(new string('a', 64) + ".example", out _));
        Assert.True(ShareHost.TryNormalize(new string('a', 63) + ".example", out _));
    }

    [Fact]
    public void TryNormalize_HandlesFullWidthDotsAndRejectsIpLikeIdnaResult()
    {
        Assert.True(ShareHost.TryNormalize("ＥＸＡＭＰＬＥ．ＣＯＭ", out string normalized));
        Assert.Equal("example.com", normalized);
        Assert.False(ShareHost.TryNormalize("１２７。０。０。１", out _));
        Assert.False(ShareHost.TryNormalize("example。com。", out _));
    }
}
