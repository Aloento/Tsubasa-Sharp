using System.Security.Cryptography;

namespace TsubasaSharp.Rollout;

internal static class ReleaseKeyId
{
    public static void Validate(string? keyId, string parameterName)
    {
        if (string.IsNullOrEmpty(keyId) || keyId.Length > 64 || !char.IsAsciiLetterOrDigit(keyId[0]))
        {
            throw new ArgumentException("A key id must be 1-64 characters, start with a letter or digit and contain only letters, digits, '.', '-', '_' or ':'.", parameterName);
        }

        foreach (var c in keyId)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_' or ':'))
            {
                throw new ArgumentException("A key id must be 1-64 characters, start with a letter or digit and contain only letters, digits, '.', '-', '_' or ':'.", parameterName);
            }
        }
    }
}

/// <summary>An immutable trusted ECDSA P-256 public key identified by <see cref="KeyId"/>.</summary>
public sealed class ReleaseVerificationKey
{
    private const string P256Oid = "1.2.840.10045.3.1.7";
    private readonly byte[] _subjectPublicKeyInfo;

    public ReleaseVerificationKey(string keyId, string subjectPublicKeyInfoPem)
    {
        ReleaseKeyId.Validate(keyId, nameof(keyId));
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectPublicKeyInfoPem);
        try
        {
            using var key = ECDsa.Create();
            key.ImportFromPem(subjectPublicKeyInfoPem.AsSpan());
            EnsureP256(key);
            _subjectPublicKeyInfo = key.ExportSubjectPublicKeyInfo();
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            throw new ArgumentException("The value is not a valid ECDSA P-256 public key in SubjectPublicKeyInfo PEM form.", nameof(subjectPublicKeyInfoPem), ex);
        }

        KeyId = keyId;
    }

    public ReleaseVerificationKey(string keyId, ReadOnlySpan<byte> subjectPublicKeyInfoDer)
    {
        ReleaseKeyId.Validate(keyId, nameof(keyId));
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(subjectPublicKeyInfoDer, out _);
            EnsureP256(key);
            _subjectPublicKeyInfo = key.ExportSubjectPublicKeyInfo();
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            throw new ArgumentException("The value is not a valid ECDSA P-256 public key in SubjectPublicKeyInfo DER form.", nameof(subjectPublicKeyInfoDer), ex);
        }

        KeyId = keyId;
    }

    /// <summary>Copies the public half of <paramref name="key"/> into a new verification key. The caller keeps ownership of <paramref name="key"/>.</summary>
    public static ReleaseVerificationKey FromKey(string keyId, ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        ReleaseKeyId.Validate(keyId, nameof(keyId));
        EnsureP256(key);
        return new ReleaseVerificationKey(keyId, key.ExportSubjectPublicKeyInfo());
    }

    public string KeyId { get; }

    /// <summary>Returns the public key in SubjectPublicKeyInfo PEM form.</summary>
    public string ExportPem()
    {
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(_subjectPublicKeyInfo, out _);
        return key.ExportSubjectPublicKeyInfoPem();
    }

    internal bool Verify(ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(_subjectPublicKeyInfo, out _);
            return key.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    internal static void EnsureP256(ECDsa key)
    {
        var curve = key.ExportParameters(includePrivateParameters: false).Curve;
        var isP256 = curve.IsNamed &&
            (string.Equals(curve.Oid.Value, P256Oid, StringComparison.Ordinal) ||
             string.Equals(curve.Oid.FriendlyName, "nistP256", StringComparison.OrdinalIgnoreCase));
        if (key.KeySize != 256 || !isP256)
        {
            throw new ArgumentException("Only ECDSA P-256 keys are supported.");
        }
    }
}

/// <summary>An immutable set of trusted release-signing public keys. At least one key is required and key ids must be unique.</summary>
public sealed class ReleaseTrustStore
{
    private readonly Dictionary<string, ReleaseVerificationKey> _keys;
    private readonly List<ReleaseVerificationKey> _ordered;

    public ReleaseTrustStore(params ReleaseVerificationKey[] keys)
        : this((IEnumerable<ReleaseVerificationKey>)keys)
    {
    }

    public ReleaseTrustStore(IEnumerable<ReleaseVerificationKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        _keys = new Dictionary<string, ReleaseVerificationKey>(StringComparer.Ordinal);
        _ordered = [];
        foreach (var key in keys)
        {
            ArgumentNullException.ThrowIfNull(key);
            if (!_keys.TryAdd(key.KeyId, key))
            {
                throw new ArgumentException($"Duplicate trusted key id '{key.KeyId}'.", nameof(keys));
            }

            _ordered.Add(key);
        }

        if (_ordered.Count == 0)
        {
            throw new ArgumentException("At least one trusted release key is required.", nameof(keys));
        }

        KeyIds = _ordered.Select(key => key.KeyId).ToArray();
    }

    public IReadOnlyList<string> KeyIds { get; }

    public IReadOnlyList<ReleaseVerificationKey> Keys => _ordered;

    public int Count => _keys.Count;

    internal bool TryGetKey(string keyId, out ReleaseVerificationKey key) => _keys.TryGetValue(keyId, out key!);
}
