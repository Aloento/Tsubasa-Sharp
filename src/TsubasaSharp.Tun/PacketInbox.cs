using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace TsubasaSharp.Tun;

internal readonly record struct PacketLease(byte[] Buffer, int Length);

/// <summary>
/// Bounded, pooled inbox between a platform receive pump and ReadPacketAsync. The pump hands over
/// ownership of a rented buffer in PostAsync; the inbox returns it to ArrayPool once it is copied to
/// the caller, discarded for being too large, or dropped. Complete(failure) lets readers drain what
/// was queued and then observe the failure; Abort() discards queued packets and makes pending and
/// new reads return 0 (device closed), even when a failure was recorded.
/// </summary>
internal sealed class PacketInbox
{
    private readonly Channel<PacketLease> _channel;
    private readonly ChannelReader<PacketLease> _reader;
    private readonly ChannelWriter<PacketLease> _writer;
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private Exception? _failure;
    private int _aborted;

    public PacketInbox(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _channel = Channel.CreateBounded<PacketLease>(new BoundedChannelOptions(capacity)
        {
            SingleReader = false,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });
        _reader = _channel.Reader;
        _writer = _channel.Writer;
    }

    /// <summary>
    /// Queues one complete packet, waiting while the inbox is full (bounded backpressure). Always takes
    /// ownership of <paramref name="buffer"/>: on every outcome the buffer is either queued or returned
    /// to ArrayPool. Returns false when the inbox has been completed/aborted (or completed while waiting).
    /// </summary>
    public async ValueTask<bool> PostAsync(byte[] buffer, int length, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if ((uint)length > (uint)buffer.Length)
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        if (Volatile.Read(ref _aborted) != 0)
        {
            ArrayPool<byte>.Shared.Return(buffer);
            return false;
        }

        try
        {
            await _writer.WriteAsync(new PacketLease(buffer, length), cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            ArrayPool<byte>.Shared.Return(buffer);
            return false;
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }

        if (Volatile.Read(ref _aborted) != 0)
        {
            // Abort raced with the write: the accepted lease will never be read, so drop it now.
            while (_reader.TryRead(out PacketLease discarded))
            {
                ArrayPool<byte>.Shared.Return(discarded.Buffer);
            }

            return false;
        }

        return true;
    }

    /// <summary>
    /// Reads exactly one packet. Returns its length, -1 when the packet does not fit (the packet is
    /// discarded), or 0 once the inbox is aborted/completed. A recorded failure is thrown only after
    /// packets queued before the completion have been delivered.
    /// </summary>
    public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken)
    {
        await _readGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _aborted) != 0)
                {
                    return 0;
                }

                if (_reader.TryRead(out PacketLease packet))
                {
                    try
                    {
                        if (packet.Length > destination.Length)
                        {
                            return -1;
                        }

                        packet.Buffer.AsSpan(0, packet.Length).CopyTo(destination.Span);
                        return packet.Length;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(packet.Buffer);
                    }
                }

                if (!await _reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    Exception? failure = Volatile.Read(ref _failure);
                    if (failure is not null && Volatile.Read(ref _aborted) == 0)
                    {
                        ExceptionDispatchInfo.Throw(failure);
                    }

                    return 0;
                }
            }
        }
        finally
        {
            _readGate.Release();
        }
    }

    /// <summary>Stops accepting packets; already queued packets stay readable. The first failure wins.</summary>
    public void Complete(Exception? failure = null)
    {
        if (failure is not null)
        {
            Interlocked.CompareExchange(ref _failure, failure, null);
        }

        _ = _writer.TryComplete();
    }

    /// <summary>Device is being disposed: drop queued packets and release every blocked reader with 0.</summary>
    public void Abort()
    {
        Volatile.Write(ref _aborted, 1);
        _ = _writer.TryComplete();
        while (_reader.TryRead(out PacketLease packet))
        {
            ArrayPool<byte>.Shared.Return(packet.Buffer);
        }
    }
}
