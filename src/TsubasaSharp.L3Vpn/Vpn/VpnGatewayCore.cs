using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

using TsubasaSharp.L3Vpn;

namespace TsubasaSharp.Vpn;

/// <summary>
/// Protocol-neutral packet core of a multi-client Tsubasa gateway. A transport adapter
/// authenticates a client against a <see cref="VpnPeerDirectory"/>, admits the link once,
/// feeds every authenticated inner IP packet to <see cref="HandleClientPacketAsync"/> and
/// hands return traffic to <see cref="DeliverFromGatewayAsync"/>. The core owns source
/// admission, address ownership, client-to-client routing, gateway allowlists, idle and
/// session limits, per-client counters and atomic peer reloads; it does not know the
/// wire format and never encrypts or decrypts.
/// </summary>
public sealed class VpnGatewayCore : IAsyncDisposable
{
    /// <summary>Inner addresses one session may hold for return traffic, declared or learned from sources.</summary>
    public const int MaxHeldInnerAddresses = 8;

    private readonly object _gate = new();
    private readonly VpnGatewayPolicy _policy;
    private readonly IVpnGatewayForwarder? _forwarder;
    private readonly TimeProvider _time;
    private readonly Dictionary<long, VpnSessionState> _sessions = [];
    private readonly Dictionary<IPAddress, VpnSessionState> _routes = [];
    private readonly Dictionary<string, VpnUserCounters> _users = new(StringComparer.Ordinal);
    private VpnPeerDirectory _directory;
    private long _nextSessionId;
    private bool _disposed;

    private long _packetsFromClients;
    private long _bytesFromClients;
    private long _packetsToClients;
    private long _bytesToClients;
    private long _droppedMalformed;
    private long _droppedOversized;
    private long _droppedStreamsOnly;
    private long _droppedSourceNotAllowed;
    private long _droppedClientToClientDisabled;
    private long _droppedGatewayDisabled;
    private long _droppedGatewayNotAllowed;
    private long _droppedIpv6Disabled;
    private long _droppedSessionClosed;
    private long _droppedUnknownDestination;
    private long _sendFailures;
    private long _sessionsOpened;
    private long _sessionsClosed;
    private long _sessionsRejectedLimit;
    private long _peerReloads;

    /// <summary>Creates a gateway for the given policy and peer set.</summary>
    public VpnGatewayCore(
        VpnGatewayPolicy policy,
        VpnPeerDirectory directory,
        IVpnGatewayForwarder? forwarder = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(directory);
        _policy = policy.Validate();
        if (directory.StreamsEnabled != _policy.EnableStreams)
            throw new ArgumentException("The peer directory was validated for a different stream setting.", nameof(directory));
        if (_policy.EnableGateway && forwarder is null)
            throw new ArgumentException("Gateway forwarding is enabled, so a forwarder is required.", nameof(forwarder));
        _directory = directory;
        _forwarder = forwarder;
        _time = timeProvider ?? TimeProvider.System;
        DateTimeOffset now = _time.GetUtcNow();
        foreach (string name in CollectNames(directory)) _users.Add(name, new VpnUserCounters(name, now));
    }

    /// <summary>The peer set currently in force.</summary>
    public VpnPeerDirectory Directory => Volatile.Read(ref _directory);

    /// <summary>The policy the gateway was created with.</summary>
    public VpnGatewayPolicy Policy => _policy;

