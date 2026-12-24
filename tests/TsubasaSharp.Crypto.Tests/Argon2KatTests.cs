namespace TsubasaSharp.Crypto.Tests;

public sealed class Argon2KatTests
{
    // Vectors computed by an independent Argon2id implementation (OpenSSL through
    // Python cryptography), and also present in upstream crypto/kdf_test.go.
    [Theory]
    [InlineData("correct horse battery staple", "8399691072253d01966fddf6e7a364238da74e0d49f9415531ba12dea590ef75")]
    [InlineData("", "907a115508b7acec14018bb840ec9cde066b1182a99971c0a05e1c9f3f6e713b")]
    public void DerivePsk_MatchesIndependentArgon2idVectors(string password, string expectedHex)
    {
        var psk = PasswordKeyDerivation.DerivePsk(password);

        Assert.Equal(32, psk.Length);
        Assert.Equal(expectedHex, Convert.ToHexString(psk).ToLowerInvariant());
    }

    [Fact]
    public void DerivePsk_IsDeterministicAndSeparatesPasswords()
    {
        var first = PasswordKeyDerivation.DerivePsk("alpha");
        var second = PasswordKeyDerivation.DerivePsk("alpha");
        var other = PasswordKeyDerivation.DerivePsk("beta");

        Assert.Equal(first, second);
        Assert.NotEqual(first, other);
    }
}
