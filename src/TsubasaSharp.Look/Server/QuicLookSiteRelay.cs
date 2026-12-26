using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Look;

/// <summary>The relay's own connection to the look site for one prober flow.</summary>
public interface IQuicLookSiteConnection : IDisposable
{
    ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken);
    ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken);
}

/// <summary>A connected UDP socket to the look site. One socket per prober flow.</summary>
public sealed class UdpQuicLookSiteConnection : IQuicLookSiteConnection
{
    private readonly Socket _socket;

    public UdpQuicLookSiteConnection(IPEndPoint target)
    {
        ArgumentNullException.ThrowIfNull(target);
        _socket = new Socket(target.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try { _socket.Connect(target); }
        catch { _socket.Dispose(); throw; }
    }

    public ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
        _socket.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);

    public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken)
    {
        _ = _socket.SendAsync(datagram, SocketFlags.None, cancellationToken);
        return ValueTask.CompletedTask;
    }

    public void Dispose() => _socket.Dispose();
}

public sealed class QuicLookSiteRelayOptions
{
    /// <summary>A flow with no datagram either way for this long is ended. Default 30 seconds.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public int MaxFlows { get; init; } = 1024;
    public int MaxHeldBytes { get; init; } = 64 * 1024;
    /// <summary>Consecutive receive errors on a flow socket before the flow ends. Default 16.</summary>
    public int MaxReadErrors { get; init; } = 16;
    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(2);
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    /// <summary>Optional replacement for the per-flow connected UDP socket (tests, custom networks).</summary>
    public Func<IPEndPoint, IQuicLookSiteConnection>? Dial { get; init; }
}

public sealed class QuicLookSiteRelayStats
{
    public long Flows { get; internal set; }
    public long Refused { get; internal set; }
    public long SentBytes { get; internal set; }
    public long Held { get; internal set; }
    public long Validated { get; internal set; }
    public long Dropped { get; internal set; }
    public long SendErrors { get; internal set; }
    public long SiteErrors { get; internal set; }

    internal QuicLookSiteRelayStats Copy() => (QuicLookSiteRelayStats)MemberwiseClone();
}

/// <summary>
/// Carries datagrams that are not a look handshake of this server to the real
/// site, one connected UDP flow per prober address, and carries the site's
/// replies back. Until the prober's address is validated it receives at most
/// three times what it has sent (RFC 9000 section 8.1); the address is
/// validated when the prober sends a packet to a connection ID of at least
/// 64 bits that the site chose. Site replies that do not fit yet are held in
/// order up to a bounded size. The relay never sends anywhere but the fixed
/// target site and never forwards one prober's reply to another prober.
/// </summary>
public sealed class QuicLookSiteRelay : IDisposable
{
    public const int MinValidatingConnectionId = 8;
    public const int MaxRememberedConnectionIds = 4;

    private sealed class Flow
    {
        public required IPEndPoint Prober { get; init; }
        public required IQuicLookSiteConnection Connection { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public AmplificationLedger Amplification { get; } = new();
        public Queue<byte[]> Held { get; } = new();
        public int HeldBytes { get; set; }
        public long LastActivityMs { get; set; }
        public bool Validated { get; set; }
        public bool TooManyOwnConnectionIds { get; set; }
        public List<byte[]> SiteConnectionIds { get; } = [];
        public List<byte[]> OwnConnectionIds { get; } = [];
        public Task ReadTask { get; set; } = Task.CompletedTask;
    }

    private readonly object _gate = new();
    private readonly Dictionary<IPEndPoint, Flow> _flows = new();
    private readonly IPEndPoint _target;
    private readonly Func<IPEndPoint, ReadOnlyMemory<byte>, ValueTask> _sendToProber;
    private readonly QuicLookSiteRelayOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ITimer? _timer;
    private readonly QuicLookSiteRelayStats _stats = new();
    private bool _disposed;

    public QuicLookSiteRelay(IPEndPoint target, Func<IPEndPoint, ReadOnlyMemory<byte>, ValueTask> sendToProber, QuicLookSiteRelayOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(sendToProber);
        _target = new IPEndPoint(target.Address, target.Port);
        _sendToProber = sendToProber;
        _options = options ?? new QuicLookSiteRelayOptions();
        _timeProvider = _options.TimeProvider;
        if (_options.MaxFlows <= 0) throw new ArgumentOutOfRangeException(nameof(options), "MaxFlows must be positive.");
        if (_options.IdleTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "IdleTimeout must be positive.");
        if (_options.MaxHeldBytes < 0) throw new ArgumentOutOfRangeException(nameof(options), "MaxHeldBytes must not be negative.");
        if (_options.SweepInterval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "SweepInterval must be positive.");
        _timer = _timeProvider.CreateTimer(static state => ((QuicLookSiteRelay)state!).Sweep(), this, _options.SweepInterval, _options.SweepInterval);
    }

    public IPEndPoint Target => new(_target.Address, _target.Port);

    public QuicLookSiteRelayStats Stats
    {
        get { lock (_gate) return _stats.Copy(); }
    }

    public int FlowCount
    {
        get { lock (_gate) return _flows.Count; }
    }

