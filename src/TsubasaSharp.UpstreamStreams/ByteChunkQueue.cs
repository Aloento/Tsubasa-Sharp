namespace TsubasaSharp.UpstreamStreams;

/// <summary>FIFO of copied byte chunks with a cheap head peek; all access is under the connection gate.</summary>
internal sealed class ByteChunkQueue
{
    private readonly Queue<byte[]> _chunks = new();
    private int _head;
    private long _count;

    public long Count => _count;

    public ReadOnlyMemory<byte> PeekContiguous()
    {
        return _chunks.Count == 0 ? ReadOnlyMemory<byte>.Empty : _chunks.Peek().AsMemory(_head);
    }

    public void Enqueue(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        byte[] chunk = data.ToArray();
        _chunks.Enqueue(chunk);
        _count += chunk.Length;
    }

    public int CopyTo(Span<byte> destination)
    {
        if (destination.IsEmpty) return 0;
        int copied = 0;
        int head = _head;
        foreach (byte[] chunk in _chunks)
        {
            int start = head;
            head = 0;
            int available = chunk.Length - start;
            if (available <= 0) continue;
            int take = Math.Min(available, destination.Length - copied);
            chunk.AsSpan(start, take).CopyTo(destination[copied..]);
            copied += take;
            if (copied == destination.Length) break;
        }
        return copied;
    }

    public void Discard(int count)
    {
        if (count < 0 || count > _count) throw new ArgumentOutOfRangeException(nameof(count));
        _count -= count;
        while (count > 0)
        {
            byte[] chunk = _chunks.Peek();
            int available = chunk.Length - _head;
            if (count < available)
            {
                _head += count;
                count = 0;
            }
            else
            {
                count -= available;
                _chunks.Dequeue();
                _head = 0;
            }
        }
    }

    public void Clear()
    {
        _chunks.Clear();
        _head = 0;
        _count = 0;
    }
}
