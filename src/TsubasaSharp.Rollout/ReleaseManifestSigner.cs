using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;

namespace TsubasaSharp.Rollout;

/// <summary>
/// Signs release manifests with an ECDSA P-256 key (SHA-256, IEEE P1363 fixed-field signature encoding).
/// Intended for packaging tooling. The signer does not own or dispose the supplied key and never
/// persists key material; production callers must load private keys from their own secure storage.
/// </summary>
public sealed class ReleaseManifestSigner
{
    private readonly ECDsa _signingKey;
    private readonly object _gate = new();

    public ReleaseManifestSigner(ECDsa signingKey, string keyId)
    {
        ArgumentNullException.ThrowIfNull(signingKey);
        ReleaseKeyId.Validate(keyId, nameof(keyId));
        ReleaseVerificationKey.EnsureP256(signingKey);
        try
        {
            signingKey.ExportParameters(includePrivateParameters: true);
        }
        catch (CryptographicException ex)
        {
            throw new ArgumentException("The signing key must include its private parameters.", nameof(signingKey), ex);
        }

        _signingKey = signingKey;
        KeyId = keyId;
    }

    public string KeyId { get; }

    /// <summary>Exports the public verification key that corresponds to this signer.</summary>
    public ReleaseVerificationKey CreateVerificationKey() => ReleaseVerificationKey.FromKey(KeyId, _signingKey);

    /// <summary>Validates and signs a manifest, returning the complete JSON document as text.</summary>
    public string Sign(ReleaseManifest manifest) => System.Text.Encoding.UTF8.GetString(SignUtf8(manifest));

    /// <summary>Validates and signs a manifest, returning the complete UTF-8 JSON document.</summary>
    public byte[] SignUtf8(ReleaseManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ReleaseManifestValidator.Validate(manifest);

        var unsignedBytes = ReleaseManifestJson.WriteUnsignedUtf8(manifest);
        byte[] canonical;
        using (var document = JsonDocument.Parse(unsignedBytes))
        {
            canonical = ReleaseManifestJson.CanonicalizeManifestPayload(document.RootElement);
        }

        byte[] signature;
        lock (_gate)
        {
            try
            {
                signature = _signingKey.SignData(canonical, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            }
            catch (CryptographicException ex)
            {
                throw new InvalidOperationException("The manifest could not be signed with the supplied key: " + ex.Message, ex);
            }
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, ReleaseManifestJson.DocumentWriterOptions))
        {
            writer.WriteStartObject();
            ReleaseManifestJson.WriteUnsignedFields(writer, manifest);
            writer.WriteStartObject("signature");
            writer.WriteString("algorithm", ReleaseManifestVerifier.SignatureAlgorithm);
            writer.WriteString("keyId", KeyId);
            writer.WriteString("value", Convert.ToBase64String(signature));
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }
}
