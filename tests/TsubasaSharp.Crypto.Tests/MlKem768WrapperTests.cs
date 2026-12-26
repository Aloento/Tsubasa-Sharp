namespace TsubasaSharp.Crypto.Tests;

public sealed class MlKem768WrapperTests
{
    [Fact]
    public void ManagedWrapper_AgreesWithCheckedInGoVector()
    {
        var v = VectorLoader.Load<MlKem768Vector>("mlkem768-kat.json");
        var seed = Convert.FromHexString(v.SeedHex);
        var ciphertext = Convert.FromHexString(v.CiphertextHex);
        var expectedShared = Convert.FromHexString(v.SharedSecretHex);
        var pair = MlKem768.DeriveKeyPair(seed);
        Assert.Equal(Convert.FromHexString(v.EncapsulationKeyHex), pair.EncapsulationKey);
        Assert.Equal(expectedShared, pair.Decapsulate(ciphertext));

        var generated = MlKem768.Encapsulate(pair.EncapsulationKey);
        Assert.Equal(ProtocolV2.MlKem768CiphertextSize, generated.Ciphertext.Length);
        Assert.Equal(ProtocolV2.MlKem768SharedSecretSize, generated.SharedSecret.Length);
        Assert.Equal(generated.SharedSecret, pair.Decapsulate(generated.Ciphertext));
    }

    [Fact]
    public void ManagedWrapper_GeneratesDistinctPairsAndRejectsWrongSizes()
    {
        var a = MlKem768.GenerateKeyPair();
        var b = MlKem768.GenerateKeyPair();
        Assert.Equal(ProtocolV2.MlKem768EncapsulationKeySize, a.EncapsulationKey.Length);
        Assert.NotEqual(a.EncapsulationKey, b.EncapsulationKey);
        Assert.ThrowsAny<Exception>(() => a.Decapsulate(new byte[ProtocolV2.MlKem768CiphertextSize - 1]));
        Assert.ThrowsAny<Exception>(() => MlKem768.Encapsulate(new byte[ProtocolV2.MlKem768EncapsulationKeySize - 1]));
        Assert.ThrowsAny<Exception>(() => MlKem768.DeriveKeyPair(new byte[63]));
        // Modulus check: the first 12-bit coefficient is 3329 (q), not below q.
        var badModulus = new byte[ProtocolV2.MlKem768EncapsulationKeySize];
        badModulus[0] = 0x01;
        badModulus[1] = 0x0D;
        Assert.ThrowsAny<Exception>(() => MlKem768.Encapsulate(badModulus));
    }
}