    public bool HasFlow(IPEndPoint prober)
    {
        ArgumentNullException.ThrowIfNull(prober);
        lock (_gate) return _flows.ContainsKey(prober);
    }

    /// <summary>Carries one non-look datagram from <paramref name="prober"/> to the site, sending any site datagrams the arrival makes room for.</summary>
    public void Forward(IPEndPoint prober, ReadOnlySpan<byte> datagram)
    {
        ArgumentNullException.ThrowIfNull(prober);
        if (datagram.Length == 0) return;
        byte[] copy = datagram.ToArray();
        long nowMs = NowMs();
        Flow? flow;
        var immediate = new List<byte[]>();
        lock (_gate)
        {
            if (_disposed) return;
            if (_flows.Count >= _options.MaxFlows) SweepLocked(nowMs);
            if (!_flows.TryGetValue(prober, out flow))
            {
                if (_flows.Count >= _options.MaxFlows)
                {
                    _stats.Refused++;
                    return;
                }
                IQuicLookSiteConnection connection;
                try
                {
                    connection = _options.Dial is { } dial ? dial(_target) : new UdpQuicLookSiteConnection(_target);
                }
                catch (Exception ex) when (ex is SocketException or IOException or InvalidOperationException)
                {
                    _stats.SiteErrors++;
                    return;
                }
                flow = new Flow { Prober = prober, Connection = connection, Cts = new CancellationTokenSource(), LastActivityMs = nowMs };
                _flows.Add(prober, flow);
                _stats.Flows++;
                flow.ReadTask = Task.Run(() => ReadLoopAsync(flow));
            }

            flow.Amplification.AccountReceived(copy.Length);
            flow.LastActivityMs = nowMs;
            if (!flow.Validated && FromProber(flow, copy))
            {
                flow.Validated = true;
                flow.SiteConnectionIds.Clear();
                flow.OwnConnectionIds.Clear();
                flow.TooManyOwnConnectionIds = false;
                _stats.Validated++;
            }
            ReleaseHeldLocked(flow, immediate);
        }

        foreach (byte[] released in immediate) SendToProber(flow.Prober, released);
        SendToSite(flow, copy);
    }

    /// <summary>Ends and forgets one prober's flow, if present.</summary>
    public void Forget(IPEndPoint prober)
    {
        ArgumentNullException.ThrowIfNull(prober);
        Flow? flow = null;
        lock (_gate)
        {
            if (_flows.Remove(prober, out Flow? removed)) flow = removed;
        }
        if (flow != null) Close(flow);
    }

    public void Dispose()
    {
        List<Flow>? flows = null;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            flows = [.. _flows.Values];
            _flows.Clear();
        }
        _timer?.Dispose();
        foreach (Flow flow in flows) Close(flow);
    }

    private void Sweep()
    {
        List<Flow>? expired = null;
        lock (_gate)
        {
            if (_disposed) return;
            expired = SweepLocked(NowMs());
        }
        if (expired != null)
            foreach (Flow flow in expired) Close(flow);
    }

    private List<Flow>? SweepLocked(long nowMs)
    {
        List<Flow>? expired = null;
        double idleMs = _options.IdleTimeout.TotalMilliseconds;
        foreach (var pair in _flows)
        {
            if (nowMs - pair.Value.LastActivityMs <= idleMs) continue;
            expired ??= [];
            expired.Add(pair.Value);
        }
        if (expired == null) return null;
        foreach (Flow flow in expired) _flows.Remove(flow.Prober);
        return expired;
    }

    private void Close(Flow flow)
    {
        try { flow.Cts.Cancel(); } catch (ObjectDisposedException) { }
        try { flow.Connection.Dispose(); } catch (ObjectDisposedException) { }
        flow.Cts.Dispose();
    }

    private void ReleaseHeldLocked(Flow flow, List<byte[]> output)
    {
        while (flow.Held.Count > 0 && (flow.Validated || flow.Amplification.TryAccountSend(flow.Held.Peek().Length)))
        {
            byte[] datagram = flow.Held.Dequeue();
            flow.HeldBytes -= datagram.Length;
            _stats.SentBytes += datagram.Length;
            output.Add(datagram);
        }
    }

    private bool OfferSiteDatagramLocked(Flow flow, byte[] datagram)
    {
        if (!flow.Validated) FromSite(flow, datagram);
        if (flow.Validated || flow.Amplification.TryAccountSend(datagram.Length))
        {
            _stats.SentBytes += datagram.Length;
            return true;
        }
        if (flow.HeldBytes + datagram.Length > _options.MaxHeldBytes)
        {
            _stats.Dropped++;
            return false;
        }
        flow.Held.Enqueue(datagram);
        flow.HeldBytes += datagram.Length;
        _stats.Held++;
        return false;
    }

