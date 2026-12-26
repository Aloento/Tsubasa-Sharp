using System.Runtime.InteropServices;

namespace TsubasaSharp.FakeTcp;

/// <summary>
/// Mirrors the 80-byte WINDIVERT_ADDRESS layout from the official WinDivert 2.2.2 header.
/// The first 32-bit flags word contains Layer in bits 0-7, Event in bits 8-15, and
/// Sniffed/Outbound/Loopback/Impostor/IPv6/checksum flags in bits 16-23.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WinDivertAddress
{
    internal const uint OutboundBit = 1u << 17;
    internal const uint LoopbackBit = 1u << 18;
    internal const uint ImpostorBit = 1u << 19;
    internal const uint Ipv6Bit = 1u << 20;
    internal const uint IpChecksumBit = 1u << 21;
    internal const uint TcpChecksumBit = 1u << 22;

    internal long Timestamp;
    internal uint FlagsAndLayer;
    internal uint Reserved2;
    internal fixed byte Reserved3[64];

    internal readonly bool IsOutbound => (FlagsAndLayer & OutboundBit) != 0;
    internal readonly bool IsLoopback => (FlagsAndLayer & LoopbackBit) != 0;
    internal readonly bool IsImpostor => (FlagsAndLayer & ImpostorBit) != 0;
    internal readonly bool IsIpv6 => (FlagsAndLayer & Ipv6Bit) != 0;
    internal readonly bool HasValidIpChecksum => (FlagsAndLayer & IpChecksumBit) != 0;
    internal readonly bool HasValidTcpChecksum => (FlagsAndLayer & TcpChecksumBit) != 0;
    internal readonly int Layer => (int)(FlagsAndLayer & 0xFFu);

    /// <summary>Creates the network-layer address for an outbound, impostor IPv4 packet injection.</summary>
    internal static WinDivertAddress ForOutboundInjection() => new()
    {
        FlagsAndLayer = OutboundBit | ImpostorBit,
    };

    /// <summary>
    /// IPv6 injection: WinDivert requires the IPv6 bit for an IPv6 packet and treats the TCP
    /// checksum as valid when TCPChecksum is set. Our codec always supplies that checksum.
    /// (IPv6 has no header checksum, so IPChecksum stays clear.)
    /// </summary>
    internal static WinDivertAddress ForOutboundInjection6() => new()
    {
        FlagsAndLayer = OutboundBit | ImpostorBit | Ipv6Bit | TcpChecksumBit,
    };
}

/// <summary>The WinDivert 2.2.2 functions used by this transport, bound with source-generated P/Invoke.</summary>
internal static unsafe partial class WinDivertNative
{
    internal const int LayerNetwork = 0;
    internal const ulong FlagReceiveOnly = 0x0004;
    internal const ulong FlagSendOnly = 0x0008;
    internal const int ShutdownReceive = 0x0001;
    internal static readonly nint InvalidHandleValue = new(-1);

    [LibraryImport("WinDivert.dll", EntryPoint = "WinDivertOpen", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint WinDivertOpen(string filter, int layer, short priority, ulong flags);

    [LibraryImport("WinDivert.dll", EntryPoint = "WinDivertRecv", SetLastError = true)]
    internal static partial int WinDivertRecv(nint handle, byte* packet, uint packetLength, out uint receivedLength, out WinDivertAddress address);

    [LibraryImport("WinDivert.dll", EntryPoint = "WinDivertSend", SetLastError = true)]
    internal static partial int WinDivertSend(nint handle, byte* packet, uint packetLength, out uint sentLength, ref WinDivertAddress address);

    [LibraryImport("WinDivert.dll", EntryPoint = "WinDivertShutdown", SetLastError = true)]
    internal static partial int WinDivertShutdown(nint handle, int how);

    [LibraryImport("WinDivert.dll", EntryPoint = "WinDivertClose", SetLastError = true)]
    internal static partial int WinDivertClose(nint handle);
}

/// <summary>Small seam around the WinDivert calls so the receive/send lifecycle can be tested without the driver.</summary>
internal interface IWinDivertApi
{
    nint Open(string filter, short priority, ulong flags);
    bool Receive(nint handle, Span<byte> packet, out int received, out WinDivertAddress address);
    bool Send(nint handle, ReadOnlySpan<byte> packet, out int sent, ref WinDivertAddress address);
    bool Shutdown(nint handle, int how);
    bool Close(nint handle);
    int LastError { get; }
}

internal sealed unsafe class WinDivertApi : IWinDivertApi
{
    internal static WinDivertApi Instance { get; } = new();

    public nint Open(string filter, short priority, ulong flags) =>
        WinDivertNative.WinDivertOpen(filter, WinDivertNative.LayerNetwork, priority, flags);

    public bool Receive(nint handle, Span<byte> packet, out int received, out WinDivertAddress address)
    {
        fixed (byte* pointer = packet)
        {
            int success = WinDivertNative.WinDivertRecv(
                handle, pointer, (uint)packet.Length, out uint receivedLength, out address);
            if (success == 0)
            {
                received = 0;
                return false;
            }
            received = (int)receivedLength;
            return true;
        }
    }

    public bool Send(nint handle, ReadOnlySpan<byte> packet, out int sent, ref WinDivertAddress address)
    {
        fixed (byte* pointer = packet)
        {
            int success = WinDivertNative.WinDivertSend(
                handle, pointer, (uint)packet.Length, out uint sentLength, ref address);
            if (success == 0)
            {
                sent = 0;
                return false;
            }
            sent = (int)sentLength;
            return true;
        }
    }

    public bool Shutdown(nint handle, int how) => WinDivertNative.WinDivertShutdown(handle, how) != 0;
    public bool Close(nint handle) => WinDivertNative.WinDivertClose(handle) != 0;
    public int LastError => Marshal.GetLastPInvokeError();
}
