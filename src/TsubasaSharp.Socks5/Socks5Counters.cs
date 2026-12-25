namespace TsubasaSharp.Socks5;

/// <summary>A coherent point-in-time snapshot of <see cref="Socks5Counters"/>.</summary>
/// <param name="ActiveConnections">Accepted client connections that are still open.</param>
/// <param name="TotalConnections">Client connections accepted since the server started.</param>
/// <param name="BytesUp">Application payload bytes read from local SOCKS clients toward the tunnel.</param>
/// <param name="BytesDown">Application payload bytes successfully written back to local SOCKS clients.</param>
public readonly record struct Socks5Statistics(
    long ActiveConnections,
    long TotalConnections,
    long BytesUp,
    long BytesDown);

/// <summary>
/// Thread-safe connection and payload counters for <see cref="Socks5Server"/> and <see cref="MixedProxyServer"/>.
/// Updates are allocation-free and serialize through a seqlock, so <see cref="Snapshot"/>
/// observes all four fields from one consistent instant rather than a mixture of updates.
/// </summary>
public sealed class Socks5Counters
{
    private long _version;
    private long _activeConnections;
    private long _totalConnections;
    private long _bytesUp;
    private long _bytesDown;

    /// <summary>Returns a coherent snapshot of all counters.</summary>
    public Socks5Statistics Snapshot()
    {
        var spinner = new SpinWait();
        while (true)
        {
            long version = Volatile.Read(ref _version);
            if ((version & 1) == 0)
            {
                long active = Volatile.Read(ref _activeConnections);
                long total = Volatile.Read(ref _totalConnections);
                long bytesUp = Volatile.Read(ref _bytesUp);
                long bytesDown = Volatile.Read(ref _bytesDown);
                // Keep the field loads ahead of the version reload (seqlock read barrier).
                Interlocked.MemoryBarrier();
                if (Volatile.Read(ref _version) == version)
                {
                    return new Socks5Statistics(active, total, bytesUp, bytesDown);
                }
            }

            spinner.SpinOnce();
        }
    }

    /// <summary>Records an accepted client connection; the active and total counts advance together.</summary>
    public void ConnectionAccepted()
    {
        EnterWrite();
        _activeConnections++;
        _totalConnections++;
        ExitWrite();
    }

    /// <summary>Records that an accepted client connection has closed.</summary>
    public void ConnectionClosed()
    {
        EnterWrite();
        _activeConnections--;
        ExitWrite();
    }

    /// <summary>Adds payload bytes read from a local SOCKS client toward the tunnel.</summary>
    public void AddBytesUp(long count)
    {
        if (count <= 0) return;
        EnterWrite();
        _bytesUp += count;
        ExitWrite();
    }

    /// <summary>Adds payload bytes successfully delivered back to a local SOCKS client.</summary>
    public void AddBytesDown(long count)
    {
        if (count <= 0) return;
        EnterWrite();
        _bytesDown += count;
        ExitWrite();
    }

    private void EnterWrite()
    {
        var spinner = new SpinWait();
        while (true)
        {
            long version = Volatile.Read(ref _version);
            if ((version & 1) == 0 && Interlocked.CompareExchange(ref _version, version + 1, version) == version)
            {
                return;
            }

            spinner.SpinOnce();
        }
    }

    private void ExitWrite() => Interlocked.Increment(ref _version);
}
