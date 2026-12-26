namespace TsubasaSharp.UpstreamStreams;

/// <summary>
/// A burst-bounded byte pacer with an explicit restart credit. Time is supplied by the caller
/// in monotonic milliseconds so the shaper is deterministic in tests. Ordinary bursts are
/// limited to a small time slice of the pacing rate (bounded by packet counts); a restart grant
/// adds one-shot tokens that expire, and Pause clears any outstanding credit for recovery.
/// </summary>
public sealed class PacingShaper
{
    private readonly int _packetBytes;
    private readonly double _burstSeconds;
    private readonly double _minimumBurstBytes;
    private readonly double _maximumBurstBytes;
    private bool _primed;
    private long _lastRefillMilliseconds;
    private double _tokens;
    private double _burstCredit;
    private long _burstCreditUntilMilliseconds;
    private double _capacityBytes;
    private double _peakTokens;
    private long _restartCreditsGranted;
    private long _pausedCount;

    public PacingShaper(int maxPacketBytes, double burstSeconds = 0.002, int minimumBurstPackets = 2, int maximumBurstPackets = 4)
    {
        if (maxPacketBytes < 1) throw new ArgumentOutOfRangeException(nameof(maxPacketBytes));
        if (burstSeconds < 0) throw new ArgumentOutOfRangeException(nameof(burstSeconds));
        if (minimumBurstPackets < 1) throw new ArgumentOutOfRangeException(nameof(minimumBurstPackets));
        if (maximumBurstPackets < minimumBurstPackets) throw new ArgumentOutOfRangeException(nameof(maximumBurstPackets));
        _packetBytes = maxPacketBytes;
        _burstSeconds = burstSeconds;
        _minimumBurstBytes = (double)minimumBurstPackets * maxPacketBytes;
        _maximumBurstBytes = (double)maximumBurstPackets * maxPacketBytes;
    }

    public bool IsPrimed => _primed;
    public double Tokens => _tokens;
    public double CurrentBurstCapacityBytes => _capacityBytes;
    public double PeakTokens => _peakTokens;
    public long RestartCreditsGranted => _restartCreditsGranted;
    public long PauseCount => _pausedCount;
    public double ActiveBurstCredit => _burstCredit;

    /// <summary>Starts pacing after the first RTT sample with a two-datagram startup allowance.</summary>
    public void Prime(long nowMilliseconds)
    {
        if (_primed) return;
        _primed = true;
        _lastRefillMilliseconds = nowMilliseconds;
        _tokens = 2.0 * _packetBytes;
        _capacityBytes = _tokens;
        _peakTokens = _tokens;
    }

    /// <summary>Normal burst capacity at a rate: a short time slice capped to a few datagrams.</summary>
    public double NormalCapacityBytes(double rateBytesPerSecond)
    {
        double slice = Math.Max(0, rateBytesPerSecond) * _burstSeconds;
        return Math.Max(_minimumBurstBytes, Math.Min(_maximumBurstBytes, slice));
    }

    /// <summary>Adds elapsed tokens, expires old restart credit, and clamps to the current capacity.</summary>
    public double Refill(long nowMilliseconds, double rateBytesPerSecond)
    {
        if (!_primed) return 0;
        rateBytesPerSecond = Math.Max(0, rateBytesPerSecond);
        if (_burstCredit > 0 && nowMilliseconds >= _burstCreditUntilMilliseconds)
        {
            _burstCredit = 0;
            _burstCreditUntilMilliseconds = 0;
        }
        double capacity = NormalCapacityBytes(rateBytesPerSecond) + _burstCredit;
        if (nowMilliseconds > _lastRefillMilliseconds)
        {
            _tokens = Math.Min(capacity, _tokens + (nowMilliseconds - _lastRefillMilliseconds) * rateBytesPerSecond / 1000.0);
            _lastRefillMilliseconds = nowMilliseconds;
        }
        else if (_tokens > capacity)
        {
            _tokens = capacity;
        }
        _capacityBytes = capacity;
        if (_tokens > _peakTokens) _peakTokens = _tokens;
        return capacity;
    }

    /// <summary>Takes tokens for one packet before it is built; returns false when the burst is spent.</summary>
    public bool TryReserve(long nowMilliseconds, double rateBytesPerSecond, int bytes)
    {
        if (!_primed || bytes <= 0) return true;
        Refill(nowMilliseconds, rateBytesPerSecond);
        if (_tokens < bytes) return false;
        _tokens -= bytes;
        return true;
    }

    /// <summary>
    /// Reserves one packet for latency-sensitive work, permitting a limited negative token balance.
    /// Later refills repay the debt before ordinary work can spend tokens again.
    /// </summary>
    public bool TryReserveBorrowing(long nowMilliseconds, double rateBytesPerSecond, int bytes, int maximumBorrowBytes)
    {
        if (!_primed || bytes <= 0) return true;
        Refill(nowMilliseconds, rateBytesPerSecond);
        if (_tokens >= bytes) { _tokens -= bytes; return true; }
        double deficit = bytes - _tokens;
        if (deficit > Math.Max(0, maximumBorrowBytes)) return false;
        _tokens = -deficit;
        return true;
    }

    /// <summary>Returns the unused part of a reservation when the built packet was shorter.</summary>
    public void Refund(int bytes)
    {
        if (bytes > 0) _tokens += bytes;
    }

    /// <summary>Grants one-shot restart credit valid for a short window and adds it to the budget.</summary>
    public void GrantBurst(long nowMilliseconds, long bytes, long validForMilliseconds)
    {
        if (!_primed || bytes <= 0) return;
        _burstCredit = Math.Max(_burstCredit, (double)bytes);
        _burstCreditUntilMilliseconds = Math.Max(_burstCreditUntilMilliseconds, nowMilliseconds + Math.Max(1, validForMilliseconds));
        _tokens += bytes;
        _restartCreditsGranted += bytes;
        if (_tokens > _peakTokens) _peakTokens = _tokens;
    }

    /// <summary>Clears the send budget and restart credit after a loss-spell backoff.</summary>
    public void Pause(long nowMilliseconds)
    {
        _tokens = 0;
        _burstCredit = 0;
        _burstCreditUntilMilliseconds = 0;
        _lastRefillMilliseconds = nowMilliseconds;
        _capacityBytes = 0;
        _pausedCount++;
    }
}
