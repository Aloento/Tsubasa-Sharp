using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Share;

/// <summary>
/// Host normalization shared by share URIs and secret-free exports. IPv4 addresses must be strict dotted-quad
/// decimal, IPv6 literals are stored bare (optional surrounding brackets are stripped) in compressed lowercase
/// form, and DNS names are converted with IDNA to lowercase ASCII (xn-- punycode) without a trailing dot.
/// </summary>
public static class ShareHost
{
    /// <summary>Maximum length of the canonical ASCII DNS hostname.</summary>
    public const int MaxDnsNameLength = 253;

    /// <summary>Maximum length of one ASCII DNS label.</summary>
    public const int MaxLabelLength = 63;

    private const int MaxInputChars = 512;

    /// <summary>Normalizes a host to the canonical form stored in <see cref="ShareProfile.ServerHost"/>.</summary>
    public static bool TryNormalize(string? host, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrEmpty(host) || host.Length > MaxInputChars)
        {
            return false;
        }

        foreach (char c in host)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format)
            {
                return false;
            }
        }

        string candidate = host;
        bool bracketed = candidate.Length >= 2 && candidate[0] == '[' && candidate[^1] == ']';
        if (bracketed)
        {
            candidate = candidate[1..^1];
        }

        if (candidate.IndexOfAny(['[', ']']) >= 0)
        {
            return false;
        }

        if (candidate.Contains(':'))
        {
            if (candidate.Length > 64 || candidate.Contains('%'))
            {
                return false;
            }

            foreach (char c in candidate)
            {
                if (c != ':' && c != '.' && !Uri.IsHexDigit(c))
                {
                    return false;
                }
            }

            if (!IPAddress.TryParse(candidate, out IPAddress? address) ||
                address.AddressFamily != AddressFamily.InterNetworkV6 ||
                address.ScopeId != 0)
            {
                return false;
            }

            normalized = address.ToString();
            return true;
        }

        if (bracketed)
        {
            return false;
        }

        if (IsAsciiDigitsAndDots(candidate))
        {
            return TryNormalizeIpv4(candidate, out normalized);
        }

        try
        {
            var idn = new IdnMapping { AllowUnassigned = false, UseStd3AsciiRules = true };
            string ascii = idn.GetAscii(candidate).ToLowerInvariant();
            if (!IsValidAsciiHostname(ascii))
            {
                return false;
            }

            normalized = ascii;
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool IsAsciiDigitsAndDots(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        foreach (char c in value)
        {
            if (c is not ((>= '0' and <= '9') or '.'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryNormalizeIpv4(string candidate, out string normalized)
    {
        normalized = string.Empty;
        string[] parts = candidate.Split('.');
        if (parts.Length != 4)
        {
            return false;
        }

        foreach (string part in parts)
        {
            if (part.Length is 0 or > 3)
            {
                return false;
            }

            if (part.Length > 1 && part[0] == '0')
            {
                return false;
            }

            int value = 0;
            foreach (char c in part)
            {
                if (c is < '0' or > '9')
                {
                    return false;
                }

                value = (value * 10) + (c - '0');
            }

            if (value > 255)
            {
                return false;
            }
        }

        // Parts are already canonical decimal octets (no leading zeros), so the input is the canonical form.
        normalized = candidate;
        return true;
    }

    private static bool IsValidAsciiHostname(string host)
    {
        if (host.Length is 0 or > MaxDnsNameLength)
        {
            return false;
        }

        string[] labels = host.Split('.');
        foreach (string label in labels)
        {
            if (label.Length is 0 or > MaxLabelLength || label[0] == '-' || label[^1] == '-')
            {
                return false;
            }

            foreach (char c in label)
            {
                if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
                {
                    return false;
                }
            }
        }

        string last = labels[^1];
        foreach (char c in last)
        {
            if (c is < '0' or > '9')
            {
                return true;
            }
        }

        return false;
    }
}
