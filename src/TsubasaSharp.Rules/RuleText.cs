using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Rules;

/// <summary>Internal normalization and value-validation helpers shared by the parser, datasets and engine.</summary>
internal static class RuleText
{
    public const int MaxDomainLength = 253;
    public const int MaxNameLength = 64;

    /// <summary>Normalizes a flow's domain: trims, drops trailing dots and lowercases. Returns null when unavailable.</summary>
    public static string? NormalizeContextDomain(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim().TrimEnd('.');
        return trimmed.Length == 0 ? null : trimmed.ToLowerInvariant();
    }

    /// <summary>Normalizes a flow's process name: trims and lowercases. Returns null when unavailable.</summary>
    public static string? NormalizeContextProcess(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        return trimmed.Length == 0 ? null : trimmed.ToLowerInvariant();
    }

    /// <summary>Group and node names: [A-Za-z0-9_][A-Za-z0-9_.-]{0,63}.</summary>
    public static bool IsValidName(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxNameLength)
        {
            return false;
        }

        char first = value[0];
        if (!(char.IsAsciiLetterOrDigit(first) || first == '_'))
        {
            return false;
        }

        for (int i = 1; i < value.Length; i++)
        {
            char c = value[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsReservedName(string value) =>
        value.Equals("DIRECT", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("REJECT", StringComparison.OrdinalIgnoreCase);

    /// <summary>Dataset metadata names: [A-Za-z0-9][A-Za-z0-9._-]{0,63}.</summary>
    public static bool IsValidDatasetName(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxNameLength)
        {
            return false;
        }

        if (!char.IsAsciiLetterOrDigit(value[0]))
        {
            return false;
        }

        for (int i = 1; i < value.Length; i++)
        {
            char c = value[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    public static bool TryNormalizeDomain(string? raw, bool allowLeadingDot, out string normalized, out string error)
    {
        normalized = string.Empty;
        error = string.Empty;
        string value = (raw ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            error = "domain name is empty";
            return false;
        }

        if (value[0] == '.')
        {
            if (!allowLeadingDot)
            {
                error = "domain name must not start with '.'";
                return false;
            }

            value = value[1..];
        }

        if (value.Length > 0 && value[^1] == '.')
        {
            value = value[..^1];
        }

        if (value.Length == 0)
        {
            error = "domain name is empty";
            return false;
        }

        if (value.Length > MaxDomainLength)
        {
            error = "domain name is longer than 253 characters";
            return false;
        }

        if (value[0] == '.' || value[^1] == '.' || value.Contains("..", StringComparison.Ordinal))
        {
            error = "domain name contains an empty label";
            return false;
        }

        int labelStart = 0;
        for (int i = 0; i <= value.Length; i++)
        {
            if (i == value.Length || value[i] == '.')
            {
                int labelLength = i - labelStart;
                if (labelLength is 0 or > 63)
                {
                    error = "domain name labels must be 1..63 characters";
                    return false;
                }

                for (int j = labelStart; j < i; j++)
                {
                    char c = value[j];
                    if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                    {
                        error = "domain name contains an invalid character '" + c + "'";
                        return false;
                    }
                }

                labelStart = i + 1;
            }
        }

        normalized = value.ToLowerInvariant();
        return true;
    }

    public static bool TryNormalizeKeyword(string? raw, out string normalized, out string error)
    {
        normalized = string.Empty;
        error = string.Empty;
        string value = (raw ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            error = "keyword is empty";
            return false;
        }

        if (value.Length > MaxDomainLength)
        {
            error = "keyword is longer than 253 characters";
            return false;
        }

        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c == ',')
            {
                error = "keyword contains whitespace, a comma, or a control character";
                return false;
            }
        }

        normalized = value.ToLowerInvariant();
        return true;
    }

    public static bool TryNormalizeProcessName(string? raw, out string normalized, out string error)
    {
        normalized = string.Empty;
        error = string.Empty;
        string value = (raw ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            error = "process name is empty";
            return false;
        }

        if (value.Length > 260)
        {
            error = "process name is longer than 260 characters";
            return false;
        }

        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                error = "process name contains a control character";
                return false;
            }
        }

        normalized = value.ToLowerInvariant();
        return true;
    }

    public static bool TryNormalizeCountryCode(string? raw, out string normalized, out string error)
    {
        normalized = string.Empty;
        error = string.Empty;
        string value = (raw ?? string.Empty).Trim();
        if (value.Length is 0 or > 16)
        {
            error = "country code must be 1..16 characters";
            return false;
        }

        foreach (char c in value)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            {
                error = "country code contains an invalid character '" + c + "'";
                return false;
            }
        }

        normalized = value.ToUpperInvariant();
        return true;
    }

