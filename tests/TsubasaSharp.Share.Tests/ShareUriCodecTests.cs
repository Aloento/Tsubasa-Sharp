namespace TsubasaSharp.Share.Tests;

public sealed class ShareUriCodecTests
{
    [Fact]
    public void Encode_ThenDecode_RoundTripsAllFields()
    {
        ShareProfile profile = TestData.Profile();
        string uri = ShareUriCodec.Encode(profile);

        Assert.StartsWith("tsubasa-sharp://v1/share?", uri);
        Assert.Contains("&secret=", uri);

        ShareProfile decoded = ShareUriCodec.Decode(uri);
        Assert.Equal(profile, decoded);
        Assert.Equal(profile.Password, decoded.Password);
        Assert.Equal(uri, ShareUriCodec.Encode(decoded));
    }

    [Fact]
    public void Encode_EmitsCanonicalFieldOrderAndPercentEncoding()
    {
        var profile = new ShareProfile
        {
            Name = "Office + Home",
            ServerHost = "vpn.example.com",
            ServerPort = 443,
            FecGeneration = 16,
            FecRepairs = 8,
            Harq = false,
            Reorder = false,
            ObfsPrefix = ObfsPrefix.Off,
            Password = new string('a', 43),
        };

        string expected =
            "tsubasa-sharp://v1/share?host=vpn.example.com&port=443&name=Office%20%2B%20Home" +
            "&fecGeneration=16&fecRepairs=8&harq=false&reorder=false&obfsPrefix=off" +
            "&env=TSUBASA_PASSWORD&secret" + "=" + new string('a', 43);

        Assert.Equal(expected, ShareUriCodec.Encode(profile));
    }

    [Fact]
    public void Decode_AcceptsParametersInAnyOrder_AndCanonicalizesOnReencode()
    {
        string canonical = TestData.ValidUri();
        string[] segments = TestData.Query(canonical).Split('&');
        Array.Reverse(segments);
        string reordered = "tsubasa-sharp://v1/share?" + string.Join('&', segments);

        ShareProfile decoded = ShareUriCodec.Decode(reordered);

        Assert.Equal(TestData.Profile(), decoded);
        Assert.Equal(canonical, ShareUriCodec.Encode(decoded));
    }

    [Fact]
    public void Decode_AcceptsUppercaseSchemeAndVersionToken()
    {
        string canonical = TestData.ValidUri();
        string upper = "TSUBASA-SHARP://V1" + canonical["tsubasa-sharp://v1".Length..];

        Assert.Equal(TestData.Profile(), ShareUriCodec.Decode(upper));
    }

    [Fact]
    public void Decode_DefaultsMissingOptionalEnvToTsubasaPassword()
    {
        string withoutEnv = TestData.RemoveParameter(TestData.ValidUri(), "env");

        ShareProfile decoded = ShareUriCodec.Decode(withoutEnv);

        Assert.Equal("TSUBASA_PASSWORD", decoded.PasswordEnvironmentVariable);
        Assert.Equal(ShareProfile.DefaultPasswordEnvironmentVariable, decoded.PasswordEnvironmentVariable);
        Assert.Equal(TestData.Profile().Password, decoded.Password);
    }

    [Fact]
    public void Decode_LegacyUriWithoutCarrier_DefaultsToAuto()
    {
        string legacy = TestData.RemoveParameter(TestData.ValidUri(), "carrier");

        ShareProfile decoded = ShareUriCodec.Decode(legacy);

        Assert.Equal(CarrierSelectionMode.Auto, decoded.Carrier);
        Assert.DoesNotContain("carrier=", TestData.ValidUri());
    }

