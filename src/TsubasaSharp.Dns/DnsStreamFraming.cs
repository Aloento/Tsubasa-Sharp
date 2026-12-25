using System.Buffers.Binary;

namespace TsubasaSharp.Dns;

/// <summary>Two-byte length-prefixed DNS stream framing (RFC 1035 TCP, RFC 7858 DoT).</summary>
internal static class DnsStreamFraming
{
    public static async ValueTask WriteMessageAsync(Stream stream, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        if (message.Length > ushort.MaxValue)
            throw new DnsTransportException(DnsTransportError.Protocol, "A framed DNS message cannot exceed 65535 bytes.");
        byte[] frame = new byte[message.Length + 2];
        BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)message.Length);
        message.Span.CopyTo(frame.AsSpan(2));
        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async ValueTask<byte[]> ReadMessageAsync(Stream stream, int maxLength, CancellationToken cancellationToken)
    {
        byte[] lengthBytes = new byte[2];
        if (!await ReadExactlyAsync(stream, lengthBytes, cancellationToken).ConfigureAwait(false))
            throw new DnsTransportException(DnsTransportError.Io, "The DNS stream closed before the length prefix was received.");
        int length = BinaryPrimitives.ReadUInt16BigEndian(lengthBytes);
        if (length == 0 || length > maxLength)
            throw new DnsTransportException(DnsTransportError.Protocol, "The DNS stream reported an invalid framed message length.");
        byte[] payload = new byte[length];
        if (!await ReadExactlyAsync(stream, payload, cancellationToken).ConfigureAwait(false))
            throw new DnsTransportException(DnsTransportError.Io, "The DNS stream closed in the middle of a framed message.");
        return payload;
    }

    private static async ValueTask<bool> ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int count = await stream.ReadAsync(buffer[read..], cancellationToken).ConfigureAwait(false);
            if (count == 0)
                return false;
            read += count;
        }
        return true;
    }
}