    public static bool TryNormalizeSiteName(string? raw, out string normalized, out string error)
    {
        normalized = string.Empty;
        error = string.Empty;
        string value = (raw ?? string.Empty).Trim();
        if (value.Length is 0 or > MaxNameLength || !char.IsAsciiLetterOrDigit(value[0]))
        {
            error = "site name must start with an ASCII letter or digit and be at most 64 characters";
            return false;
        }

        for (int i = 1; i < value.Length; i++)
        {
            char c = value[i];
            // Upstream GEOSITE category names commonly use a negated-country suffix such as
            // "category-ai-!cn" (v2fly domain-list-community); '!' is valid after the first character.
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '!'))
            {
                error = "site name contains an invalid character '" + c + "'";
                return false;
            }
        }

        normalized = value.ToLowerInvariant();
        return true;
    }

    public static bool TryParsePort(string? raw, out int port, out string error)
    {
        port = 0;
        error = string.Empty;
        string value = (raw ?? string.Empty).Trim();
        if (value.Length is 0 or > 5)
        {
            error = "port must be a decimal number in 1..65535";
            return false;
        }

        foreach (char c in value)
        {
            if (c is < '0' or > '9')
            {
                error = "port must contain digits only";
                return false;
            }

            port = (port * 10) + (c - '0');
        }

        if (port is < 1 or > 65535)
        {
            port = 0;
            error = "port must be in 1..65535";
            return false;
        }

        return true;
    }

    /// <summary>Validates and canonicalizes a rule value for its type.</summary>
    public static bool TryNormalizeRuleValue(RuleType type, string? raw, out string normalized, out string error)
    {
        normalized = string.Empty;
        error = string.Empty;
        switch (type)
        {
            case RuleType.Domain:
                return TryNormalizeDomain(raw, allowLeadingDot: false, out normalized, out error);
            case RuleType.DomainSuffix:
                return TryNormalizeDomain(raw, allowLeadingDot: true, out normalized, out error);
            case RuleType.DomainKeyword:
                return TryNormalizeKeyword(raw, out normalized, out error);
            case RuleType.IpCidr:
            case RuleType.IpCidr6:
            {
                if (type == RuleType.IpCidr && raw is not null && raw.Contains(':', StringComparison.Ordinal))
                {
                    error = "IP-CIDR requires an IPv4 CIDR; use IP-CIDR6 for IPv6";
                    return false;
                }

                if (!IpCidr.TryParse(raw?.Trim(), out IpCidr? cidr))
                {
                    error = type == RuleType.IpCidr ? "invalid IPv4 CIDR (expected a.b.c.d/prefix)" : "invalid IPv6 CIDR (expected addr/prefix)";
                    return false;
                }

                if (type == RuleType.IpCidr && !cidr.IsIPv4)
                {
                    error = "IP-CIDR requires an IPv4 CIDR; use IP-CIDR6 for IPv6";
                    return false;
                }

                if (type == RuleType.IpCidr6 && !cidr.IsIPv6)
                {
                    error = "IP-CIDR6 requires an IPv6 CIDR; use IP-CIDR for IPv4";
                    return false;
                }

                normalized = cidr.ToString();
                return true;
            }

            case RuleType.DstPort:
            {
                if (!TryParsePort(raw, out int port, out error))
                {
                    return false;
                }

                normalized = port.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            case RuleType.GeoIp:
                return TryNormalizeCountryCode(raw, out normalized, out error);
            case RuleType.GeoSite:
                return TryNormalizeSiteName(raw, out normalized, out error);
            case RuleType.RuleSet:
            {
                string value = (raw ?? string.Empty).Trim();
                if (!IsValidDatasetName(value))
                {
                    error = "dataset name must match [A-Za-z0-9][A-Za-z0-9._-]{0,63}";
                    return false;
                }

                normalized = value;
                return true;
            }

            case RuleType.ProcessName:
                return TryNormalizeProcessName(raw, out normalized, out error);
            default:
                error = "MATCH takes no value";
                return false;
        }
    }
}

internal static class IpAddressUtil
{
    /// <summary>Maps IPv4-mapped IPv6 addresses to IPv4 and strips IPv6 scope IDs so matching uses plain bytes.</summary>
    public static IPAddress? Normalize(IPAddress? address)
    {
        if (address is null)
        {
            return null;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0)
        {
            address = new IPAddress(address.GetAddressBytes());
        }

        return address;
    }
}