    /// <summary>
    /// Opens a session for an already authenticated client. The credential must be one of
    /// the keys in force; refused keys and streams-only clients on a gateway without streams
    /// are rejected, as is a session beyond <see cref="VpnGatewayPolicy.MaxSessions"/>.
    /// </summary>
    public VpnGatewaySession AdmitSession(VpnPeer credential, IVpnGatewaySessionSink sink)
    {
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(sink);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (credential.IsRefused)
                throw new VpnGatewayAdmissionException(VpnAdmissionFailure.Refused, "This client key is refused.");
            if (!_directory.Accepts(credential))
                throw new VpnGatewayAdmissionException(VpnAdmissionFailure.NotAuthorized, "The credential is not part of the current peer set.");
            if (credential.StreamsOnly && !_policy.EnableStreams)
                throw new VpnGatewayAdmissionException(VpnAdmissionFailure.StreamsDisabled, "This client is served streams only, and streams are disabled.");
            if (_sessions.Count >= _policy.MaxSessions)
            {
                Interlocked.Increment(ref _sessionsRejectedLimit);
                throw new VpnGatewayAdmissionException(VpnAdmissionFailure.SessionLimitReached, "The session limit has been reached.");
            }

            DateTimeOffset now = _time.GetUtcNow();
            long id = ++_nextSessionId;
            if (!_users.TryGetValue(credential.Name, out VpnUserCounters? user))
            {
                user = new VpnUserCounters(credential.Name, now);
                _users.Add(credential.Name, user);
            }
            var state = new VpnSessionState(id, this, credential, sink, user, now, _time.GetTimestamp());
            var handle = new VpnGatewaySession(state);
            state.Handle = handle;
            _sessions.Add(id, state);
            Interlocked.Increment(ref _sessionsOpened);
            return handle;
        }
    }

    /// <summary>
    /// Offers one authenticated inner IP packet from a client. Source admission, address
    /// ownership, client-to-client reach, the gateway allowlist and the IPv6 switch are
    /// applied here. Traffic for another connected client is delivered to its sink;
    /// traffic for no connected client is forwarded only when the gateway is enabled and
    /// the destination is allowed.
    /// </summary>
    public async ValueTask<VpnPacketResult> HandleClientPacketAsync(
        VpnGatewaySession session,
        ReadOnlyMemory<byte> packet,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        VpnSessionState state = session.State;
        if (!ReferenceEquals(state.Owner, this))
            throw new ArgumentException("The session does not belong to this gateway.", nameof(session));
        cancellationToken.ThrowIfCancellationRequested();

        VpnPacketResult result;
        VpnSessionState? clientTarget = null;
        bool gatewayTarget = false;

        lock (_gate)
        {
            if (state.IsClosed)
            {
                Interlocked.Increment(ref _droppedSessionClosed);
                return VpnPacketResult.DroppedSessionClosed;
            }
            state.LastActivityTimestamp = _time.GetTimestamp();
            VpnPeer credential = state.Credential;

            if (credential.StreamsOnly)
            {
                Interlocked.Increment(ref _droppedStreamsOnly);
                return VpnPacketResult.DroppedStreamsOnlyClient;
            }
            if (packet.Length > _policy.MaxPacketBytes)
            {
                Interlocked.Increment(ref _droppedOversized);
                return VpnPacketResult.DroppedOversized;
            }
            if (packet.Length == 0 || !L3VpnPacketCodec.TryParse(packet.Span, out L3VpnPacket parsed, out _))
            {
                Interlocked.Increment(ref _droppedMalformed);
                return VpnPacketResult.DroppedMalformed;
            }
            if (parsed.AddressFamily == AddressFamily.InterNetworkV6 && !_policy.EnableIpv6)
            {
                Interlocked.Increment(ref _droppedIpv6Disabled);
                return VpnPacketResult.DroppedIpv6Disabled;
            }

            IPAddress source = VpnAddress.Normalize(parsed.Source);
            IPAddress destination = VpnAddress.Normalize(parsed.Destination);
            if (!_directory.MayHoldAddress(credential, source))
            {
                Interlocked.Increment(ref _droppedSourceNotAllowed);
                return VpnPacketResult.DroppedSourceNotAllowed;
            }

            // Source admission passed: this is traffic the client really sent.
            Interlocked.Increment(ref _packetsFromClients);
            Interlocked.Add(ref _bytesFromClients, packet.Length);
            Interlocked.Add(ref state.User.FromClient, packet.Length);

            // Every accepted source claims its address for return traffic, last heard wins.
            if (state.Held.Contains(source) || state.Held.Count < MaxHeldInnerAddresses)
            {
                state.Held.Add(source);
                _routes[source] = state;
            }

            if (_routes.TryGetValue(destination, out VpnSessionState? owner) && !ReferenceEquals(owner, state))
            {
                if (_policy.EnableClientToClient)
                {
                    clientTarget = owner;
                    result = VpnPacketResult.DeliveredToClient;
                }
                else
                {
                    Interlocked.Increment(ref _droppedClientToClientDisabled);
                    result = VpnPacketResult.DroppedClientToClientDisabled;
                }
            }
            else if (!_policy.EnableGateway)
            {
                Interlocked.Increment(ref _droppedGatewayDisabled);
                result = VpnPacketResult.DroppedGatewayDisabled;
            }
            else if (!IsGatewayDestinationAllowed(destination))
            {
                Interlocked.Increment(ref _droppedGatewayNotAllowed);
                result = VpnPacketResult.DroppedGatewayDestinationNotAllowed;
            }
            else
            {
                gatewayTarget = true;
                result = VpnPacketResult.DeliveredToGateway;
            }
        }

        if (clientTarget is not null)
        {
            return await DeliverToClientAsync(clientTarget, packet, cancellationToken).ConfigureAwait(false)
                ? VpnPacketResult.DeliveredToClient
                : VpnPacketResult.SendFailed;
        }
        if (gatewayTarget)
        {
            try
            {
                await _forwarder!.ForwardAsync(packet, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _sendFailures);
                return VpnPacketResult.SendFailed;
            }
        }
        return result;
    }

    /// <summary>
    /// Declares the single inner addresses a client holds, for one address family, as the
    /// latest protocol's address fields do. Declarations replace the previous set for that
    /// family; an address dropped from the declaration loses its route. Addresses the key
    /// may not hold are ignored. This affects return routing only; source admission is
    /// always checked on the packet itself.
    /// </summary>
    public void DeclareClientAddresses(VpnGatewaySession session, AddressFamily family, IReadOnlyList<IPAddress> addresses)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(addresses);
        if (family is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            throw new ArgumentException("Only IPv4 and IPv6 addresses can be declared.", nameof(family));
        VpnSessionState state = session.State;
        if (!ReferenceEquals(state.Owner, this))
            throw new ArgumentException("The session does not belong to this gateway.", nameof(session));

        lock (_gate)
        {
            if (state.IsClosed) return;
            state.LastActivityTimestamp = _time.GetTimestamp();
            VpnPeer credential = state.Credential;
            if (credential.StreamsOnly) return;

            var word = new HashSet<IPAddress>();
            foreach (IPAddress? raw in addresses)
            {
                if (raw is null || raw.AddressFamily != family) continue;
                IPAddress address = VpnAddress.Normalize(raw);
                if (!_directory.MayHoldAddress(credential, address)) continue;
                if (word.Count >= MaxHeldInnerAddresses) continue;
                word.Add(address);
            }

            HashSet<IPAddress> declared = family == AddressFamily.InterNetwork ? state.DeclaredV4 : state.DeclaredV6;
            IPAddress[] gone = [.. declared.Where(address => !word.Contains(address))];
            declared.Clear();
            declared.UnionWith(word);
            foreach (IPAddress address in gone)
            {
                state.Held.Remove(address);
                if (_routes.TryGetValue(address, out VpnSessionState? owner) && ReferenceEquals(owner, state)) _routes.Remove(address);
            }
            foreach (IPAddress address in word)
            {
                if (state.Held.Contains(address))
                {
                    _routes[address] = state;
                    continue;
                }
                if (state.Held.Count >= MaxHeldInnerAddresses) continue;
                state.Held.Add(address);
                _routes[address] = state;
            }
        }
    }

    /// <summary>
    /// Routes one packet from the gateway side (a TUN reply or a forwarder's answer) to
    /// the session that holds its destination address. Returns false when no session
    /// holds it, the packet is malformed, or IPv6 is disabled.
    /// </summary>
    public async ValueTask<bool> DeliverFromGatewayAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        VpnSessionState? target;

        lock (_gate)
        {
            if (_disposed) return false;
            if (packet.Length == 0 || packet.Length > 65535 || !L3VpnPacketCodec.TryParse(packet.Span, out L3VpnPacket parsed, out _))
                return false;
            if (parsed.AddressFamily == AddressFamily.InterNetworkV6 && !_policy.EnableIpv6) return false;
            if (!_routes.TryGetValue(VpnAddress.Normalize(parsed.Destination), out target) || target.IsClosed)
            {
                Interlocked.Increment(ref _droppedUnknownDestination);
                return false;
            }
        }

        return await DeliverToClientAsync(target, packet, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Closes a session at the client's or transport's request. Idempotent.</summary>
    public async ValueTask CloseSessionAsync(
        VpnGatewaySession session,
        VpnSessionCloseReason reason = VpnSessionCloseReason.ClientClosed,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        VpnSessionState state = session.State;
        if (!ReferenceEquals(state.Owner, this))
            throw new ArgumentException("The session does not belong to this gateway.", nameof(session));

        lock (_gate)
        {
            if (state.IsClosed) return;
            RemoveSessionLocked(state);
        }
        cancellationToken.ThrowIfCancellationRequested();
        await CloseSinkAsync(state, reason).ConfigureAwait(false);
    }

    /// <summary>Closes every open session whose last client activity is older than the idle timeout.</summary>
    public async ValueTask<int> ReapIdleSessionsAsync(CancellationToken cancellationToken = default)
    {
        TimeSpan timeout = _policy.IdleTimeout;
        if (timeout == Timeout.InfiniteTimeSpan) return 0;
        var expired = new List<VpnSessionState>();
        lock (_gate)
        {
            long now = _time.GetTimestamp();
            foreach (VpnSessionState state in _sessions.Values)
            {
                if (_time.GetElapsedTime(state.LastActivityTimestamp, now) > timeout) expired.Add(state);
            }
            foreach (VpnSessionState state in expired) RemoveSessionLocked(state);
        }
        foreach (VpnSessionState state in expired) await CloseSinkAsync(state, VpnSessionCloseReason.IdleTimeout).ConfigureAwait(false);
        return expired.Count;
    }

    /// <summary>Reaps idle sessions every <paramref name="interval"/> until cancelled.</summary>
    public async Task RunIdleReaperAsync(TimeSpan interval, CancellationToken cancellationToken = default)
    {
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        if (_policy.IdleTimeout == Timeout.InfiniteTimeSpan) return;
        using var timer = new PeriodicTimer(interval, _time);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            await ReapIdleSessionsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Atomically replaces the peer set. A client whose key and policy are unchanged keeps
    /// its sessions and counters; a changed, removed or newly refused client has its
    /// sessions closed (and its addresses released); a changed client keeps its cumulative
    /// counters under the same name. An invalid replacement throws before anything changes.
    /// The shared credential is fixed for the life of the gateway.
    /// </summary>
    public async ValueTask<VpnReloadResult> ReloadPeersAsync(VpnPeerDirectory next, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        cancellationToken.ThrowIfCancellationRequested();

        VpnReloadResult result;
        var closing = new List<(VpnSessionState State, VpnSessionCloseReason Reason)>();

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            VpnPeerDirectory old = _directory;
            if (next.StreamsEnabled != _policy.EnableStreams)
                throw new VpnPeerReloadException("The peer set was validated for a different stream setting.");
            if (old.HasSharedKey != next.HasSharedKey
                || (old.Shared is not null && (next.Shared is null || !CryptographicOperations.FixedTimeEquals(old.Shared.PskSpan, next.Shared.PskSpan))))
                throw new VpnPeerReloadException("The shared credential cannot change through a peer reload.");

            int oldCount = old.Peers.Count;
            int newCount = next.Peers.Count;
            bool[] oldMatched = new bool[oldCount];
            bool[] newMatched = new bool[newCount];
            for (int i = 0; i < oldCount; i++)
            {
                for (int j = 0; j < newCount; j++)
                {
                    if (newMatched[j] || !VpnPeer.HasSameDefinition(old.Peers[i], next.Peers[j])) continue;
                    oldMatched[i] = true;
                    newMatched[j] = true;
                    break;
                }
            }

            var removedNames = new SortedSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < oldCount; i++)
            {
                if (!oldMatched[i]) removedNames.Add(old.Peers[i].Name);
            }
            var addedNames = new SortedSet<string>(StringComparer.Ordinal);
            for (int j = 0; j < newCount; j++)
            {
                if (!newMatched[j]) addedNames.Add(next.Peers[j].Name);
            }

            string[] added = [.. addedNames.Where(name => !removedNames.Contains(name))];
            string[] changed = [.. addedNames.Where(removedNames.Contains)];
            string[] removed = [.. removedNames.Where(name => !addedNames.Contains(name))];

            foreach (VpnSessionState state in _sessions.Values)
            {
                if (next.Accepts(state.Credential)) continue;
                closing.Add((state, ClosingReason(next, state.Credential)));
            }
            foreach ((VpnSessionState state, _) in closing) RemoveSessionLocked(state);

            Volatile.Write(ref _directory, next);
            Interlocked.Increment(ref _peerReloads);

            DateTimeOffset now = _time.GetUtcNow();
            HashSet<string> nextNames = CollectNames(next);
            foreach (string name in nextNames)
            {
                if (!_users.ContainsKey(name)) _users.Add(name, new VpnUserCounters(name, now));
            }

            var final = new List<VpnFinalUserStat>();
            foreach (string name in _users.Keys.ToArray())
            {
                if (nextNames.Contains(name)) continue;
                VpnUserCounters counters = _users[name];
                final.Add(new VpnFinalUserStat(
                    name,
                    (ulong)Interlocked.Read(ref counters.FromClient),
                    (ulong)Interlocked.Read(ref counters.ToClient)));
                _users.Remove(name);
            }
            final.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));

            result = new VpnReloadResult(added, changed, removed, closing.Count, final);
        }

        foreach ((VpnSessionState state, VpnSessionCloseReason reason) in closing)
            await CloseSinkAsync(state, reason).ConfigureAwait(false);
        return result;
    }

    /// <summary>Per-client counters, including clients with keys but no open session.</summary>
    public IReadOnlyList<VpnUserStat> GetUsers()
    {
        lock (_gate)
        {
            var active = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (VpnSessionState state in _sessions.Values)
            {
                active.TryGetValue(state.Credential.Name, out int count);
                active[state.Credential.Name] = count + 1;
            }
            var users = new List<VpnUserStat>(_users.Count);
            foreach ((string name, VpnUserCounters counters) in _users)
            {
                users.Add(new VpnUserStat(
                    name,
                    active.TryGetValue(name, out int sessions) ? sessions : 0,
                    0,
                    (ulong)Interlocked.Read(ref counters.FromClient),
                    (ulong)Interlocked.Read(ref counters.ToClient),
                    counters.Since));
            }
            users.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
            return users;
        }
    }

    /// <summary>Packet, drop and session counters for the local status endpoint.</summary>
    public VpnGatewayStatus GetStatus()
    {
        lock (_gate)
        {
            VpnPeerDirectory directory = _directory;
            return new VpnGatewayStatus(
                ActiveSessions: _sessions.Count,
                Clients: _users.Count,
                Keys: directory.Keys.Count,
                HasSharedKey: directory.HasSharedKey,
                EnableGateway: _policy.EnableGateway,
                EnableClientToClient: _policy.EnableClientToClient,
                EnableStreams: _policy.EnableStreams,
                EnableIpv6: _policy.EnableIpv6,
                PacketsFromClients: Read(ref _packetsFromClients),
                BytesFromClients: Read(ref _bytesFromClients),
                PacketsToClients: Read(ref _packetsToClients),
                BytesToClients: Read(ref _bytesToClients),
                DroppedMalformed: Read(ref _droppedMalformed),
                DroppedOversized: Read(ref _droppedOversized),
                DroppedStreamsOnly: Read(ref _droppedStreamsOnly),
                DroppedSourceNotAllowed: Read(ref _droppedSourceNotAllowed),
                DroppedClientToClientDisabled: Read(ref _droppedClientToClientDisabled),
                DroppedGatewayDisabled: Read(ref _droppedGatewayDisabled),
                DroppedGatewayNotAllowed: Read(ref _droppedGatewayNotAllowed),
                DroppedIpv6Disabled: Read(ref _droppedIpv6Disabled),
                DroppedSessionClosed: Read(ref _droppedSessionClosed),
                DroppedUnknownDestination: Read(ref _droppedUnknownDestination),
                SendFailures: Read(ref _sendFailures),
                SessionsOpened: Read(ref _sessionsOpened),
                SessionsClosed: Read(ref _sessionsClosed),
                SessionsRejectedLimit: Read(ref _sessionsRejectedLimit),
                PeerReloads: Read(ref _peerReloads));
        }
    }

    /// <summary>Closes every session and refuses further admissions. Idempotent.</summary>
    public async ValueTask DisposeAsync()
    {
        List<VpnSessionState> closing;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            closing = [.. _sessions.Values];
            foreach (VpnSessionState state in closing) RemoveSessionLocked(state);
        }
        foreach (VpnSessionState state in closing)
            await CloseSinkAsync(state, VpnSessionCloseReason.GatewayStopped).ConfigureAwait(false);
    }

    private bool IsGatewayDestinationAllowed(IPAddress destination)
    {
        if (!_policy.EnableGateway || _forwarder is null) return false;
        if (!VpnPeerDirectory.Contains(_policy.GatewayAllowedNetworks, destination)) return false;
        return !VpnPeerDirectory.Contains(_policy.GatewayDeniedNetworks, destination);
    }

    private async ValueTask<bool> DeliverToClientAsync(VpnSessionState target, ReadOnlyMemory<byte> packet, CancellationToken cancellationToken)
    {
        try
        {
            await target.Sink.SendInnerPacketAsync(packet, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _sendFailures);
            return false;
        }
        Interlocked.Increment(ref _packetsToClients);
        Interlocked.Add(ref _bytesToClients, packet.Length);
        Interlocked.Add(ref target.User.ToClient, packet.Length);
        return true;
    }

    private void RemoveSessionLocked(VpnSessionState state)
    {
        if (state.IsClosed) return;
        _sessions.Remove(state.Id);
        state.MarkClosed();
        foreach (IPAddress address in state.Held)
        {
            if (_routes.TryGetValue(address, out VpnSessionState? owner) && ReferenceEquals(owner, state)) _routes.Remove(address);
        }
        state.Held.Clear();
        state.DeclaredV4.Clear();
        state.DeclaredV6.Clear();
        Interlocked.Increment(ref _sessionsClosed);
    }

    private static async ValueTask CloseSinkAsync(VpnSessionState state, VpnSessionCloseReason reason)
    {
        try
        {
            await state.Sink.CloseAsync(reason, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A sink that fails to close cannot bring the session back: it is already out of every map.
        }
    }

    private static VpnSessionCloseReason ClosingReason(VpnPeerDirectory next, VpnPeer credential)
    {
        bool nameRemains = false;
        foreach (VpnPeer peer in next.Peers)
        {
            if (!string.Equals(peer.Name, credential.Name, StringComparison.Ordinal)) continue;
            nameRemains = true;
            if (!CryptographicOperations.FixedTimeEquals(peer.PskSpan, credential.PskSpan)) continue;
            return peer.IsRefused ? VpnSessionCloseReason.PeerRefused : VpnSessionCloseReason.PeerChanged;
        }
        // A client whose name still exists under a new key has changed credentials;
        // only a name that disappeared from the file counts as removed.
        return nameRemains ? VpnSessionCloseReason.PeerChanged : VpnSessionCloseReason.PeerRemoved;
    }

    private static HashSet<string> CollectNames(VpnPeerDirectory directory)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (VpnPeer key in directory.Keys) names.Add(key.Name);
        return names;
    }

    private static ulong Read(ref long value) => (ulong)Interlocked.Read(ref value);
}
