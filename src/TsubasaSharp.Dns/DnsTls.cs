using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net.Security;

namespace TsubasaSharp.Dns;

/// <summary>
/// Optional TLS trust augmentation for encrypted DNS transports (DoH and DoT). Certificate and host-name
/// validation can never be disabled: without <see cref="TrustedRoots"/> the operating system trust store is
/// used; when roots are supplied, chain building is restricted to exactly those roots (OS roots are not
/// consulted). <see cref="CertificateSha256Pins"/> are additive: the leaf certificate must match one of the
/// configured SHA-256 fingerprints in addition to passing chain and host-name validation.
/// </summary>
public sealed record DnsTlsOptions
{
    /// <summary>
    /// Optional CA roots to trust instead of the operating system store. Certificates must not carry private
    /// keys. The collection is snapshotted when a transport is constructed.
    /// </summary>
    public X509Certificate2Collection? TrustedRoots { get; init; }

    /// <summary>
    /// Optional leaf-certificate SHA-256 pins, each either 64 hexadecimal digits (optionally separated by
    /// ':', '-' or whitespace) or Base64 encoding of the 32-byte digest. Pins never replace chain or
    /// host-name validation.
    /// </summary>
    public IReadOnlyList<string>? CertificateSha256Pins { get; init; }
}

/// <summary>Validation helpers shared by the DNS transports and the transport factory.</summary>
internal static class DnsTlsNames
{
    internal static bool IsValidDnsHostName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 253)
            return false;
        if (IPAddress.TryParse(name, out _))
            return false;
        int labelLength = 0;
        char previous = '.';
        foreach (char c in name)
        {
            if (c == '.')
            {
                if (labelLength is 0 or > 63 || previous == '-')
                    return false;
                labelLength = 0;
                previous = c;
                continue;
            }

            bool letter = c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
            bool digit = c is >= '0' and <= '9';
            if (!letter && !digit && c != '-')
                return false;
            if (labelLength == 0 && c == '-')
                return false;
            labelLength++;
            previous = c;
        }

        return labelLength is > 0 and <= 63 && previous != '.' && previous != '-';
    }

    internal static bool IsValidHostOrAddress(string? host)
        => IPAddress.TryParse(host, out _) || IsValidDnsHostName(host);
}

/// <summary>Immutable snapshot of <see cref="DnsTlsOptions"/> used by the built-in TLS validators.</summary>
internal sealed class DnsTlsTrust
{
    private static readonly Oid ServerAuthenticationOid = new("1.3.6.1.5.5.7.3.1", "id-kp-serverAuth");

    private readonly byte[][] _roots;
    private readonly string[] _pins;

    private DnsTlsTrust(byte[][] roots, string[] pins)
    {
        _roots = roots;
        _pins = pins;
    }

    /// <summary>
    /// Validates <paramref name="options"/> and snapshots it. Returns null when no options were supplied
    /// (the caller then uses the platform's default validation).
    /// </summary>
    public static DnsTlsTrust? Create(DnsTlsOptions? options, string paramName = "options")
    {
        if (options is null)
            return null;

        var roots = new List<byte[]>();
        if (options.TrustedRoots is { } trustedRoots)
        {
            if (trustedRoots.Count == 0)
                throw new ArgumentException("TrustedRoots cannot be empty when specified; use null for system trust.", paramName);
            foreach (X509Certificate2? root in trustedRoots)
            {
                if (root is null)
                    throw new ArgumentException("TrustedRoots cannot contain null certificates.", paramName);
                if (root.HasPrivateKey)
                    throw new ArgumentException("TrustedRoots must contain certificates without private keys.", paramName);
                roots.Add(root.RawData);
            }
        }

        var pins = new List<string>();
        if (options.CertificateSha256Pins is { } configuredPins)
        {
            if (configuredPins.Count == 0)
                throw new ArgumentException("CertificateSha256Pins cannot be empty when specified.", paramName);
            foreach (string? pin in configuredPins)
            {
                if (pin is null || !TryNormalizePin(pin, out string normalized))
                {
                    throw new ArgumentException(
                        "CertificateSha256Pins entries must be a SHA-256 fingerprint (64 hex digits, optionally separated by ':' or '-') or Base64 of the 32-byte digest.",
                        paramName);
                }
                pins.Add(normalized);
            }
        }

        if (roots.Count == 0 && pins.Count == 0)
            throw new ArgumentException("Tls must specify TrustedRoots, CertificateSha256Pins, or both.", paramName);

        return new DnsTlsTrust(roots.ToArray(), pins.ToArray());
    }

