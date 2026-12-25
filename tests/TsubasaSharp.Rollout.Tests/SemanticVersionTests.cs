namespace TsubasaSharp.Rollout.Tests;

public sealed class SemanticVersionTests
{
    [Theory]
    [InlineData("0.0.0")]
    [InlineData("1.2.3")]
    [InlineData("10.20.30")]
    [InlineData("1.0.0-alpha")]
    [InlineData("1.0.0-alpha.1")]
    [InlineData("1.0.0-0.3.7")]
    [InlineData("1.0.0-x.7.z.92")]
    [InlineData("1.0.0-alpha-1")]
    [InlineData("1.0.0+20130313144700")]
    [InlineData("1.0.0-beta+exp.sha.5114f85")]
    public void Parse_ValidVersion_RoundTrips(string text)
    {
        var version = SemanticVersion.Parse(text);

        Assert.Equal(text, version.ToString());
        Assert.True(SemanticVersion.TryParse(text, out var reparsed));
        Assert.Equal(version, reparsed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("v1.2.3")]
    [InlineData("01.2.3")]
    [InlineData("1.02.3")]
    [InlineData("1.2.03")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3+")]
    [InlineData("1.2.3-alpha..1")]
    [InlineData("1.2.3-alpha.01")]
    [InlineData("1.2.3-01")]
    [InlineData("1.2.3-alpha_1")]
    [InlineData("1.2.3+build..1")]
    [InlineData("1.2.3+build+more")]
    [InlineData(" 1.2.3")]
    [InlineData("1.2.3 ")]
    [InlineData("a.b.c")]
    [InlineData("1.2.x")]
    public void TryParse_InvalidVersion_ReturnsFalse(string text)
    {
        Assert.False(SemanticVersion.TryParse(text, out _));
        Assert.Throws<FormatException>(() => SemanticVersion.Parse(text));
    }

    [Fact]
    public void CompareTo_FollowsSemVerPrecedence()
    {
        string[] ordered =
        [
            "1.0.0-alpha",
            "1.0.0-alpha.1",
            "1.0.0-alpha.beta",
            "1.0.0-beta",
            "1.0.0-beta.2",
            "1.0.0-beta.11",
            "1.0.0-rc.1",
            "1.0.0",
            "1.0.1",
            "1.1.0",
            "2.0.0",
        ];

        for (var i = 0; i < ordered.Length; i++)
        {
            for (var j = 0; j < ordered.Length; j++)
            {
                var left = SemanticVersion.Parse(ordered[i]);
                var right = SemanticVersion.Parse(ordered[j]);
                Assert.Equal(Math.Sign(i - j), Math.Sign(left.CompareTo(right)));
                Assert.Equal(i == j, left == right);
                Assert.Equal(i < j, left < right);
                Assert.Equal(i > j, left > right);
                Assert.Equal(i <= j, left <= right);
                Assert.Equal(i >= j, left >= right);
            }
        }
    }

    [Fact]
    public void EqualityAndHashCode_IgnoreBuildMetadata()
    {
        var plain = SemanticVersion.Parse("1.2.3-alpha");
        var withBuild = SemanticVersion.Parse("1.2.3-alpha+build.5");
        var otherBuild = SemanticVersion.Parse("1.2.3-alpha+other");

        Assert.Equal(plain, withBuild);
        Assert.Equal(withBuild, otherBuild);
        Assert.Equal(plain.GetHashCode(), withBuild.GetHashCode());
        Assert.Equal(0, plain.CompareTo(withBuild));
        Assert.Equal("1.2.3-alpha+build.5", withBuild.ToString());
        Assert.True(withBuild.IsPrerelease);
        Assert.False(SemanticVersion.Parse("1.2.3").IsPrerelease);
    }

    [Fact]
    public void Constructor_RejectsInvalidPrereleaseAndBuildMetadata()
    {
        Assert.Throws<ArgumentException>(() => new SemanticVersion(1, 0, 0, "01"));
        Assert.Throws<ArgumentException>(() => new SemanticVersion(1, 0, 0, "alpha..1"));
        Assert.Throws<ArgumentException>(() => new SemanticVersion(1, 0, 0, "alpha_1"));
        Assert.Throws<ArgumentException>(() => new SemanticVersion(1, 0, 0, null, "build..1"));
        Assert.Throws<ArgumentException>(() => new SemanticVersion(1, 0, 0, null, "build+1"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SemanticVersion(-1, 0, 0));
    }
}
