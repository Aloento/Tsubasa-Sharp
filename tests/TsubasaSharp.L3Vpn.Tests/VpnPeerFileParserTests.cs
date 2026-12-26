using System.Text;
using TsubasaSharp.Vpn;
using Xunit;

namespace TsubasaSharp.L3Vpn.Tests;

public sealed class VpnPeerFileParserTests
{
    private const string Quote = "\"";
    [Fact]
    public void Parse_ReadsQuotedAndBareValues_Arrays_Comments_AndMergedSections()
    {
        string text = $$"""
        # peers file
        [alice]  # header comment
        password = {{Quote}}s3cr3t # not a comment{{Quote}}   # trailing comment
        ips = [
          10.9.0.2,
          "10.9.1.0/24",
        ]

        [alice]
        refuse = "moved to another team"

        [bob]
        password = bobpass
        ips = "none"

        [carol]
        password = {{Quote}}carol-secret{{Quote}}
        ips = ["fd00::2", "2001:db8:1::/64"]
        """;
        IReadOnlyList<VpnPeerFileEntry> entries = VpnPeerFileParser.Parse(text, "peers.conf");
        Assert.Equal(3, entries.Count);

        VpnPeerFileEntry alice = entries[0];
        Assert.Equal("alice", alice.Name);
        Assert.Equal("s3cr3t # not a comment", alice.Password);
        Assert.Equal(new[] { "10.9.0.2/32", "10.9.1.0/24" }, alice.AllowedInnerPrefixes.Select(p => p.ToString()).ToArray());
        Assert.False(alice.StreamsOnly);
        Assert.Equal("moved to another team", alice.RefuseReason);

        VpnPeerFileEntry bob = entries[1];
        Assert.Equal("bob", bob.Name);
        Assert.Equal("bobpass", bob.Password);
        Assert.Empty(bob.AllowedInnerPrefixes);
        Assert.True(bob.StreamsOnly);
        Assert.Null(bob.RefuseReason);

        VpnPeerFileEntry carol = entries[2];
        Assert.Equal("carol", carol.Name);
        Assert.Equal("carol-secret", carol.Password);
        Assert.Equal(new[] { "fd00::2/128", "2001:db8:1::/64" }, carol.AllowedInnerPrefixes.Select(p => p.ToString()).ToArray());
        Assert.False(carol.StreamsOnly);
        Assert.Null(carol.RefuseReason);
    }

    [Fact]
    public void Parse_StripsBomAndCarriageReturns_AndDecodesQuotedEscapes()
    {
        string text = "\uFEFF[alice]\r\npassword = \"a\\\"b\\\\c\\n\\t\\u0041\\x42\\u00e9\\U0001F600\\/\"\r\nips = \"10.9.0.2\"\r\n";
        IReadOnlyList<VpnPeerFileEntry> entries = VpnPeerFileParser.Parse(text);
        Assert.Single(entries);
        Assert.Equal("a\"b\\c\n\tAB\u00e9\U0001F600/", entries[0].Password);
        Assert.Equal("10.9.0.2/32", entries[0].AllowedInnerPrefixes[0].ToString());
    }

    [Theory]
    [InlineData("none")]
    [InlineData("\"none\"")]
    [InlineData("[ \"none\" ]")]
    [InlineData("[none]")]
    public void Parse_SingleNoneMeansStreamsOnly(string ips)
    {
        string text = "[browser]\npassword = \"pw\"\nips = " + ips + "\n";
        IReadOnlyList<VpnPeerFileEntry> entries = VpnPeerFileParser.Parse(text);
        VpnPeerFileEntry entry = Assert.Single(entries);
        Assert.True(entry.StreamsOnly);
        Assert.Empty(entry.AllowedInnerPrefixes);
        Assert.Equal("pw", entry.Password);
    }

    [Fact]
    public void Parse_WhitespaceRefuseReason_IsNoRefusal_AndEmptyPasswordIsRejected()
    {
        const string text = "[alice]\npassword = \"pw\"\nips = \"10.9.0.2\"\nrefuse = \"   \"\n";
        IReadOnlyList<VpnPeerFileEntry> entries = VpnPeerFileParser.Parse(text);
        Assert.Null(entries[0].RefuseReason);

        VpnPeerReloadException empty = Assert.Throws<VpnPeerReloadException>(() => VpnPeerFileParser.Parse("[alice]\npassword = \"\"\nips = \"10.9.0.2\"\n"));
        Assert.Contains("has no password", empty.Message);
    }

