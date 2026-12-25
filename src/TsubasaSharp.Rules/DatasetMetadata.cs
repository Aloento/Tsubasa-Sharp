using System.Security.Cryptography;
using System.Text;

namespace TsubasaSharp.Rules;

/// <summary>Thrown when dataset metadata or dataset content is invalid (for example a failing integrity hash).</summary>
public sealed class RuleDatasetException : Exception
{
    public RuleDatasetException(string message)
        : base(message)
    {
    }

    public RuleDatasetException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Dataset metadata. Datasets are local, immutable and content-addressed: <see cref="Sha256"/> must equal the
/// dataset's canonical content hash, otherwise the dataset is rejected on load.
/// </summary>
public sealed record DatasetMetadata
{
    public DatasetMetadata(string name, string version, string source, string sha256, string license)
    {
        if (string.IsNullOrEmpty(name) || !RuleText.IsValidDatasetName(name))
        {
            throw new RuleDatasetException("Dataset name must match [A-Za-z0-9][A-Za-z0-9._-]{0,63}.");
        }

        version = (version ?? string.Empty).Trim();
        if (version.Length is 0 or > 64 || ContainsControl(version))
        {
            throw new RuleDatasetException("Dataset version must be 1..64 printable characters.");
        }

        source = (source ?? string.Empty).Trim();
        if (source.Length is 0 or > 512 || ContainsControl(source))
        {
            throw new RuleDatasetException("Dataset source must be 1..512 printable characters.");
        }

        license = (license ?? string.Empty).Trim();
        if (license.Length is 0 or > 256 || ContainsControl(license))
        {
            throw new RuleDatasetException("Dataset license must be 1..256 printable characters.");
        }

        sha256 = (sha256 ?? string.Empty).Trim().ToLowerInvariant();
        if (!IsSha256Hex(sha256))
        {
            throw new RuleDatasetException("Dataset sha256 must be exactly 64 hexadecimal characters.");
        }

        Name = name;
        Version = version;
        Source = source;
        Sha256 = sha256;
        License = license;
    }

    public string Name { get; }
    public string Version { get; }
    public string Source { get; }
    public string Sha256 { get; }
    public string License { get; }

    /// <summary>Lowercase hex SHA-256 of UTF-8 lines joined by a single newline (no trailing newline).</summary>
    public static string ComputeSha256Hex(IEnumerable<string> canonicalLines)
    {
        ArgumentNullException.ThrowIfNull(canonicalLines);
        var builder = new StringBuilder();
        bool first = true;
        foreach (string line in canonicalLines)
        {
            if (line is null)
            {
                throw new RuleDatasetException("Canonical dataset lines must not be null.");
            }

            if (!first)
            {
                builder.Append('\n');
            }

            builder.Append(line);
            first = false;
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexStringLower(digest);
    }

    public static bool IsSha256Hex(string? value)
    {
        if (value is null || value.Length != 64)
        {
            return false;
        }

        foreach (char c in value)
        {
            if (!((c is >= '0' and <= '9') || (c is >= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsControl(string value)
    {
        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }
}
