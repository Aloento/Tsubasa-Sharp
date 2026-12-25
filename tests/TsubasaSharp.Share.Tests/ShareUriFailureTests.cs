namespace TsubasaSharp.Share.Tests;

public sealed class ShareUriFailureTests
{
    private static readonly string Base = TestData.ValidUri();

    private static ShareUriException DecodeThrows(string text)
        => Assert.Throws<ShareUriException>(() => ShareUriCodec.Decode(text));

    private static ShareUriException DecodeParamThrows(string parameter, string rawValue)
        => DecodeThrows(TestData.ReplaceRawParameter(Base, parameter, rawValue));

    private static string WithAuthority(string authority)
        => "tsubasa-sharp://" + authority + "/share?" + TestData.Query(Base);

    [Fact]
    public void Decode_NullOrEmpty_ThrowsMissingInput()
    {
        Assert.Equal(ShareUriError.MissingInput, DecodeThrows("").Error);
        Assert.Equal(ShareUriError.MissingInput, DecodeThrows(null!).Error);

        Assert.False(ShareUriCodec.TryDecode(null, out ShareProfile? profile, out ShareUriError error));
        Assert.Null(profile);
        Assert.Equal(ShareUriError.MissingInput, error);
    }

    [Fact]
    public void Decode_TooLong_ThrowsBeforeParsing()
    {
        string tooLong = "tsubasa-sharp://v1/share?x=" + new string('a', ShareUriCodec.MaxUriLength);
        Assert.True(tooLong.Length > ShareUriCodec.MaxUriLength);

        ShareUriException ex = DecodeThrows(tooLong);

        Assert.Equal(ShareUriError.TooLong, ex.Error);
        Assert.Contains("8192", ex.Message);

        Assert.False(ShareUriCodec.TryDecode(tooLong, out ShareProfile? profile, out ShareUriError error));
        Assert.Null(profile);
        Assert.Equal(ShareUriError.TooLong, error);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\t")]
    [InlineData("\0")]
    [InlineData("\uFEFF")]
    public void Decode_RawControlOrFormatCharacter_ThrowsControlCharacter(string suffix)
    {
        ShareUriException ex = DecodeThrows(Base + suffix);

        Assert.Equal(ShareUriError.ControlCharacter, ex.Error);
        Assert.Null(ex.Parameter);
    }

    [Fact]
    public void Decode_RawLeadingControlCharacter_ThrowsControlCharacter()
    {
        Assert.Equal(ShareUriError.ControlCharacter, DecodeThrows("\n" + Base).Error);
        Assert.Equal(ShareUriError.ControlCharacter, DecodeThrows("\uFEFF" + Base).Error);
    }

    [Fact]
    public void Decode_EncodedControlOrFormatCharactersInFields_ThrowControlCharacter()
    {
        ShareUriException nameError = DecodeThrows(TestData.ReplaceRawParameter(Base, "name", "node%0Aname"));
        Assert.Equal(ShareUriError.ControlCharacter, nameError.Error);
        Assert.Equal("name", nameError.Parameter);

        ShareUriException formatError = DecodeThrows(TestData.ReplaceRawParameter(Base, "name", "node%E2%80%AEname"));
        Assert.Equal(ShareUriError.ControlCharacter, formatError.Error);
        Assert.Equal("name", formatError.Parameter);

        ShareUriException secretError = DecodeThrows(
            TestData.ReplaceParameter(Base, "secret", TestData.SampleMaterial + "\n"));
        Assert.Equal(ShareUriError.ControlCharacter, secretError.Error);
        Assert.Equal("secret", secretError.Parameter);
    }

    [Theory]
    [InlineData("https://v1/share?host=x")]
    [InlineData("tsubasa-sharp:/v1/share?host=x")]
    [InlineData("tsubasa_sharp://v1/share?host=x")]
    [InlineData(" tsubasa-sharp://v1/share?host=x")]
    [InlineData("not a uri")]
    public void Decode_InvalidScheme_Throws(string text)
    {
        Assert.Equal(ShareUriError.InvalidScheme, DecodeThrows(text).Error);
    }

    [Theory]
    [InlineData("v1x")]
    [InlineData("")]
    [InlineData("share")]
    [InlineData("v")]
    [InlineData("v1:443")]
    public void Decode_InvalidAuthority_Throws(string authority)
    {
        Assert.Equal(ShareUriError.InvalidAuthority, DecodeThrows(WithAuthority(authority)).Error);
    }

    [Theory]
    [InlineData("v0")]
    [InlineData("v2")]
    [InlineData("v10")]
    [InlineData("V99")]
    [InlineData("v01")]
    public void Decode_UnsupportedVersion_Throws(string version)
    {
        ShareUriException ex = DecodeThrows(WithAuthority(version));

        Assert.Equal(ShareUriError.UnsupportedVersion, ex.Error);
        Assert.Contains("version", ex.Message);
    }

    [Fact]
    public void Decode_UnsupportedVersion_IsCheckedBeforeMissingQuery()
    {
        Assert.Equal(ShareUriError.UnsupportedVersion, DecodeThrows("tsubasa-sharp://v2/share").Error);
    }

    [Theory]
    [InlineData("/import")]
    [InlineData("/share/")]
    [InlineData("/Share")]
    [InlineData("/share/extra")]
    [InlineData("")]
    public void Decode_InvalidPath_Throws(string path)
    {
        string uri = "tsubasa-sharp://v1" + path + "?" + TestData.Query(Base);
        Assert.Equal(ShareUriError.InvalidPath, DecodeThrows(uri).Error);
    }

    [Fact]
    public void Decode_Fragment_ThrowsFragmentNotAllowed()
    {
        Assert.Equal(ShareUriError.FragmentNotAllowed, DecodeThrows(Base + "#fragment").Error);
        string beforeQuery = "tsubasa-sharp://v1/share#fragment?" + TestData.Query(Base);
        Assert.Equal(ShareUriError.FragmentNotAllowed, DecodeThrows(beforeQuery).Error);
    }

    [Theory]
    [InlineData("tsubasa-sharp://v1/share")]
    [InlineData("tsubasa-sharp://v1/share?")]
    public void Decode_MissingQuery_Throws(string uri)
    {
        Assert.Equal(ShareUriError.MissingQuery, DecodeThrows(uri).Error);
    }

    [Theory]
    [InlineData("?")]
    [InlineData("&&")]
    [InlineData("onlykey")]
    [InlineData("=value")]
    [InlineData("host=vpn.example.com&&port=443")]
    [InlineData("host=vpn.example.com&")]
    [InlineData("host=vpn.example.com&onlykey")]
    [InlineData("host")]
    public void Decode_InvalidQuery_Throws(string query)
    {
        string uri = "tsubasa-sharp://v1/share?" + query;
        Assert.Equal(ShareUriError.InvalidQuery, DecodeThrows(uri).Error);
    }

    [Fact]
    public void Decode_UnknownParameter_ThrowsWithoutEchoingTheParameter()
    {
        ShareUriException ex = DecodeThrows(TestData.AppendRaw(Base, "password=whatever"));

        Assert.Equal(ShareUriError.UnknownParameter, ex.Error);
        Assert.Null(ex.Parameter);
        Assert.DoesNotContain("whatever", ex.Message);
        Assert.DoesNotContain("password", ex.Message);

        Assert.Equal(ShareUriError.UnknownParameter, DecodeThrows(Base.Replace("&port=", "&Port=")).Error);
    }

    [Theory]
    [InlineData("host", "vpn.example.com")]
    [InlineData("port", "443")]
    [InlineData("name", "other")]
    [InlineData("secret", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("env", "TSUBASA_PASSWORD")]
    public void Decode_DuplicateParameter_ThrowsWithParameterName(string key, string rawValue)
    {
        ShareUriException ex = DecodeThrows(TestData.AppendRaw(Base, key + "=" + rawValue));

        Assert.Equal(ShareUriError.DuplicateParameter, ex.Error);
        Assert.Equal(key, ex.Parameter);
    }

    [Theory]
    [InlineData("host")]
    [InlineData("port")]
    [InlineData("name")]
    [InlineData("fecGeneration")]
    [InlineData("fecRepairs")]
    [InlineData("harq")]
    [InlineData("reorder")]
    [InlineData("obfsPrefix")]
    [InlineData("secret")]
    public void Decode_MissingRequiredParameter_ThrowsWithParameterName(string key)
    {
        ShareUriException ex = DecodeThrows(TestData.RemoveParameter(Base, key));

        Assert.Equal(ShareUriError.MissingParameter, ex.Error);
        Assert.Equal(key, ex.Parameter);
    }

    [Theory]
    [InlineData("name", "%")]
    [InlineData("name", "%2")]
    [InlineData("name", "a%")]
    [InlineData("name", "%GG")]
    [InlineData("name", "a%2Gb")]
    [InlineData("secret", "%2")]
    [InlineData("host", "vpn%2Eexample%2")]
    public void Decode_InvalidPercentEncoding_ThrowsWithParameter(string parameter, string rawValue)
    {
        ShareUriException ex = DecodeParamThrows(parameter, rawValue);

        Assert.Equal(ShareUriError.InvalidPercentEncoding, ex.Error);
        Assert.Equal(parameter, ex.Parameter);
    }

    [Theory]
    [InlineData("name", "a b")]
    [InlineData("name", "a+b")]
    [InlineData("name", "日本")]
    [InlineData("name", "a=b")]
    [InlineData("name", "a/b")]
    [InlineData("name", "a?b")]
    [InlineData("host", "vpn example.com")]
    [InlineData("host", "vpn:443")]
    [InlineData("port", "44 3")]
    public void Decode_UnescapedCharacter_ThrowsInvalidCharacterWithParameter(string parameter, string rawValue)
    {
        ShareUriException ex = DecodeParamThrows(parameter, rawValue);

        Assert.Equal(ShareUriError.InvalidCharacter, ex.Error);
        Assert.Equal(parameter, ex.Parameter);
    }

    [Theory]
    [InlineData("name", "%FF")]
    [InlineData("name", "%C0%AF")]
    [InlineData("name", "%E4%B8")]
    [InlineData("host", "%FF")]
    [InlineData("secret", "%FF")]
    public void Decode_InvalidUtf8_ThrowsWithParameter(string parameter, string rawValue)
    {
        ShareUriException ex = DecodeParamThrows(parameter, rawValue);

        Assert.Equal(ShareUriError.InvalidUtf8, ex.Error);
        Assert.Equal(parameter, ex.Parameter);
    }

    [Theory]
    [InlineData("256.1.1.1")]
    [InlineData("127.1")]
    [InlineData("192.168.001.1")]
    [InlineData("-bad.example")]
    [InlineData("bad-.example")]
    [InlineData("a..b")]
    [InlineData("example.com.")]
    [InlineData("a_b.example")]
    [InlineData("bad host")]
    [InlineData("host:443")]
    [InlineData("[::1")]
    [InlineData("fe80::1%eth0")]
    [InlineData("example.com/path")]
    [InlineData("")]
    public void Decode_InvalidHost_ThrowsWithParameter(string host)
    {
        ShareUriException ex = DecodeThrows(TestData.ReplaceParameter(Base, "host", host));

        Assert.Equal(ShareUriError.InvalidHost, ex.Error);
        Assert.Equal("host", ex.Parameter);
    }

    [Fact]
    public void Decode_EncodedNulInHost_ThrowsInvalidHost()
    {
        ShareUriException ex = DecodeParamThrows("host", "vpn%00example.com");

        Assert.Equal(ShareUriError.InvalidHost, ex.Error);
        Assert.Equal("host", ex.Parameter);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("0443")]
    [InlineData("%2B443")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("443%20")]
    [InlineData("")]
    [InlineData("99999999999999999999")]
    public void Decode_InvalidPort_ThrowsWithParameter(string rawValue)
    {
        ShareUriException ex = DecodeParamThrows("port", rawValue);

        Assert.Equal(ShareUriError.InvalidPort, ex.Error);
        Assert.Equal("port", ex.Parameter);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" leading")]
    [InlineData("trailing ")]
    public void Decode_InvalidName_ThrowsWithParameter(string name)
    {
        ShareUriException ex = DecodeThrows(TestData.ReplaceParameter(Base, "name", name));

        Assert.Equal(ShareUriError.InvalidName, ex.Error);
        Assert.Equal("name", ex.Parameter);
    }

    [Fact]
    public void Decode_NameOver64CodeUnits_ThrowsInvalidName()
    {
        ShareUriException ascii = DecodeThrows(TestData.ReplaceParameter(Base, "name", new string('n', 65)));
        Assert.Equal(ShareUriError.InvalidName, ascii.Error);
        Assert.Equal("name", ascii.Parameter);

        string emoji33 = string.Concat(Enumerable.Repeat("🚀", 33));
        Assert.Equal(66, emoji33.Length);
        ShareUriException pair = DecodeThrows(TestData.ReplaceParameter(Base, "name", emoji33));
        Assert.Equal(ShareUriError.InvalidName, pair.Error);
        Assert.Equal("name", pair.Parameter);
    }

    [Theory]
    [InlineData("lower")]
    [InlineData("1ABC")]
    [InlineData("")]
    [InlineData("ABC-DEF")]
    [InlineData("ABC DEF")]
    public void Decode_InvalidEnvironmentVariable_ThrowsWithParameter(string environmentVariable)
    {
        ShareUriException ex = DecodeThrows(TestData.ReplaceParameter(Base, "env", environmentVariable));

        Assert.Equal(ShareUriError.InvalidEnvironmentVariable, ex.Error);
        Assert.Equal("env", ex.Parameter);
    }

    [Fact]
    public void Decode_EnvironmentVariableOver128Chars_ThrowsInvalidEnvironmentVariable()
    {
        ShareUriException ex = DecodeThrows(TestData.ReplaceParameter(Base, "env", "A" + new string('B', 128)));

        Assert.Equal(ShareUriError.InvalidEnvironmentVariable, ex.Error);
        Assert.Equal("env", ex.Parameter);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("257")]
    [InlineData("-1")]
    [InlineData("01")]
    [InlineData("%2B16")]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("99999999999999999999")]
    public void Decode_InvalidFecGeneration_ThrowsWithParameter(string rawValue)
    {
        ShareUriException ex = DecodeParamThrows("fecGeneration", rawValue);

        Assert.Equal(ShareUriError.InvalidFecGeneration, ex.Error);
        Assert.Equal("fecGeneration", ex.Parameter);
    }

