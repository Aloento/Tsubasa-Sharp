using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace TsubasaSharp.Presentation;

/// <summary>DNS upstream transport configured for a TUN session.</summary>
public enum TunDnsTransport
{
    Udp = 0,
    Tcp = 1,
    Doh = 2,
    Dot = 3,
}

/// <summary>Linux mechanism that points the OS resolver at the TUN DNS sink.</summary>
public enum TunLinuxDnsBackend
{
    Resolvectl = 0,
    Resolvconf = 1,
}

/// <summary>
/// Validation and normalization helpers for the advanced TUN options persisted in <see cref="CapturePreferences"/>.
/// They mirror the input rules the TUN command applies so that invalid values are reported while editing
/// instead of failing a later start. The command remains the authority for checks that need runtime state,
/// such as host-name resolution, tunnel-subnet membership, or paths and files on disk.
/// </summary>
public static class TunOptionValidation
{
    public const int MinimumMtu = 576;
    public const int MaximumMtu = 65535;
    public const int DefaultMtu = 1400;
    public const int DefaultDotPort = 853;
    public const string DefaultInterfaceName = "tsubasa0";
    public const string DefaultMacInterfaceName = "utun";

    /// <summary>The TUN interface name used when the user has not chosen one: tsubasa0 on Windows/Linux and utun on macOS.</summary>
    public static string DefaultInterfaceNameFor(OSPlatform platform) =>
        platform == OSPlatform.OSX ? DefaultMacInterfaceName : DefaultInterfaceName;

    /// <summary>Parses the MTU text accepted by the settings page; throws <see cref="ArgumentException"/> when it is not a whole number in range.</summary>
    public static int ParseMtu(string? text)
    {
        string trimmed = (text ?? string.Empty).Trim();
        if (!int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ||
            value is < MinimumMtu or > MaximumMtu)
        {
            throw new ArgumentException($"MTU must be an integer from {MinimumMtu} to {MaximumMtu}.", nameof(text));
        }
        return value;
    }

    /// <summary>Parses an optional DoT port; empty text returns null, which keeps the command's default port.</summary>
    public static int? ParseDotPort(string? text)
    {
        string trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0) return null;
        if (!int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value is < 1 or > 65535)
            throw new ArgumentException("DoT port must be empty or an integer from 1 to 65535.", nameof(text));
        return value;
    }

    /// <summary>Whether the name is non-empty, at most 15 characters, starts with an ASCII letter or digit and continues with ASCII letters, digits, '_', '.' or '-'.</summary>
    public static bool IsValidInterfaceName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 15) return false;
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            bool letterOrDigit = c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9';
            if (!letterOrDigit && !(i > 0 && c is '_' or '.' or '-')) return false;
        }
        return true;
    }

    /// <summary>Whether the text is a DNS host name (ASCII labels of letters, digits and inner hyphens, no trailing dot, no port); IP literals are not host names.</summary>
    public static bool IsValidDnsHostName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 253) return false;
        if (IPAddress.TryParse(name, out _)) return false;
        int labelLength = 0;
        char previous = '.';
        foreach (char c in name)
        {
            if (c == '.')
            {
                if (labelLength is 0 or > 63 || previous == '-') return false;
                labelLength = 0;
                previous = c;
                continue;
            }
            bool letter = c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
            bool digit = c is >= '0' and <= '9';
            if (!letter && !digit && c != '-') return false;
            if (labelLength == 0 && c == '-') return false;
            labelLength++;
            previous = c;
        }
        return labelLength is > 0 and <= 63 && previous != '.' && previous != '-';
    }

    /// <summary>Whether the trimmed text is a single IPv4 literal; the relay override accepts neither host names nor IPv6.</summary>
    public static bool IsIpv4(string? text) =>
        !string.IsNullOrWhiteSpace(text) && IPAddress.TryParse(text.Trim(), out IPAddress? address) && address.AddressFamily == AddressFamily.InterNetwork;

    /// <summary>
    /// Normalizes an optional IPv4 list to comma-separated canonical addresses, removing duplicates and rejecting
    /// non-IPv4 entries. Blank text returns an empty string. As in the command's parser, the maximum count applies
    /// to the entries before duplicates are removed.
    /// </summary>
    public static string NormalizeIpv4List(string? text, string optionName, int maxCount)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string[] parts = text.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length > maxCount)
            throw new ArgumentException($"{optionName} accepts at most {maxCount} IPv4 addresses.", nameof(text));
        var addresses = new List<IPAddress>(parts.Length);
        foreach (string part in parts)
        {
            if (!IPAddress.TryParse(part, out IPAddress? address) || address.AddressFamily != AddressFamily.InterNetwork)
                throw new ArgumentException($"{optionName} expects IPv4 addresses; '{part}' is not an IPv4 address.", nameof(text));
            if (!addresses.Contains(address)) addresses.Add(address);
        }
        return string.Join(',', addresses.Select(static address => address.ToString()));
    }

    internal static string ToToken(TunDnsTransport transport) => transport switch
    {
        TunDnsTransport.Udp => "udp",
        TunDnsTransport.Tcp => "tcp",
        TunDnsTransport.Doh => "doh",
        TunDnsTransport.Dot => "dot",
        _ => throw new ArgumentOutOfRangeException(nameof(transport)),
    };

    internal static string ToToken(TunLinuxDnsBackend backend) => backend switch
    {
        TunLinuxDnsBackend.Resolvectl => "resolvectl",
        TunLinuxDnsBackend.Resolvconf => "resolvconf",
        _ => throw new ArgumentOutOfRangeException(nameof(backend)),
    };
}
