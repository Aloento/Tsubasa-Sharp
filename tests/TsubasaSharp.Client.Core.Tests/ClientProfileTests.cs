namespace TsubasaSharp.Client.Core.Tests;

public sealed class ClientProfileTests
{
    private static ClientProfile LossyProfile => ClientProfile.DefaultLossy;

    [Fact]
    public void DefaultLossy_ExposesRequestedMeasuredCandidateValues()
    {
        ClientProfile profile = ClientProfile.DefaultLossy;

        Assert.Equal("lossy-v1", profile.Name);
        Assert.Equal("127.0.0.1", profile.ServerHost);
        Assert.Equal(443, profile.ServerPort);
        Assert.Equal("TSUBASA_PASSWORD", profile.PasswordEnvironmentVariable);
        Assert.Equal(16, profile.FecGeneration);
        Assert.Equal(8, profile.FecRepairs);
        Assert.False(profile.Harq);
        Assert.False(profile.Reorder);
        Assert.Equal(ObfsPrefix.Off, profile.ObfsPrefix);
        profile.Validate();
    }

    [Fact]
    public void Basic_IsValid_AndLeavesFecAndHarqOff()
    {
        ClientProfile profile = ClientProfile.Basic;

        Assert.Equal("basic-v1", profile.Name);
        Assert.Equal(16, profile.FecGeneration);
        Assert.Equal(0, profile.FecRepairs);
        Assert.False(profile.Harq);
        Assert.False(profile.Reorder);
        Assert.Equal(ObfsPrefix.Off, profile.ObfsPrefix);
        Assert.Equal("TSUBASA_PASSWORD", profile.PasswordEnvironmentVariable);
        profile.Validate();
        Assert.NotEqual(ClientProfile.DefaultLossy, profile);
    }

    [Theory]
    [InlineData(1, 0, false)]
    [InlineData(256, 0, false)]
    [InlineData(1, 256, true)]
    [InlineData(256, 256, true)]
    [InlineData(16, 8, true)]
    public void Validate_AcceptsFecBoundaries(int generation, int repairs, bool harq)
    {
        ClientProfile profile = LossyProfile with { FecGeneration = generation, FecRepairs = repairs, Harq = harq };

        profile.Validate();
        Assert.Equal(generation, profile.FecGeneration);
        Assert.Equal(repairs, profile.FecRepairs);
        Assert.Equal(harq, profile.Harq);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(257)]
    [InlineData(int.MaxValue)]
    public void Validate_RejectsFecGenerationOutsideRange(int generation)
    {
        ClientProfile profile = LossyProfile with { FecGeneration = generation };

        ClientProfileValidationException error = Assert.Throws<ClientProfileValidationException>(profile.Validate);
        Assert.Equal(nameof(ClientProfile.FecGeneration), error.Field);
        Assert.Equal(nameof(ClientProfile.FecGeneration), error.ParamName);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(257)]
    [InlineData(int.MaxValue)]
    public void Validate_RejectsFecRepairsOutsideRange(int repairs)
    {
        ClientProfile profile = LossyProfile with { FecRepairs = repairs };

        ClientProfileValidationException error = Assert.Throws<ClientProfileValidationException>(profile.Validate);
        Assert.Equal(nameof(ClientProfile.FecRepairs), error.Field);
    }

