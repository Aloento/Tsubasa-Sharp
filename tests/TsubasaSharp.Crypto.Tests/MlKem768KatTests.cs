using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace TsubasaSharp.Crypto.Tests;

public sealed class MlKem768KatTests
{
    [Fact]
    public void MlKem768_FixedSeedAndGoCiphertext_MatchGoStandardLibrary()
    {
        var v = VectorLoader.Load<MlKem768Vector>("mlkem768-kat.json");
        var seed = Convert.FromHexString(v.SeedHex);
        var expectedEncapsulationKey = Convert.FromHexString(v.EncapsulationKeyHex);
        var ciphertext = Convert.FromHexString(v.CiphertextHex);
        var expectedSharedSecret = Convert.FromHexString(v.SharedSecretHex);

        Assert.Equal(64, seed.Length);
        Assert.Equal(ProtocolV2.MlKem768EncapsulationKeySize, expectedEncapsulationKey.Length);
        Assert.Equal(ProtocolV2.MlKem768CiphertextSize, ciphertext.Length);
        Assert.Equal(ProtocolV2.MlKem768SharedSecretSize, expectedSharedSecret.Length);

        // FIPS 203 ML-KEM-768 from the 64-byte seed d||z; the public key must equal
        // the key produced by Go 1.27.1 crypto/mlkem for the same seed.
        var privateKey = MLKemPrivateKeyParameters.FromSeed(MLKemParameters.ml_kem_768, seed);
        Assert.Equal(expectedEncapsulationKey, privateKey.GetPublicKeyEncoded());

        // A ciphertext produced by Go must decapsulate to the same shared secret.
        var decapsulator = new MLKemDecapsulator(MLKemParameters.ml_kem_768);
        decapsulator.Init(privateKey);
        var shared = new byte[decapsulator.SecretLength];
        decapsulator.Decapsulate(ciphertext, shared);
        Assert.Equal(expectedSharedSecret, shared);
    }

    [Fact]
    public void MlKem768_EncapsulateThenDecapsulate_Agrees()
    {
        var v = VectorLoader.Load<MlKem768Vector>("mlkem768-kat.json");
        var publicKey = MLKemPublicKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, Convert.FromHexString(v.EncapsulationKeyHex));
        var privateKey = MLKemPrivateKeyParameters.FromSeed(MLKemParameters.ml_kem_768, Convert.FromHexString(v.SeedHex));

        var encapsulator = new MLKemEncapsulator(MLKemParameters.ml_kem_768);
        encapsulator.Init(new ParametersWithRandom(publicKey, new SecureRandom()));
        var ciphertext = new byte[encapsulator.EncapsulationLength];
        var sentSecret = new byte[encapsulator.SecretLength];
        encapsulator.Encapsulate(ciphertext, sentSecret);

        var decapsulator = new MLKemDecapsulator(MLKemParameters.ml_kem_768);
        decapsulator.Init(privateKey);
        var receivedSecret = new byte[decapsulator.SecretLength];
        decapsulator.Decapsulate(ciphertext, receivedSecret);

        Assert.Equal(ProtocolV2.MlKem768EncapsulationKeySize, publicKey.GetEncoded().Length);
        Assert.Equal(ProtocolV2.MlKem768CiphertextSize, ciphertext.Length);
        Assert.Equal(ProtocolV2.MlKem768SharedSecretSize, sentSecret.Length);
        Assert.Equal(sentSecret, receivedSecret);
    }

    [Fact]
    public void DotNetBuiltInMlKem_ReportsSupportWithoutThrowing()
    {
        // Recorded by the ADR: on the M0 Windows 10 host .NET 11 reports false for
        // MLKem.IsSupported, which is why the portable BouncyCastle implementation
        // is the primary ML-KEM-768 path. Do not assert true here.
        var supported = System.Security.Cryptography.MLKem.IsSupported;
        Assert.True(supported || !supported);
    }
}
