using System.Buffers.Binary;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Client.Relay;

/// <summary>Builds and reads the STREAM (0x0F) outer tunnel frame used by the relay.</summary>
internal static class RelayStreamFrameCodec
{
    private const int StreamHeaderSize = 7;

    public static byte[] BuildStreamFrame(ReadOnlySpan<byte> packet, uint token = 0)
    {
        if (packet.Length > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(packet), "STREAM payload exceeds 65535 bytes");
        var frame = new byte[StreamHeaderSize + packet.Length];
        frame[0] = (byte)TunnelFrameType.Stream;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1), (ushort)packet.Length);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(3), token);
        packet.CopyTo(frame.AsSpan(StreamHeaderSize));
        return frame;
    }

    /// <summary>Extracts the STREAM payload from an outer v2 frame and ignores trailing zero padding.</summary>
    public static bool TryGetStreamPayload(ReadOnlySpan<byte> frame, out ReadOnlySpan<byte> payload)
    {
        if (frame.Length >= StreamHeaderSize && frame[0] == (byte)TunnelFrameType.Stream)
        {
            int length = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(1, 2));
            if (length <= frame.Length - StreamHeaderSize)
            {
                payload = frame.Slice(StreamHeaderSize, length);
                return true;
            }
        }
        payload = default;
        return false;
    }
}