    [Fact]
    public void Validate_HarqRequiresPositiveRepairs()
    {
        ClientProfile invalid = LossyProfile with { FecRepairs = 0, Harq = true };

        ClientProfileValidationException error = Assert.Throws<ClientProfileValidationException>(invalid.Validate);
        Assert.Equal(nameof(ClientProfile.FecRepairs), error.Field);

        (LossyProfile with { FecRepairs = 0, Harq = false }).Validate();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(int.MaxValue)]
    public void Validate_RejectsServerPortOutsideRange(int port)
    {
        ClientProfile profile = LossyProfile with { ServerPort = port };

        ClientProfileValidationException error = Assert.Throws<ClientProfileValidationException>(profile.Validate);
        Assert.Equal(nameof(ClientProfile.ServerPort), error.Field);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(65535)]
    public void Validate_AcceptsServerPortBoundaries(int port)
    {
        ClientProfile profile = LossyProfile with { ServerPort = port };

        profile.Validate();
        Assert.Equal(port, profile.ServerPort);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" example.com")]
    [InlineData("example.com ")]
    [InlineData("example .com")]
    [InlineData("example.com\n")]
    [InlineData("exa\tmple.com")]
    public void Validate_RejectsHostWithWhitespaceOrEmpty(string? host)
    {
        ClientProfile profile = LossyProfile with { ServerHost = host! };

        ClientProfileValidationException error = Assert.Throws<ClientProfileValidationException>(profile.Validate);
        Assert.Equal(nameof(ClientProfile.ServerHost), error.Field);
    }

    [Theory]
    [InlineData("example.com")]
    [InlineData("203.0.113.7")]
    [InlineData("::1")]
    [InlineData("[2001:db8::1]")]
    public void Validate_AcceptsNonWhitespaceHosts(string host)
    {
        ClientProfile profile = LossyProfile with { ServerHost = host };

        profile.Validate();
        Assert.Equal(host, profile.ServerHost);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("tSubasa")]
    [InlineData("1PASSWORD")]
    [InlineData("TSUBASA-PASSWORD")]
    [InlineData("TSUBASA PASSWORD")]
    [InlineData("TÜBASA_PASSWORD")]
    [InlineData("TSUBASA_PASSWORD\n")]
    [InlineData(" TSUBASA_PASSWORD")]
    public void Validate_RejectsPasswordEnvironmentVariableThatIsNotUppercaseIdentifier(string? variable)
    {
        ClientProfile profile = LossyProfile with { PasswordEnvironmentVariable = variable! };

        ClientProfileValidationException error = Assert.Throws<ClientProfileValidationException>(profile.Validate);
        Assert.Equal(nameof(ClientProfile.PasswordEnvironmentVariable), error.Field);
    }

    [Theory]
    [InlineData("A")]
    [InlineData("TSUBASA_PASSWORD")]
    [InlineData("PASSWORD_2")]
    public void Validate_AcceptsUppercasePasswordEnvironmentIdentifier(string variable)
    {
        ClientProfile profile = LossyProfile with { PasswordEnvironmentVariable = variable };

        profile.Validate();
        Assert.Equal(variable, profile.PasswordEnvironmentVariable);
    }

    [Fact]
    public void Validate_EnforcesPasswordEnvironmentVariableLengthLimit()
    {
        (LossyProfile with { PasswordEnvironmentVariable = new string('A', ClientProfile.MaxEnvironmentVariableLength) }).Validate();
        ClientProfile tooLong = LossyProfile with { PasswordEnvironmentVariable = new string('A', ClientProfile.MaxEnvironmentVariableLength + 1) };

        ClientProfileValidationException error = Assert.Throws<ClientProfileValidationException>(tooLong.Validate);
        Assert.Equal(nameof(ClientProfile.PasswordEnvironmentVariable), error.Field);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" padded")]
    [InlineData("trailing ")]
    [InlineData("bad\nname")]
    public void Validate_RejectsEmptyOrUncleanName(string? name)
    {
        ClientProfile profile = LossyProfile with { Name = name! };

        ClientProfileValidationException error = Assert.Throws<ClientProfileValidationException>(profile.Validate);
        Assert.Equal(nameof(ClientProfile.Name), error.Field);
    }

    [Fact]
    public void Validate_AcceptsReadableNameAndEnforcesLengthLimit()
    {
        (LossyProfile with { Name = "My 中文 Profile" }).Validate();
        (LossyProfile with { Name = new string('x', ClientProfile.MaxNameLength) }).Validate();
        ClientProfile tooLong = LossyProfile with { Name = new string('x', ClientProfile.MaxNameLength + 1) };

        ClientProfileValidationException error = Assert.Throws<ClientProfileValidationException>(tooLong.Validate);
        Assert.Equal(nameof(ClientProfile.Name), error.Field);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(99)]
    public void Validate_RejectsUndefinedObfsPrefix(int value)
    {
        ClientProfile profile = LossyProfile with { ObfsPrefix = (ObfsPrefix)value };

        ClientProfileValidationException error = Assert.Throws<ClientProfileValidationException>(profile.Validate);
        Assert.Equal(nameof(ClientProfile.ObfsPrefix), error.Field);
    }
}
