namespace TsubasaSharp.RelayPaths;

public readonly record struct CarriedSizesResult(int MaxWire, int Mtu);

/// <summary>Size arithmetic for a session carried by a chain of relays.</summary>
public static class CarriedSessionSizes
{
    public const int CarriedOverhead = 2;
    public const int HopCost = 72;
    public const int DefaultHopMaxWire = 1452;
    public const int CryptoOverhead = 28;
    public const int DataHeaderLength = 7;

    /// <summary>For a hop whose wire is at most hopMaxWire (zero selects the default 1452), returns inner max wire and TUN MTU.</summary>
    public static CarriedSizesResult ForHop(int hopMaxWire)
    {
        if (hopMaxWire <= 0) hopMaxWire = DefaultHopMaxWire;
        int maxWire = hopMaxWire - HopCost - CarriedOverhead;
        return new CarriedSizesResult(maxWire, maxWire - CryptoOverhead - DataHeaderLength);
    }
}