using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace TsubasaSharp.Crypto;

/// <summary>The ciphertext and shared secret produced by one ML-KEM-768 encapsulation.</summary>
public sealed record MlKemEncapsulationResult(byte[] Ciphertext, byte[] SharedSecret);

/// <summary>
/// ML-KEM-768 key pair produced from the 64-byte FIPS 203 seed d||z. The public
/// key is kept as encoded bytes so it can be placed on the wire without asking
/// the key object again. The private key never leaves this object.
/// </summary>
public sealed class MlKem768KeyPair
{
    private readonly MLKemPrivateKeyParameters _privateKey;
    private readonly byte[] _encapsulationKey;

    internal MlKem768KeyPair(MLKemPrivateKeyParameters privateKey, byte[] encapsulationKey)
    {
        _privateKey = privateKey;
        _encapsulationKey = encapsulationKey;
    }

    /// <summary>The 1184-byte FIPS 203 encapsulation key.</summary>
    public byte[] EncapsulationKey => _encapsulationKey.ToArray();

    /// <summary>Returns a copy of the public key for callers that keep it in a fixed buffer.</summary>
    public void CopyEncapsulationKey(Span<byte> destination) => _encapsulationKey.CopyTo(destination);

    /// <summary>Decapsulates a 1088-byte ciphertext and returns the 32-byte shared secret.</summary>
    public byte[] Decapsulate(ReadOnlySpan<byte> ciphertext)
    {
        if (ciphertext.Length != ProtocolV2.MlKem768CiphertextSize)
            throw new CryptographicException($"ML-KEM-768 ciphertext must be {ProtocolV2.MlKem768CiphertextSize} bytes");
        try
        {
            var decapsulator = new MLKemDecapsulator(MLKemParameters.ml_kem_768);
            decapsulator.Init(_privateKey);
            var shared = new byte[decapsulator.SecretLength];
            decapsulator.Decapsulate(ciphertext.ToArray(), shared);
            return shared;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new CryptographicException("ML-KEM-768 decapsulation failed", ex);
        }
    }
}

/// <summary>
/// FIPS 203 ML-KEM-768 through the portable BouncyCastle implementation, the
/// same primitive the checked-in Go interoperability vectors exercise. Used by
/// the post-quantum session upgrade and the one-round-trip hybrid handshake.
/// </summary>
public static class MlKem768
{
    public const int SeedSize = 64;
    public const int EncapsulationKeySize = ProtocolV2.MlKem768EncapsulationKeySize;
    public const int CiphertextSize = ProtocolV2.MlKem768CiphertextSize;
    public const int SharedSecretSize = ProtocolV2.MlKem768SharedSecretSize;

    /// <summary>Generates a fresh key pair from the system random source.</summary>
    public static MlKem768KeyPair GenerateKeyPair()
    {
        Span<byte> seed = stackalloc byte[SeedSize];
        RandomNumberGenerator.Fill(seed);
        var pair = DeriveKeyPair(seed);
        seed.Clear();
        return pair;
    }

    /// <summary>Derives the deterministic FIPS 203 key pair for a 64-byte seed d||z.</summary>
    public static MlKem768KeyPair DeriveKeyPair(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != SeedSize)
            throw new CryptographicException($"ML-KEM-768 seed must be {SeedSize} bytes");
        try
        {
            var privateKey = MLKemPrivateKeyParameters.FromSeed(MLKemParameters.ml_kem_768, seed.ToArray());
            var publicKey = privateKey.GetPublicKeyEncoded();
            if (publicKey.Length != EncapsulationKeySize)
                throw new CryptographicException("ML-KEM-768 key generation produced an unexpected public key length");
            return new MlKem768KeyPair(privateKey, publicKey);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not CryptographicException)
        {
            throw new CryptographicException("ML-KEM-768 key generation failed", ex);
        }
    }

    /// <summary>Encapsulates to an 1184-byte encapsulation key using the system random source.</summary>
    public static MlKemEncapsulationResult Encapsulate(ReadOnlySpan<byte> encapsulationKey)
    {
        if (encapsulationKey.Length != EncapsulationKeySize)
            throw new CryptographicException($"ML-KEM-768 encapsulation key must be {EncapsulationKeySize} bytes");
        if (!HasValidModuli(encapsulationKey))
            throw new CryptographicException("ML-KEM-768 encapsulation key fails the FIPS 203 modulus check");
        try
        {
            var publicKey = MLKemPublicKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, encapsulationKey.ToArray());
            var encapsulator = new MLKemEncapsulator(MLKemParameters.ml_kem_768);
            encapsulator.Init(new ParametersWithRandom(publicKey, new SecureRandom()));
            var ciphertext = new byte[encapsulator.EncapsulationLength];
            var shared = new byte[encapsulator.SecretLength];
            encapsulator.Encapsulate(ciphertext, shared);
            if (ciphertext.Length != CiphertextSize || shared.Length != SharedSecretSize)
                throw new CryptographicException("ML-KEM-768 encapsulation produced an unexpected length");
            return new MlKemEncapsulationResult(ciphertext, shared);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not CryptographicException)
        {
            throw new CryptographicException("ML-KEM-768 encapsulation failed", ex);
        }
    }
    /// <summary>
    /// FIPS 203 modulus check of an ML-KEM-768 encapsulation key: each of the 768
    /// packed 12-bit coefficients of t-hat (the first 1152 bytes; the last 32 are
    /// the seed rho) must be below q = 3329. BouncyCastle's FromEncoding checks the
    /// length only, while the Go standard library rejects such keys, so the check
    /// is done here before encapsulation.
    /// </summary>
    private static bool HasValidModuli(ReadOnlySpan<byte> encapsulationKey)
    {
        for (int offset = 0; offset < EncapsulationKeySize - 32; offset += 3)
        {
            int first = encapsulationKey[offset] | ((encapsulationKey[offset + 1] & 0x0F) << 8);
            int second = (encapsulationKey[offset + 1] >> 4) | (encapsulationKey[offset + 2] << 4);
            if (first >= 3329 || second >= 3329) return false;
        }
        return true;
    }
}
