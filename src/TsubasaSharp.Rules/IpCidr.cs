using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Rules;

/// <summary>
/// A normalized CIDR prefix. Host bits are cleared on construction; IPv4 and IPv6 are never mixed.
/// </summary>
public sealed class IpCidr : IEquatable<IpCidr>
{
    private readonly byte[] _network;

    private IpCidr(byte[] network, int prefixLength)
    {
        _network = network;
        PrefixLength = prefixLength;
        Network = new IPAddress(network);
    }

    /// <summary>The network address with host bits cleared.</summary>
    public IPAddress Network { get; }

    public int PrefixLength { get; }

    public bool IsIPv4 => _network.Length == 4;

    public bool IsIPv6 => _network.Length == 16;

    /// <summary>Parses an explicit CIDR such as 203.0.113.0/24 or 2001:db8::/32.</summary>
    public static bool TryParse(string? text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IpCidr? cidr)
    {
        cidr = null;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        int slash = text.IndexOf('/');
        if (slash <= 0 || slash == text.Length - 1 || text.IndexOf('/', slash + 1) >= 0)
        {
            return false;
        }

        string addressText = text[..slash];
        string prefixText = text[(slash + 1)..];
        if (!TryParsePrefix(prefixText, out int prefix))
        {
            return false;
        }

        byte[] bytes;
        if (addressText.IndexOf(':') < 0)
        {
            if (prefix > 32 || !TryParseIPv4(addressText, out bytes))
            {
                return false;
            }
        }
        else
        {
            if (prefix > 128 || !TryParseIPv6(addressText, out bytes))
            {
                return false;
            }
        }

        MaskNetwork(bytes, prefix);
        cidr = new IpCidr(bytes, prefix);
        return true;
    }

    public static IpCidr Parse(string text)
    {
        if (!TryParse(text, out IpCidr? cidr))
        {
            throw new FormatException("Invalid CIDR '" + text + "'.");
        }

        return cidr;
    }

    /// <summary>True when the address has the same family and falls inside this prefix.</summary>
    public bool Contains(IPAddress? address)
    {
        if (address is null)
        {
            return false;
        }

        byte[] other = address.GetAddressBytes();
        if (other.Length != _network.Length)
        {
            return false;
        }

        int fullBytes = PrefixLength / 8;
        for (int i = 0; i < fullBytes; i++)
        {
            if (_network[i] != other[i])
            {
                return false;
            }
        }

        int remainingBits = PrefixLength % 8;
        if (remainingBits > 0)
        {
            int mask = ((0xFF << (8 - remainingBits)) & 0xFF);
            if ((_network[fullBytes] & mask) != (other[fullBytes] & mask))
            {
                return false;
            }
        }

        return true;
    }

    public bool Equals(IpCidr? other) =>
        other is not null && PrefixLength == other.PrefixLength && _network.AsSpan().SequenceEqual(other._network);

    public override bool Equals(object? obj) => obj is IpCidr other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(PrefixLength);
        hash.AddBytes(_network);
        return hash.ToHashCode();
    }

    public override string ToString() => Network.ToString() + "/" + PrefixLength.ToString(CultureInfo.InvariantCulture);

    private static bool TryParsePrefix(string text, out int prefix)
    {
        prefix = 0;
        if (text.Length is 0 or > 3)
        {
            return false;
        }

        foreach (char c in text)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }

            prefix = prefix * 10 + (c - '0');
        }

        return true;
    }

    private static bool TryParseIPv4(string text, out byte[] bytes)
    {
        bytes = new byte[4];
        int pos = 0;
        for (int index = 0; index < 4; index++)
        {
            int start = pos;
            int value = 0;
            while (pos < text.Length && text[pos] != '.')
            {
                char c = text[pos];
                if (c is < '0' or > '9')
                {
                    return false;
                }

                value = (value * 10) + (c - '0');
                pos++;
                if (pos - start > 3)
                {
                    return false;
                }
            }

            int length = pos - start;
            if (length == 0 || value > 255 || (length > 1 && text[start] == '0'))
            {
                return false;
            }

            bytes[index] = (byte)value;
            if (index < 3)
            {
                if (pos >= text.Length || text[pos] != '.')
                {
                    return false;
                }

                pos++;
            }
        }

        return pos == text.Length;
    }

    private static bool TryParseIPv6(string text, out byte[] bytes)
    {
        bytes = [];
        if (text.IndexOf('%') >= 0 || text.IndexOf('[') >= 0 || text.IndexOf(']') >= 0)
        {
            return false;
        }

        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                return false;
            }
        }

        if (!IPAddress.TryParse(text, out IPAddress? address) || address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return false;
        }

        bytes = address.GetAddressBytes();
        return bytes.Length == 16;
    }

    private static void MaskNetwork(byte[] bytes, int prefix)
    {
        int fullBytes = prefix / 8;
        int remainingBits = prefix % 8;
        if (remainingBits > 0)
        {
            bytes[fullBytes] &= (byte)(0xFF << (8 - remainingBits));
            fullBytes++;
        }

        for (int i = fullBytes; i < bytes.Length; i++)
        {
            bytes[i] = 0;
        }
    }
}
