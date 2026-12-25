using System.Security.Cryptography;
using System.Text;
using TsubasaSharp.Update;

namespace TsubasaSharp.Cli;

/// <summary>Loads one operator-supplied update verification key from a bounded PEM file.</summary>
internal static class UpdateTrustAnchorFile
{
    /// <summary>Upper bound for a single SubjectPublicKeyInfo PEM file. No private-key or metadata files are accepted.</summary>
    internal const int MaximumBytes = 16 * 1024;

    internal static UpdateTrustStore Load(string publicKeyPath, string keyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicKeyPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);

        string fullPath = Path.GetFullPath(publicKeyPath);
        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] bytes = new byte[MaximumBytes + 1];
        int total = 0;
        while (total < bytes.Length)
        {
            int read = stream.Read(bytes, total, bytes.Length - total);
            if (read == 0)
                break;
            total += read;
        }

        if (total == 0 || total > MaximumBytes)
            throw new InvalidDataException("The public key file is empty or too large.");

        string pem = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
            .GetString(bytes, 0, total);
        if (pem.Length > 0 && pem[0] == '\uFEFF')
            pem = pem[1..];

        // UpdateVerificationKey rejects private-key blocks, non-PUBLIC KEY labels, multiple blocks,
        // trailing data and non-P-256 keys. Only the public point is retained in the trust store.
        UpdateVerificationKey key = UpdateVerificationKey.Parse(keyId, pem);
        return new UpdateTrustStore([key]);
    }
}
