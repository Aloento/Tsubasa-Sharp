using System.Buffers.Binary;
using System.Text;

namespace TsubasaSharp.UpstreamStreams;

/// <summary>Growable byte buffer used by wire encoders. Not thread-safe; not exposed.</summary>
internal sealed class WireWriter
{
    private byte[] _bytes = new byte[256];
    private int _length;

    public int Length => _length;
    public ReadOnlySpan<byte> WrittenSpan => _bytes.AsSpan(0, _length);

    public void WriteByte(byte value)
    {
        Ensure(1);
        _bytes[_length++] = value;
    }

    public void WriteUvarint(ulong value)
    {
        Ensure(Uvarint.MaxEncodedLength);
        _length += Uvarint.Write(_bytes.AsSpan(_length), value);
    }

    public void WriteUInt32BigEndian(uint value)
    {
        Ensure(4);
        BinaryPrimitives.WriteUInt32BigEndian(_bytes.AsSpan(_length), value);
        _length += 4;
    }

    public void WriteBytes(ReadOnlySpan<byte> value)
    {
        Ensure(value.Length);
        value.CopyTo(_bytes.AsSpan(_length));
        _length += value.Length;
    }

    public void Truncate(int length)
    {
        if (length < 0 || length > _length) throw new ArgumentOutOfRangeException(nameof(length));
        _length = length;
    }

    public byte[] ToArray() => _bytes.AsSpan(0, _length).ToArray();

    private void Ensure(int extra)
    {
        int needed = checked(_length + extra);
        if (needed <= _bytes.Length) return;
        int size = _bytes.Length;
        while (size < needed) size = checked(size * 2);
        Array.Resize(ref _bytes, size);
    }
}

/// <summary>A slice cursor over encoded stream-layer bytes; every failure is the upstream errShort text.</summary>
internal ref struct WireReader
{
    private ReadOnlySpan<byte> _remaining;

    public WireReader(ReadOnlySpan<byte> span)
    {
        _remaining = span;
    }

    public int Remaining => _remaining.Length;

    public byte ReadByte()
    {
        if (_remaining.IsEmpty) throw Truncated();
        byte value = _remaining[0];
        _remaining = _remaining[1..];
        return value;
    }

    public ulong ReadUvarint()
    {
        if (!Uvarint.TryRead(_remaining, out ulong value, out int consumed)) throw Truncated();
        _remaining = _remaining[consumed..];
        return value;
    }

    public uint ReadUInt32BigEndian()
    {
        if (_remaining.Length < 4) throw Truncated();
        uint value = BinaryPrimitives.ReadUInt32BigEndian(_remaining);
        _remaining = _remaining[4..];
        return value;
    }

    public ReadOnlySpan<byte> ReadBytes(int count)
    {
        if (count < 0 || count > _remaining.Length) throw Truncated();
        ReadOnlySpan<byte> value = _remaining[..count];
        _remaining = _remaining[count..];
        return value;
    }

    public ReadOnlySpan<byte> ReadBytes(ulong count)
    {
        if (count > (ulong)_remaining.Length) throw Truncated();
        return ReadBytes((int)count);
    }

    public string ReadUtf8(byte length)
    {
        return Encoding.UTF8.GetString(ReadBytes((int)length));
    }

    public WireReader Slice(int count)
    {
        if (count < 0 || count > _remaining.Length) throw Truncated();
        WireReader inner = new(_remaining[..count]);
        _remaining = _remaining[count..];
        return inner;
    }

    public bool TryReadUvarint(out ulong value)
    {
        if (Uvarint.TryRead(_remaining, out value, out int consumed))
        {
            _remaining = _remaining[consumed..];
            return true;
        }
        value = 0;
        return false;
    }

    private void ReadExactly(Span<byte> destination)
    {
        if (_remaining.Length < destination.Length) throw Truncated();
        _remaining[..destination.Length].CopyTo(destination);
        _remaining = _remaining[destination.Length..];
    }

    public static StreamWireException Truncated() => new("stream: frame truncated");
}
