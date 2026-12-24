using System.Buffers.Binary;
using System.Security.Cryptography;

namespace TsubasaSharp.Crypto;

/// <summary>Keys of the handshake-created phase (phase 0) and the optional PQ chain key.</summary>
public sealed record InitialKeyMaterial(byte[] ClientToServer, byte[] ServerToClient, byte[]? Chain);

/// <summary>Keys of the post-quantum phase (phase 1).</summary>
public sealed record UpgradedKeyMaterial(byte[] ClientToServer, byte[] ServerToClient);

/// <summary>
/// HKDF-SHA256 key schedule of Tsubasa v2. This mirrors the labels and input order
/// of the wire specification: HKDF-Extract(IKM = X25519 output, salt = PSK), then
/// HKDF-Expand with direction labels and the full ephemeral transcript.
/// All inputs are raw bytes; labels are ASCII and never locale-dependent.
/// </summary>
public static class SessionKeySchedule
{
    public const int KeySize = 32;

    private static readonly byte[] LabelC2S = "tsubasa key c2s "u8.ToArray();
    private static readonly byte[] LabelS2C = "tsubasa key s2c "u8.ToArray();
    private static readonly byte[] LabelChain = "tsubasa chain v1|"u8.ToArray();
    private static readonly byte[] LabelHybrid = "tsubasa-hybrid-v1|"u8.ToArray();
    private static readonly byte[] LabelPqContext = "pq v1|"u8.ToArray();

    /// <summary>
    /// Phase-0 keys. The chain key is derived exactly when the shared capability set
    /// contains CapPQ (bit 0), as in the reference implementation.
    /// </summary>
    public static InitialKeyMaterial DeriveInitial(
        ReadOnlySpan<byte> psk,
        ReadOnlySpan<byte> x25519SharedSecret,
        ReadOnlySpan<byte> ephemeralClientPublic,
        ReadOnlySpan<byte> ephemeralServerPublic,
        byte version,
        ulong sharedCapabilities)
    {
        RequireSize(psk, 32, nameof(psk));
        RequireSize(x25519SharedSecret, 32, nameof(x25519SharedSecret));

        var transcript = new byte[ephemeralClientPublic.Length + ephemeralServerPublic.Length + 1];
        ephemeralClientPublic.CopyTo(transcript);
        ephemeralServerPublic.CopyTo(transcript.AsSpan(ephemeralClientPublic.Length));
        transcript[^1] = version;

        byte[] prk = HKDF.Extract(HashAlgorithmName.SHA256, x25519SharedSecret.ToArray(), psk.ToArray());

        // context = "v0|" || ephC || ephS || version
        var context = new byte[3 + transcript.Length];
        "v0|"u8.CopyTo(context);
        transcript.CopyTo(context.AsSpan(3));
        var (c2s, s2c) = ExpandDirections(prk, context);

        byte[]? chain = null;
        if ((sharedCapabilities & ProtocolV2.CapPq) != 0)
        {
            var caps = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(caps, sharedCapabilities);
            // info = "tsubasa chain v1|" || ephC || ephS || version || sharedCapsLE
            var info = new byte[LabelChain.Length + transcript.Length + 8];
            LabelChain.CopyTo(info, 0);
            transcript.CopyTo(info.AsSpan(LabelChain.Length));
            caps.CopyTo(info.AsSpan(LabelChain.Length + transcript.Length));
            chain = HKDF.Expand(HashAlgorithmName.SHA256, prk, KeySize, info);
        }

        return new InitialKeyMaterial(c2s, s2c, chain);
    }

