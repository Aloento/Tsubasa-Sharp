using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Parameters;
using BcX25519Agreement = Org.BouncyCastle.Crypto.Agreement.X25519Agreement;
using Org.BouncyCastle.Security;

namespace TsubasaSharp.Crypto;

/// <summary>
/// X25519 for the v2 ephemeral exchange. Prefers .NET 11's X25519DiffieHellman;
/// falls back to BouncyCastle on a platform where the runtime reports it unsupported.
/// </summary>
public static class X25519Agreement
{
    public const int KeySize = 32;
    public const int SharedSecretSize = 32;

    public static bool BuiltInSupported => X25519DiffieHellman.IsSupported;

    public static void GenerateKeyPair(Span<byte> privateKey, Span<byte> publicKey)
    {
        if (privateKey.Length != KeySize) throw new ArgumentException("X25519 private key must be 32 bytes", nameof(privateKey));
        if (publicKey.Length != KeySize) throw new ArgumentException("X25519 public key must be 32 bytes", nameof(publicKey));

        if (BuiltInSupported)
        {
            using var key = X25519DiffieHellman.GenerateKey();
            key.ExportPrivateKey(privateKey);
            key.ExportPublicKey(publicKey);
            return;
        }

        var generated = new X25519PrivateKeyParameters(new SecureRandom());
        generated.GetEncoded().AsSpan().CopyTo(privateKey);
        generated.GeneratePublicKey().GetEncoded().AsSpan().CopyTo(publicKey);
    }

    /// <summary>Returns the raw 32-byte X25519 shared secret (the RFC 7748 output, not a hash of it).</summary>
    public static byte[] DeriveSharedSecret(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> peerPublicKey)
    {
        ValidateKey(privateKey, nameof(privateKey));
        ValidateKey(peerPublicKey, nameof(peerPublicKey));

        if (BuiltInSupported)
        {
            using var own = X25519DiffieHellman.ImportPrivateKey(privateKey);
            using var peer = X25519DiffieHellman.ImportPublicKey(peerPublicKey);
            var shared = new byte[SharedSecretSize];
            own.DeriveRawSecretAgreement(peer, shared);
            return shared;
        }

        return DeriveSharedSecretPortable(privateKey, peerPublicKey);
    }

    /// <summary>BouncyCastle path, kept public so tests can exercise the fallback on a host where the built-in is supported.</summary>
    public static byte[] DeriveSharedSecretPortable(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> peerPublicKey)
    {
        ValidateKey(privateKey, nameof(privateKey));
        ValidateKey(peerPublicKey, nameof(peerPublicKey));

        var own = new X25519PrivateKeyParameters(privateKey.ToArray(), 0);
        var peer = new X25519PublicKeyParameters(peerPublicKey.ToArray(), 0);
        var agreement = new BcX25519Agreement();
        agreement.Init(own);
        var shared = new byte[SharedSecretSize];
        agreement.CalculateAgreement(peer, shared, 0);
        return shared;
    }

    private static void ValidateKey(ReadOnlySpan<byte> key, string paramName)
    {
        if (key.Length != KeySize) throw new ArgumentException("X25519 key must be 32 bytes", paramName);
    }
}
