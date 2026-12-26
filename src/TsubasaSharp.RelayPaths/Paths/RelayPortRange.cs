using System.Globalization;

namespace TsubasaSharp.RelayPaths;

/// <summary>An inclusive FIRST-LAST port range, as advertised by a multi-port relay.</summary>
public readonly record struct RelayPortRange
{
    public RelayPortRange(ushort first, ushort last)
    {
        if (first < 1 || last > ushort.MaxValue || first > last)
        {
            throw new ArgumentOutOfRangeException(nameof(first), "A valid range is FIRST-LAST within 1..65535.");
        }

        if (last - first + 1 > RelayWireConstants.MaxPorts)
        {
            throw new ArgumentOutOfRangeException(nameof(last), "A port range can advertise at most 64 ports.");
        }

        First = first;
        Last = last;
    }

    public int First { get; }
    public int Last { get; }
    public int Count => Last - First + 1;

    public IEnumerable<ushort> Ports
    {
        get
        {
            for (int port = First; port <= Last; port++) yield return (ushort)port;
        }
    }

    /// <summary>Parses FIRST-LAST exactly as the latest relay's port-range listener does.</summary>
    public static bool TryParse(string text, out RelayPortRange range)
    {
        range = default;
        if (text is null) return false;
        int dash = text.IndexOf('-');
        if (dash < 0) return false;
        if (!TryParseInteger(text[..dash], out int first) || !TryParseInteger(text[(dash + 1)..], out int last)) return false;
        if (first < 1 || last > ushort.MaxValue || first > last) return false;
        if (last - first + 1 > RelayWireConstants.MaxPorts) return false;
        range = new RelayPortRange((ushort)first, (ushort)last);
        return true;
    }

    private static bool TryParseInteger(string text, out int value)
        => int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
}