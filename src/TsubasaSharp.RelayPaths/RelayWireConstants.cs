namespace TsubasaSharp.RelayPaths;

/// <summary>Numeric limits and flag values shared by the latest relay path wire contract.</summary>
public static class RelayWireConstants
{
    public const int MaxPaths = 16;
    public const int MaxPorts = 64;
    public const int MaxHopsPerField = 19;
    public const int MaxFieldValueLength = 255;
    public const int MaxDeclarationValueLength = 253;
    public const int PathReportLength = 37;
    public const int HopStatusLength = 13;
    public const int MaxCarriedChannel = ushort.MaxValue;
    public const int CarriedChannelPrefixLength = 2;

    public const byte FieldFrameFlag = 0x80;
    public const byte WantReportFlag = 0x40;
    public const byte FrameTypeMask = 0x3F;

    public const byte CarryAloneFlag = 0x80;
    public const byte CarryFewFlag = 0x40;
    public const byte CarryCountMask = 0x3F;

    public const byte FrameTypeNone = 0x00;
    public const byte FrameTypeKeepalive = 0x03;
    public const byte KeepaliveMoved = 0x01;

    public const int DefaultHopMaxWire = 1452;
    public const int HopWireCost = 72;
    public const int FixedDataOverhead = 28;
    public const int DataFrameHeaderLength = 7;
}
