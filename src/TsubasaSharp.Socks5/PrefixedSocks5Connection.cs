namespace TsubasaSharp.Socks5;

/// <summary>Replays already-read bytes in front of an inner connection (used to demultiplex the mixed listener).</summary>
internal sealed class PrefixedSocks5Connection : ISocks5Connection
{
    private readonly ISocks5Connection _inner;
    private readonly ReadOnlyMemory<byte> _prefix;
    private int _prefixOffset;

    internal PrefixedSocks5Connection(ISocks5Connection inner, byte prefix)
    {
        _inner = inner;
        _prefix = new byte[] { prefix };
    }

    internal PrefixedSocks5Connection(ISocks5Connection inner, ReadOnlyMemory<byte> prefix)
    {
        _inner = inner;
        _prefix = prefix.ToArray();
    }

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (_prefixOffset < _prefix.Length && buffer.Length > 0)
        {
            int count = Math.Min(buffer.Length, _prefix.Length - _prefixOffset);
            _prefix.Span.Slice(_prefixOffset, count).CopyTo(buffer.Span);
            _prefixOffset += count;
            return ValueTask.FromResult(count);
        }

        return _inner.ReadAsync(buffer, ct);
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct) => _inner.WriteAsync(buffer, ct);

    public ValueTask CompleteWritesAsync(CancellationToken ct) => _inner.CompleteWritesAsync(ct);

    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}
