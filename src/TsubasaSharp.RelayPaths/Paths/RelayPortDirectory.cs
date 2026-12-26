namespace TsubasaSharp.RelayPaths;

public readonly record struct RelayPortBinding(int Socket, bool Authenticated, TimeSpan LastSeen);

/// <summary>
/// Pure port-set memory: which listening socket a remote address/port flow came to.
/// Unauthenticated notes may move an unconfirmed binding, but never one that an authenticated
/// datagram confirmed. Notes coalesce for 30 seconds; bindings expire after 10 minutes.
/// Sockets are indices 0..255 and an unknown flow goes from socket zero.
/// </summary>
public sealed class RelayPortDirectory
{
    public const int MaxSockets = 256;
    public static readonly TimeSpan FreshInterval = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private sealed class Entry
    {
        public int Socket;
        public bool Sure;
        public TimeSpan At;
    }

    private readonly Dictionary<RelayEndpoint, Entry> _via = new();

    public int KnownFlows => _via.Count;

    /// <summary>Records a datagram from remote on socket; sure is true only after it authenticated.</summary>
    public bool Note(RelayEndpoint remote, int socket, bool sure, TimeSpan now)
    {
        if ((uint)socket >= MaxSockets) throw new ArgumentOutOfRangeException(nameof(socket));
        now = WholeSecond(now);
        Prune(now);
        if (socket == 0 && _via.Count == 0) return false;

        _via.TryGetValue(remote, out Entry? current);
        if (current is not null && current.Socket == socket && (current.Sure || !sure) && now - current.At < FreshInterval)
        {
            return false;
        }

        if (current is not null && current.Sure && !sure && current.Socket != socket)
        {
            return false;
        }

        bool confirmed = sure || (current is not null && current.Sure && current.Socket == socket);
        if (current is null)
        {
            current = new Entry();
            _via.Add(remote, current);
        }

        current.Socket = socket;
        current.Sure = confirmed;
        current.At = now;
        return true;
    }

    public bool NoteUnauthenticated(RelayEndpoint remote, int socket, TimeSpan now) => Note(remote, socket, false, now);
    public bool NoteAuthenticated(RelayEndpoint remote, int socket, TimeSpan now) => Note(remote, socket, true, now);

    /// <summary>The socket an answer to remote leaves from; expired bindings are ignored.</summary>
    public int GetSocket(RelayEndpoint remote, TimeSpan now)
    {
        now = WholeSecond(now);
        Prune(now);
        if (_via.Count == 0) return 0;
        return _via.TryGetValue(remote, out Entry? entry) ? entry.Socket : 0;
    }

    public bool TryGetBinding(RelayEndpoint remote, TimeSpan now, out RelayPortBinding binding)
    {
        now = WholeSecond(now);
        Prune(now);
        if (_via.TryGetValue(remote, out Entry? entry))
        {
            binding = new RelayPortBinding(entry.Socket, entry.Sure, entry.At);
            return true;
        }

        binding = default;
        return false;
    }

    public void Prune(TimeSpan now)
    {
        now = WholeSecond(now);
        var expired = new List<RelayEndpoint>();
        foreach (KeyValuePair<RelayEndpoint, Entry> pair in _via)
        {
            if (now - pair.Value.At >= Lifetime) expired.Add(pair.Key);
        }

        foreach (RelayEndpoint remote in expired) _via.Remove(remote);
    }

    public void Clear() => _via.Clear();

    private static TimeSpan WholeSecond(TimeSpan now)
        => TimeSpan.FromTicks((long)Math.Floor(now.Ticks / (double)TimeSpan.TicksPerSecond) * TimeSpan.TicksPerSecond);
}