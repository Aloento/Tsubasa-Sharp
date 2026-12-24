using System.Diagnostics;
using System.Threading.Channels;

namespace TsubasaSharp.FakeTcp;

/// <summary>
/// A client-side fake-TCP wire connection: a connected datagram channel to one
/// server endpoint. <see cref="Dial"/> performs the fake handshake (retrying SYN
/// every 300 ms) and Send/Receive carry one upper-layer datagram per segment.
/// </summary>
public sealed class FakeTcpConnection : IDisposable, IAsyncDisposable
{
    private const int ReceiveQueueCapacity = 256;
    private static readonly TimeSpan SynRetryInterval = TimeSpan.FromMilliseconds(300);

    private readonly Endpoint _endpoint;
    private readonly RawTcpSocket _socket;
    private readonly Ipv4Address _serverAddress;
    private readonly Channel<byte[]> _received;
    private int _disposed;
    private Exception? _cleanupError;

    private FakeTcpConnection(Endpoint endpoint, RawTcpSocket socket, Ipv4Address serverAddress, Channel<byte[]> received)
    {
        _endpoint = endpoint;
        _socket = socket;
        _serverAddress = serverAddress;
        _received = received;
    }

    public Ipv4EndPoint LocalEndPoint => _endpoint.LocalEndPoint;
    public Ipv4EndPoint RemoteEndPoint => _endpoint.RemoteEndPoint;
    public bool IsEstablished => _endpoint.Established;
    public FakeTcpState State => _endpoint.State;
    public Exception? CleanupError => Volatile.Read(ref _cleanupError);

    /// <summary>The fatal raw-socket receive error, if the receive loop stopped unexpectedly.</summary>
    public Exception? ReceiveError => _socket.ReceiveError;