    [Theory]
    [InlineData(CarrierSelectionMode.Udp, "udp")]
    [InlineData(CarrierSelectionMode.FakeTcp, "fake-tcp")]
    public void RoundTrip_ExplicitCarrier(CarrierSelectionMode carrier, string expectedText)
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), carrier: carrier);

        string uri = ShareUriCodec.Encode(profile);

        Assert.Contains("&carrier=" + expectedText + "&", uri);
        Assert.Equal(profile, ShareUriCodec.Decode(uri));
        Assert.Equal(uri, ShareUriCodec.Encode(ShareUriCodec.Decode(uri)));
    }

    [Theory]
    [InlineData(ObfsPrefix.Off, "off")]
    [InlineData(ObfsPrefix.Tls, "tls")]
    [InlineData(ObfsPrefix.Random, "random")]
    public void RoundTrip_AllObfsPrefixValues(ObfsPrefix prefix, string expectedText)
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), obfsPrefix: prefix);

        string uri = ShareUriCodec.Encode(profile);

        Assert.Contains("&obfsPrefix=" + expectedText + "&", uri);
        Assert.Equal(profile, ShareUriCodec.Decode(uri));
    }

    [Fact]
    public void RoundTrip_AllBooleanCombinations()
    {
        bool[] values = [false, true];
        foreach (bool harq in values)
        {
            foreach (bool reorder in values)
            {
                ShareProfile profile = TestData.Clone(
                    TestData.Profile(),
                    harq: harq,
                    reorder: reorder,
                    fecRepairs: harq ? 1 : 0);

                Assert.Equal(profile, ShareUriCodec.Decode(ShareUriCodec.Encode(profile)));
            }
        }
    }

    [Fact]
    public void RoundTrip_PasswordWithUnicodeAndReservedCharacters_IsPreservedExactly()
    {
        string password = string.Concat(Enumerable.Repeat("päss /+&=%#? 密码 ", 3));
        Assert.True(Encoding.UTF8.GetByteCount(password) >= 32);
        ShareProfile profile = TestData.Clone(
            TestData.Profile(),
            name: "节点🚀 + 日本",
            sample: password);

        string uri = ShareUriCodec.Encode(profile);
        ShareProfile decoded = ShareUriCodec.Decode(uri);

        Assert.Equal(password, decoded.Password);
        Assert.Equal(profile, decoded);
        Assert.DoesNotContain(" ", TestData.Query(uri));
        Assert.DoesNotContain(password, uri);
        Assert.DoesNotContain("日本", uri);
    }

    [Fact]
    public void RoundTrip_NameWithSurrogatePairsAtLengthBoundary()
    {
        string name = string.Concat(Enumerable.Repeat("🚀", 32));
        Assert.Equal(64, name.Length);
        ShareProfile profile = TestData.Clone(TestData.Basic(), name: name);

        ShareProfile decoded = ShareUriCodec.Decode(ShareUriCodec.Encode(profile));

        Assert.Equal(name, decoded.Name);
    }

    [Fact]
    public void RoundTrip_NameWithQueryDelimiterCharacters_IsPercentEncoded()
    {
        string name = "a#b?c&d=e%f 名";
        ShareProfile profile = TestData.Clone(TestData.Basic(), name: name);

        string uri = ShareUriCodec.Encode(profile);

        Assert.Contains("&name=a%23b%3Fc%26d%3De%25f%20%E5%90%8D&", uri);
        Assert.DoesNotContain("#", uri);
        Assert.Equal(name, ShareUriCodec.Decode(uri).Name);
    }

    [Fact]
    public void Encode_MaximallyEscapedValidProfile_FitsWithinUriLimit()
    {
        string password = string.Concat(Enumerable.Repeat("🚀", 256));
        Assert.Equal(1024, Encoding.UTF8.GetByteCount(password));
        ShareProfile profile = TestData.Clone(
            TestData.Profile(),
            name: string.Concat(Enumerable.Repeat("🚀", 32)),
            host: "vpn.example.com",
            sample: password);
        profile = TestData.Clone(profile, env: "A" + new string('B', 127));

        string uri = ShareUriCodec.Encode(profile);

        Assert.True(uri.Length <= ShareUriCodec.MaxUriLength);
        ShareProfile decoded = ShareUriCodec.Decode(uri);
        Assert.Equal(password, decoded.Password);
        Assert.Equal(profile.Name, decoded.Name);
        Assert.Equal(profile.PasswordEnvironmentVariable, decoded.PasswordEnvironmentVariable);
    }

    [Fact]
    public void Decode_AcceptsLowercasePercentHexDigits()
    {
        string uri = TestData.ValidUri();
        Assert.Contains("%2B", uri);
        string lower = uri.Replace("%2B", "%2b");

        Assert.Equal(TestData.Profile(), ShareUriCodec.Decode(lower));
    }

    [Fact]
    public void EncodeDocument_FlagsContainsSecret_AndWithholdsUriInToString()
    {
        ShareProfile profile = TestData.Profile();
        ShareUriDocument document = ShareUriCodec.EncodeDocument(profile);

        Assert.Equal(ShareUriCodec.Encode(profile), document.Uri);
        Assert.True(document.ContainsSecret);
        Assert.Equal(ShareUriCodec.SecretWarning, document.Warning);
        Assert.Contains("secret", document.Warning);
        Assert.Contains("password", document.Warning);
        Assert.DoesNotContain(profile.Password, document.ToString());
        Assert.DoesNotContain(document.Uri, document.ToString());
        Assert.DoesNotContain(TestData.SampleMaterial, document.ToString());
    }

    [Fact]
    public void Decode_CanonicalizesHost_AndReencodeIsStable()
    {
        string uri = "tsubasa-sharp://v1/share?host=EXAMPLE.COM&port=443&name=node" +
            "&fecGeneration=16&fecRepairs=0&harq=false&reorder=false&obfsPrefix=off&secret" + "=" + new string('s', 40);

        ShareProfile decoded = ShareUriCodec.Decode(uri);
        Assert.Equal("example.com", decoded.ServerHost);

        string canonical = ShareUriCodec.Encode(decoded);
        Assert.Contains("host=example.com&", canonical);
        Assert.Equal(canonical, ShareUriCodec.Encode(ShareUriCodec.Decode(canonical)));
    }

    [Fact]
    public void Decode_EncodedUnreservedCharactersInHost_AreAccepted()
    {
        string uri = "tsubasa-sharp://v1/share?host=vpn%2Eexample%2Ecom&port=443&name=node" +
            "&fecGeneration=16&fecRepairs=0&harq=false&reorder=false&obfsPrefix=off&secret" + "=" + new string('s', 40);

        Assert.Equal("vpn.example.com", ShareUriCodec.Decode(uri).ServerHost);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(65535)]
    public void RoundTrip_PortBoundaries(int port)
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), port: port);
        Assert.Equal(profile, ShareUriCodec.Decode(ShareUriCodec.Encode(profile)));
    }

    [Theory]
    [InlineData(1, 0, false)]
    [InlineData(256, 0, false)]
    [InlineData(1, 256, true)]
    [InlineData(256, 256, true)]
    [InlineData(1, 1, true)]
    public void RoundTrip_FecBoundaries(int generation, int repairs, bool harq)
    {
        ShareProfile profile = TestData.Clone(
            TestData.Basic(),
            fecGeneration: generation,
            fecRepairs: repairs,
            harq: harq);

        Assert.Equal(profile, ShareUriCodec.Decode(ShareUriCodec.Encode(profile)));
    }

    [Theory]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(1024)]
    public void RoundTrip_PasswordByteBoundaries(int bytes)
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), sample: new string('p', bytes));

        ShareProfile decoded = ShareUriCodec.Decode(ShareUriCodec.Encode(profile));

        Assert.Equal(bytes, Encoding.UTF8.GetByteCount(decoded.Password));
        Assert.Equal(profile, decoded);
    }

    [Fact]
    public void PasswordLengthLimit_UsesUtf8Bytes_NotChars()
    {
        string password = string.Concat(Enumerable.Repeat("密", 10)) + "ab";
        Assert.Equal(32, Encoding.UTF8.GetByteCount(password));
        Assert.Equal(12, password.Length);
        ShareProfile profile = TestData.Clone(TestData.Basic(), sample: password);

        Assert.Equal(password, ShareUriCodec.Decode(ShareUriCodec.Encode(profile)).Password);
    }

    [Fact]
    public void RoundTrip_NameAndEnvironmentAtMaximumLengths()
    {
        string name = new string('名', 64);
        string environmentVariable = "A" + new string('B', 127);
        ShareProfile profile = TestData.Clone(TestData.Basic(), name: name, env: environmentVariable);

        ShareProfile decoded = ShareUriCodec.Decode(ShareUriCodec.Encode(profile));

        Assert.Equal(name, decoded.Name);
        Assert.Equal(environmentVariable, decoded.PasswordEnvironmentVariable);
    }

    [Fact]
    public void RoundTrip_HostAtMaximumLength()
    {
        string host = string.Join('.', new string('a', 63), new string('b', 63), new string('c', 63), new string('d', 61));
        Assert.Equal(253, host.Length);
        ShareProfile profile = TestData.Clone(TestData.Basic(), host: host);

        Assert.Equal(host, ShareUriCodec.Decode(ShareUriCodec.Encode(profile)).ServerHost);
    }

    [Fact]
    public void RoundTrip_Ipv6Literal_IsPercentEncodedAndBracketedForDisplay()
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), host: "2001:0DB8:0:0::1");

        string uri = ShareUriCodec.Encode(profile);
        Assert.Contains("?host=2001%3Adb8%3A%3A1&", uri);

        ShareProfile decoded = ShareUriCodec.Decode(uri);
        Assert.Equal("2001:db8::1", decoded.ServerHost);
        Assert.Equal("[2001:db8::1]:443", decoded.FormatServerEndpoint());
        Assert.Equal("2001:db8::1", decoded.ToClientProfile().ServerHost);
        Assert.Equal(uri, ShareUriCodec.Encode(decoded));
    }

    [Fact]
    public void RoundTrip_BracketedIPv6AndZeroCompression_AreNormalized()
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), host: "[0:0:0:0:0:0:0:1]");
        string uri = ShareUriCodec.Encode(profile);
        Assert.Contains("?host=%3A%3A1&", uri);
        Assert.Equal("::1", ShareUriCodec.Decode(uri).ServerHost);
    }

    [Fact]
    public void RoundTrip_InternationalizedHost_IsCanonicalizedToIdnaAscii()
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), host: "bücher.example");

        string uri = ShareUriCodec.Encode(profile);
        Assert.Contains("?host=xn--bcher-kva.example&", uri);

        ShareProfile decoded = ShareUriCodec.Decode(uri);
        Assert.Equal("xn--bcher-kva.example", decoded.ServerHost);
        Assert.Equal(uri, ShareUriCodec.Encode(decoded));
    }

    [Fact]
    public void Encode_NormalizesHost_WithoutMutatingInputProfile()
    {
        ShareProfile original = TestData.Clone(TestData.Basic(), host: "VPN.Example.COM");
        string uri = ShareUriCodec.Encode(original);

        Assert.Contains("host=vpn.example.com&", uri);
        Assert.Equal("VPN.Example.COM", original.ServerHost);
        Assert.Equal("vpn.example.com", ShareUriCodec.Decode(uri).ServerHost);
    }

    [Fact]
    public void TryDecode_ReturnsProfileAndNone_OnSuccess()
    {
        Assert.True(ShareUriCodec.TryDecode(TestData.ValidUri(), out ShareProfile? profile, out ShareUriError error));
        Assert.NotNull(profile);
        Assert.Equal(TestData.Profile(), profile);
        Assert.Equal(ShareUriError.None, error);
    }
}
