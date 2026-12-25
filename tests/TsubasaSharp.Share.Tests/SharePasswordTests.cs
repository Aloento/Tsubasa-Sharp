using System.Buffers.Text;

namespace TsubasaSharp.Share.Tests;

public sealed class SharePasswordTests
{
    [Fact]
    public void Generate_Default_Is32RandomBytesAsUnpaddedBase64Url()
    {
        string password = SharePassword.Generate();

        Assert.Equal(43, password.Length);
        Assert.All(password, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_'));
        byte[] decoded = Base64Url.DecodeFromChars(password);
        Assert.Equal(SharePassword.DefaultBytes, decoded.Length);
        Assert.Equal(32, decoded.Length);
        Assert.Equal(password, Base64Url.EncodeToString(decoded));
        Assert.DoesNotContain("=", password);
    }

    [Fact]
    public void Generate_ManyCalls_AreDistinct()
    {
        string[] values = Enumerable.Range(0, 32).Select(_ => SharePassword.Generate()).ToArray();

        Assert.Equal(32, values.Distinct(StringComparer.Ordinal).Count());
        Assert.All(values, value => Assert.True(value.Length >= 43));
    }

    [Theory]
    [InlineData(32, 43)]
    [InlineData(33, 44)]
    [InlineData(48, 64)]
    [InlineData(64, 86)]
    [InlineData(1024, 1366)]
    public void Generate_RespectsRequestedSize(int byteCount, int expectedChars)
    {
        string password = SharePassword.Generate(byteCount);

        Assert.Equal(expectedChars, password.Length);
        Assert.Equal(byteCount, Base64Url.DecodeFromChars(password).Length);
        Assert.DoesNotContain("=", password);
        Assert.DoesNotContain("+", password);
        Assert.DoesNotContain("/", password);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(31)]
    [InlineData(1025)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public void Generate_RejectsSizesOutsideRange(int byteCount)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SharePassword.Generate(byteCount));
    }

    [Fact]
    public void GeneratedPasswords_AreAcceptedByShareUriRoundTrip()
    {
        foreach (int byteCount in new[] { 32, 48, 64 })
        {
            ShareProfile profile = TestData.Clone(TestData.Basic(), password: SharePassword.Generate(byteCount));
            ShareProfile decoded = ShareUriCodec.Decode(ShareUriCodec.Encode(profile));

            Assert.Equal(profile.Password, decoded.Password);
            Assert.Equal(byteCount, Base64Url.DecodeFromChars(decoded.Password).Length);
        }
    }
}
