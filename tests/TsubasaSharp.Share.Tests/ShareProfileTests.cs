namespace TsubasaSharp.Share.Tests;

public sealed class ShareProfileTests
{
    [Fact]
    public void ValidProfile_PassesValidation_AndImplementsValueEquality()
    {
        ShareProfile a = TestData.Profile();
        ShareProfile b = TestData.Profile();
        a.Validate();

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.True(a.Equals((object)b));
        Assert.False(a.Equals((object?)null));
        Assert.False(a.Equals("not a profile"));
    }

    [Fact]
    public void Equals_DetectsEveryDifferingField()
    {
        ShareProfile baseline = TestData.Profile();
        ShareProfile[] differing =
        [
            TestData.Clone(baseline, name: "other"),
            TestData.Clone(baseline, host: "vpn2.example.com"),
            TestData.Clone(baseline, port: 443),
            TestData.Clone(baseline, fecGeneration: 32),
            TestData.Clone(baseline, fecRepairs: 4),
            TestData.Clone(baseline, harq: false),
            TestData.Clone(baseline, reorder: false),
            TestData.Clone(baseline, obfsPrefix: ObfsPrefix.Off),
            TestData.Clone(baseline, env: "OTHER_PASSWORD"),
            TestData.Clone(baseline, sample: new string('x', 40)),
        ];

        Assert.All(differing, other => Assert.False(baseline.Equals(other)));
    }