    /// <summary>
    /// Validates a server certificate. Host-name mismatch and unavailable certificate are always fatal.
    /// Without custom roots the platform chain result is required; with custom roots the chain is rebuilt
    /// against only the configured roots. Pins must match the leaf certificate when present.
    /// </summary>
    public bool Validate(X509Certificate? certificate, X509Chain? presentedChain, SslPolicyErrors errors)
    {
        if (certificate is null)
            return false;
        if ((errors & (SslPolicyErrors.RemoteCertificateNotAvailable | SslPolicyErrors.RemoteCertificateNameMismatch)) != 0)
            return false;

        if (_roots.Length > 0)
        {
            if (!ValidateWithCustomRoots(certificate, presentedChain))
                return false;
        }
        else if ((errors & SslPolicyErrors.RemoteCertificateChainErrors) != 0)
        {
            return false;
        }

        if (_pins.Length > 0)
        {
            string actual;
            try
            {
                actual = Convert.ToHexStringLower(SHA256.HashData(certificate.GetRawCertData()));
            }
            catch (CryptographicException)
            {
                return false;
            }

            foreach (string pin in _pins)
            {
                if (string.Equals(actual, pin, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        return true;
    }

    private bool ValidateWithCustomRoots(X509Certificate certificate, X509Chain? presentedChain)
    {
        var loadedRoots = new List<X509Certificate2>(_roots.Length);
        var chain = new X509Chain();
        X509Certificate2? loadedLeaf = null;
        try
        {
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
            chain.ChainPolicy.ApplicationPolicy.Add(ServerAuthenticationOid);
            foreach (byte[] der in _roots)
            {
                X509Certificate2 root = X509CertificateLoader.LoadCertificate(der);
                loadedRoots.Add(root);
                chain.ChainPolicy.CustomTrustStore.Add(root);
            }
            if (presentedChain is not null)
            {
                for (int i = 1; i < presentedChain.ChainElements.Count; i++)
                    chain.ChainPolicy.ExtraStore.Add(presentedChain.ChainElements[i].Certificate);
            }

            X509Certificate2 leaf = certificate as X509Certificate2
                ?? (loadedLeaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData()));
            return chain.Build(leaf) && chain.ChainStatus.Length == 0;
        }
        catch (CryptographicException)
        {
            return false;
        }
        finally
        {
            loadedLeaf?.Dispose();
            chain.Dispose();
            foreach (X509Certificate2 root in loadedRoots)
                root.Dispose();
        }
    }

    private static bool TryNormalizePin(string raw, out string normalized)
    {
        normalized = string.Empty;
        string trimmed = raw.Trim();
        if (trimmed.Length == 0)
            return false;

        var hex = new System.Text.StringBuilder(trimmed.Length);
        foreach (char c in trimmed)
        {
            if (c is ':' or '-' || char.IsWhiteSpace(c))
                continue;
            hex.Append(c);
        }

        if (hex.Length == 64 && IsHex(hex))
        {
            normalized = hex.ToString().ToLowerInvariant();
            return true;
        }

        try
        {
            byte[] decoded = Convert.FromBase64String(trimmed);
            if (decoded.Length == 32)
            {
                normalized = Convert.ToHexStringLower(decoded);
                return true;
            }
        }
        catch (FormatException)
        {
        }

        return false;
    }

    private static bool IsHex(System.Text.StringBuilder value)
    {
        foreach (char c in value.ToString())
        {
            if (!Uri.IsHexDigit(c))
                return false;
        }
        return true;
    }
}
