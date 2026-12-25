using System.Threading.Channels;
using Foundation;
using NetworkExtension;
using TsubasaSharp.Client.Net;

namespace TsubasaSharp.App.Avalonia.Platforms.iOS.Extension;

/// <summary>
/// Adapts the Network Extension packet flow to the shared <see cref="ITunDevice"/> contract so the
/// existing TUN pipeline, DNS, rules and relay transports can run unchanged inside the extension process.
/// The flow is the only owner of the tunnel interface: inbound packets are copied from the packet arrays
/// handed to <see cref="NEPacketTunnelFlow.ReadPackets"/> into a bounded queue, and outbound packets are
/// written back with the address family encoded from the IP header version.
/// </summary>
internal sealed class IosPacketTunnelDevice : ITunDevice
{
    private const int AddressFamilyInet = 2;
    private const int AddressFamilyInet6 = 30;
    private const int QueueCapacity = 256;

    private readonly NEPacketTunnelFlow _flow;
    private readonly Channel<byte[]> _packets = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(QueueCapacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
    });
    private readonly object _writeGate = new();
    private int _started;
    private int _disposed;

    internal IosPacketTunnelDevice(NEPacketTunnelFlow flow)
    {
        _flow = flow ?? throw new ArgumentNullException(nameof(flow));
    }

    /// <summary>Arms the first asynchronous packet read. Called once, after iOS accepted the tunnel network settings.</summary>
    internal void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("The packet flow has already been started.");
        ArmRead();
    }

    private void ArmRead()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        try
        {
            // The completion handler is invoked on a Network Extension queue; it copies, enqueues and arms again.
            _flow.ReadPackets(OnPacketsRead);
        }
        catch (Exception ex)
        {
            _packets.Writer.TryComplete(ex);
        }
    }

    private void OnPacketsRead(NSData[] packets, NSNumber[] protocols)
    {
        if (packets is not null)
        {
            foreach (NSData packet in packets)
            {
                if (packet is null)
                    continue;
                byte[] bytes = packet.ToArray();
                if (bytes.Length == 0)
                    continue;
                if (Volatile.Read(ref _disposed) != 0)
                    return;
                // A full queue drops the incoming datagram instead of blocking the Network Extension queue.
                _ = _packets.Writer.TryWrite(bytes);
            }
        }

        ArmRead();
    }

    /// <inheritdoc />
    public async ValueTask<int> ReadPacketAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return 0;
            if (!await _packets.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                return 0;
            while (_packets.Reader.TryRead(out byte[]? packet))
            {
                if (packet is null)
                    continue;
                if (packet.Length > buffer.Length)
                    return -1;
                packet.AsSpan().CopyTo(buffer.Span);
                return packet.Length;
            }
        }
    }

    /// <inheritdoc />
    public ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (packet.IsEmpty)
            return ValueTask.CompletedTask;

        int protocol = (packet.Span[0] >> 4) switch
        {
            4 => AddressFamilyInet,
            6 => AddressFamilyInet6,
            _ => throw new IOException("The TUN pipeline produced a packet with an unknown IP version."),
        };

        using NSData data = NSData.FromArray(packet.ToArray());
        using NSNumber number = NSNumber.FromInt32(protocol);
        lock (_writeGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_flow.WritePackets(new[] { data }, new[] { number }))
                throw new IOException("The iOS packet tunnel flow rejected a packet write.");
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _packets.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}
