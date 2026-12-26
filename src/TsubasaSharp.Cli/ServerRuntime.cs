using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Crypto;
using TsubasaSharp.Obfs;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Cli;

internal static class ServerRuntime
{
    public static async Task<int> RunAsync(IPEndPoint listen, IPEndPoint upstream, byte[] psk, CancellationToken ct, int fecRepairs = 0, int fecGeneration = 16, bool harq = false, ObfsCodec? obfs = null, ReorderConfig? reorder = null, bool adaptive = false, PostQuantumPolicy postQuantum = PostQuantumPolicy.Opportunistic)
    {
        using var wire = UdpSupport.Bind(listen);
        using var link = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var responder = new HandshakeResponder(psk, ProtocolConstants.Version, ProtocolConstants.Version, ProtocolV2.CapPq, postQuantumPolicy: postQuantum);
        var sessions = new Dictionary<uint, ServerPeer>();
        var tasks = new List<Task>();
        var sendGate = new object();
        var buffer = new byte[65535];
        string fec = fecRepairs > 0 ? $"gen={fecGeneration},repairs={fecRepairs}" : "off";
        if (harq) fec += " harq=on";
        if (adaptive) fec += " adaptive=on";
        string reorderText = reorder is null ? "off" : reorder.Describe();
        CliLog.Info("server", $"ready listen={wire.LocalEndPoint} upstream={upstream} capabilities=0x{responder.Capabilities:x} fec={fec} obfs={(obfs is null ? "off" : obfs.PrefixStyle.ToString())} reorder={reorderText}");
        try
        {
            while (!ct.IsCancellationRequested)
            {
                SocketReceiveFromResult received;
                try
                {
                    received = await wire.ReceiveFromAsync(buffer, UdpSupport.AnyEndPoint(listen), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                {
                    // Windows reports ICMP port-unreachable as WSAECONNRESET on a UDP
                    // socket (often from an earlier SendTo). It is transient, not a
                    // reason to terminate the listener or its live sessions.
                    CliLog.Info("server", "ignored UDP connection-reset indication");
                    continue;
                }

                var remote = (IPEndPoint)received.RemoteEndPoint;
                ReadOnlySpan<byte> datagram = buffer.AsSpan(0, received.ReceivedBytes);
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

                    if (accepted.Response is { } response) SendWire(wire, sendGate, response, remote, "handshake response", obfs);
                    if (accepted.Succeeded && accepted.Session is { } session)
                    {
                        uint sid = session.SessionId;
                        if (sessions.ContainsKey(sid))
                        {
                            session.Dispose();
                            CliLog.Error("server", $"duplicate session id {sid:x8} from {remote} ignored");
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
                                (ushort)((IPEndPoint)wire.LocalEndPoint!).Port);
                        }
                        catch (Exception ex)
                        {
                            session.Dispose();
                            CliLog.Error("server", $"could not open upstream socket for {remote}: {ex.Message}");
                            continue;
                        }
                        sessions.Add(sid, peer);
                        peer.Start(link.Token);
                        tasks.Add(peer.Completion);
                        CliLog.Info("server", $"session {sid:x8} established peer={remote}");
                    }
                    else if (accepted.IsRefusal)
                    {
                        CliLog.Info("server", $"refused handshake from {remote}: peer versions {accepted.PeerMinVersion}..{accepted.PeerMaxVersion}, local {accepted.LocalMinVersion}..{accepted.LocalMaxVersion}");
                    }
                    else if (accepted.Error == HandshakeError.PostQuantumRequired)
                    {
                        CliLog.Info("server", $"rejected handshake from {remote}: post-quantum capability required by local policy");
                    }
                }
                else if (datagram.Length >= 4)
                {
                    uint sid = BinaryPrimitives.ReadUInt32BigEndian(datagram);
                    if (sessions.TryGetValue(sid, out var peer))
                    {
                        peer.HandleWireDatagram(datagram, remote);
                        try { await HandlePlacementsAsync(peer, sessions).ConfigureAwait(false); }
                        finally { peer.FlushDeferredUpstream(); }
                    }
                }
            }
        }
        finally
        {
            link.Cancel();
            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { /* peer tasks log their own errors */ }
            foreach (var peer in sessions.Values) peer.Dispose();
            sessions.Clear();
            CliLog.Info("server", "stopped");
        }
        return 0;
    }

    private static async Task HandlePlacementsAsync(ServerPeer peer, Dictionary<uint, ServerPeer> sessions)
    {
        IReadOnlyList<byte[]> placements = peer.Multipath.TakePendingPlacements();
        foreach (byte[] placement in placements)
        {
            if (!SessionMobility.TryReadOldSessionId(placement, out uint oldSessionId, out _)) continue;
            if (oldSessionId == peer.Session.SessionId) continue;
            if (!sessions.TryGetValue(oldSessionId, out ServerPeer? oldPeer)) continue;
            if (!SessionMobility.TryVerifyPlacement(oldPeer.Session, placement, peer.Session.SessionId, out PlacementFailure failure))
            {
                CliLog.Info("server", $"session {peer.Session.SessionId:x8}: placement of {oldSessionId:x8} rejected ({failure})");
                continue;
            }

            sessions.Remove(oldSessionId);
            await oldPeer.StopAsync().ConfigureAwait(false);
            Socket? adopted = oldPeer.DetachUpstream();
            oldPeer.Dispose();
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
