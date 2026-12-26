// CA1416: platform-specific device entry points are exercised only behind the relevant OS guard.
#pragma warning disable CA1416
using System.Buffers.Binary;
using TsubasaSharp.Tun;

namespace TsubasaSharp.Tun.Tests;

public sealed class MacOsUtunProtocolTests
{
    [Theory]
    [InlineData("utun0", 0)]
    [InlineData("utun4", 4)]
    [InlineData("utun42", 42)]
    [InlineData("utun65534", 65534)]
    public void Canonical_name_parses_to_unit_and_control_unit(string name, int unit)
    {
        Assert.True(MacOsUtunProtocol.TryParseCanonicalName(name, out int parsed));
        Assert.Equal(unit, parsed);
        Assert.Equal((uint)(unit + 1), MacOsUtunProtocol.ParseControlUnit(name, out int? requested));
        Assert.Equal(unit, requested);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("auto")]
    [InlineData("utun")]
    public void Auto_names_request_kernel_assigned_unit(string? name)
    {
        Assert.Equal(0u, MacOsUtunProtocol.ParseControlUnit(name, out int? requested));
        Assert.Null(requested);
    }

    [Theory]
    [InlineData("")]
    [InlineData("utun01")]
    [InlineData("utun65535")]
    [InlineData("utun-1")]
    [InlineData("utun+1")]
    [InlineData("utun 1")]
    [InlineData("tun4")]
    [InlineData("UTUN4")]
    [InlineData("en0")]
    [InlineData("utun4%en0")]
    public void Invalid_names_are_rejected(string name)
    {
        Assert.False(MacOsUtunProtocol.TryParseCanonicalName(name, out _));
        Assert.Throws<ArgumentException>(() => MacOsUtunProtocol.ParseControlUnit(name, out _));
    }

    [Fact]
    public void Encode_writes_big_endian_address_family_and_decodes_only_matching_ip_versions()
    {
        byte[] frame = new byte[MacOsUtunProtocol.MaxFrameLength];
        byte[] v4 = [0x45, 0x00, 0x00, 0x14, 0x12, 0x34];
        int v4Length = MacOsUtunProtocol.EncodePacket(v4, frame);
        Assert.Equal(v4.Length + 4, v4Length);
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian(frame));
        Assert.True(MacOsUtunProtocol.TryDecodePacket(frame.AsSpan(0, v4Length), out ReadOnlySpan<byte> decodedV4));
        Assert.Equal(v4, decodedV4.ToArray());

        byte[] v6 = [0x60, 0x00, 0x00, 0x00, 0xAB, 0xCD];
        int v6Length = MacOsUtunProtocol.EncodePacket(v6, frame);
        Assert.Equal(v6.Length + 4, v6Length);
        Assert.Equal(30u, BinaryPrimitives.ReadUInt32BigEndian(frame));
        Assert.True(MacOsUtunProtocol.TryDecodePacket(frame.AsSpan(0, v6Length), out ReadOnlySpan<byte> decodedV6));
        Assert.Equal(v6, decodedV6.ToArray());

        BinaryPrimitives.WriteUInt32BigEndian(frame, MacOsUtunProtocol.AfInet);
        frame[4] = 0x60;
        Assert.False(MacOsUtunProtocol.TryDecodePacket(frame.AsSpan(0, 5), out _));
        BinaryPrimitives.WriteUInt32BigEndian(frame, 0);
        frame[4] = 0x45;
        Assert.False(MacOsUtunProtocol.TryDecodePacket(frame.AsSpan(0, 5), out _));
        Assert.False(MacOsUtunProtocol.TryDecodePacket(frame.AsSpan(0, 4), out _));
    }

    [Fact]
    public void Encode_rejects_empty_unknown_version_oversize_and_short_output()
    {
        byte[] output = new byte[16];
        Assert.Throws<ArgumentException>(() => MacOsUtunProtocol.EncodePacket(ReadOnlySpan<byte>.Empty, output));
        Assert.Throws<ArgumentException>(() => MacOsUtunProtocol.EncodePacket(new byte[] { 0x00, 1 }, output));
        Assert.Throws<ArgumentException>(() => MacOsUtunProtocol.EncodePacket(new byte[] { 0x45, 1 }, new byte[4]));
        byte[] tooLarge = new byte[MacOsUtunProtocol.MaxPacketLength + 1];
        tooLarge[0] = 0x60;
        Assert.Throws<ArgumentException>(() => MacOsUtunProtocol.EncodePacket(tooLarge, new byte[MacOsUtunProtocol.MaxFrameLength]));
        byte[] largest = new byte[MacOsUtunProtocol.MaxPacketLength];
        largest[0] = 0x45;
        Assert.Equal(MacOsUtunProtocol.MaxFrameLength, MacOsUtunProtocol.EncodePacket(largest, new byte[MacOsUtunProtocol.MaxFrameLength]));
    }

    [Fact]
    public void Device_rejects_garbage_names_while_guarding_the_host_os()
    {
        if (!OperatingSystem.IsMacOS())
        {
            PlatformNotSupportedException ex = Assert.Throws<PlatformNotSupportedException>(() => MacOsUtunDevice.Open(new TunDeviceOptions()));
            Assert.Contains("macOS", ex.Message);
        }
        Assert.Throws<ArgumentException>(() => MacOsUtunProtocol.ParseControlUnit("en0", out _));
    }
}
