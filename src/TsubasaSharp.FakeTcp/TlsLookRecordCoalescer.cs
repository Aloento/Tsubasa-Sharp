using System.Buffers.Binary;

namespace TsubasaSharp.FakeTcp;

/// <summary>
/// Reassembles Cap312 push runs. Segments without PSH are held; a PSH segment ends the
/// run. At that boundary complete TLS application-data records are separated so each
/// record becomes one narrow read, while non-TLS payloads pass through unchanged.
/// A non-pushed run is never delivered by itself.
/// </summary>
public sealed class TlsLookRecordCoalescer
{
    public const int DefaultMaxBufferedBytes = 1 << 20;
    private readonly object _gate = new();
    private readonly Queue<byte[]> _records = new();
    private byte[] _buffer = [];
    private int _count;

    public TlsLookRecordCoalescer(int maxBufferedBytes = DefaultMaxBufferedBytes)
    {
        if (maxBufferedBytes < 5)
            throw new ArgumentOutOfRangeException(nameof(maxBufferedBytes), "the coalescing limit must be at least 5 bytes");
        MaxBufferedBytes = maxBufferedBytes;
    }

    public int MaxBufferedBytes { get; }

    /// <summary>Bytes currently held until a PSH boundary.</summary>
    public int BufferedBytes
    {
        get { lock (_gate) return _count; }
    }

    /// <summary>Completed payloads ready for <see cref="TryRead"/>.</summary>
    public int QueuedRecords
    {
        get { lock (_gate) return _records.Count; }
    }

    /// <summary>
    /// Adds a segment payload in sequence order. <paramref name="push"/> is true when
    /// PSH was set. Throws <see cref="InvalidDataException"/> if the pending run would
    /// exceed <see cref="MaxBufferedBytes"/>.
    /// </summary>
    public void Push(ReadOnlySpan<byte> payload, bool push)
    {
        lock (_gate)
        {
            if (payload.Length > MaxBufferedBytes - _count)
                throw new InvalidDataException($"a fake-TCP push run exceeds {MaxBufferedBytes} buffered bytes");
            if (payload.Length > 0)
            {
                if (_count + payload.Length > _buffer.Length)
                    Array.Resize(ref _buffer, Math.Max(_count + payload.Length, Math.Max(64, _buffer.Length * 2)));
                payload.CopyTo(_buffer.AsSpan(_count));
                _count += payload.Length;
            }
            if (push)
                FinishPushLocked();
        }
    }

    /// <summary>Takes the next payload completed by a push boundary, if any.</summary>
    public bool TryRead(out byte[]? record)
    {
        lock (_gate)
            return _records.TryDequeue(out record);
    }

    /// <summary>Discards unfinished and queued data.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _count = 0;
            _records.Clear();
        }
    }

    private void FinishPushLocked()
    {
        int offset = 0;
        while (offset < _count)
        {
            int left = _count - offset;
            if (left > 5 && _buffer[offset] == TlsLookRecordShaper.ApplicationDataRecordType && _buffer[offset + 1] == 3 && _buffer[offset + 2] == 3)
            {
                int recordLength = 5 + BinaryPrimitives.ReadUInt16BigEndian(_buffer.AsSpan(offset + 3, 2));
                if (recordLength > 0 && recordLength < left)
                {
                    _records.Enqueue(_buffer.AsSpan(offset, recordLength).ToArray());
                    offset += recordLength;
                    continue;
                }
            }
            _records.Enqueue(_buffer.AsSpan(offset, left).ToArray());
            break;
        }
        _count = 0;
    }
}
