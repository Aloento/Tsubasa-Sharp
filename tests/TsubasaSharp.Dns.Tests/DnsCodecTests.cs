using System.Buffers.Binary;
using System.Net;
using System.Text;
using Xunit;

namespace TsubasaSharp.Dns.Tests;

public sealed class DnsCodecTests
{
    private static readonly byte[] QNameBytes = [7, (byte)'e', (byte)'x', (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e', 4, (byte)'t', (byte)'e', (byte)'s', (byte)'t', 0];

    internal static byte[] HandBuiltQuery() =>
    [
        0x12, 0x34, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        .. QNameBytes,
        0x00, 0x01, 0x00, 0x01,
    ];

    internal static byte[] HandBuiltResponse() =>
    [
        0x12, 0x34, 0x81, 0x80, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00,
        .. QNameBytes,
        0x00, 0x01, 0x00, 0x01,
        0xC0, 0x0C, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x01, 0x2C, 0x00, 0x04, 192, 0, 2, 10,
    ];

    [Fact]
    public void HandBuiltQuery_ParsesAndSerializesToSameBytes()
    {
        byte[] bytes = HandBuiltQuery();
        DnsMessage message = DnsCodec.Parse(bytes);
        Assert.Equal(0x1234, message.Id);
        Assert.False(message.IsResponse);
        Assert.True(message.RecursionDesired);
        Assert.Equal(DnsRCode.NoError, message.RCode);
        DnsQuestion question = Assert.Single(message.Questions);
        Assert.Equal("example.test.", question.Name);
        Assert.Equal(DnsType.A, question.Type);
        Assert.Equal(DnsClass.IN, question.Class);
        Assert.Empty(message.Answers);
        Assert.Equal(bytes, DnsCodec.Serialize(message));
    }

    [Fact]
    public void HandBuiltResponse_WithPointerOwner_Parses()
    {
        DnsMessage message = DnsCodec.Parse(HandBuiltResponse());
        Assert.True(message.IsResponse);
        Assert.True(message.RecursionDesired);
        Assert.True(message.RecursionAvailable);
        Assert.False(message.AuthoritativeAnswer);
        Assert.Equal("example.test.", message.Questions[0].Name);
        DnsResourceRecord answer = Assert.Single(message.Answers);
        Assert.Equal("example.test.", answer.Name);
        Assert.Equal(DnsType.A, answer.Type);
        Assert.Equal(DnsClass.IN, answer.Class);
        Assert.Equal(300u, answer.Ttl);
        Assert.Equal(IPAddress.Parse("192.0.2.10"), answer.Address);
        Assert.Equal([IPAddress.Parse("192.0.2.10")], message.GetAddresses());
        Assert.Equal(IPAddress.Parse("192.0.2.10"), message.FirstAnswer(DnsType.A)!.Address);
        Assert.Null(message.FirstAnswer(DnsType.AAAA));
        Assert.Equal(300u, message.MinimumAnswerTtl());
    }

    [Fact]
    public void Serializer_CompressesRepeatedNames()
    {
        DnsMessage query = DnsTestData.Query("example.test", DnsType.A, 0x1234);
        DnsMessage response = DnsTestData.AResponse(query, 60, "192.0.2.1", "192.0.2.2");
        byte[] bytes = DnsCodec.Serialize(response);
        Assert.Equal(30, 12 + QNameBytes.Length + 4);
        Assert.Equal(0xC0, bytes[30]);
        Assert.Equal(0x0C, bytes[31]);
        Assert.Equal(0xC0, bytes[46]);
        Assert.Equal(0x0C, bytes[47]);
        DnsMessage parsed = DnsCodec.Parse(bytes);
        Assert.Equal([IPAddress.Parse("192.0.2.1"), IPAddress.Parse("192.0.2.2")], parsed.GetAddresses());
    }

    [Fact]
    public void AllSupportedRecordTypes_RoundTrip()
    {
        byte[] binaryText = [0x00, 0x68, 0x69, 0xFF];
        byte[] rawRData = [0xDE, 0xAD, 0xBE, 0xEF, 0x00];
        var soa = new DnsSoaData("ns1.example.test.", "hostmaster.example.test.", 7, 3600, 600, 86400, 90);
        var message = new DnsMessage
        {
            Id = 0xABCD,
            IsResponse = true,
            AuthoritativeAnswer = true,
            RecursionDesired = true,
            RecursionAvailable = true,
            CheckingDisabled = true,
            Questions = [new DnsQuestion("example.test.", DnsType.A)],
            Answers =
            [
                DnsResourceRecord.A("example.test.", 300, IPAddress.Parse("192.0.2.10")),
                DnsResourceRecord.Aaaa("example.test.", 300, IPAddress.Parse("2001:db8::1")),
                DnsResourceRecord.Cname("alias.example.test.", 120, "example.test."),
            ],
            Authorities =
            [
                DnsResourceRecord.Ns("example.test.", 600, "ns1.example.test."),
                DnsResourceRecord.Soa("example.test.", 600, soa),
            ],
            Additionals =
            [
                DnsResourceRecord.Ptr("10.2.0.192.in-addr.arpa.", 60, "host.example.test."),
                DnsResourceRecord.Dname("old.example.test.", 60, "example.test."),
                DnsResourceRecord.Mx("example.test.", 60, 10, "mail.example.test."),
                DnsResourceRecord.Srv("_dns._udp.example.test.", 60, 1, 2, 53, "ns1.example.test."),
                DnsResourceRecord.TxtBytes("example.test.", 60, Encoding.ASCII.GetBytes("hello"), [], binaryText),
                DnsResourceRecord.Raw("unknown.example.test.", (DnsType)65280, 45, rawRData),
                DnsResourceRecord.Opt(new DnsEdns(1232, 1, 0, DnssecOk: true, Options: [new DnsEdnsOption(65001, [0xCA, 0xFE])])),
            ],
        };

        byte[] bytes = DnsCodec.Serialize(message);
        DnsMessage parsed = DnsCodec.Parse(bytes);

        Assert.Equal(0xABCD, parsed.Id);
        Assert.True(parsed.AuthoritativeAnswer);
        Assert.True(parsed.CheckingDisabled);
        Assert.Equal(3, parsed.Answers.Count);
        Assert.Equal(IPAddress.Parse("192.0.2.10"), parsed.Answers[0].Address);
        Assert.Equal(IPAddress.Parse("2001:db8::1"), parsed.Answers[1].Address);
        Assert.Equal("example.test.", parsed.Answers[2].DomainName);
        Assert.Null(parsed.Answers[2].Address);

        Assert.Equal("ns1.example.test.", parsed.Authorities[0].DomainName);
        Assert.Equal(soa, parsed.Authorities[1].SoaData);

        Assert.Equal("host.example.test.", parsed.Additionals[0].DomainName);
        Assert.Equal("example.test.", parsed.Additionals[1].DomainName);
        var mx = Assert.IsType<DnsMxData>(parsed.Additionals[2].MxData);
        Assert.Equal(10, mx.Preference);
        Assert.Equal("mail.example.test.", mx.Exchange);
        var srv = Assert.IsType<DnsSrvData>(parsed.Additionals[3].SrvData);
        Assert.Equal(new DnsSrvData(1, 2, 53, "ns1.example.test."), srv);

        DnsResourceRecord txt = parsed.Additionals[4];
        Assert.NotNull(txt.TxtChunks);
        Assert.Equal(3, txt.TxtChunks!.Count);
        Assert.Equal(Encoding.ASCII.GetBytes("hello"), txt.TxtChunks[0]);
        Assert.Empty(txt.TxtChunks[1]);
        Assert.Equal(binaryText, txt.TxtChunks[2]);

        DnsResourceRecord raw = parsed.Additionals[5];
        Assert.Equal((DnsType)65280, raw.Type);
        Assert.Equal(45u, raw.Ttl);
        Assert.Equal(rawRData, raw.RawRData);

        DnsResourceRecord? opt = parsed.FindOpt();
        Assert.NotNull(opt);
        Assert.Equal(1232, opt!.Edns!.UdpPayloadSize);
        Assert.True(opt.Edns.DnssecOk);
        Assert.Equal((byte)1, opt.Edns.ExtendedRCode);
        Assert.Single(opt.Edns.Options!);
        Assert.Equal((ushort)65001, opt.Edns.Options![0].Code);
        Assert.Equal(new byte[] { 0xCA, 0xFE }, opt.Edns.Options[0].Data);
        Assert.Equal(16, parsed.FullRCode);
        Assert.Equal(DnsRCode.NoError, parsed.RCode);

        Assert.Equal(bytes, DnsCodec.Serialize(parsed));
        Assert.Equal(16, DnsCodec.Parse(bytes).FullRCode);
        Assert.Equal(soa, DnsCodec.Parse(bytes).Authorities[1].SoaData);
    }

    [Fact]
    public void TruncationFlagAndRCode_RoundTrip()
    {
        DnsMessage query = DnsTestData.Query("example.test", DnsType.AAAA, 0x7777);
        DnsMessage response = DnsMessage.CreateResponse(query, DnsRCode.NameError) with { Truncated = true };
        DnsMessage parsed = DnsCodec.Parse(DnsCodec.Serialize(response));
        Assert.True(parsed.Truncated);
        Assert.Equal(DnsRCode.NameError, parsed.RCode);
        Assert.Equal(0x7777, parsed.Id);
        Assert.Equal(DnsType.AAAA, parsed.Questions[0].Type);
    }

    [Fact]
    public void CreateQuery_NormalizesNameAndAddsEdns()
    {
        DnsMessage query = DnsMessage.CreateQuery("WWW.Example.TEST", DnsType.A, DnsClass.IN, 1, recursionDesired: true, ednsUdpSize: 1232, dnssecOk: true);
        Assert.Equal("www.example.test.", query.Questions[0].Name);
        DnsResourceRecord? opt = query.FindOpt();
        Assert.NotNull(opt);
        Assert.Equal(1232, opt!.Edns!.UdpPayloadSize);
        Assert.True(opt.Edns.DnssecOk);
        DnsMessage roundTrip = DnsCodec.Parse(DnsCodec.Serialize(query));
        Assert.True(roundTrip.FindOpt()!.Edns!.DnssecOk);
        Assert.True(roundTrip.RecursionDesired);
    }

    [Fact]
    public void CreateResponse_EchoesQuestionAndIdAndAddsOptForEdnsQuery()
    {
        DnsMessage query = DnsTestData.Query("example.test", DnsType.TXT, 0x4242, edns: true);
        DnsMessage response = DnsMessage.CreateResponse(query, DnsRCode.NoError);
        Assert.True(response.IsResponse);
        Assert.True(response.RecursionAvailable);
        Assert.Equal(0x4242, response.Id);
        Assert.Same(query.Questions[0], response.Questions[0]);
        Assert.NotNull(response.FindOpt());
        DnsMessage parsed = DnsCodec.Parse(DnsCodec.Serialize(response));
        Assert.NotNull(parsed.FindOpt());
    }

    [Fact]
    public void NameHelpers_FollowCnameChainsSafely()
    {
        DnsMessage query = DnsTestData.Query("a.example.test", DnsType.A);
        DnsMessage chain = DnsMessage.CreateResponse(query, DnsRCode.NoError,
        [
            DnsResourceRecord.Cname("a.example.test.", 30, "b.example.test."),
            DnsResourceRecord.Cname("b.example.test.", 30, "c.example.test."),
            DnsResourceRecord.Cname("c.example.test.", 30, "d.example.test."),
            DnsResourceRecord.Cname("unrelated.example.test.", 30, "x.example.test."),
        ]);
        Assert.Equal("b.example.test.", chain.FindCnameTarget("a.example.test"));
        Assert.Null(chain.FindCnameTarget("missing.example.test"));
        Assert.Equal(["b.example.test.", "c.example.test.", "d.example.test."], chain.GetCnameChain("A.Example.Test"));
        Assert.Equal(["b.example.test.", "c.example.test."], chain.GetCnameChain("a.example.test.", maxHops: 2));
        Assert.False(chain.HasCnameLoop("a.example.test"));
        Assert.True(chain.HasCnameLoop("a.example.test", maxHops: 2));

        DnsMessage loop = DnsTestData.CnameLoopResponse(query);
        Assert.True(loop.HasCnameLoop("a.example.test"));
        Assert.True(loop.HasCnameLoop("LOOP-B.example.test."));
        Assert.Equal(["loop-b.example.test."], loop.GetCnameChain("a.example.test"));

        DnsMessage selfLoop = DnsMessage.CreateResponse(query, DnsRCode.NoError,
            [DnsResourceRecord.Cname("a.example.test.", 30, "A.example.test.")]);
        Assert.True(selfLoop.HasCnameLoop("a.example.test"));
    }

    [Fact]
    public void MalformedPackets_AreRejectedWithSpecificErrors()
    {
        byte[] validQuery = HandBuiltQuery();
        byte[] validResponse = HandBuiltResponse();

        DnsFormatError? Expectation(byte[] packet) =>
            DnsCodec.TryParse(packet, out DnsMessage? parsed, out DnsFormatException? error) is var ok && ok
                ? throw new Xunit.Sdk.XunitException("Malformed packet was accepted: " + Convert.ToHexString(packet) + " -> " + parsed!.Questions.Count)
                : error!.Error;

        Assert.Equal(DnsFormatError.HeaderTooShort, Expectation([]));
        Assert.Equal(DnsFormatError.HeaderTooShort, Expectation([1, 2, 3, 4, 5]));
        Assert.Equal(DnsFormatError.Truncated, Expectation(validQuery[..^1]));
        Assert.Equal(DnsFormatError.TrailingData, Expectation([.. validQuery, 0]));

        byte[] twoQuestions = [.. validQuery];
        BinaryPrimitives.WriteUInt16BigEndian(twoQuestions.AsSpan(4), 2);
        Assert.Equal(DnsFormatError.Truncated, Expectation(twoQuestions));

        // Answer claims RDATA length 4 but the packet stops one byte early.
        byte[] shortRData = validResponse[..^1];
        Assert.Equal(DnsFormatError.Truncated, Expectation(shortRData));

        // Answer claims an A record of length 3 (must be exactly 4).
        byte[] badALength = validResponse[..^1];
        BinaryPrimitives.WriteUInt16BigEndian(badALength.AsSpan(40), 3);
        Assert.Equal(DnsFormatError.MalformedRData, Expectation(badALength));

        byte[] HeaderWith(params byte[] rest) => [0x12, 0x34, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, .. rest];

        // Reserved label prefix 01xxxxxx.
        Assert.Equal(DnsFormatError.InvalidLabel, Expectation(HeaderWith(0x40, 0x00, 0x00, 0x01, 0x00, 0x01)));
        // Compression pointer pointing at itself.
        Assert.Equal(DnsFormatError.CompressionLoop, Expectation(HeaderWith(0xC0, 0x0C, 0x00, 0x01, 0x00, 0x01)));
        // Compression pointer pointing outside the packet.
        Assert.Equal(DnsFormatError.CompressionPointer, Expectation(HeaderWith(0xC0, 0xFF, 0x00, 0x01, 0x00, 0x01)));

        // Compression pointer pointing forward (offset 12 -> offset 32).
        byte[] forward = new byte[40];
        HeaderWith(0xC0, 0x20, 0x00, 0x01, 0x00, 0x01).CopyTo(forward, 0);
        Assert.Equal(DnsFormatError.CompressionLoop, Expectation(forward));

        // Five 63-byte labels exceed the 255-byte wire limit.
        var longName = new List<byte>();
        for (int i = 0; i < 5; i++)
        {
            longName.Add(63);
            for (int j = 0; j < 63; j++)
                longName.Add((byte)'a');
        }
        longName.Add(0);
        longName.AddRange([0x00, 0x01, 0x00, 0x01]);
        Assert.Equal(DnsFormatError.NameTooLong, Expectation(HeaderWith([.. longName])));

        // TXT record whose character-string length exceeds its RDATA.
        byte[] badTxt = [.. validResponse[..30], 0xC0, 0x0C, 0x00, 0x10, 0x00, 0x01, 0x00, 0x00, 0x00, 0x3C, 0x00, 0x01, 0x05];
        Assert.Equal(DnsFormatError.MalformedRData, Expectation(badTxt));
    }

    [Fact]
    public void FuzzStyle_MutationsNeverEscapeAsNonFormatExceptions()
    {
        byte[] seed = DnsCodec.Serialize(BuildFuzzSeed());
        var random = new Random(20261225);
        int parsedCount = 0;
        for (int i = 0; i < 1200; i++)
        {
            byte[] mutated = (byte[])seed.Clone();
            int mutations = 1 + random.Next(4);
            for (int m = 0; m < mutations; m++)
            {
                int position = random.Next(mutated.Length);
                mutated[position] ^= (byte)(1 + random.Next(255));
            }

            bool ok = DnsCodec.TryParse(mutated, out DnsMessage? message, out DnsFormatException? error);
            if (ok)
            {
                parsedCount++;
                Assert.Null(error);
                Assert.NotNull(message);
                byte[] serialized = DnsCodec.Serialize(message!);
                DnsMessage reparsed = DnsCodec.Parse(serialized);
                Assert.Equal(message.Id, reparsed.Id);
                Assert.Equal(serialized, DnsCodec.Serialize(reparsed));
            }
            else
            {
                Assert.Null(message);
                Assert.NotNull(error);
                Assert.True(Enum.IsDefined(error!.Error));
            }
        }
        Assert.True(parsedCount > 0, "The mutation corpus should still accept at least a few structurally valid packets.");
    }

    [Fact]
    public void FuzzStyle_RandomPacketsNeverThrowFromTryParse()
    {
        var random = new Random(77);
        for (int i = 0; i < 500; i++)
        {
            byte[] packet = new byte[random.Next(0, 96)];
            random.NextBytes(packet);
            bool ok = DnsCodec.TryParse(packet, out DnsMessage? message, out DnsFormatException? error);
            Assert.Equal(ok, message is not null);
            Assert.Equal(!ok, error is not null);
        }
    }

    [Fact]
    public void Parse_ThrowsTypedExceptionForBadInput()
    {
        DnsFormatException error = Assert.Throws<DnsFormatException>(() => DnsCodec.Parse([0x01]));
        Assert.Equal(DnsFormatError.HeaderTooShort, error.Error);
    }

    private static DnsMessage BuildFuzzSeed()
    {
        DnsMessage query = DnsTestData.Query("example.test", DnsType.A, 0x1818, edns: true);
        return DnsMessage.CreateResponse(query, DnsRCode.NoError,
        [
            DnsResourceRecord.A("example.test.", 60, IPAddress.Parse("192.0.2.1")),
            DnsResourceRecord.Cname("www.example.test.", 120, "example.test."),
            DnsResourceRecord.Txt("example.test.", 30, "text"),
        ],
        [DnsResourceRecord.Soa("example.test.", 60, new DnsSoaData("ns1.example.test.", "hostmaster.example.test.", 1, 3600, 600, 86400, 60))],
        [DnsResourceRecord.Opt(1232)]);
    }
}

public sealed class DnsNameTests
{
    [Fact]
    public void Normalize_IsCaseInsensitiveAndAddsRootDot()
    {
        Assert.Equal("www.example.test.", DnsName.Normalize("WWW.Example.TEST"));
        Assert.Equal("www.example.test.", DnsName.Normalize("www.example.test."));
        Assert.Equal(".", DnsName.Normalize("."));
        Assert.True(DnsName.TryNormalize("Example.Test", out string normalized));
        Assert.Equal("example.test.", normalized);
        Assert.False(DnsName.TryNormalize(null, out _));
        Assert.False(DnsName.TryNormalize("", out _));
    }

    [Theory]
    [InlineData("a..b")]
    [InlineData(".leading")]
    [InlineData("trailing..")]
    [InlineData("with space.test")]
    [InlineData("bad\\999.test")]
    public void TryParse_RejectsMalformedPresentationNames(string name)
    {
        Assert.False(DnsName.TryParse(name, out _));
        Assert.False(DnsName.TryNormalize(name, out _));
    }

    [Fact]
    public void TryParse_RejectsOverlongLabelsAndNames()
    {
        Assert.False(DnsName.TryParse(new string('a', 64) + ".test", out _));
        Assert.False(DnsName.TryParse(string.Join('.', Enumerable.Repeat(new string('a', 63), 4)), out _));
        Assert.True(DnsName.TryParse(string.Join('.', Enumerable.Repeat(new string('a', 63), 3)), out _));
    }

    [Fact]
    public void Escapes_RoundTripThroughParseAndFormat()
    {
        byte[][] labels = DnsName.Parse(@"a\.b\\c\032d.test");
        Assert.Equal(2, labels.Length);
        Assert.Equal([(byte)'a', (byte)'.', (byte)'b', (byte)'\\', (byte)'c', (byte)' ', (byte)'d'], labels[0]);
        Assert.Equal("a\\.b\\\\c\\032d.test.", DnsName.Format(labels));
        byte[][] unicode = DnsName.Parse(@"caf\233.example.test");
        Assert.Equal([(byte)'c', (byte)'a', (byte)'f', 233], unicode[0]);
        Assert.Equal("caf\\233.example.test.", DnsName.Format(unicode));
    }

    [Fact]
    public void MatchesSuffix_HandlesSubdomainsWildcardsAndCase()
    {
        Assert.True(DnsName.MatchesSuffix("example.test", "example.test"));
        Assert.True(DnsName.MatchesSuffix("WWW.Example.Test.", "example.test"));
        Assert.True(DnsName.MatchesSuffix("a.b.example.test", "example.test"));
        Assert.False(DnsName.MatchesSuffix("badexample.test", "example.test"));
        Assert.False(DnsName.MatchesSuffix("test", "example.test"));

        Assert.True(DnsName.MatchesSuffix("a.example.test", "*.example.test"));
        Assert.True(DnsName.MatchesSuffix("A.Example.Test.", "*.EXAMPLE.test"));
        Assert.False(DnsName.MatchesSuffix("a.b.example.test", "*.example.test"));
        Assert.False(DnsName.MatchesSuffix("example.test", "*.example.test"));

        Assert.True(DnsName.MatchesSuffix("any.name", "."));
        Assert.False(DnsName.MatchesSuffix("bad..name", "example.test"));
        Assert.False(DnsName.MatchesSuffix(null, "example.test"));
        Assert.False(DnsName.MatchesSuffix("example.test", null));
    }
}