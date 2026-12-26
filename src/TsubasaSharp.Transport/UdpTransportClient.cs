using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using TsubasaSharp.Crypto;

namespace TsubasaSharp.Transport;

/// <summary>
/// Real UDP client for one latest-only raw-IP session. Construct it with the Argon2id PSK
/// (PasswordKeyDerivation.DerivePsk), the server endpoint and TransportOptions; StartAsync runs
/// the v2 handshake and the ML-KEM exchange before returning. DatagramReceived delivers validated,
/// reordered inner raw IPv4/IPv6 datagrams; SendAsync sends them as DATA/FRAG frames.
/// </summary>
public sealed class UdpTransportClient : IAsyncDisposable
{
    private readonly IPEndPoint _server;
    private readonly TransportOptions _options;
    private readonly Socket _socket;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _established = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private byte[]? _clientPrivate;
    private byte[]? _clientPublic;
    private LatestSession? _session;
    private Exception? _failure;
    private DateTime _lastHelloAt;
    private DateTime _handshakeSentAt;
    private TimeSpan _retry = TimeSpan.FromMilliseconds(250);
    private Task? _receiveLoop;
    private Task? _tickLoop;
    private long _handshakeInitiations;
    private long _handshakeRetransmits;
    private long _handshakesCompleted;
    private int _started;
    private bool _disposed;
    private const long SkewSeconds = 120;