    [Theory]
    [InlineData("[alice]\npassword = \"p\"\n", "has no ips: give the inner addresses")]
    [InlineData("[alice]\nips = \"10.9.0.2\"\n", "has no password")]
    [InlineData("password = \"p\"\n[alice]\nips = \"10.9.0.2\"\n", "keys must be inside a [client] section")]
    [InlineData("[alice]\npassword = \"p\"\nips = [\"10.9.0.2\", \"none\"]\n", "\"none\" stands alone")]
    [InlineData("[alice]\npassword = \"p\"\nips = [\"none\", \"none\"]\n", "\"none\" stands alone")]
    [InlineData("[alice]\npassword = \"p\"\nips = [\"10.9.0.3/24\"]\n", "has bits set beyond its prefix length (did you mean 10.9.0.0/24?)")]
    [InlineData("[alice]\npassword = \"p\"\nips = [\"10.9.0.2\", \"10.9.0.2/32\"]\n", "repeats the inner prefix 10.9.0.2/32")]
    [InlineData("[alice]\npassword = \"p\"\npassword = \"q\"\nips = \"10.9.0.2\"\n", "duplicate key 'password' in [alice]")]
    [InlineData("[alice]\npassword = \"p\"\nfoo = \"x\"\nips = \"10.9.0.2\"\n", "unknown key 'foo' (want password, ips, refuse)")]
    [InlineData("[bad name]\npassword = \"p\"\nips = \"10.9.0.2\"\n", "invalid client name in section header")]
    [InlineData("[alice\npassword = \"p\"\n", "malformed [client] section header")]
    [InlineData("# only a comment\n", "no [client] sections")]
    [InlineData("[alice]\npassword = \"p\"\nips = [\"10.9.0.2\"\n", "array missing closing ]")]
    [InlineData("[alice]\npassword = \"p\"\nips = \"10.9.0.2\"]\n", "array missing opening [")]
    [InlineData("[alice]\npassword = \"p\nips = \"10.9.0.2\"\n", "unterminated quoted string")]
    [InlineData("[alice]\npassword = \"p\"\nips = [\"10.9.0.2\",, \"10.9.0.3\"]\n", "array contains an empty element")]
    [InlineData("[alice]\npassword = \"p\"\nips = [\"10.9.0.2\"] junk\n", "malformed array (expected [ ... ])")]
    [InlineData("[alice]\npassword = [\"p\"]\nips = \"10.9.0.2\"\n", "password must be a single value")]
    [InlineData("[alice]\npassword = \"p\"\nips = []\n", "[alice] has no ips")]
    [InlineData("[alice]\npassword = \"p\"\nips = \"10.9.0.2\"\n[alice]\nips = \"10.9.0.3\"\n", "duplicate key 'ips' in [alice]")]
    [InlineData("[alice]\npassword = \"p\"\nips = [\"10.9.0.2\",\n\"10.9.0.3\" ,,\n]\n", "array contains an empty element")]
    [InlineData("[alice]\npassword = \"p\\q\"\nips = \"10.9.0.2\"\n", "invalid escape in quoted string")]
    [InlineData("[alice]\npassword = \"p\"\nips = [\"10.9.0.2\" \"10.9.0.3\"]\n", "unexpected quote in value")]
    [InlineData("[alice]\npassword = \"p\"\nips = \"10.9.0.2\"\nrefuse = [\"why\"]\n", "refuse must be a single value")]
    [InlineData("[alice]\npassword = \"p\"\nips\n", "expected key = value")]
    public void Parse_RejectsMalformedFiles_WithLocatedErrors(string text, string fragment)
    {
        VpnPeerReloadException exception = Assert.Throws<VpnPeerReloadException>(() => VpnPeerFileParser.Parse(text, "peers.conf"));
        Assert.StartsWith("peers.conf: line ", exception.Message);
        Assert.Contains(fragment, exception.Message);
    }

    [Theory]
    [InlineData("[alice]\npassword = \"TOP-SECRET-TOKEN\"\nips = [\"none\", \"10.9.0.2\"]\n")]
    [InlineData("[alice]\npassword = \"TOP-SECRET-TOKEN\"\nips = \"10.9.0.2\"\nfoo = \"bar\"\n")]
    [InlineData("[alice]\npassword = \"TOP-SECRET-TOKEN\"\nips = \"not-an-address\"\n")]
    [InlineData("[alice]\npassword = \"TOP-SECRET-TOKEN\"\nips = \"10.9.0.2\"\n[alice]\npassword = \"x\"\n")]
    [InlineData("[alice]\npassword = \"TOP-SECRET-TOKEN\\q\"\nips = \"10.9.0.2\"\n")]
    [InlineData("[alice]\npassword = \"TOP-SECRET-TOKEN\"\nips = \"10.9.0.2\"\n[bob]\npassword = \"bob-password\"\nips = \"bad-address\"\n")]
    [InlineData("[alice]\npassword = \"TOP-SECRET-TOKEN\"\n")]
    public void Parse_ErrorsNeverContainPasswordValues(string text)
    {
        VpnPeerReloadException exception = Assert.Throws<VpnPeerReloadException>(() => VpnPeerFileParser.Parse(text, "peers.conf"));
        Assert.DoesNotContain("TOP-SECRET-TOKEN", exception.Message);
        Assert.DoesNotContain("bob-password", exception.Message);
    }

    [Fact]
    public void Parse_AllowsMaximumNumberOfClients_AndRejectsOneMore()
    {
        static string Build(int count)
        {
            var builder = new StringBuilder();
            for (int i = 0; i < count; i++)
                builder.Append('[').Append("user").Append(i).Append("]\npassword = \"p").Append(i).Append("\"\nips = \"none\"\n");
            return builder.ToString();
        }

        IReadOnlyList<VpnPeerFileEntry> entries = VpnPeerFileParser.Parse(Build(VpnPeerDirectory.MaxKeys));
        Assert.Equal(VpnPeerDirectory.MaxKeys, entries.Count);
        Assert.All(entries, e => Assert.True(e.StreamsOnly));
        VpnPeerReloadException exception = Assert.Throws<VpnPeerReloadException>(() => VpnPeerFileParser.Parse(Build(VpnPeerDirectory.MaxKeys + 1), "peers.conf"));
        Assert.Contains("1025 clients, at most 1024", exception.Message);
    }
}
