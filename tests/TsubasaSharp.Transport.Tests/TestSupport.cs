using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Crypto;

namespace TsubasaSharp.Transport.Tests;

internal static class TestSupport
{
    public static byte[] Psk { get; } = PasswordKeyDerivation.DerivePsk("latest-session-test");

    public static ushort Checksum(ReadOnlySpan<byte> header)
    {
        uint sum = 0;
        for (int i = 0; i + 1 < header.Length; i += 2)
            sum += BinaryPrimitives.ReadUInt16BigEndian(header[i..]);
        if ((header.Length & 1) != 0) sum += (uint)header[^1] << 8;
        while ((sum >> 16) != 0) sum = (sum & 0xFFFF) + (sum >> 16);
        return (ushort)~sum;
    }

    public static byte[] V4(string source, string destination, int payloadLength, byte fill = 0x2A)
    {
        if (payloadLength < 0 || payloadLength > 65515) throw new ArgumentOutOfRangeException(nameof(payloadLength));
        var packet = new byte[20 + payloadLength];
        packet[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
        packet[8] = 64;
        packet[9] = 17;
        IPAddress.Parse(source).GetAddressBytes().CopyTo(packet, 12);
        IPAddress.Parse(destination).GetAddressBytes().CopyTo(packet, 16);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), Checksum(packet.AsSpan(0, 20)));
        for (int i = 20; i < packet.Length; i++) packet[i] = (byte)(fill + (i - 20) * 7);
        return packet;
    }

    public static byte[] V6(string source, string destination, int payloadLength, byte fill = 0x33)
    {
        if (payloadLength < 0 || payloadLength > 65535 - 40) throw new ArgumentOutOfRangeException(nameof(payloadLength));
        var packet = new byte[40 + payloadLength];
        BinaryPrimitives.WriteUInt32BigEndian(packet, 0x60000000u);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), (ushort)payloadLength);
        packet[6] = 17;
        packet[7] = 64;
        IPAddress.Parse(source).GetAddressBytes().CopyTo(packet, 8);
        IPAddress.Parse(destination).GetAddressBytes().CopyTo(packet, 24);
        for (int i = 40; i < packet.Length; i++) packet[i] = (byte)(fill + (i - 40) * 5);
        return packet;
    }

    public static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string? what = null)
    {
        DateTime end = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= end) throw new TimeoutException("condition not reached: " + (what ?? "unnamed"));
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    public static async Task<T> WithTimeout<T>(Task<T> task, int seconds = 10)
    {
        return await task.WaitAsync(TimeSpan.FromSeconds(seconds)).ConfigureAwait(false);
    }
}