    [Fact]
    public void ToString_IsRedacted()
    {
        ShareProfile profile = TestData.Clone(TestData.Profile(), sample: TestData.SampleMarker);
        string text = profile.ToString();

        Assert.DoesNotContain(TestData.SampleMarker, text);
        Assert.Contains("<redacted>", text);
        Assert.Contains(profile.Name, text);
        Assert.Contains(profile.ServerHost, text);
        Assert.DoesNotContain(profile.Password, text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" leading")]
    [InlineData("trailing ")]
    public void Validate_InvalidName_Throws(string name)
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), name: name);

        ShareUriException ex = Assert.Throws<ShareUriException>(profile.Validate);

        Assert.Equal(ShareUriError.InvalidName, ex.Error);
        Assert.Equal("name", ex.Parameter);
    }

    [Fact]
    public void Validate_NameTooLong_ThrowsInvalidName()
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), name: new string('n', 65));

        ShareUriException ex = Assert.Throws<ShareUriException>(profile.Validate);

        Assert.Equal(ShareUriError.InvalidName, ex.Error);
        Assert.Equal("name", ex.Parameter);
    }

    [Fact]
    public void Validate_NameWithControlOrFormatCharacter_ThrowsControlCharacter()
    {
        foreach (string name in new[] { "bad\nname", "bad\u0000name", "bad\u202Ename" })
        {
            ShareProfile profile = TestData.Clone(TestData.Basic(), name: name);

            ShareUriException ex = Assert.Throws<ShareUriException>(profile.Validate);

            Assert.Equal(ShareUriError.ControlCharacter, ex.Error);
            Assert.Equal("name", ex.Parameter);
        }
    }

    [Fact]
    public void Validate_NameWithInvalidUtf16_ThrowsInvalidName()
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), name: "bad\uD800name");

        ShareUriException ex = Assert.Throws<ShareUriException>(profile.Validate);

        Assert.Equal(ShareUriError.InvalidName, ex.Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad host")]
    [InlineData("host:443")]
    [InlineData("256.1.1.1")]
    public void Validate_InvalidHost_Throws(string host)
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), host: host);

        ShareUriException ex = Assert.Throws<ShareUriException>(profile.Validate);

        Assert.Equal(ShareUriError.InvalidHost, ex.Error);
        Assert.Equal("host", ex.Parameter);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(-1)]
    public void Validate_InvalidPort_Throws(int port)
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), port: port);

        ShareUriException ex = Assert.Throws<ShareUriException>(profile.Validate);

        Assert.Equal(ShareUriError.InvalidPort, ex.Error);
        Assert.Equal("port", ex.Parameter);
    }

    [Theory]
    [InlineData("")]
    [InlineData("lower")]
    [InlineData("1ABC")]
    [InlineData("ABC-DEF")]
    [InlineData("A B")]
    public void Validate_InvalidEnvironmentVariable_Throws(string environmentVariable)
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), env: environmentVariable);

        ShareUriException ex = Assert.Throws<ShareUriException>(profile.Validate);

        Assert.Equal(ShareUriError.InvalidEnvironmentVariable, ex.Error);
        Assert.Equal("env", ex.Parameter);
    }

    [Fact]
    public void Validate_EnvironmentVariableTooLong_Throws()
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), env: "A" + new string('B', 128));

        ShareUriException ex = Assert.Throws<ShareUriException>(profile.Validate);

        Assert.Equal(ShareUriError.InvalidEnvironmentVariable, ex.Error);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(257)]
    [InlineData(int.MaxValue)]
    public void Validate_InvalidFecGeneration_Throws(int generation)
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), fecGeneration: generation);

        ShareUriException ex = Assert.Throws<ShareUriException>(profile.Validate);

        Assert.Equal(ShareUriError.InvalidFecGeneration, ex.Error);
        Assert.Equal("fecGeneration", ex.Parameter);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(257)]
    [InlineData(int.MaxValue)]
    public void Validate_InvalidFecRepairs_Throws(int repairs)
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), fecRepairs: repairs);

        ShareUriException ex = Assert.Throws<ShareUriException>(profile.Validate);

        Assert.Equal(ShareUriError.InvalidFecRepairs, ex.Error);
        Assert.Equal("fecRepairs", ex.Parameter);
    }

    [Fact]
    public void Validate_HarqWithoutRepairs_ThrowsInvalidFecRepairs()
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), harq: true, fecRepairs: 0);

        ShareUriException ex = Assert.Throws<ShareUriException>(profile.Validate);

        Assert.Equal(ShareUriError.InvalidFecRepairs, ex.Error);
        Assert.Equal("fecRepairs", ex.Parameter);
        Assert.Contains("harq", ex.Message);
    }

    [Fact]
    public void Validate_UndefinedObfsPrefix_Throws()
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), obfsPrefix: (ObfsPrefix)99);

        ShareUriException ex = Assert.Throws<ShareUriException>(profile.Validate);

        Assert.Equal(ShareUriError.InvalidObfsPrefix, ex.Error);
        Assert.Equal("obfsPrefix", ex.Parameter);
    }

    [Fact]
    public void Validate_UndefinedCarrier_Throws()
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), carrier: (CarrierSelectionMode)99);

        ShareUriException ex = Assert.Throws<ShareUriException>(profile.Validate);

        Assert.Equal(ShareUriError.InvalidCarrier, ex.Error);
        Assert.Equal("carrier", ex.Parameter);
    }

    [Fact]
    public void Validate_NullPassword_ThrowsInvalidPassword()
    {
        var profile = new ShareProfile
        {
            Name = "node",
            ServerHost = "127.0.0.1",
            ServerPort = 443,
            FecGeneration = 16,
            FecRepairs = 0,
            Harq = false,
            Reorder = false,
            ObfsPrefix = ObfsPrefix.Off,
            Password = null!,
        };

        ShareUriException ex = Assert.Throws<ShareUriException>(profile.Validate);

        Assert.Equal(ShareUriError.InvalidPassword, ex.Error);
        Assert.Equal("secret", ex.Parameter);
    }

    [Fact]
    public void Validate_PasswordWithInvalidUtf16_ThrowsInvalidPassword()
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), sample: new string('a', 40) + "\uD800");

        ShareUriException ex = Assert.Throws<ShareUriException>(profile.Validate);

        Assert.Equal(ShareUriError.InvalidPassword, ex.Error);
        Assert.Equal("secret", ex.Parameter);
    }

    [Fact]
    public void Validate_PasswordTooShort_Throws()
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), sample: new string('p', 31));

        ShareUriException ex = Assert.Throws<ShareUriException>(profile.Validate);

        Assert.Equal(ShareUriError.PasswordTooShort, ex.Error);
        Assert.Equal("secret", ex.Parameter);
    }

    [Fact]
    public void Validate_PasswordTooLong_Throws()
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), sample: new string('p', 1025));

        ShareUriException ex = Assert.Throws<ShareUriException>(profile.Validate);

        Assert.Equal(ShareUriError.PasswordTooLong, ex.Error);
        Assert.Equal("secret", ex.Parameter);
    }

    [Fact]
    public void Validate_PasswordWithControlOrFormatCharacter_ThrowsControlCharacter()
    {
        foreach (char bad in new[] { '\n', '\0', '\u007F', '\u200B' })
        {
            ShareProfile profile = TestData.Clone(TestData.Basic(), sample: new string('p', 40) + bad);

            ShareUriException ex = Assert.Throws<ShareUriException>(profile.Validate);

            Assert.Equal(ShareUriError.ControlCharacter, ex.Error);
            Assert.Equal("secret", ex.Parameter);
        }
    }

    [Fact]
    public void ToClientProfile_MapsAllFields_AndPreservesDefaultEnvironmentSemantics()
    {
        ShareProfile share = TestData.Profile();

        ClientProfile mapped = share.ToClientProfile();

        ClientProfile expected = ClientProfile.DefaultLossy with
        {
            Name = share.Name,
            ServerHost = share.ServerHost,
            ServerPort = share.ServerPort,
            PasswordEnvironmentVariable = share.PasswordEnvironmentVariable,
            FecGeneration = share.FecGeneration,
            FecRepairs = share.FecRepairs,
            Harq = share.Harq,
            Reorder = share.Reorder,
            ObfsPrefix = share.ObfsPrefix,
        };
        Assert.Equal(expected, mapped);
        mapped.Validate();

        Assert.Equal("TSUBASA_PASSWORD", ClientProfile.DefaultLossy.PasswordEnvironmentVariable);
        Assert.Equal(ShareProfile.DefaultPasswordEnvironmentVariable, ClientProfile.DefaultLossy.PasswordEnvironmentVariable);
        Assert.Equal("TSUBASA_PASSWORD", ClientProfile.Basic.PasswordEnvironmentVariable);

        ClientProfile defaultMapped = TestData.Basic().ToClientProfile();
        Assert.Equal("TSUBASA_PASSWORD", defaultMapped.PasswordEnvironmentVariable);
        defaultMapped.Validate();
    }

    [Fact]
    public void ToClientProfile_UsesOverrides_AndValidatesThem()
    {
        ShareProfile share = TestData.Profile();

        ClientProfile mapped = share.ToClientProfile(name: "Renamed", passwordEnvironmentVariable: "OTHER_PASSWORD");

        Assert.Equal("Renamed", mapped.Name);
        Assert.Equal("OTHER_PASSWORD", mapped.PasswordEnvironmentVariable);
        Assert.Equal(share.ServerHost, mapped.ServerHost);
        Assert.Equal(share.ServerPort, mapped.ServerPort);
        mapped.Validate();

        Assert.Throws<ClientProfileValidationException>(() => share.ToClientProfile(name: " bad "));
        Assert.Throws<ClientProfileValidationException>(() => share.ToClientProfile(passwordEnvironmentVariable: "lowercase"));
    }

    [Fact]
    public void ToClientProfile_NormalizesHost()
    {
        ShareProfile share = TestData.Clone(TestData.Basic(), host: "VPN.Example.COM");

        Assert.Equal("vpn.example.com", share.ToClientProfile().ServerHost);
    }

    [Fact]
    public void ToClientProfile_ValidatesSourceBeforeMapping()
    {
        ShareProfile invalid = TestData.Clone(TestData.Basic(), port: 0);

        ShareUriException ex = Assert.Throws<ShareUriException>(() => invalid.ToClientProfile());

        Assert.Equal(ShareUriError.InvalidPort, ex.Error);
        Assert.Null(typeof(ClientProfile).GetProperty("Password"));
    }

    [Fact]
    public void ToClientProfile_DoesNotStorePassword_OrSetEnvironmentVariable()
    {
        const string variable = "TSUBASA_SHARE_TEST_PASSWORD";
        string? before = Environment.GetEnvironmentVariable(variable);
        try
        {
            ShareProfile share = TestData.Clone(TestData.Profile(), sample: TestData.SampleMarker);

            ClientProfile mapped = share.ToClientProfile(passwordEnvironmentVariable: variable);
            string json = JsonSerializer.Serialize(mapped);

            Assert.DoesNotContain(TestData.SampleMarker, json);
            Assert.Equal(before, Environment.GetEnvironmentVariable(variable));
            Assert.Equal(variable, mapped.PasswordEnvironmentVariable);
        }
        finally
        {
            // ToClientProfile must not mutate the environment; restore defensively if that ever regresses.
            Environment.SetEnvironmentVariable(variable, before);
        }
    }

    [Fact]
    public void FormatServerEndpoint_BracketsIpv6_AndLeavesHostnamesUnbracketed()
    {
        Assert.Equal("[2001:db8::1]:443", TestData.Clone(TestData.Basic(), host: "2001:db8::1").FormatServerEndpoint());
        ShareProfile hostname = TestData.Clone(TestData.Basic(), host: "vpn.example.com");
        Assert.Equal("vpn.example.com:443", hostname.FormatServerEndpoint());
        Assert.Equal("[::1]:8443", TestData.Clone(TestData.Basic(), host: "[::1]", port: 8443).FormatServerEndpoint());
    }
}
