namespace TsubasaSharp.Protocol;

/// <summary>
/// Rebuilds FRAG messages following the upstream internal/frame.Reassembler semantics:
/// (MsgID, Seq, Total) identifies a partial, overlapping bytes count once, a first-come
/// byte wins, a Total=0 fragment completes empty and drops any partial with that MsgID, and
/// capacity is bounded by in-flight message count and buffered bytes (oldest evicted first).
/// TsubasaSharp-private FragExtended frames (32-bit offset/total) use the same state for
/// whole packets above 65535 bytes, allowing the IPv6 maximum of 65575 bytes.
/// </summary>
public sealed class FragmentReassembler
{
    public const int DefaultMaxInFlight = 512;
    public const int DefaultMaxBufferedBytes = 8 * 1024 * 1024;

    private sealed class Partial
    {
        public required uint Seq;
        public required uint Total;
        public required byte[] Buffer;
        public required bool[] Covered;
        public int Got;
        public long Stamp;
    }

    private readonly Dictionary<ushort, Partial> _messages = new();
    private readonly int _maxInFlight;
    private readonly int _maxBufferedBytes;
    private long _tick;
    private long _bufferedBytes;

    public FragmentReassembler(int maxInFlight = DefaultMaxInFlight, int maxBufferedBytes = DefaultMaxBufferedBytes)
    {
        if (maxInFlight <= 0) throw new ArgumentOutOfRangeException(nameof(maxInFlight));
        if (maxBufferedBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxBufferedBytes));
        _maxInFlight = maxInFlight;
        _maxBufferedBytes = maxBufferedBytes;
    }

    public int MaxInFlight => _maxInFlight;
    public int MaxBufferedBytes => _maxBufferedBytes;
    public int Count => _messages.Count;
    public int BufferedBytes => checked((int)_bufferedBytes);

    /// <summary>Feeds a parsed FRAG frame. Returns true once the message is complete (empty is valid).</summary>
    public bool TryPush(TunnelFrame? frame, out byte[]? message)
    {
        message = null;
        if (frame == null || !frame.IsKnownType) return false;
        bool extended = frame.Type == (byte)TunnelFrameType.FragExtended;
        if (!extended && frame.Type != (byte)TunnelFrameType.Frag) return false;
        uint offset = extended ? frame.Offset32 : frame.Offset;
        uint total = extended ? frame.Total32 : frame.Total;

        if (total == 0)
        {
            Remove(frame.MessageId);
            message = Array.Empty<byte>();
            return true;
        }

        if ((ulong)offset + (ulong)frame.Data.Length > total) return false;
        if (total > (uint)_maxBufferedBytes) return false;

        _messages.TryGetValue(frame.MessageId, out var partial);
        if (partial == null || partial.Seq != frame.Seq || partial.Total != total)
        {
            if (partial != null) Remove(frame.MessageId);
            while (_messages.Count >= _maxInFlight || _bufferedBytes + (long)total > _maxBufferedBytes)
            {
                if (!EvictOldest()) return false;
            }
            int size = (int)total;
            partial = new Partial
            {
                Seq = frame.Seq,
                Total = total,
                Buffer = new byte[size],
                Covered = new bool[size],
                Stamp = ++_tick,
            };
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
            var complete = partial.Buffer;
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
        if (_messages.Remove(messageId, out var partial)) _bufferedBytes -= partial.Buffer.Length;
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
