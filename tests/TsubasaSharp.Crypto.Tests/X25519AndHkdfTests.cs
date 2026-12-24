using System.Security.Cryptography;

namespace TsubasaSharp.Crypto.Tests;

public sealed class X25519AndHkdfTests
{
    private const string AlicePrivate = "77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a";
    private const string AlicePublic = "8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a";
    private const string BobPrivate = "5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb";
    private const string BobPublic = "de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f";
    private const string Shared = "4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742";

    [Fact]
    public void X25519_BuiltIn_MatchesRfc7748Section61()
    {
        // This is the primary path on the M0 Windows host; the suite fails loudly if a
        // future runtime drops support, so the ADR can be revisited rather than silently
        // exercising only the fallback.
        Assert.True(X25519Agreement.BuiltInSupported);

        var shared = X25519Agreement.DeriveSharedSecret(Convert.FromHexString(AlicePrivate), Convert.FromHexString(BobPublic));

        Assert.Equal(Shared, Convert.ToHexString(shared).ToLowerInvariant());

        // GenerateKeyPair fills both spans with a compatible pair.
        Span<byte> privateKey = stackalloc byte[32];
        Span<byte> publicKey = stackalloc byte[32];
        X25519Agreement.GenerateKeyPair(privateKey, publicKey);
        Assert.Contains(privateKey.ToArray(), v => v != 0);
        Assert.Contains(publicKey.ToArray(), v => v != 0);
        Assert.Equal(shared.Length, X25519Agreement.DeriveSharedSecret(privateKey, publicKey).Length);
    }

    [Fact]
    public void X25519_BouncyCastleFallback_MatchesRfc7748Section61()
    {
        var shared = X25519Agreement.DeriveSharedSecretPortable(Convert.FromHexString(AlicePrivate), Convert.FromHexString(BobPublic));
        Assert.Equal(Shared, Convert.ToHexString(shared).ToLowerInvariant());

        var agreement = X25519Agreement.DeriveSharedSecretPortable(Convert.FromHexString(BobPrivate), Convert.FromHexString(AlicePublic));
        Assert.Equal(Shared, Convert.ToHexString(agreement).ToLowerInvariant());
    }

    [Fact]
    public void Hkdf_MatchesRfc5869TestCase1()
    {
        var ikm = Enumerable.Repeat((byte)0x0B, 22).ToArray();
        var salt = Convert.FromHexString("000102030405060708090a0b0c");
        var info = Convert.FromHexString("f0f1f2f3f4f5f6f7f8f9");

        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        Assert.Equal("077709362c2e32df0ddc3f0dc47bba6390b6c73bb50f9c3122ec844ad7c2b3e5", Convert.ToHexString(prk).ToLowerInvariant());

        var okm = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 42, salt, info);
        Assert.Equal("3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865", Convert.ToHexString(okm).ToLowerInvariant());
    }

    [Fact]
    public void SessionSchedule_MatchesIndependentGoOracle_IncludingUpgrade()
    {
        var v = VectorLoader.Load<SessionKeyVector>("session-key-schedule.json");
        var initial = SessionKeySchedule.DeriveInitial(
            Convert.FromHexString(v.PskHex),
            Convert.FromHexString(v.X25519SharedSecretHex),
            Convert.FromHexString(v.EphemeralClientPublicHex),
            Convert.FromHexString(v.EphemeralServerPublicHex),
            v.Version,
            v.SharedCapabilities);

        Assert.Equal(v.ClientToServerKeyHex, Convert.ToHexString(initial.ClientToServer).ToLowerInvariant());
        Assert.Equal(v.ServerToClientKeyHex, Convert.ToHexString(initial.ServerToClient).ToLowerInvariant());
        Assert.NotNull(initial.Chain);
        Assert.Equal(v.ChainKeyHex, Convert.ToHexString(initial.Chain!).ToLowerInvariant());

        var shared = Convert.FromHexString(v.MlKemSharedSecretHex);
        var ek = Convert.FromHexString(v.MlKemEncapsulationKeyHex);
        var ct = Convert.FromHexString(v.MlKemCiphertextHex);

        // Ordinary two-phase upgrade: sha256(ek||ct), no hybrid label.
        var upgraded = SessionKeySchedule.DeriveUpgraded(initial.Chain!, shared, ek, ct);
        Assert.Equal(v.UpgradedClientToServerKeyHex, Convert.ToHexString(upgraded.ClientToServer).ToLowerInvariant());
        Assert.Equal(v.UpgradedServerToClientKeyHex, Convert.ToHexString(upgraded.ServerToClient).ToLowerInvariant());

        // One-round-trip hybrid handshake hashes label||ek||ct.
        var hybrid = SessionKeySchedule.DeriveHybridUpgraded(initial.Chain!, shared, ek, ct);
        Assert.Equal(v.HybridUpgradedClientToServerKeyHex, Convert.ToHexString(hybrid.ClientToServer).ToLowerInvariant());
        Assert.Equal(v.HybridUpgradedServerToClientKeyHex, Convert.ToHexString(hybrid.ServerToClient).ToLowerInvariant());
        var labelled = new byte[18 + ek.Length + ct.Length]; // "tsubasa-hybrid-v1|" is 18 ASCII bytes
        "tsubasa-hybrid-v1|"u8.CopyTo(labelled);
        ek.CopyTo(labelled, 18);
        ct.CopyTo(labelled, 18 + ek.Length);
        var fromTranscript = SessionKeySchedule.DeriveUpgradedFromTranscript(initial.Chain!, shared, labelled);
        Assert.Equal(hybrid.ClientToServer, fromTranscript.ClientToServer);
        Assert.Equal(hybrid.ServerToClient, fromTranscript.ServerToClient);
    }

    [Fact]
    public void SessionSchedule_WithoutPqCapability_HasNoChainKey_AndHonoursSharedBits()
    {
        var v = VectorLoader.Load<SessionKeyVector>("session-key-schedule.json");
        var noPq = SessionKeySchedule.DeriveInitial(
            Convert.FromHexString(v.PskHex),
            Convert.FromHexString(v.X25519SharedSecretHex),
            Convert.FromHexString(v.EphemeralClientPublicHex),
            Convert.FromHexString(v.EphemeralServerPublicHex),
            v.Version,
            ProtocolV2.CapStream);

        Assert.Null(noPq.Chain);
        // Keys before the optional chain are independent of capabilities.
        Assert.Equal(v.ClientToServerKeyHex, Convert.ToHexString(noPq.ClientToServer).ToLowerInvariant());
        Assert.Equal(v.ServerToClientKeyHex, Convert.ToHexString(noPq.ServerToClient).ToLowerInvariant());
    }
}