    [Theory]
    [InlineData("257")]
    [InlineData("-1")]
    [InlineData("01")]
    [InlineData("%2B1")]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("99999999999999999999")]
    public void Decode_InvalidFecRepairs_ThrowsWithParameter(string rawValue)
    {
        ShareUriException ex = DecodeParamThrows("fecRepairs", rawValue);

        Assert.Equal(ShareUriError.InvalidFecRepairs, ex.Error);
        Assert.Equal("fecRepairs", ex.Parameter);
    }

    [Fact]
    public void Decode_HarqWithoutRepairs_ThrowsInvalidFecRepairs()
    {
        string uri = TestData.ReplaceRawParameter(TestData.ReplaceRawParameter(Base, "harq", "true"), "fecRepairs", "0");

        ShareUriException ex = DecodeThrows(uri);

        Assert.Equal(ShareUriError.InvalidFecRepairs, ex.Error);
        Assert.Equal("fecRepairs", ex.Parameter);
        Assert.Contains("harq", ex.Message);
    }

    [Theory]
    [InlineData("True")]
    [InlineData("FALSE")]
    [InlineData("1")]
    [InlineData("0")]
    [InlineData("yes")]
    [InlineData("")]
    public void Decode_InvalidHarq_ThrowsWithParameter(string rawValue)
    {
        ShareUriException ex = DecodeParamThrows("harq", rawValue);

        Assert.Equal(ShareUriError.InvalidHarq, ex.Error);
        Assert.Equal("harq", ex.Parameter);
    }

    [Theory]
    [InlineData("True")]
    [InlineData("FALSE")]
    [InlineData("1")]
    [InlineData("0")]
    [InlineData("yes")]
    [InlineData("")]
    public void Decode_InvalidReorder_ThrowsWithParameter(string rawValue)
    {
        ShareUriException ex = DecodeParamThrows("reorder", rawValue);

        Assert.Equal(ShareUriError.InvalidReorder, ex.Error);
        Assert.Equal("reorder", ex.Parameter);
    }

    [Theory]
    [InlineData("Off")]
    [InlineData("none")]
    [InlineData("0")]
    [InlineData("unknown")]
    [InlineData("")]
    public void Decode_InvalidObfsPrefix_ThrowsWithParameter(string rawValue)
    {
        ShareUriException ex = DecodeParamThrows("obfsPrefix", rawValue);

        Assert.Equal(ShareUriError.InvalidObfsPrefix, ex.Error);
        Assert.Equal("obfsPrefix", ex.Parameter);
    }

    [Theory]
    [InlineData("Fake-TCP")]
    [InlineData("tcp")]
    [InlineData("0")]
    [InlineData("unknown")]
    [InlineData("")]
    public void Decode_InvalidCarrier_ThrowsWithParameter(string rawValue)
    {
        string withCarrier = TestData.ValidUri(TestData.Clone(TestData.Profile(), carrier: CarrierSelectionMode.FakeTcp));

        ShareUriException ex = DecodeThrows(TestData.ReplaceRawParameter(withCarrier, "carrier", rawValue));

        Assert.Equal(ShareUriError.InvalidCarrier, ex.Error);
        Assert.Equal("carrier", ex.Parameter);
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("0123456789012345678901234567890")]
    public void Decode_PasswordTooShort_ThrowsWithParameter(string password)
    {
        ShareUriException ex = DecodeThrows(TestData.ReplaceParameter(Base, "secret", password));

        Assert.Equal(ShareUriError.PasswordTooShort, ex.Error);
        Assert.Equal("secret", ex.Parameter);
    }

    [Fact]
    public void Decode_PasswordTooLong_ThrowsWithParameter()
    {
        ShareUriException ex = DecodeThrows(TestData.ReplaceParameter(Base, "secret", new string('p', 1025)));

        Assert.Equal(ShareUriError.PasswordTooLong, ex.Error);
        Assert.Equal("secret", ex.Parameter);
    }

    [Fact]
    public void Decode_PasswordMinimum_UsesUtf8Bytes()
    {
        string tooShort = string.Concat(Enumerable.Repeat("密", 10)) + "a";
        Assert.Equal(31, Encoding.UTF8.GetByteCount(tooShort));
        ShareUriException ex = DecodeThrows(TestData.ReplaceParameter(Base, "secret", tooShort));
        Assert.Equal(ShareUriError.PasswordTooShort, ex.Error);

        string ok = tooShort + "b";
        Assert.Equal(32, Encoding.UTF8.GetByteCount(ok));
        Assert.Equal(ok, ShareUriCodec.Decode(TestData.ReplaceParameter(Base, "secret", ok)).Password);
    }

    [Fact]
    public void TryDecode_Failure_ReturnsFalseWithError()
    {
        bool ok = ShareUriCodec.TryDecode(
            TestData.ReplaceRawParameter(Base, "port", "0"),
            out ShareProfile? profile,
            out ShareUriError error);

        Assert.False(ok);
        Assert.Null(profile);
        Assert.Equal(ShareUriError.InvalidPort, error);
    }

    [Fact]
    public void DecodeFailures_NeverIncludeThePasswordSentinelInMessages()
    {
        ShareProfile profile = TestData.Clone(TestData.Profile(), sample: TestData.SampleMarker);
        string uri = ShareUriCodec.Encode(profile);
        string[] invalidUris =
        [
            uri + "\n",
            uri + "#frag",
            uri.Replace("://v1/", "://v2/"),
            TestData.AppendRaw(uri, "unknown=" + TestData.SampleMarker),
            TestData.AppendRaw(uri, "secret=" + TestData.SampleMarker),
            TestData.ReplaceRawParameter(uri, "port", "not-a-port"),
            TestData.ReplaceRawParameter(uri, "name", "%00"),
            TestData.ReplaceRawParameter(uri, "secret", TestData.SampleMarker + "%0A"),
            TestData.RemoveParameter(uri, "port"),
            TestData.ReplaceParameter(uri, "host", "bad host"),
            "tsubasa-sharp://v1/share?secret" + "=" + TestData.SampleMarker + "&secret=%2",
        ];

        Assert.All(invalidUris, invalid =>
        {
            ShareUriException ex = Assert.Throws<ShareUriException>(() => ShareUriCodec.Decode(invalid));
            Assert.DoesNotContain(TestData.SampleMarker, ex.Message);
            Assert.DoesNotContain(TestData.SampleMarker, ex.ToString());
            Assert.DoesNotContain(TestData.SampleMarker, ex.StackTrace ?? string.Empty);
        });
    }

    [Fact]
    public void EncodeFailures_NeverIncludeThePasswordSentinelInMessages()
    {
        ShareProfile[] invalidProfiles =
        [
            TestData.Clone(TestData.Profile(), port: 0),
            TestData.Clone(TestData.Profile(), host: "bad host"),
            TestData.Clone(TestData.Profile(), name: "trailing "),
            TestData.Clone(TestData.Profile(), sample: "short"),
            TestData.Clone(TestData.Profile(), env: "lower"),
            TestData.Clone(TestData.Profile(), obfsPrefix: (ObfsPrefix)42),
            TestData.Clone(TestData.Profile(), carrier: (CarrierSelectionMode)99),
            TestData.Clone(TestData.Profile(), fecGeneration: 0),
            TestData.Clone(TestData.Profile(), harq: true, fecRepairs: 0),
            TestData.Clone(TestData.Profile(), sample: TestData.SampleMarker + "\n"),
        ];

        Assert.All(invalidProfiles, invalid =>
        {
            ShareUriException ex = Assert.Throws<ShareUriException>(() => ShareUriCodec.Encode(invalid));
            Assert.DoesNotContain(TestData.SampleMarker, ex.Message);
            Assert.DoesNotContain(TestData.SampleMarker, ex.ToString());
        });
    }
}
