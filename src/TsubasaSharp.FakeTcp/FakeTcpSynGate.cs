using System.Net;

namespace TsubasaSharp.FakeTcp;

/// <summary>
/// Server-side admission for password-authenticated initial sequence numbers. Tokens
/// may be accepted within two minutes of their minute under any current key, and a
/// token accepted from one remote endpoint is refused from a different endpoint until
/// its replay lifetime ends. Retransmissions from the original endpoint are admitted.
/// </summary>
public sealed class FakeTcpSynGate
{
    private readonly object _gate = new();
    private readonly TimeProvider _timeProvider;
    private byte[][] _keys;
    private readonly Dictionary<uint, Use> _used = new();

    private readonly record struct Use(IPEndPoint From, long UntilUnixSeconds);

    /// <summary>Creates a gate that judges tokens under one pre-shared key.</summary>
    public FakeTcpSynGate(ReadOnlySpan<byte> psk, TimeProvider? timeProvider = null)
    {
        byte[] key = FakeTcpSynToken.DeriveKey(psk);
        _keys = [key];
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Creates a gate with one token key derived from each supplied pre-shared key.</summary>
    public FakeTcpSynGate(IEnumerable<byte[]> psks, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(psks);
        _keys = DeriveKeys(psks);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    private static byte[][] DeriveKeys(IEnumerable<byte[]> psks)
    {
        List<byte[]> keys = new();
        foreach (byte[] psk in psks)
        {
            ArgumentNullException.ThrowIfNull(psk);
            keys.Add(FakeTcpSynToken.DeriveKey(psk));
        }
        return keys.ToArray();
    }

    /// <summary>Atomically replaces the current pre-shared-key set; empty denies every new SYN.</summary>
    public void UpdateKeys(IEnumerable<byte[]> psks)
    {
        ArgumentNullException.ThrowIfNull(psks);
        byte[][] keys = DeriveKeys(psks);
        lock (_gate)
            _keys = keys;
    }

    /// <summary>Number of live replay records retained by this gate.</summary>
    public int UsedTokenCount
    {
        get
        {
            lock (_gate)
                return _used.Count;
        }
    }

    /// <summary>
    /// Admits a SYN's initial sequence number from its remote endpoint. The default
    /// clock comes from <see cref="TimeProvider"/>; callers with a shared test clock can
    /// supply <paramref name="now"/> explicitly.
    /// </summary>
    public bool Admit(uint initialSequenceNumber, IPEndPoint from, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(from);
        if (from.AddressFamily is not (System.Net.Sockets.AddressFamily.InterNetwork or System.Net.Sockets.AddressFamily.InterNetworkV6))
            throw new ArgumentException("a SYN source must be an IPv4 or IPv6 endpoint", nameof(from));
        DateTimeOffset instant = now ?? _timeProvider.GetUtcNow();
        byte[][] keys;
        lock (_gate)
            keys = _keys;
        bool valid = false;
        foreach (byte[] key in keys)
            valid |= FakeTcpSynToken.Validate(key, initialSequenceNumber, instant);
        if (!valid)
            return false;

        long unixSeconds = instant.ToUnixTimeSeconds();
        long until = checked(unixSeconds + (2 * FakeTcpSynToken.SkewMinutes + 1) * 60L);
        lock (_gate)
        {
            if (_used.TryGetValue(initialSequenceNumber, out Use seen) && seen.UntilUnixSeconds >= unixSeconds &&
                !seen.From.Equals(from))
                return false;
            foreach (uint token in _used.Where(p => p.Value.UntilUnixSeconds < unixSeconds).Select(p => p.Key).ToArray())
                _used.Remove(token);
            _used[initialSequenceNumber] = new Use(from, until);
            return true;
        }
    }
}
