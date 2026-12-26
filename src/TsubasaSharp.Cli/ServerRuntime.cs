using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Crypto;
using TsubasaSharp.Obfs;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Cli;

internal static class ServerRuntime
{
    internal const int DefaultMaxSessions = 64;

    public static async Task<int> RunAsync(IPEndPoint listen, IPEndPoint upstream, byte[] psk, CancellationToken ct, int fecRepairs = 0, int fecGeneration = 16, bool harq = false, ObfsCodec? obfs = null, ReorderConfig? reorder = null, bool adaptive = false, PostQuantumPolicy postQuantum = PostQuantumPolicy.Opportunistic, TimeSpan? postQuantumExchangeTimeout = null, Action<ServerPeer>? onSessionClosed = null, int maxSessions = DefaultMaxSessions, PeerTaskTracker? taskTracker = null, Action<ServerPeer>? onPeerAdmitted = null)
    {
        if (maxSessions < 1)
            throw new ArgumentOutOfRangeException(nameof(maxSessions));
        using TimerResolutionScope timerResolution = TimerResolutionScope.TryEnable();
        using var wire = UdpSupport.Bind(listen);
        // The receive loop blocks synchronously; a short timeout bounds cancellation latency.
        wire.ReceiveTimeout = 250;
        using var link = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var responder = new HandshakeResponder(psk, ProtocolConstants.Version, ProtocolConstants.Version, ProtocolV2.CapPq, postQuantumPolicy: postQuantum);
        var sessions = new Dictionary<uint, ServerPeer>();
        var sessionsGate = new object();
        var peerTasks = taskTracker ?? new PeerTaskTracker();
        var sendGate = new object();
        var buffer = new byte[65535];
        string fec = fecRepairs > 0 ? $"gen={fecGeneration},repairs={fecRepairs}" : "off";
        if (harq) fec += " harq=on";
        if (adaptive) fec += " adaptive=on";
        string reorderText = reorder is null ? "off" : reorder.Describe();
        CliLog.Info("server", $"ready listen={wire.LocalEndPoint} upstream={upstream} capabilities=0x{responder.Capabilities:x} fec={fec} obfs={(obfs is null ? "off" : obfs.PrefixStyle.ToString())} reorder={reorderText}");
        void RemoveAndDispose(ServerPeer peer)
        {
            bool removed;
            lock (sessionsGate)
            {
                removed = sessions.TryGetValue(peer.Session.SessionId, out ServerPeer? current) && ReferenceEquals(current, peer);
                if (removed) sessions.Remove(peer.Session.SessionId);
            }
            if (!removed) return;
            peer.Dispose();
            onSessionClosed?.Invoke(peer);
        }
        void OnExchangeFailed(ServerPeer peer) => RemoveAndDispose(peer);
        async Task TrackPeerAsync(ServerPeer peer)
        {
            uint sessionId = peer.Session.SessionId;
            try { await peer.Completion.ConfigureAwait(false); }
            catch { /* RunAsync logs its own failures; completion still releases the session slot. */ }
            try { RemoveAndDispose(peer); }
            catch (Exception ex) { CliLog.Error("server", $"session {sessionId:x8}: cleanup after peer completion failed: {ex.Message}"); }
        }
        // Blocking receive on a dedicated thread: an async receive per datagram costs a
        // thread-pool wake that dwarfs the work it feeds. RunAsync stays asynchronous even
        // when its caller awaits the returned task in-process.
        Task receiveLoop = Task.Factory.StartNew(() =>
        {
            while (!ct.IsCancellationRequested)
            {
                EndPoint receivedFrom = UdpSupport.AnyEndPoint(listen);
                int receivedBytes;
                try
                {
                    // Blocking receive: one wake per datagram and no thread-pool dispatch per packet.
                    receivedBytes = wire.ReceiveFrom(buffer, SocketFlags.None, ref receivedFrom);
                }
                catch (SocketException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
                {
                    if (ct.IsCancellationRequested) break;
                    continue;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                {
                    // Windows reports ICMP port-unreachable as WSAECONNRESET on a UDP
                    // socket (often from an earlier SendTo). It is transient, not a
                    // reason to terminate the listener or its live sessions.
                    CliLog.Info("server", "ignored UDP connection-reset indication");
                    continue;
                }

                var remote = (IPEndPoint)receivedFrom;
                ReadOnlySpan<byte> datagram = buffer.AsSpan(0, receivedBytes);
                if (obfs is not null)
                {
                    if (!obfs.TryUnwrap(datagram, out byte[] unwrapped)) continue;
                    datagram = unwrapped;
                }
                if (datagram.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(datagram) == 0)
                {
                    HandshakeAcceptResult accepted;
                    try
                    {
                        accepted = responder.Accept(datagram);
                    }
                    catch (Exception ex)
                    {
                        CliLog.Error("server", $"handshake processing failed for {remote}: {ex.Message}");
                        continue;
                    }

                    if (accepted.Succeeded && accepted.Session is { } session)
                    {
                        uint sid = session.SessionId;
                        bool duplicate;
                        bool atCapacity;
                        lock (sessionsGate)
                        {
                            duplicate = sessions.ContainsKey(sid);
                            atCapacity = !duplicate && sessions.Count >= maxSessions;
                        }
                        if (duplicate || atCapacity)
                        {
                            session.Dispose();
                            if (duplicate)
                                CliLog.Error("server", $"duplicate session id {sid:x8} from {remote} ignored");
                            else
                                CliLog.Info("server", $"session limit {maxSessions} reached; refused session {sid:x8} from {remote}");
                            continue;
                        }
                        ServerPeer peer;
                        try
                        {
                            peer = new ServerPeer(
                                session,
                                remote,
                                upstream,
                                (data, destination) => SendWire(wire, sendGate, data, destination, "data", obfs),
                                fecRepairs,
                                fecGeneration,
                                harq,
                                reorder,
                                obfs is null ? (spanData, destination) => SendWireFast(wire, sendGate, spanData, destination) : null,
                                adaptive,
                                (ushort)((IPEndPoint)wire.LocalEndPoint!).Port,
                                OnExchangeFailed,
                                postQuantumExchangeTimeout);
                        }
                        catch (Exception ex)
                        {
                            session.Dispose();
                            CliLog.Error("server", $"could not open upstream socket for {remote}: {ex.Message}");
                            continue;
                        }
                        bool added;
                        lock (sessionsGate)
                        {
                            added = sessions.Count < maxSessions && !sessions.ContainsKey(sid);
                            if (added) sessions.Add(sid, peer);
                        }
                        if (!added)
                        {
                            peer.Dispose();
                            CliLog.Info("server", $"session {sid:x8} from {remote} was not admitted (duplicate or session limit {maxSessions})");
                            continue;
                        }
                        peer.Start(link.Token);
                        Task trackedPeer = TrackPeerAsync(peer);
                        peerTasks.Add(trackedPeer);
                        // Advertise success only after the peer owns a session slot. A client that
                        // loses admission must not believe it has a working session and send into a
                        // black hole until its handshake retry timeout expires.
                        if (accepted.Response is { } response)
                            SendWire(wire, sendGate, response, remote, "handshake response", obfs);
                        // A peer can finish without FailExchange (for example an unexpected upstream failure).
                        // Its entry must leave the admission table or a bounded number of such failures would
                        // permanently consume every slot. The tracked task includes cleanup so shutdown waits
                        // for completion callbacks, and RemoveAndDispose remains idempotent via its reference check.
                        onPeerAdmitted?.Invoke(peer);
                        CliLog.Info("server", $"session {sid:x8} established peer={remote}");
                    }
                    else
                    {
                        if (accepted.Response is { } response)
                            SendWire(wire, sendGate, response, remote, "handshake response", obfs);
                        if (accepted.IsRefusal)
                        {
                            CliLog.Info("server", $"refused handshake from {remote}: peer versions {accepted.PeerMinVersion}..{accepted.PeerMaxVersion}, local {accepted.LocalMinVersion}..{accepted.LocalMaxVersion}");
                        }
                        else if (accepted.Error == HandshakeError.PostQuantumRequired)
                        {
                            CliLog.Info("server", $"rejected handshake from {remote}: post-quantum capability required by local policy");
                        }
                    }
                }
                else if (datagram.Length >= 4)
                {
                    uint sid = BinaryPrimitives.ReadUInt32BigEndian(datagram);
                    ServerPeer? peer;
                    lock (sessionsGate) sessions.TryGetValue(sid, out peer);
                    if (peer is not null)
                    {
                        try { peer.HandleWireDatagram(datagram, remote); }
                        catch (ObjectDisposedException)
                        {
                            // Completion cleanup may dispose this peer while its packet is in flight.
                            // A stale datagram belongs to the retired session, not to the listener.
                            continue;
                        }
                        if (peer.IsDisposed) continue;
                        try { HandlePlacementsAsync(peer, sessions, sessionsGate, onSessionClosed).GetAwaiter().GetResult(); }
                        finally { if (!peer.IsDisposed) peer.FlushDeferredUpstream(); }
                    }
                }
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await receiveLoop.ConfigureAwait(false);
        }
        finally
        {
            link.Cancel();
            try { await Task.WhenAll(peerTasks.Snapshot()).ConfigureAwait(false); } catch { /* peer tasks log their own errors */ }
            ServerPeer[] closing;
            lock (sessionsGate)
            {
                closing = sessions.Values.ToArray();
                sessions.Clear();
            }
            foreach (ServerPeer peer in closing)
            {
                peer.Dispose();
                onSessionClosed?.Invoke(peer);
            }
            CliLog.Info("server", "stopped");
        }
        return 0;
    }

    private static async Task HandlePlacementsAsync(ServerPeer peer, Dictionary<uint, ServerPeer> sessions, object sessionsGate, Action<ServerPeer>? onSessionClosed)
    {
        IReadOnlyList<byte[]> placements = peer.Multipath.TakePendingPlacements();
        foreach (byte[] placement in placements)
        {
            if (!SessionMobility.TryReadOldSessionId(placement, out uint oldSessionId, out _)) continue;
            if (oldSessionId == peer.Session.SessionId) continue;
            ServerPeer? oldPeer;
            lock (sessionsGate) sessions.TryGetValue(oldSessionId, out oldPeer);
            if (oldPeer is null) continue;
            bool verified;
            PlacementFailure failure;
            try
            {
                verified = SessionMobility.TryVerifyPlacement(oldPeer.Session, placement, peer.Session.SessionId, out failure);
            }
            catch (ObjectDisposedException)
            {
                // The old peer completed and cleanup disposed its session between lookup and
                // verification. There is nothing left to transfer from that session.
                continue;
            }
            if (!verified)
            {
                CliLog.Info("server", $"session {peer.Session.SessionId:x8}: placement of {oldSessionId:x8} rejected ({failure})");
                continue;
            }

            bool removed;
            lock (sessionsGate)
            {
                removed = sessions.TryGetValue(oldSessionId, out ServerPeer? current) && ReferenceEquals(current, oldPeer);
                if (removed) sessions.Remove(oldSessionId);
            }
            if (!removed) continue;
            await oldPeer.StopAsync().ConfigureAwait(false);
            Socket? adopted = oldPeer.DetachUpstream();
            oldPeer.Dispose();
            onSessionClosed?.Invoke(oldPeer);
            if (adopted is null) continue;
            peer.AdoptUpstream(adopted);
            CliLog.Info("server", $"session {peer.Session.SessionId:x8} took the place of {oldSessionId:x8}");
        }
    }

    private static void SendWire(Socket wire, object gate, byte[] data, IPEndPoint destination, string what, ObfsCodec? obfs = null)
    {
        try
        {
            byte[] wireData = obfs is null ? data : obfs.Wrap(data);
            lock (gate) wire.SendTo(wireData, SocketFlags.None, destination);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            CliLog.Error("server", $"send {what} to {destination} failed: {ex.Message}");
        }
    }

    private static void SendWireFast(Socket wire, object gate, ReadOnlySpan<byte> data, IPEndPoint destination)
    {
        try
        {
            lock (gate) wire.SendTo(data, SocketFlags.None, destination);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            CliLog.Error("server", $"send data to {destination} failed: {ex.Message}");
        }
    }
}

/// <summary>
/// Tracks running peer tasks without retaining every completed peer for the lifetime of the server.
/// Completed entries are pruned whenever a new peer is added and on shutdown snapshots.
/// </summary>
internal sealed class PeerTaskTracker
{
    private readonly List<Task> _tasks = new();

    public int Count
    {
        get { lock (_tasks) return _tasks.Count; }
    }

    public void Add(Task task)
    {
        ArgumentNullException.ThrowIfNull(task);
        lock (_tasks)
        {
            _tasks.RemoveAll(static t => t.IsCompleted);
            _tasks.Add(task);
        }
    }

    public Task[] Snapshot()
    {
        lock (_tasks) return _tasks.ToArray();
    }
}
