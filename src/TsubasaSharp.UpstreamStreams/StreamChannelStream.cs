using System;
using System.Threading;
using System.Threading.Tasks;

namespace TsubasaSharp.UpstreamStreams;

/// <summary>
/// Exposes an upstream <see cref="StreamChannel"/> through the .NET <see cref="Stream"/> abstraction so existing
/// relay byte pumps can use either multiplexer without protocol-specific branches. Reads and writes are asynchronous;
/// synchronous IO and seeking are not supported. Disposing after both a clean local FIN and a fully read peer FIN
/// releases the channel without sending RESET, while an incomplete close sends RESET so the peer does not wait forever.
/// </summary>
public sealed class StreamChannelStream : Stream
{
    private readonly StreamChannel _channel;
    private bool _readCompleted;
    private int _disposed;

    public StreamChannelStream(StreamChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        _channel = channel;
    }

    /// <summary>The wrapped upstream stream channel.</summary>
    public StreamChannel Channel => _channel;

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException("upstream streams have no known length");

    public override long Position
    {
        get => throw new NotSupportedException("upstream streams are not seekable");
        set => throw new NotSupportedException("upstream streams are not seekable");
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("use ReadAsync on an upstream stream");

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("use WriteAsync on an upstream stream");

    public override long Seek(long offset, SeekOrigin origin) =>
        throw new NotSupportedException("upstream streams are not seekable");

    public override void SetLength(long value) =>
        throw new NotSupportedException("upstream streams have no known length");

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (buffer.IsEmpty) return 0;
        int read = await _channel.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (read == 0) _readCompleted = true;
        return read;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _channel.WriteAsync(buffer, cancellationToken);
    }

    /// <summary>Queues FIN after every buffered byte; a second call is a no-op.</summary>
    public ValueTask CompleteWritesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _channel.CompleteWrites();
        return ValueTask.CompletedTask;
    }

    /// <summary>Releases the channel, sending RESET unless both write and read sides reached a clean FIN.</summary>
    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_channel.IsReset || (_readCompleted && _channel.WritesCompleted)) return;
        try
        {
            _channel.Reset(StreamResetCodes.Stopped);
        }
        catch (ObjectDisposedException)
        {
            // The owning connection closed first; there is no peer left to reset.
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) DisposeAsync().AsTask().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }
}
