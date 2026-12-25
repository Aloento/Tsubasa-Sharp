using System.Security.Cryptography;
using System.Text;

namespace TsubasaSharp.Update;

/// <summary>A named ECDSA P-256 public verification key (SubjectPublicKeyInfo, PEM or DER).</summary>
public sealed class UpdateVerificationKey
{
    private const string P256Oid = "1.2.840.10045.3.1.7";
    private readonly byte[] _subjectPublicKeyInfo;

    private UpdateVerificationKey(string keyId, byte[] subjectPublicKeyInfo)
    {
        KeyId = keyId;
        _subjectPublicKeyInfo = subjectPublicKeyInfo;
    }

    public string KeyId { get; }

    /// <summary>Creates a verification key from an existing P-256 key (which may be private; only the public part is retained).</summary>
    public static UpdateVerificationKey FromKey(string keyId, ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        ValidateKeyId(keyId);
        EnsureP256(key);
        return new UpdateVerificationKey(keyId, key.ExportSubjectPublicKeyInfo());
    }

    /// <summary>Parses a single SubjectPublicKeyInfo PEM block containing an ECDSA P-256 public key.</summary>
    public static UpdateVerificationKey Parse(string keyId, string publicKeyPem)
    {
        ArgumentNullException.ThrowIfNull(publicKeyPem);
        ValidateKeyId(keyId);
        byte[] der = ParsePublicKeyDer(publicKeyPem, nameof(publicKeyPem));
        try
        {
            using ECDsa key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(der, out int read);
            if (read != der.Length)
                throw new ArgumentException("The public key PEM contains trailing data.", nameof(publicKeyPem));
            EnsureP256(key);
            return new UpdateVerificationKey(keyId, key.ExportSubjectPublicKeyInfo());
        }
        catch (CryptographicException ex)
        {
            throw new ArgumentException("The value is not a valid ECDSA P-256 SubjectPublicKeyInfo public key.", nameof(publicKeyPem), ex);
        }
    }

    /// <summary>Creates a verification key from raw SubjectPublicKeyInfo DER bytes.</summary>
    public static UpdateVerificationKey FromSubjectPublicKeyInfo(string keyId, ReadOnlySpan<byte> subjectPublicKeyInfo)
    {
        ValidateKeyId(keyId);
        try
        {
            using ECDsa key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(subjectPublicKeyInfo, out int read);
            if (read != subjectPublicKeyInfo.Length)
                throw new ArgumentException("The SubjectPublicKeyInfo value contains trailing data.", nameof(subjectPublicKeyInfo));
            EnsureP256(key);
            return new UpdateVerificationKey(keyId, key.ExportSubjectPublicKeyInfo());
        }
        catch (CryptographicException ex)
        {
            throw new ArgumentException("The value is not a valid ECDSA P-256 SubjectPublicKeyInfo public key.", nameof(subjectPublicKeyInfo), ex);
        }
    }

    /// <summary>Exports the canonical SubjectPublicKeyInfo PEM for this public key.</summary>
    public string ExportPem()
    {
        using ECDsa key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(_subjectPublicKeyInfo, out _);
        return key.ExportSubjectPublicKeyInfoPem();
    }

