using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class DisplayFormatTests
{
    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(-5, "0 B")]
    [InlineData(1, "1 B")]
    [InlineData(1023, "1,023 B")]
    [InlineData(1024, "1.0 KB")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(1024L * 1024, "1.00 MB")]
    [InlineData(1024L * 1024 * 1024, "1.00 GB")]
    [InlineData(1024L * 1024 * 1024 * 1024, "1.00 TB")]
    public void Bytes_UsesBinaryUnitsWithStablePrecision(long bytes, string expected)
    {
        Assert.Equal(expected, DisplayFormat.Bytes(bytes));
    }

    [Fact]
    public void Count_UsesInvariantGrouping()
    {
        Assert.Equal("0", DisplayFormat.Count(0));
        Assert.Equal("1,234", DisplayFormat.Count(1234));
    }

    [Theory]
    [InlineData(0, "00:00")]
    [InlineData(9, "00:09")]
    [InlineData(65, "01:05")]
    [InlineData(3599, "59:59")]
    [InlineData(3600, "1:00:00")]
    [InlineData(3661, "1:01:01")]
    [InlineData(90061, "25:01:01")]
    public void Duration_FormatsMinutesOrHours(int seconds, string expected)
    {
        Assert.Equal(expected, DisplayFormat.Duration(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void Duration_NegativeIsClamped()
    {
        Assert.Equal("00:00", DisplayFormat.Duration(TimeSpan.FromSeconds(-5)));
    }

    [Fact]
    public void Timestamp_ConvertsToZoneAndFormatsInvariantly()
    {
        var utc = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var plusTwo = TimeZoneInfo.CreateCustomTimeZone("t+2", TimeSpan.FromHours(2), "t+2", "t+2");
        Assert.Equal("2026-03-04 07:06:07", DisplayFormat.Timestamp(utc, plusTwo));
        Assert.Equal("07:06:07", DisplayFormat.LogTime(utc, plusTwo));
        Assert.Equal("—", DisplayFormat.Timestamp((DateTimeOffset?)null));
        Assert.Equal("—", DisplayFormat.Timestamp((DateTimeOffset?)null, plusTwo));
    }

    [Theory]
    [InlineData("127.0.0.1", 1080, "127.0.0.1:1080")]
    [InlineData("localhost", 8080, "localhost:8080")]
    [InlineData("::1", 1080, "[::1]:1080")]
    [InlineData("2001:db8::1", 443, "[2001:db8::1]:443")]
    public void Endpoint_BracketsIpv6(string host, int port, string expected)
    {
        Assert.Equal(expected, DisplayFormat.Endpoint(host, port));
    }

    [Fact]
    public void Latency_AndSeconds_UseInvariantNumbers()
    {
        Assert.Equal("12 ms", DisplayFormat.Latency(TimeSpan.FromMilliseconds(12)));
        Assert.Equal("12.5 ms", DisplayFormat.Latency(TimeSpan.FromMilliseconds(12.5)));
        Assert.Equal("3", DisplayFormat.Seconds(TimeSpan.FromSeconds(3)));
        Assert.Equal("0.5", DisplayFormat.Seconds(TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public void StateKeys_MapAllFourStatesToLocalizedLabels()
    {
        var loc = TestData.Loc("en-US");
        Assert.Equal("Disconnected", loc[DisplayText.StateKey(ClientConnectionState.Disconnected)]);
        Assert.Equal("Connecting", loc[DisplayText.StateKey(ClientConnectionState.Connecting)]);
        Assert.Equal("Connected", loc[DisplayText.StateKey(ClientConnectionState.Connected)]);
        Assert.Equal("Error", loc[DisplayText.StateKey(ClientConnectionState.Error)]);
        foreach (ClientConnectionState state in Enum.GetValues<ClientConnectionState>())
            Assert.False(string.IsNullOrWhiteSpace(loc[DisplayText.StateHintKey(state)]));
        Assert.Equal("Error", loc[DisplayText.LogLevelKey(ClientSessionLogLevel.Error)]);
        Assert.Equal("全部级别", TestData.Loc()[DisplayText.LogLevelKey(null)]);
    }

    [Fact]
    public void ProfileSummary_LocalizesFlagsAndObfuscation()
    {
        var zh = TestData.Loc();
        var en = TestData.Loc("en-US");
        var profile = TestData.Profile(harq: true, reorder: false, obfs: ObfsPrefix.Tls, generation: 12, repairs: 4, carrier: CarrierSelectionMode.FakeTcp);
        string chinese = DisplayText.ProfileSummary(zh, profile);
        string english = DisplayText.ProfileSummary(en, profile);
        Assert.Contains("12", chinese);
        Assert.Contains("4", chinese);
        Assert.Contains("开", chinese);
        Assert.Contains("TLS", english);
        Assert.Contains("on", english);
        Assert.Contains("off", english);
        Assert.NotEqual(chinese, english);
    }

    [Fact]
    public void CarrierLabels_CoverEveryPolicyInBothLanguages()
    {
        foreach (string language in new[] { LocalizationService.ChineseSimplified, "en-US" })
        {
            LocalizationService loc = TestData.Loc(language);
            string[] labels = Enum.GetValues<CarrierSelectionMode>()
                .Select(carrier => DisplayText.CarrierLabel(loc, carrier))
                .ToArray();
            Assert.Equal(Enum.GetValues<CarrierSelectionMode>().Length, labels.Distinct(StringComparer.Ordinal).Count());
            Assert.DoesNotContain(labels, string.IsNullOrWhiteSpace);
            Assert.All(labels, label => Assert.DoesNotContain("Nodes.Carrier", label, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void ProxyFailureKeys_AreAllDistinctNonEmptyLocalizedStrings()
    {
        var loc = TestData.Loc("en-US");
        var seen = new HashSet<string>();
        foreach (SystemProxyFailure failure in Enum.GetValues<SystemProxyFailure>())
        {
            string key = DisplayText.ProxyFailureKey(failure);
            Assert.False(string.IsNullOrWhiteSpace(loc[key]));
            if (failure != SystemProxyFailure.None && failure != SystemProxyFailure.Unsupported)
                seen.Add(key);
        }
        Assert.Equal(7, seen.Count);
    }
}