    private static bool FromProber(Flow flow, ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length == 0) return false;
        if ((datagram[0] & 0x80) == 0)
        {
            foreach (byte[] cid in flow.SiteConnectionIds)
                if (datagram.Length > cid.Length && datagram.Slice(1, cid.Length).SequenceEqual(cid)) return true;
            return false;
        }
        if (!TryReadLongHeaderConnectionIds(datagram, out ReadOnlySpan<byte> destination, out _)) return false;
        if (ContainsConnectionId(flow.SiteConnectionIds, destination)) return true;
        if (!ContainsConnectionId(flow.OwnConnectionIds, destination))
        {
            if (flow.OwnConnectionIds.Count >= MaxRememberedConnectionIds)
            {
                flow.TooManyOwnConnectionIds = true;
                return false;
            }
            flow.OwnConnectionIds.Add(destination.ToArray());
        }
        return false;
    }

    private static void FromSite(Flow flow, ReadOnlySpan<byte> datagram)
    {
        if (!TryReadLongHeaderConnectionIds(datagram, out _, out ReadOnlySpan<byte> source)) return;
        if (source.Length < MinValidatingConnectionId || flow.TooManyOwnConnectionIds) return;
        if (ContainsConnectionId(flow.OwnConnectionIds, source) || ContainsConnectionId(flow.SiteConnectionIds, source)) return;
        if (flow.SiteConnectionIds.Count >= MaxRememberedConnectionIds) return;
        flow.SiteConnectionIds.Add(source.ToArray());
    }

    private static bool ContainsConnectionId(List<byte[]> set, ReadOnlySpan<byte> candidate)
    {
        foreach (byte[] cid in set)
            if (cid.AsSpan().SequenceEqual(candidate)) return true;
        return false;
    }

    private static bool TryReadLongHeaderConnectionIds(ReadOnlySpan<byte> datagram, out ReadOnlySpan<byte> destination, out ReadOnlySpan<byte> source)
    {
        destination = default;
        source = default;
        if (datagram.Length < 7 || (datagram[0] & 0x80) == 0) return false;
        // Version negotiation packets carry no connection ID owned by either endpoint.
        if (datagram[1] == 0 && datagram[2] == 0 && datagram[3] == 0 && datagram[4] == 0) return false;
        int destinationLength = datagram[5];
        if (datagram.Length < 6 + destinationLength + 1) return false;
        destination = datagram.Slice(6, destinationLength);
        int sourceLength = datagram[6 + destinationLength];
        if (datagram.Length < 7 + destinationLength + sourceLength) return false;
        source = datagram.Slice(7 + destinationLength, sourceLength);
        return true;
    }

    private async Task ReadLoopAsync(Flow flow)
    {
        var buffer = new byte[65535];
        int consecutiveErrors = 0;
        try
        {
            while (!flow.Cts.IsCancellationRequested)
            {
                int n;
                try
                {
                    n = await flow.Connection.ReceiveAsync(buffer.AsMemory(), flow.Cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException)
                {
                    consecutiveErrors++;
                    bool ended = false;
                    lock (_gate)
                    {
                        if (!_flows.TryGetValue(flow.Prober, out Flow? current) || !ReferenceEquals(current, flow))
                        {
                            ended = true;
                        }
                        else if (consecutiveErrors > _options.MaxReadErrors)
                        {
                            _flows.Remove(flow.Prober);
                            ended = true;
                        }
                        if (!ended) _stats.SiteErrors++;
                    }
                    if (ended) break;
                    try { await Task.Delay(1, flow.Cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }
                if (n <= 0) continue;
                consecutiveErrors = 0;
                byte[] datagram = buffer.AsSpan(0, n).ToArray();
                bool sendNow;
                lock (_gate)
                {
                    if (!_flows.TryGetValue(flow.Prober, out Flow? current) || !ReferenceEquals(current, flow)) break;
                    flow.LastActivityMs = NowMs();
                    sendNow = OfferSiteDatagramLocked(flow, datagram);
                }
                if (sendNow) SendToProber(flow.Prober, datagram);
            }
        }
        catch (Exception)
        {
            // An unexpected transport failure ends this flow only; other probers keep their own sockets.
        }
        finally
        {
            bool removed;
            lock (_gate) removed = _flows.Remove(flow.Prober);
            if (removed) Close(flow);
        }
    }

    private void SendToProber(IPEndPoint prober, byte[] datagram)
    {
        ValueTask pending;
        try { pending = _sendToProber(prober, datagram); }
        catch (Exception) { IncrementSendErrors(); return; }
        if (pending.IsCompletedSuccessfully) return;
        _ = ObserveSendAsync(pending);
    }

    private async Task ObserveSendAsync(ValueTask pending)
    {
        try { await pending.ConfigureAwait(false); }
        catch (Exception) { IncrementSendErrors(); }
    }

    private void IncrementSendErrors()
    {
        lock (_gate) _stats.SendErrors++;
    }

    private void SendToSite(Flow flow, byte[] datagram) => _ = SendToSiteAsync(flow, datagram);

    private async Task SendToSiteAsync(Flow flow, byte[] datagram)
    {
        try { await flow.Connection.SendAsync(datagram, flow.Cts.Token).ConfigureAwait(false); }
        catch (SocketException) { lock (_gate) _stats.SiteErrors++; }
        catch (ObjectDisposedException) { }
        catch (OperationCanceledException) { }
    }

    private long NowMs() => _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
}
