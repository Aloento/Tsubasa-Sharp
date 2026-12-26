using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.L3Vpn;

/// <summary>An IPv4 or IPv6 CIDR prefix. Host bits are cleared and address families never mix.</summary>
public sealed class L3VpnCidr
{
    private readonly byte[] _network;

    private L3VpnCidr(byte[] network, int prefixLength, AddressFamily addressFamily)
    {
        _network = network;
        PrefixLength = prefixLength;
        AddressFamily = addressFamily;
    }

    public AddressFamily AddressFamily { get; }
    public int PrefixLength { get; }
    public IPAddress Network => new(_network);

    public static L3VpnCidr Parse(string text) =>
        TryParse(text, out L3VpnCidr? cidr) ? cidr! : throw new FormatException($"Invalid CIDR prefix: {text}");

    public static bool TryParse(string? text, out L3VpnCidr? cidr)
    {
        cidr = null;
        if (string.IsNullOrWhiteSpace(text) || text.Contains('%', StringComparison.Ordinal)) return false;
        string trimmed = text.Trim();
        int slash = trimmed.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash != trimmed.LastIndexOf('/') || slash == trimmed.Length - 1) return false;
        string addressText = trimmed[..slash];
        string prefixText = trimmed[(slash + 1)..];
        if (!IPAddress.TryParse(addressText, out IPAddress? address)) return false;
        if (address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)) return false;
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0) return false;
        byte[] bytes = address.GetAddressBytes();
        int maximum = bytes.Length * 8;
        if (!int.TryParse(prefixText, NumberStyles.None, CultureInfo.InvariantCulture, out int prefix) || prefix > maximum) return false;
        int bitsLeft = prefix;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bitsLeft >= 8) { bitsLeft -= 8; continue; }
            if (bitsLeft <= 0) { bytes[i] = 0; continue; }
            bytes[i] &= (byte)(0xFF << (8 - bitsLeft));
            bitsLeft = 0;
        }
        cidr = new L3VpnCidr(bytes, prefix, address.AddressFamily);
        return true;
    }

    public bool Contains(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily != AddressFamily) return false;
        byte[] bytes = address.GetAddressBytes();
        int bitsLeft = PrefixLength;
        for (int i = 0; i < _network.Length && bitsLeft > 0; i++)
        {
            int bits = Math.Min(bitsLeft, 8);
            byte mask = (byte)(0xFF << (8 - bits));
            if ((bytes[i] & mask) != (_network[i] & mask)) return false;
            bitsLeft -= bits;
        }
        return true;
    }

    public override string ToString() => $"{Network}/{PrefixLength}";
}
