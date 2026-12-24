using System.Security.Cryptography;
using TsubasaSharp.Crypto;
using Org.BouncyCastle.Crypto.Parameters;

namespace TsubasaSharp.Protocol;

internal static class X25519KeyUtility
{
    public static byte[] DerivePublicKey(ReadOnlySpan<byte> privateKey)
    {
        if (privateKey.Length != 32) throw new ArgumentException("X25519 private key must be 32 bytes", nameof(privateKey));
        if (X25519Agreement.BuiltInSupported)
        {
            using var key = X25519DiffieHellman.ImportPrivateKey(privateKey);
            var pub = new byte[32];
            key.ExportPublicKey(pub);
            return pub;
        }
        var generated = new X25519PrivateKeyParameters(privateKey.ToArray(), 0).GeneratePublicKey();
        return generated.GetEncoded();
    }

    public static bool TryDeriveSharedSecret(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> peerPublicKey, out byte[] shared)
    {
        shared = Array.Empty<byte>();
        if (privateKey.Length != 32 || peerPublicKey.Length != 32) return false;
        try
        {
            byte[] secret = X25519Agreement.DeriveSharedSecret(privateKey, peerPublicKey);
            if (secret.Length != 32 || IsAllZero(secret)) return false;
            shared = secret;
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsAllZero(ReadOnlySpan<byte> bytes)
    {
        byte any = 0;
        foreach (byte b in bytes) any |= b;
        return any == 0;
    }
}