    public UdpTransportClient(IPEndPoint serverEndpoint, TransportOptions options)
    {
        ArgumentNullException.ThrowIfNull(serverEndpoint);
        ArgumentNullException.ThrowIfNull(options);
        if (serverEndpoint.Address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            throw new ArgumentException("server endpoint must be IPv4 or IPv6", nameof(serverEndpoint));
        options.Validate();
        _server = serverEndpoint;
        _options = options;
        _socket = new Socket(serverEndpoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        _socket.Bind(new IPEndPoint(serverEndpoint.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
    }

    /// <summary>Raised on a background thread with each validated, in-order raw-IP app datagram.</summary>
    public event Action<RawIpDatagram>? DatagramReceived;

    public uint SessionId
    {
        get { lock (_gate) return _session?.SessionId ?? 0; }
    }

    public IPEndPoint LocalEndPoint => (IPEndPoint)_socket.LocalEndPoint!;
    public IPEndPoint ServerEndPoint => _server;

    public bool IsEstablished
    {
        get { lock (_gate) return _session is { IsEstablished: true, IsClosed: false } && _failure == null; }
    }

    public string? LastError
    {
        get { lock (_gate) return _failure?.Message; }
    }

    public TransportCounters Statistics
    {
        get
        {
            lock (_gate)
            {
                TransportCounters snapshot = _session != null ? _session.Statistics() : new TransportCounters();
                return snapshot with
                {
                    HandshakeInitiations = Interlocked.Read(ref _handshakeInitiations),
                    HandshakeRetransmits = Interlocked.Read(ref _handshakeRetransmits),
                    HandshakesCompleted = Interlocked.Read(ref _handshakesCompleted),
                };
            }
        }
    }

    /// <summary>Runs the handshake and the PQ exchange; returns once the session is established or throws.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("client already started");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _clientPrivate = new byte[32];
            _clientPublic = new byte[32];
            X25519Agreement.GenerateKeyPair(_clientPrivate, _clientPublic);
            _retry = TimeSpan.FromMilliseconds(250);
            Interlocked.Increment(ref _handshakeInitiations);
            SendHelloLocked(DateTime.UtcNow);
            _receiveLoop = Task.Run(ReceiveLoopAsync);
            _tickLoop = Task.Run(TickLoopAsync);
        }
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_options.ConnectTimeout);
        try
        {
            await _established.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Exception timeout = new TimeoutException("transport session was not established within " + _options.ConnectTimeout);
            lock (_gate) FailLocked(timeout.Message, timeout);
            throw timeout;
        }
        catch (OperationCanceledException)
        {
            lock (_gate) FailLocked("client start was cancelled");
            throw;
        }
    }

    /// <summary>Sends one raw IPv4/IPv6 datagram (already carrying its IP header).</summary>
    public Task SendAsync(ReadOnlyMemory<byte> rawIp, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failure != null) throw new InvalidOperationException("client failed: " + _failure.Message, _failure);
            if (_session == null) throw new InvalidOperationException("client is not started");
            if (!_session.IsEstablished) throw new InvalidOperationException("session is not established");
            List<byte[]> wires = _session.SendRawIp(rawIp.ToArray(), DateTime.UtcNow);
            CheckSessionFaultLocked(_session);
            SendWireLocked(wires);
        }
        return Task.CompletedTask;
    }

    private void SendHelloLocked(DateTime now)
    {
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        byte[] hello = HandshakeCodec.BuildInit(_options.Psk, _clientPublic!, timestamp, LatestCapabilities.Version, LatestCapabilities.Version, LatestCapabilities.Offered);
        try
        {
            _socket.SendTo(hello, SocketFlags.None, _server);
        }
        catch (SocketException ex)
        {
            throw new InvalidOperationException("UDP send of handshake failed: " + ex.Message, ex);
        }
        _lastHelloAt = now;
        _handshakeSentAt = now;
    }

    private void SendWireLocked(List<byte[]> wires)
    {
        if (wires.Count == 0) return;
        try
        {
            foreach (byte[] wire in wires) _socket.SendTo(wire, SocketFlags.None, _server);
        }
        catch (SocketException ex)
        {
            FailLocked("UDP send failed: " + ex.Message, ex);
        }
        catch (ObjectDisposedException ex)
        {
            if (!_disposed) FailLocked("UDP socket closed: " + ex.Message, ex);
        }
    }

    private void FailLocked(string message, Exception? error = null)
    {
        _failure ??= error ?? new InvalidOperationException(message);
        _established.TrySetException(_failure);
        _session?.Close();
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void CheckSessionFaultLocked(LatestSession session)
    {
        if (session.FaultReason != null) FailLocked("session failed: " + session.FaultReason);
    }

    private void HandleHandshakeResponseLocked(byte[] datagram, DateTime now)
    {
        HandshakeError error = HandshakeCodec.TryParseResponse(datagram, _options.Psk, _clientPublic!, out HandshakeResponseMessage? message);
        if (error != HandshakeError.None || message == null) return;
        long nowSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (Math.Abs(nowSeconds - message.TimestampSeconds) > SkewSeconds)
        {
            FailLocked("handshake response timestamp is outside the allowed skew");
            return;
        }
        if (message.SessionId == 0)
        {
            FailLocked("server refused the handshake (versions " + string.Join(",", message.Versions) + ")");
            return;
        }
        if (message.Versions.Length != 1 || message.Versions[0] != LatestCapabilities.Version)
        {
            FailLocked("server did not select latest protocol version 2");
            return;
        }
        if ((message.Capabilities & LatestCapabilities.Required) != LatestCapabilities.Required)
        {
            FailLocked("server does not offer both CapPq and Cap312");
            return;
        }
        if (message.Ephemeral.Length != 32) return;
        byte[] shared = X25519Agreement.DeriveSharedSecret(_clientPrivate!, message.Ephemeral);
        TimeSpan rtt = now - _handshakeSentAt;
        if (rtt < TimeSpan.FromMilliseconds(1)) rtt = TimeSpan.FromMilliseconds(100);
        if (rtt > TimeSpan.FromSeconds(2)) rtt = TimeSpan.FromSeconds(2);
        var session = new LatestSession(_options.Psk, isClient: true, message.SessionId, _clientPublic!, message.Ephemeral, shared,
            LatestCapabilities.Offered, message.Capabilities, _options, now, rtt);
        _session = session;
        SendWireLocked(session.Begin(now));
    }

    private async Task ReceiveLoopAsync()
    {
        byte[] buffer = new byte[65535];
        EndPoint any = new IPEndPoint(_socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (!_cts.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                if (_cts.IsCancellationRequested) break;
                continue;
            }
            if (result.ReceivedBytes <= 0) continue;
            IPEndPoint remote = (IPEndPoint)result.RemoteEndPoint;
            if (!remote.Address.Equals(_server.Address) || remote.Port != _server.Port) continue;
            byte[] datagram = buffer.AsSpan(0, result.ReceivedBytes).ToArray();
            List<RawIpDatagram>? ready = null;
            bool becameEstablished = false;
            lock (_gate)
            {
                if (_disposed || _failure != null) continue;
                DateTime now = DateTime.UtcNow;
                if (_session == null)
                {
                    HandleHandshakeResponseLocked(datagram, now);
                }
                else
                {
                    LatestSession session = _session;
                    SendWireLocked(session.HandleDatagram(datagram, now));
                    CheckSessionFaultLocked(session);
                    ready = session.TakeReady();
                    if (session.IsEstablished && Interlocked.Read(ref _handshakesCompleted) == 0)
                    {
                        Interlocked.Exchange(ref _handshakesCompleted, 1);
                        becameEstablished = true;
                    }
                }
            }
            if (becameEstablished) _established.TrySetResult();
            RaiseReady(ready);
        }
    }

    private async Task TickLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(10, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            List<RawIpDatagram>? ready = null;
            bool becameEstablished = false;
            lock (_gate)
            {
                if (_disposed || _failure != null) continue;
                DateTime now = DateTime.UtcNow;
                if (_session == null)
                {
                    if (_clientPublic != null && now - _lastHelloAt >= _retry)
                    {
                        SendHelloLocked(now);
                        Interlocked.Increment(ref _handshakeRetransmits);
                        TimeSpan doubled = TimeSpan.FromTicks(_retry.Ticks * 2);
                        _retry = doubled > TimeSpan.FromSeconds(2) ? TimeSpan.FromSeconds(2) : doubled;
                    }
                    continue;
                }
                LatestSession session = _session;
                SendWireLocked(session.Tick(now));
                CheckSessionFaultLocked(session);
                ready = session.TakeReady();
                if (session.IsEstablished && Interlocked.Read(ref _handshakesCompleted) == 0)
                {
                    Interlocked.Exchange(ref _handshakesCompleted, 1);
                    becameEstablished = true;
                }
            }
            if (becameEstablished) _established.TrySetResult();
            RaiseReady(ready);
        }
    }

    private void RaiseReady(List<RawIpDatagram>? ready)
    {
        if (ready == null || ready.Count == 0) return;
        Action<RawIpDatagram>? handler = DatagramReceived;
        if (handler == null) return;
        foreach (RawIpDatagram datagram in ready)
        {
            try { handler(datagram); }
            catch { /* a consumer callback must not kill the receive loop */ }
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        try { _socket.Dispose(); } catch (ObjectDisposedException) { }
        lock (_gate)
        {
            _session?.Dispose();
            _session = null;
        }
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }
}