    /// <summary>
    /// Ordinary two-phase ML-KEM-768 upgrade (PROTOCOL.md §6): HKDF-Extract(
    /// IKM = ML-KEM shared secret, salt = phase-0 chain), then expand directions
    /// with "tsubasa key {c2s|s2c} pq v1|" || SHA-256(ek || ct). Upstream
    /// link/pq.go passes the raw key||ct transcript to Session.Upgrade.
    /// </summary>
    public static UpgradedKeyMaterial DeriveUpgraded(
        ReadOnlySpan<byte> chainKey,
        ReadOnlySpan<byte> mlKemSharedSecret,
        ReadOnlySpan<byte> mlKemEncapsulationKey,
        ReadOnlySpan<byte> mlKemCiphertext)
    {
        var transcript = new byte[mlKemEncapsulationKey.Length + mlKemCiphertext.Length];
        mlKemEncapsulationKey.CopyTo(transcript);
        mlKemCiphertext.CopyTo(transcript.AsSpan(mlKemEncapsulationKey.Length));
        return DeriveUpgradedFromTranscript(chainKey, mlKemSharedSecret, transcript);
    }

    /// <summary>
    /// One-round-trip hybrid handshake upgrade (crypto/hybrid.go): the transcript
    /// hashed by the upgrade is "tsubasa-hybrid-v1|" || ek || ct.
    /// </summary>
    public static UpgradedKeyMaterial DeriveHybridUpgraded(
        ReadOnlySpan<byte> chainKey,
        ReadOnlySpan<byte> mlKemSharedSecret,
        ReadOnlySpan<byte> mlKemEncapsulationKey,
        ReadOnlySpan<byte> mlKemCiphertext)
    {
        var transcript = Concat(LabelHybrid, mlKemEncapsulationKey, mlKemCiphertext);
        return DeriveUpgradedFromTranscript(chainKey, mlKemSharedSecret, transcript);
    }

    /// <summary>
    /// Upstream Session.Upgrade(shared, transcript): the caller supplies the exact
    /// public transcript bytes to hash (raw ek||ct for an ordinary upgrade, or the
    /// already-labelled transcript for a hybrid handshake).
    /// </summary>
    public static UpgradedKeyMaterial DeriveUpgradedFromTranscript(
        ReadOnlySpan<byte> chainKey,
        ReadOnlySpan<byte> mlKemSharedSecret,
        ReadOnlySpan<byte> transcript)
    {
        RequireSize(chainKey, 32, nameof(chainKey));
        RequireSize(mlKemSharedSecret, 32, nameof(mlKemSharedSecret));

        var h = SHA256.HashData(transcript);
        var context = new byte[LabelPqContext.Length + h.Length];
        LabelPqContext.CopyTo(context, 0);
        h.CopyTo(context.AsSpan(LabelPqContext.Length));

        byte[] prk = HKDF.Extract(HashAlgorithmName.SHA256, mlKemSharedSecret.ToArray(), chainKey.ToArray());
        var (c2s, s2c) = ExpandDirections(prk, context);
        return new UpgradedKeyMaterial(c2s, s2c);
    }

    private static (byte[] C2S, byte[] S2C) ExpandDirections(byte[] prk, ReadOnlySpan<byte> context)
    {
        var c2s = HKDF.Expand(HashAlgorithmName.SHA256, prk, KeySize, Concat(LabelC2S, context));
        var s2c = HKDF.Expand(HashAlgorithmName.SHA256, prk, KeySize, Concat(LabelS2C, context));
        return (c2s, s2c);
    }

    private static byte[] Concat(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        var result = new byte[a.Length + b.Length];
        a.CopyTo(result);
        b.CopyTo(result.AsSpan(a.Length));
        return result;
    }

    private static byte[] Concat(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c)
    {
        var result = new byte[a.Length + b.Length + c.Length];
        a.CopyTo(result);
        b.CopyTo(result.AsSpan(a.Length));
        c.CopyTo(result.AsSpan(a.Length + b.Length));
        return result;
    }

    private static void RequireSize(ReadOnlySpan<byte> value, int size, string paramName)
    {
        if (value.Length != size) throw new ArgumentException($"expected {size} bytes, got {value.Length}", paramName);
    }
}
