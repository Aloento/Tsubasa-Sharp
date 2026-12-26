namespace TsubasaSharp.Transport;

/// <summary>
/// Latest upstream FRAG reassembly: (MsgID, Seq, Total) names a partial message; overlapping
/// bytes count once and the first byte to arrive wins; a zero-total fragment completes an
/// empty message after dropping the partial with that id. Capacity is bounded by in-flight
/// messages and bytes, evicting the oldest first.
/// </summary>
internal sealed class FragmentBuffer
{
    private sealed class Partial
    {
        public required uint Seq;
        public required uint Total;
        public required byte[] Buffer;
        public required bool[] Covered;
        public int Got;
        public long Stamp;
    }

    private const int MaxInFlight = 512;
    private const int MaxBufferedBytes = 8 * 1024 * 1024;
    private readonly Dictionary<ushort, Partial> _messages = new();
    private long _tick;
    private long _bufferedBytes;

    public int Count => _messages.Count;
    public int BufferedBytes => checked((int)_bufferedBytes);

    /// <summary>Feeds one FRAG frame. True once a message is complete; a zero-length message is valid.</summary>
    public bool TryPush(ParsedFrame frame, out byte[]? message)
    {
        message = null;
        if (frame.Kind != FrameKind.Frag) return false;
        uint offset = frame.Offset;
        uint total = frame.Total;
        if (total == 0)
        {
            Remove(frame.MessageId);
            message = Array.Empty<byte>();
            return true;
        }
        if ((ulong)offset + (ulong)frame.Data.Length > total) return false;
        if (total > (uint)MaxBufferedBytes) return false;
        _messages.TryGetValue(frame.MessageId, out Partial? partial);
        if (partial == null || partial.Seq != frame.Seq || partial.Total != total)
        {
            if (partial != null) Remove(frame.MessageId);
            while (_messages.Count >= MaxInFlight || _bufferedBytes + (long)total > MaxBufferedBytes)
            {
                if (!EvictOldest()) return false;
            }
            int size = (int)total;
            partial = new Partial { Seq = frame.Seq, Total = total, Buffer = new byte[size], Covered = new bool[size], Stamp = ++_tick };
            _messages[frame.MessageId] = partial;
            _bufferedBytes += size;
        }
        int start = checked((int)offset);
        for (int i = 0; i < frame.Data.Length; i++)
        {
            int at = start + i;
            if (!partial.Covered[at])
            {
                partial.Buffer[at] = frame.Data[i];
                partial.Covered[at] = true;
                partial.Got++;
            }
        }
        if ((uint)partial.Got >= partial.Total)
        {
            byte[] complete = partial.Buffer;
            Remove(frame.MessageId);
            message = complete;
            return true;
        }
        return false;
    }

    public void Clear()
    {
        _messages.Clear();
        _bufferedBytes = 0;
    }

    private void Remove(ushort messageId)
    {
        if (_messages.Remove(messageId, out Partial? partial)) _bufferedBytes -= partial.Buffer.Length;
    }

    private bool EvictOldest()
    {
        if (_messages.Count == 0) return false;
        ushort oldestId = 0;
        long oldestStamp = long.MaxValue;
        foreach (var pair in _messages)
        {
            if (pair.Value.Stamp < oldestStamp)
            {
                oldestStamp = pair.Value.Stamp;
                oldestId = pair.Key;
            }
        }
        Remove(oldestId);
        return true;
    }
}
