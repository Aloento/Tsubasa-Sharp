using System.Buffers;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Android.OS;
using Android.Systems;
using TsubasaSharp.Client.Net;
using OperationCanceledException = System.OperationCanceledException;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>
/// ITunDevice backed by the Android VpnService ParcelFileDescriptor. The descriptor must be established in
/// non-blocking mode (Builder.SetBlocking(false)): reads are driven by android.system.Os.poll with a bounded
/// timeout so shutdown never depends on closing a descriptor that another thread is blocked reading.
/// </summary>
internal sealed class TsubasaVpnAndroidTunDevice : ITunDevice
{
    private const int PollTimeoutMilliseconds = 200;
    private const int MaximumPacketLength = 65536;

    private readonly ParcelFileDescriptor _readDescriptor;
    private readonly ParcelFileDescriptor _writeDescriptor;
    private readonly Java.IO.FileDescriptor _readFileDescriptor;
    private readonly Java.IO.FileDescriptor _writeFileDescriptor;
    private readonly Channel<byte[]> _packets;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _reader;
    private readonly object _writeGate = new();
    private int _disposed;

    private TsubasaVpnAndroidTunDevice(ParcelFileDescriptor readDescriptor, ParcelFileDescriptor writeDescriptor)
    {
        _readDescriptor = readDescriptor;
        _writeDescriptor = writeDescriptor;
        _readFileDescriptor = readDescriptor.FileDescriptor
            ?? throw new InvalidOperationException("The Android TUN read descriptor is invalid.");
        _writeFileDescriptor = writeDescriptor.FileDescriptor
            ?? throw new InvalidOperationException("The Android TUN write descriptor is invalid.");
        _packets = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        _reader = Task.Factory.StartNew(ReadLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>Takes ownership of both duplicated descriptors, including on failure.</summary>
    public static TsubasaVpnAndroidTunDevice Create(ParcelFileDescriptor readDescriptor, ParcelFileDescriptor writeDescriptor)
    {
        ArgumentNullException.ThrowIfNull(readDescriptor);
        ArgumentNullException.ThrowIfNull(writeDescriptor);
        try
        {
            return new TsubasaVpnAndroidTunDevice(readDescriptor, writeDescriptor);
        }
        catch
        {
            CloseQuietly(writeDescriptor);
            CloseQuietly(readDescriptor);
            throw;
        }
    }

    public async ValueTask<int> ReadPacketAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (await _packets.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!_packets.Reader.TryRead(out byte[]? packet))
                continue;
            if (packet.Length > buffer.Length)
                return -1;
            packet.AsSpan().CopyTo(buffer.Span);
            return packet.Length;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return 0;
    }

    public ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(TsubasaVpnAndroidTunDevice));
        if (packet.Length == 0)
            return ValueTask.CompletedTask;

        lock (_writeGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(TsubasaVpnAndroidTunDevice));
            byte[]? rented = null;
            try
            {
                int written = 0;
                byte[] source;
                int sourceOffset;
                int sourceCount;
                if (MemoryMarshal.TryGetArray(packet, out ArraySegment<byte> segment) && segment.Array is not null)
                {
                    source = segment.Array;
                    sourceOffset = segment.Offset;
                    sourceCount = segment.Count;
                }
                else
                {
                    rented = ArrayPool<byte>.Shared.Rent(packet.Length);
                    packet.Span.CopyTo(rented);
                    source = rented;
                    sourceOffset = 0;
                    sourceCount = packet.Length;
                }
                // The write side shares O_NONBLOCK with the read side. A full TUN queue surfaces as
                // EAGAIN; retry briefly rather than failing the whole data plane on backpressure.
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        written = Os.Write(_writeFileDescriptor, source, sourceOffset, sourceCount);
                        break;
                    }
                    catch (ErrnoException ex) when (ex.Errno == OsConstants.Eagain && attempt < 100)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (Volatile.Read(ref _disposed) != 0)
                            throw new ObjectDisposedException(nameof(TsubasaVpnAndroidTunDevice));
                        Thread.Sleep(1);
                    }
                }
                if (written != packet.Length)
                    throw new IOException("The Android TUN write was incomplete.");
            }
            catch (ErrnoException ex)
            {
                throw new IOException("The Android TUN write failed.", ex);
            }
            catch (Java.Lang.Exception ex)
            {
                throw new IOException("The Android TUN write failed.", ex);
            }
            finally
            {
                if (rented is not null)
                    ArrayPool<byte>.Shared.Return(rented);
            }
        }
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            _stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        _packets.Writer.TryComplete();
        // The reader exits on cancellation or within the bounded poll timeout; never close descriptors
        // underneath an in-flight poll/read (a recycled fd could otherwise be touched).
        try
        {
            await _reader.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        // Serialize with in-flight writes before closing the descriptors.
        lock (_writeGate)
        {
            CloseQuietly(_readDescriptor);
            CloseQuietly(_writeDescriptor);
        }
        _stop.Dispose();
    }

    private void ReadLoop()
    {
        var buffer = new byte[MaximumPacketLength];
        StructPollfd? pollDescriptor = null;
        try
        {
            pollDescriptor = new StructPollfd
            {
                Fd = _readFileDescriptor,
                Events = (short)OsConstants.Pollin,
            };
            StructPollfd[] pollSet = { pollDescriptor };
            while (!_stop.IsCancellationRequested)
            {
                int ready;
                try
                {
                    ready = Os.Poll(pollSet, PollTimeoutMilliseconds);
                }
                catch (ErrnoException ex) when (ex.Errno == OsConstants.Eintr)
                {
                    continue;
                }
                catch (ErrnoException)
                {
                    break;
                }
                catch (Java.Lang.Exception)
                {
                    break;
                }
                if (_stop.IsCancellationRequested)
                    break;
                if (ready <= 0)
                    continue;

                int count;
                try
                {
                    count = Os.Read(_readFileDescriptor, buffer, 0, buffer.Length);
                }
                catch (ErrnoException ex) when (ex.Errno == OsConstants.Eagain || ex.Errno == OsConstants.Eintr)
                {
                    continue;
                }
                catch (ErrnoException)
                {
                    break;
                }
                catch (Java.Lang.Exception)
                {
                    break;
                }
                if (count <= 0)
                    break;

                var packet = new byte[count];
                Buffer.BlockCopy(buffer, 0, packet, 0, count);
                try
                {
                    _packets.Writer.WriteAsync(packet, _stop.Token).AsTask().GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ChannelClosedException)
                {
                    break;
                }
            }
        }
        finally
        {
            pollDescriptor?.Dispose();
            _packets.Writer.TryComplete();
        }
    }

    private static void CloseQuietly(ParcelFileDescriptor descriptor)
    {
        try
        {
            descriptor.Close();
        }
        catch (Exception)
        {
        }
    }
}
