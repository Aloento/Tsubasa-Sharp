using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Look;

/// <summary>Parsed and validated look-site identity (DNS host and port).</summary>
public sealed record LookSiteAddress(string Host, int Port)
{
    public override string ToString() => Host + ":" + Port.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Configuration rules from ADR D4 that do not depend on the CLI or relay.</summary>
public static class LookSiteRules
{
    public static bool TryParse(string? site, out LookSiteAddress? address, out string? error)
    {
        address = null;
        error = null;
        if (string.IsNullOrWhiteSpace(site))
        {
            error = "look-site is empty";
            return false;
        }

        string text = site.Trim();
        string host;
        int port = LookShapeLimits.DefaultLookPort;
        if (text.StartsWith('['))
        {
            error = "look-site must be a DNS host name, not an IP literal";
            return false;
        }

        int colon = text.LastIndexOf(':');
        if (colon >= 0)
        {
            if (text.IndexOf(':') != colon)
            {
                error = "look-site must be host or host:port (IPv6 literals are not accepted)";
                return false;
            }
            host = text[..colon];
            string portText = text[(colon + 1)..];
            if (portText.Length == 0 || !int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535)
            {
                error = "look-site port must be an integer from 1 to 65535";
                return false;
            }
        }
        else
        {
            host = text;
        }

        if (!TryNormalizeHost(host, out string normalized, out string? hostError))
        {
            error = hostError;
            return false;
        }

        address = new LookSiteAddress(normalized, port);
        return true;
    }

    public static bool TryNormalizeHost(string? host, out string normalized, out string? error)
    {
        normalized = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(host))
        {
            error = "look-site host is empty";
            return false;
        }

        string text = host.Trim();
        if (text.EndsWith('.', StringComparison.Ordinal))
            text = text[..^1];
        if (text.Length is 0 or > 253)
        {
            error = "look-site host length must be between 1 and 253 characters";
            return false;
        }
        if (IPAddress.TryParse(text, out _))
        {
            error = "look-site must be a DNS host name, not an IP literal";
            return false;
        }

        foreach (string label in text.Split('.'))
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
            {
                error = "look-site host has an empty or malformed DNS label";
                return false;
            }
            foreach (char c in label)
            {
                if (!(char.IsAsciiLetterOrDigit(c) || c == '-'))
                {
                    error = "look-site host must contain only ASCII letters, digits, hyphens and dots";
                    return false;
                }
            }
        }

        normalized = text.ToLowerInvariant();
        return true;
    }

    /// <summary>Validates the look-site/SNI pair; IP literals and mismatched SNI are unsuitable.</summary>
    public static void ValidateForQuicLook(LookSiteAddress? site, string? sni)
    {
        if (site is null)
            throw new LookConfigurationException(LookErrorCodes.SiteRequired, "look=quic requires an explicit look-site.");

        string normalizedSni;
        string? error = null;
        bool sniOk = TryNormalizeHost(sni, out normalizedSni, out error);
        if (!sniOk || !string.Equals(normalizedSni, site.Host, StringComparison.OrdinalIgnoreCase))
            throw new LookConfigurationException(LookErrorCodes.SiteUnsuitable,
                "look-name/SNI must equal the look-site host name (look-site=" + site.Host + ", sni=" + (sni ?? "null") + (error is null ? "" : ", " + error) + ").");
    }

    public static LookSiteAddress ParseRequired(string? site, string? sni)
    {
        if (string.IsNullOrWhiteSpace(site))
            throw new LookConfigurationException(LookErrorCodes.SiteRequired, "look=quic requires an explicit look-site.");
        if (!TryParse(site, out LookSiteAddress? address, out string? error))
            throw new LookConfigurationException(LookErrorCodes.SiteUnsuitable, error ?? "look-site is unsuitable.");
        ValidateForQuicLook(address, sni);
        return address!;
    }

    internal static bool IsSupportedSuite(ushort suite) => suite is 0x1301 or 0x1302 or 0x1303;
}
