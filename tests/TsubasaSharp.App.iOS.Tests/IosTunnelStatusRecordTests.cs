using System.Text.Json.Nodes;
using TsubasaSharp.App.Avalonia.Platforms.iOS;
using TsubasaSharp.Client.Core;
using Xunit;

namespace TsubasaSharp.App.iOS.Tests;

public sealed class IosTunnelStatusRecordTests
{
    private static ClientTunnelStatus CreateStatus(bool ipv6Enabled = true) => new(
        "10.111.222.1",
        30,
        ipv6Enabled ? "fd74:7375:6261::1" : null,
        ipv6Enabled ? 64 : 0,
        ipv6Enabled,
        1380,
        11,
        7,
        2200,
        5600,
        3,
        true);

    private static string CreateJson(ClientTunnelStatus? status = null, string profileId = "profile-1", int schema = 1)
    {
        var record = new IosTunnelStatusRecord
        {
            SchemaVersion = schema,
            ProfileId = profileId,
            Status = status ?? CreateStatus(),
        };
        return record.ToJson();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ToJson_RoundTripsTheCompleteNeutralStatus(bool ipv6Enabled)
    {
        ClientTunnelStatus status = CreateStatus(ipv6Enabled);

        Assert.True(IosTunnelStatusRecord.TryParse(CreateJson(status), "profile-1", out ClientTunnelStatus? parsed));
        Assert.Equal(status, parsed);
    }

    [Fact]
    public void TryParse_RejectsMissingOrWrongProfileAndSchema()
    {
        string json = CreateJson();

        Assert.False(IosTunnelStatusRecord.TryParse(null, "profile-1", out _));
        Assert.False(IosTunnelStatusRecord.TryParse(json, "profile-2", out _));
        Assert.False(IosTunnelStatusRecord.TryParse(CreateJson(profileId: "profile-2"), "profile-1", out _));
        Assert.False(IosTunnelStatusRecord.TryParse(CreateJson(schema: 2), "profile-1", out _));
    }

    [Theory]
    [InlineData("schemaVersion")]
    [InlineData("profileId")]
    [InlineData("status")]
    [InlineData("status.mtu")]
    [InlineData("status.localDrops")]
    [InlineData("status.active")]
    public void TryParse_RejectsAMissingMember(string member)
    {
        JsonObject root = (JsonObject)JsonNode.Parse(CreateJson())!;
        if (member.StartsWith("status.", StringComparison.Ordinal))
            root["status"]!.AsObject().Remove(member["status.".Length..]);
        else
            root.Remove(member);

        Assert.False(IosTunnelStatusRecord.TryParse(root.ToJsonString(), "profile-1", out _));
    }

    [Theory]
    [InlineData("999.111.222.1", 30, "fd74:7375:6261::1", 64, true, 1380, true)]
    [InlineData("not-an-address", 30, "fd74:7375:6261::1", 64, true, 1380, true)]
    [InlineData("10.111.222.1", 0, "fd74:7375:6261::1", 64, true, 1380, true)]
    [InlineData("10.111.222.1", 30, null, 64, true, 1380, true)]
    [InlineData("10.111.222.1", 30, "10.111.222.1", 64, true, 1380, true)]
    [InlineData("10.111.222.1", 30, "fd74:7375:6261::1", 0, true, 1380, true)]
    [InlineData("10.111.222.1", 30, "fd74:7375:6261::1", 64, false, 1380, true)]
    [InlineData("10.111.222.1", 30, null, 0, true, 0, true)]
    [InlineData("10.111.222.1", 30, null, 0, true, 1380, false)]
    public void TryParse_RejectsAnInvalidStatusShape(
        string ipv4,
        int ipv4Prefix,
        string? ipv6,
        int ipv6Prefix,
        bool ipv6Enabled,
        int mtu,
        bool active)
    {
        ClientTunnelStatus status = CreateStatus() with
        {
            Ipv4Address = ipv4,
            Ipv4PrefixLength = ipv4Prefix,
            Ipv6Address = ipv6,
            Ipv6PrefixLength = ipv6Prefix,
            Ipv6Enabled = ipv6Enabled,
            Mtu = mtu,
            Active = active,
        };

        Assert.False(IosTunnelStatusRecord.TryParse(CreateJson(status), "profile-1", out _));
    }

    [Fact]
    public void TryParse_RejectsNegativeCountersAndMalformedJson()
    {
        JsonObject root = (JsonObject)JsonNode.Parse(CreateJson())!;
        root["status"]!["localDrops"] = -1;
        Assert.False(IosTunnelStatusRecord.TryParse(root.ToJsonString(), "profile-1", out _));
        Assert.False(IosTunnelStatusRecord.TryParse("not json", "profile-1", out _));
    }
}
