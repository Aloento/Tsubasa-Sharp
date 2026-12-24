namespace TsubasaSharp.Socks5;

/// <summary>
/// A bidirectional byte connection used as either side of a SOCKS5 CONNECT relay.
/// Implementations must honor cancellation tokens and support one concurrent reader and one concurrent writer.
/// Disposal must release the underlying transport, unblock pending operations, and be idempotent.
/// </summary>
public interface ISocks5Connection : IAsyncDisposable
{
    /// <summary>Reads at most <paramref name="buffer"/> length bytes; a non-empty buffer returning 0 means end of stream.</summary>
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct);

    /// <summary>Writes the entire buffer or throws.</summary>
    ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct);

    /// <summary>Half-closes the write side without closing the read side. Repeated calls must be harmless.</summary>
    ValueTask CompleteWritesAsync(CancellationToken ct);
}