    internal bool Verify(ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != 64) return false;
        try
        {
            using ECDsa key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(_subjectPublicKeyInfo, out _);
            return key.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    internal static void ValidateKeyId(string? keyId)
    {
        if (!UpdateFeedValidation.IsValidKeyId(keyId))
            throw new ArgumentException("The key id must match ^[A-Za-z0-9][A-Za-z0-9._:-]{0,63}$.", nameof(keyId));
    }

    private static void EnsureP256(ECDsa key)
    {
        ECParameters parameters;
        try
        {
            parameters = key.ExportParameters(includePrivateParameters: false);
        }
        catch (CryptographicException ex)
        {
            throw new ArgumentException("The key is not an ECDSA key.", ex);
        }

        var curve = parameters.Curve;
        string? friendly = curve.Oid.FriendlyName;
        bool isP256 = curve.IsNamed &&
            (curve.Oid.Value == P256Oid ||
             string.Equals(friendly, "nistP256", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(friendly, "prime256v1", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(friendly, "ECDSA_P256", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(friendly, "secp256r1", StringComparison.OrdinalIgnoreCase));
        if (!isP256 || parameters.Q.X is not { Length: 32 } || parameters.Q.Y is not { Length: 32 })
            throw new ArgumentException("Only ECDSA P-256 (prime256v1) public keys are supported.");
    }

    private static byte[] ParsePublicKeyDer(string pem, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(pem))
            throw new ArgumentException("The public key PEM is empty.", parameterName);
        if (pem.Contains("PRIVATE KEY", StringComparison.Ordinal))
            throw new ArgumentException("A private key was supplied where a public key PEM was expected.", parameterName);

        ReadOnlySpan<char> remaining = pem.AsSpan();
        byte[]? der = null;
        int blocks = 0;
        while (PemEncoding.TryFind(remaining, out PemFields fields))
        {
            blocks++;
            if (blocks > 1)
                throw new ArgumentException("The public key PEM must contain exactly one block.", parameterName);
            if (!remaining[..fields.Location.Start].IsWhiteSpace())
                throw new ArgumentException("The public key PEM contains data outside the PEM block.", parameterName);
            if (!remaining[fields.Label].SequenceEqual("PUBLIC KEY".AsSpan()))
                throw new ArgumentException("The public key PEM must contain a PUBLIC KEY block.", parameterName);
            try
            {
                der = Convert.FromBase64String(remaining[fields.Base64Data].ToString());
            }
            catch (FormatException ex)
            {
                throw new ArgumentException("The public key PEM has invalid base64 data.", parameterName, ex);
            }
            remaining = remaining[fields.Location.End..];
        }

        if (der is null)
            throw new ArgumentException("The public key PEM does not contain a PUBLIC KEY block.", parameterName);
        if (!remaining.IsWhiteSpace())
            throw new ArgumentException("The public key PEM contains trailing data.", parameterName);
        return der;
    }
}

/// <summary>Embedded or injected set of trusted update signing keys. Key ids are unique and case-sensitive.</summary>
public sealed class UpdateTrustStore
{
    /// <summary>The public key shipped with Tsubasa for the 2026 demo update-signing key. No private key is stored here.</summary>
    public const string DefaultKeyId = "tsubasa-demo-2026";

    public const string DefaultPublicKeyPem =
        "-----BEGIN PUBLIC KEY-----\n" +
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE17wH6Y4TZj36MTM2emdd0B6j9Fw9\n" +
        "potPQ8uWTZH4EZBP1kAaYAIPAPXoyBZlUUmxLY974uLZlc4c1NDfO7bAlw==\n" +
        "-----END PUBLIC KEY-----\n";

    private readonly Dictionary<string, UpdateVerificationKey> _byId;
    private readonly UpdateVerificationKey[] _keys;

    public UpdateTrustStore(IEnumerable<UpdateVerificationKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var list = new List<UpdateVerificationKey>();
        var byId = new Dictionary<string, UpdateVerificationKey>(StringComparer.Ordinal);
        foreach (UpdateVerificationKey? key in keys)
        {
            ArgumentNullException.ThrowIfNull(key);
            if (!byId.TryAdd(key.KeyId, key))
                throw new ArgumentException($"The trust store contains duplicate key id '{key.KeyId}'.", nameof(keys));
            list.Add(key);
        }
        if (list.Count == 0)
            throw new ArgumentException("The trust store must contain at least one public key.", nameof(keys));
        _keys = [.. list];
        _byId = byId;
    }

    public static UpdateTrustStore Default { get; } = new([UpdateVerificationKey.Parse(DefaultKeyId, DefaultPublicKeyPem)]);

    public IReadOnlyList<UpdateVerificationKey> Keys => _keys;

    public bool TryGetKey(string keyId, out UpdateVerificationKey key)
    {
        ArgumentNullException.ThrowIfNull(keyId);
        return _byId.TryGetValue(keyId, out key!);
    }
}