    /// <summary>
    /// Opens a raw socket for localPort and handshakes with server. SYN is retried
    /// every 300 ms with the same sequence number until the handshake completes,
    /// the timeout elapses, an RST refuses the flow, or cancellation is requested.
    /// </summary>
    public static FakeTcpConnection Dial(
        Ipv4Address localAddress,
        ushort localPort,
        Ipv4EndPoint server,
        uint initialSequenceNumber,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        FakeTcpPlatform.EnsureSupported("fake-TCP Dial");
        if (localPort == 0)
            throw new ArgumentOutOfRangeException(nameof(localPort), "the local TCP port must be non-zero");
        if (server.Port == 0)
            throw new ArgumentOutOfRangeException(nameof(server), "the server TCP port must be non-zero");
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), "timeout must be positive");
        cancellationToken.ThrowIfCancellationRequested();

        Endpoint endpoint = new(localAddress, localPort, server.Address, server.Port, initialSequenceNumber, isServer: false);
        Channel<byte[]> received = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(ReceiveQueueCapacity)
        {
            SingleReader = false,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropWrite,
            AllowSynchronousContinuations = false,
        });

        RawTcpSocket? socket = null;
        FakeTcpConnection? connection = null;
        try
        {
            socket = RawTcpSocket.Open(localPort);
            connection = new FakeTcpConnection(endpoint, socket, server.Address, received);
            socket.Start(connection.OnRawPacket, connection.OnTransportClosed);

            Stopwatch elapsed = Stopwatch.StartNew();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (elapsed.Elapsed >= timeout)
                    throw HandshakeTimeout(server, timeout);
                byte[]? syn = endpoint.Open();
                if (syn is not null)
                    connection.SendRaw(syn);
                if (endpoint.Established)
                    return connection;
                if (endpoint.State == FakeTcpState.Closed)
                    throw new IOException($"fake-TCP handshake to {server} was refused (RST)");

                long phaseStart = Stopwatch.GetTimestamp();
                while (!endpoint.Established && endpoint.State != FakeTcpState.Closed)
                {
                    if (elapsed.Elapsed >= timeout || Stopwatch.GetElapsedTime(phaseStart) >= SynRetryInterval)
                        break;
                    if (socket.ReceiveError is not null)
                        throw new IOException("fake-TCP raw receive failed: " + socket.ReceiveError.Message, socket.ReceiveError);
                    cancellationToken.ThrowIfCancellationRequested();
                    Thread.Sleep(5);
                }
                if (socket.ReceiveError is not null)
                    throw new IOException("fake-TCP raw receive failed: " + socket.ReceiveError.Message, socket.ReceiveError);
                if (endpoint.Established)
                    return connection;
                if (endpoint.State == FakeTcpState.Closed)
                    throw new IOException($"fake-TCP handshake to {server} was refused (RST)");
                if (elapsed.Elapsed >= timeout)
                    throw HandshakeTimeout(server, timeout);
            }
        }
        catch
        {
            connection?.Dispose();
            socket?.Dispose();
            throw;
        }
    }

    /// <summary>Sends one datagram as a PSH+ACK segment; returns the datagram length.</summary>
    public int Send(ReadOnlySpan<byte> datagram)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new IOException("fake-TCP connection is closed");
        if (datagram.Length > Ipv4Tcp.MaxPayload)
            throw new ArgumentOutOfRangeException(nameof(datagram), $"a fake-TCP datagram cannot exceed {Ipv4Tcp.MaxPayload} bytes");
        byte[]? packet = _endpoint.Seal(datagram);
        if (packet is null)
            throw new InvalidOperationException("fake-TCP connection is not established or is closed");
        _socket.Send(packet, _serverAddress);
        return datagram.Length;
    }

    public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<int>(cancellationToken);
        try
        {
            return ValueTask.FromResult(Send(datagram.Span));
        }
        catch (Exception ex)
        {
            return ValueTask.FromException<int>(ex);
        }
    }

    /// <summary>Receives one datagram payload, waiting until one is queued or cancellation/the connection ends.</summary>
    public async ValueTask<byte[]> ReceiveDatagramAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await _received.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            throw ClosedException();
        }
    }

    /// <summary>Copies one received datagram into buffer (truncating if buffer is smaller) and returns the copied length.</summary>
    public async ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        byte[] datagram = await ReceiveDatagramAsync(cancellationToken).ConfigureAwait(false);
        int count = Math.Min(buffer.Length, datagram.Length);
        datagram.AsSpan(0, count).CopyTo(buffer.Span);
        return count;
    }

    /// <summary>Blocking receive of one datagram into buffer; 0 is a valid (empty) datagram, exceptions signal close.</summary>
    public int Receive(Span<byte> buffer)
    {
        byte[] datagram = ReceiveDatagramAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        int count = Math.Min(buffer.Length, datagram.Length);
        datagram.AsSpan(0, count).CopyTo(buffer);
        return count;
    }

    /// <summary>Sends a RST for this flow, closes the raw socket, and removes a rule this connection inserted.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            byte[]? rst = _endpoint.Reset();
            if (rst is not null)
            {
                try { _socket.Send(rst, _serverAddress); } catch (Exception) { }
            }
        }
        finally
        {
            _socket.Dispose();
            _received.Writer.TryComplete();
            Volatile.Write(ref _cleanupError, _socket.CleanupError);
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private void OnRawPacket(Ipv4Address sourceAddress, ushort sourcePort, ReadOnlySpan<byte> raw)
    {
        if (sourceAddress != _serverAddress || sourcePort != _endpoint.RemoteEndPoint.Port)
            return;
        EndpointResult result = _endpoint.OnPacket(raw);
        if (result.Reply is not null)
        {
            try { SendRaw(result.Reply); } catch (IOException) { }
        }
        if (result.Payload is not null)
            _received.Writer.TryWrite(result.Payload);
    }

    private void OnTransportClosed()
    {
        _received.Writer.TryComplete();
    }

    private void SendRaw(byte[] packet)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new IOException("fake-TCP connection is closed");
        _socket.Send(packet, _serverAddress);
    }

    private static TimeoutException HandshakeTimeout(Ipv4EndPoint server, TimeSpan timeout) =>
        new($"fake-TCP handshake to {server} did not complete within {timeout.TotalMilliseconds:0} ms");

    private static IOException ClosedException() => new("fake-TCP connection is closed");
}

