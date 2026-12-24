using System.Buffers.Binary;

namespace TsubasaSharp.UpstreamStreams;

/// <summary>
/// Outer tunnel STREAM frame (internal/frame/frame.go, type 0x0F): length u16 BE | token u32 BE | packet.
/// The token is chosen by the client and is not negotiated on the wire; zero is avoided by upstream.
/// The link layer may pad after the frame; decode ignores trailing bytes.
/// </summary>
public static class OuterStreamFrame
{
    public const byte FrameType = StreamProtocol.OuterStreamFrameType;
    public const int HeaderSize = StreamProtocol.OuterStreamHeaderSize;

    public static byte[] Encode(uint token, ReadOnlySpan<byte> packet)
    {
        if (packet.Length > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(packet), "a STREAM tunnel frame carries at most 65535 bytes");
        byte[] frame = new byte[HeaderSize + packet.Length];
        frame[0] = FrameType;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1), (ushort)packet.Length);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(3), token);
        packet.CopyTo(frame.AsSpan(HeaderSize));
        return frame;
    }

    /// <summary>Decodes flag-cleared plaintext frame bytes (TunnelFrameCodec.ParsePlaintext Split.FrameBytes).</summary>
    public static bool TryDecode(ReadOnlySpan<byte> frame, out uint token, out ReadOnlySpan<byte> packet)
    {
        token = 0;
        packet = default;
        if (frame.Length < HeaderSize || frame[0] != FrameType) return false;
        int length = BinaryPrimitives.ReadUInt16BigEndian(frame[1..]);
        if (length > frame.Length - HeaderSize) return false;
        token = BinaryPrimitives.ReadUInt32BigEndian(frame[3..]);
        packet = frame.Slice(HeaderSize, length);
        return true;
    }
}
