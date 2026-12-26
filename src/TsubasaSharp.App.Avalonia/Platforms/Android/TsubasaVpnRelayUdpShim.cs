using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>
/// Loopback UDP relay bridge for a RelayStreamClient that cannot receive a platform socket protector.
/// The client connects to <see cref="LocalEndPoint"/> on loopback; this shim receives its datagrams and
/// re-sends them from a VpnService-protected upstream socket to the relay. Replies are delivered from the
/// protected local socket to the first loopback endpoint that contacted it. One shim serves one client.
/// The local and upstream sockets use the relay endpoint's address family so an IPv6 relay keeps the
/// RelayStreamClient's carrier selection on its UDP path.
/// </summary>
internal sealed class TsubasaVpnRelayUdpShim : IAsyncDisposable
{
    private const int MaximumDatagramLength = 65536;

    private readonly Socket _localSocket;
    private readonly Socket _upstreamSocket;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _faultGate = new();
    private readonly Task _loops;
    private IPEndPoint? _clientEndPoint;
    private Exception? _fault;
    private int _disposed;

    private TsubasaVpnRelayUdpShim(Socket localSocket, Socket upstreamSocket)
    {
        _localSocket = localSocket;
        _upstreamSocket = upstreamSocket;
        LocalEndPoint = localSocket.LocalEndPoint as IPEndPoint
            ?? throw new InvalidOperationException("The loopback relay socket has no endpoint.");
        _loops = Task.Run(ForwardAsync);
    }

    public IPEndPoint LocalEndPoint { get; }

    /// <summary>Completes after both forwarding loops stop, whether from disposal or a socket fault.</summary>
    public Task Completion => _completion.Task;

    /// <summary>Creates, protects, and starts the shim. Throws if either socket could not be protected.</summary>
    public static TsubasaVpnRelayUdpShim Create(IPEndPoint relayEndPoint, Func<int, bool> protectSocket)
    {
        ArgumentNullException.ThrowIfNull(relayEndPoint);
        ArgumentNullException.ThrowIfNull(protectSocket);
        if (relayEndPoint.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            throw new ArgumentException("The Android relay shim requires an IPv4 or IPv6 relay endpoint.", nameof(relayEndPoint));
        var addressFamily = relayEndPoint.AddressFamily;
        IPAddress loopback = addressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;

        Socket? localSocket = null;
        Socket? upstreamSocket = null;
        try
        {
            localSocket = new Socket(addressFamily, SocketType.Dgram, ProtocolType.Udp);
            if (!protectSocket(localSocket.Handle.ToInt32()))
                throw new InvalidOperationException("Android could not protect the loopback relay socket.");
            localSocket.Bind(new IPEndPoint(loopback, 0));

            upstreamSocket = new Socket(addressFamily, SocketType.Dgram, ProtocolType.Udp);
            if (!protectSocket(upstreamSocket.Handle.ToInt32()))
                throw new InvalidOperationException("Android could not protect the relay carrier socket.");
            upstreamSocket.Connect(relayEndPoint);

            var shim = new TsubasaVpnRelayUdpShim(localSocket, upstreamSocket);
            localSocket = null;
            upstreamSocket = null;
            return shim;
        }
        catch
        {
            upstreamSocket?.Dispose();
            localSocket?.Dispose();
            throw;
        }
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
        try
        {
            _localSocket.Dispose();
        }
        catch (Exception)
        {
        }
        try
        {
            _upstreamSocket.Dispose();
        }
        catch (Exception)
        {
        }
        try
        {
            await _loops.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        _stop.Dispose();
    }

    private async Task ForwardAsync()
    {
        try
        {
            Task clientToRelay = ClientToRelayAsync();
            Task relayToClient = RelayToClientAsync();
            await Task.WhenAll(clientToRelay, relayToClient).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            RecordFault(ex);
        }
        finally
        {
            _completion.TrySetResult();
        }
    }

    private async Task ClientToRelayAsync()
    {
        var buffer = new byte[MaximumDatagramLength];
        EndPoint anyClient = new IPEndPoint(
            _localSocket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                SocketReceiveFromResult received = await _localSocket.ReceiveFromAsync(
                    buffer.AsMemory(), SocketFlags.None, anyClient, _stop.Token).ConfigureAwait(false);
                if (received.ReceivedBytes <= 0)
                    continue;
                var remote = (IPEndPoint)received.RemoteEndPoint;
                IPEndPoint? expected = Volatile.Read(ref _clientEndPoint);
                if (expected is null)
                {
                    Interlocked.CompareExchange(ref _clientEndPoint, remote, null);
                    expected = Volatile.Read(ref _clientEndPoint);
                }
                if (expected is null || !expected.Equals(remote))
                    continue;

                await _upstreamSocket.SendAsync(
                    buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested)
        {
        }
        catch (SocketException) when (_stop.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            RecordFault(ex);
        }
    }

    private async Task RelayToClientAsync()
    {
        var buffer = new byte[MaximumDatagramLength];
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                int received = await _upstreamSocket.ReceiveAsync(
                    buffer.AsMemory(), SocketFlags.None, _stop.Token).ConfigureAwait(false);
                if (received <= 0)
                    continue;
                IPEndPoint? client = Volatile.Read(ref _clientEndPoint);
                if (client is null)
                    continue;

                await _localSocket.SendToAsync(
                    buffer.AsMemory(0, received), SocketFlags.None, client, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested)
        {
        }
        catch (SocketException) when (_stop.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            RecordFault(ex);
        }
    }

    private void RecordFault(Exception exception)
    {
        lock (_faultGate)
        {
            _fault ??= exception;
        }
        try
        {
            _stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
