using System.Net;
using Xunit;

namespace TsubasaSharp.Dns.Tests;

public sealed class FakeIpResponseSanitizerTests
{
    private const ushort Svcb = 64;
    private const ushort Https = 65;

    [Fact]
    public void StripRealAddresses_RemovesAddressesAndHints_AndSerializesCleanly()
    {
        byte[] hints = [
            0, 1, 0,
            0, 1, 0, 3, 2, 0x68, 0x32,
            0, 4, 0, 4, 203, 0, 113, 5,
            0, 6, 0, 16, 0x20, 0x01, 0x0d, 0xb8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 5,
        ];
        byte[] clean = [0, 1, 0, 0, 1, 0, 3, 2, 0x68, 0x32];
        DnsMessage query = DnsTestData.Query("service.example.test", (DnsType)Svcb);
        DnsMessage response = DnsMessage.CreateResponse(
            query, DnsRCode.NoError,
            answers:
            [
                DnsResourceRecord.Raw("service.example.test.", (DnsType)Svcb, 60, hints),
                DnsResourceRecord.Raw("plain.example.test.", (DnsType)Https, 60, [0, 0, 0]),
                DnsResourceRecord.A("service.example.test.", 60, IPAddress.Parse("203.0.113.5")),
                DnsResourceRecord.Aaaa("service.example.test.", 60, IPAddress.Parse("2001:db8::5")),
            ],
            authorities:
            [
                DnsResourceRecord.Ns("example.test.", 60, "ns.example.test."),
                DnsResourceRecord.A("ns.example.test.", 60, IPAddress.Parse("203.0.113.53")),
            ],
            additionals:
            [
                DnsResourceRecord.Txt("meta.example.test.", 60, "keep"),
                DnsResourceRecord.Aaaa("meta.example.test.", 60, IPAddress.Parse("2001:db8::54")),
            ],
            includeEdns: false);

        DnsMessage stripped = FakeIpResponseSanitizer.StripRealAddresses(response);

        Assert.NotSame(response, stripped);
        Assert.Equal(2, stripped.Answers.Count);
        Assert.Equal(clean, stripped.Answers[0].RawRData);
        Assert.Equal(new byte[] { 0, 0, 0 }, stripped.Answers[1].RawRData);
        DnsResourceRecord authority = Assert.Single(stripped.Authorities);
        Assert.Equal(DnsType.NS, authority.Type);
        DnsResourceRecord additional = Assert.Single(stripped.Additionals);
        Assert.Equal(DnsType.TXT, additional.Type);

        DnsMessage parsed = DnsCodec.Parse(DnsCodec.Serialize(stripped));
        Assert.Equal(2, parsed.Answers.Count);
        Assert.Equal(clean, parsed.Answers[0].RawRData);
        Assert.Equal(DnsType.NS, Assert.Single(parsed.Authorities).Type);
        Assert.Equal(DnsType.TXT, Assert.Single(parsed.Additionals).Type);
        Assert.DoesNotContain(parsed.Answers, record => record.Type is DnsType.A or DnsType.AAAA);
    }

    [Fact]
    public void StripRealAddresses_DropsMalformedSvcbRdata_AndKeepsUnrelatedRecords()
    {
        DnsMessage query = DnsTestData.Query("bad.example.test", DnsType.TXT);
        DnsMessage response = DnsMessage.CreateResponse(
            query, DnsRCode.NoError,
            answers:
            [
                // Compression pointers are forbidden in SvcTargetName.
                DnsResourceRecord.Raw("bad.example.test.", (DnsType)Svcb, 60, [0, 1, 0xC0, 0x0C]),
                // Parameter length exceeds the remaining RDATA.
                DnsResourceRecord.Raw("bad.example.test.", (DnsType)Https, 60, [0, 1, 0, 0, 1, 0, 5, 1]),
                // No raw payload at all.
                new DnsResourceRecord { Name = "bad.example.test.", Type = (DnsType)Svcb, Ttl = 60 },
                DnsResourceRecord.Txt("bad.example.test.", 60, "kept"),
            ],
            includeEdns: false);

        DnsMessage stripped = FakeIpResponseSanitizer.StripRealAddresses(response);

        DnsResourceRecord remaining = Assert.Single(stripped.Answers);
        Assert.Equal(DnsType.TXT, remaining.Type);
        Assert.Equal("kept", System.Text.Encoding.UTF8.GetString(Assert.Single(remaining.TxtChunks!)));
    }

    [Fact]
    public void StripRealAddresses_WithoutAddressData_ReturnsOriginalMessage()
    {
        DnsMessage query = DnsTestData.Query("txt.example.test", DnsType.TXT);
        DnsMessage response = DnsMessage.CreateResponse(
            query, DnsRCode.NoError, [DnsResourceRecord.Txt("txt.example.test.", 60, "hello")], includeEdns: false);

        Assert.Same(response, FakeIpResponseSanitizer.StripRealAddresses(response));
    }
}
