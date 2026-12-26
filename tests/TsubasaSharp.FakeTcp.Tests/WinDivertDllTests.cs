using System.Runtime.InteropServices;
using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

public sealed class WinDivertDllTests
{
    private const ushort LocalPort = 4433;
    private static readonly Ipv4Address RemoteSource = Ipv4Address.Parse("192.0.2.1");
    private static readonly Ipv4Address RemoteDestination = Ipv4Address.Parse("192.0.2.2");
    private static readonly Ipv4Address Loopback = Ipv4Address.Parse("127.0.0.1");

    [DllImport("WinDivert.dll", EntryPoint = "WinDivertHelperCompileFilter", ExactSpelling = true, SetLastError = true)]
    private static extern int WinDivertHelperCompileFilter(
        [MarshalAs(UnmanagedType.LPStr)] string filter,
        int layer,
        nint compiledFilter,
        uint compiledFilterLength,
        out nint errorString,
        out uint errorPosition);

    [DllImport("WinDivert.dll", EntryPoint = "WinDivertHelperEvalFilter", ExactSpelling = true)]
    private static extern int WinDivertHelperEvalFilter(
        [MarshalAs(UnmanagedType.LPStr)] string filter,
        byte[] packet,
        uint packetLength,
        ref WinDivertAddress address);

    [Fact]
    public void Filters_CompileWithTheVendoredWinDivertDll()
    {
        if (!CanLoadWinDivert) return;

        foreach (string filter in new[] { WinDivertFilter.Build(LocalPort), WinDivertFilter.Build(LocalPort, Loopback), "false" })
        {
            int compiled = WinDivertHelperCompileFilter(filter, WinDivertNative.LayerNetwork, 0, 0, out nint error, out uint position);
            string message = error == 0 ? string.Empty : Marshal.PtrToStringAnsi(error) ?? string.Empty;
            Assert.True(compiled != 0, $"WinDivert rejected filter at position {position}: {message}; filter: {filter}");
        }
    }

    [Fact]
    public void FilterEvaluation_DeliversInboundAndLoopbackTraffic_AndLeavesOutboundResetsAlone()
    {
        if (!CanLoadWinDivert) return;
        string filter = WinDivertFilter.Build(LocalPort);

        Assert.True(Evaluate(filter, RemoteSource, RemoteDestination, 50000, LocalPort, TcpFlags.Ack | TcpFlags.Psh, 0));
        Assert.False(Evaluate(filter, RemoteSource, RemoteDestination, 50000, LocalPort + 1, TcpFlags.Ack | TcpFlags.Psh, 0));
        Assert.True(Evaluate(filter, RemoteSource, RemoteDestination, 50000, LocalPort, TcpFlags.Rst | TcpFlags.Ack, 0));
        Assert.False(Evaluate(filter, RemoteDestination, RemoteSource, LocalPort, 50000, TcpFlags.Rst, WinDivertAddress.OutboundBit));
        Assert.False(Evaluate(filter, RemoteDestination, RemoteSource, LocalPort, 50000, TcpFlags.Rst, WinDivertAddress.OutboundBit | WinDivertAddress.ImpostorBit));
        Assert.False(Evaluate(filter, RemoteDestination, RemoteSource, LocalPort, 50000, TcpFlags.Ack, WinDivertAddress.OutboundBit));
        Assert.False(Evaluate(filter, RemoteDestination, RemoteSource, 4434, 50000, TcpFlags.Rst, WinDivertAddress.OutboundBit));
        Assert.True(Evaluate(filter, RemoteDestination, RemoteDestination, 50000, LocalPort, TcpFlags.Ack, WinDivertAddress.OutboundBit | WinDivertAddress.LoopbackBit));
        Assert.False(Evaluate(filter, RemoteDestination, RemoteDestination, LocalPort, 50000, TcpFlags.Rst, WinDivertAddress.OutboundBit | WinDivertAddress.LoopbackBit));
        Assert.False(Evaluate(filter, RemoteDestination, RemoteDestination, LocalPort, 50000, TcpFlags.Rst, WinDivertAddress.OutboundBit | WinDivertAddress.LoopbackBit | WinDivertAddress.ImpostorBit));
        Assert.True(Evaluate(filter, Loopback, Loopback, 50000, LocalPort, TcpFlags.Rst, WinDivertAddress.OutboundBit | WinDivertAddress.LoopbackBit));
    }

    [Fact]
    public void FilterEvaluation_LocalAddressFilter_AcceptsOnlyTheSelectedDestination()
    {
        if (!CanLoadWinDivert) return;
        string filter = WinDivertFilter.Build(LocalPort, Loopback);

        Assert.True(Evaluate(filter, Loopback, Loopback, 50000, LocalPort, TcpFlags.Ack, WinDivertAddress.OutboundBit | WinDivertAddress.LoopbackBit));
        Assert.False(Evaluate(filter, Loopback, Ipv4Address.Parse("127.0.0.2"), 50000, LocalPort, TcpFlags.Ack, WinDivertAddress.OutboundBit | WinDivertAddress.LoopbackBit));
        Assert.True(Evaluate(filter, RemoteSource, Loopback, 50000, LocalPort, TcpFlags.Ack, 0));
        Assert.False(Evaluate(filter, RemoteSource, Ipv4Address.Parse("127.0.0.2"), 50000, LocalPort, TcpFlags.Ack, 0));
        Assert.False(Evaluate(filter, RemoteDestination, RemoteSource, LocalPort, 50000, TcpFlags.Rst, WinDivertAddress.OutboundBit));
    }

    private static bool CanLoadWinDivert =>
        OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    private static bool Evaluate(
        string filter, Ipv4Address source, Ipv4Address destination, ushort sourcePort, ushort destinationPort, TcpFlags flags, uint addressFlags)
    {
        byte[] packet = TestHelpers.BuildPacket(flags, 1, 2, srcPort: sourcePort, dstPort: destinationPort, source: source, destination: destination);
        WinDivertAddress address = default;
        address.FlagsAndLayer = addressFlags;
        return WinDivertHelperEvalFilter(filter, packet, (uint)packet.Length, ref address) != 0;
    }
}
