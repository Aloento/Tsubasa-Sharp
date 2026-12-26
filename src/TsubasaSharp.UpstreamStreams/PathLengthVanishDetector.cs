namespace TsubasaSharp.UpstreamStreams;

/// <summary>One packet's fate in an acknowledgment span, including its on-wire length.</summary>
public readonly record struct PathPacketOutcome(
    ulong PacketNumber,
    long Bytes,
    long SentAtMilliseconds,
    bool Delivered);

/// <summary>
/// Looks for a length range that a path persistently drops while shorter and longer packets
/// still arrive. Packets are grouped in 32-byte steps up to 2048 bytes. A range becomes a
/// suspect only after at least three reports in which every packet of that range was lost;
/// the chance of observing that many losses at the loss rate of the surrounding packets
/// must be below 1e-9. A delivery in the range clears its history before the next test.
/// The detector is advisory: it never drops or changes a packet, and it is not thread-safe.
/// </summary>
public sealed class PathLengthVanishDetector
{
    public const int LengthStepBytes = 32;
    public const int BucketCount = 64;
    public const int MinimumReports = 3;
    public const double LossProbabilityFloor = 1e-9;
    private const double LogFloor = -20.72326583694641; // ln(1e-9)

    private sealed class Evidence
    {
        public long Packets;
        public long OthersPackets;
        public long OthersLost;
        public int Reports;

        public void Clear()
        {
            Packets = 0;
            OthersPackets = 0;
            OthersLost = 0;
            Reports = 0;
        }
    }

    private readonly Evidence[] _buckets = new Evidence[BucketCount];
    private readonly Evidence[] _suffixes = new Evidence[BucketCount];
    private readonly long[] _lostByBucket = new long[BucketCount];
    private readonly long[] _deliveredByBucket = new long[BucketCount];
    private int _lastVanishedLengthBytes;
    private int _eventCount;

    public PathLengthVanishDetector()
    {
        for (int i = 0; i < BucketCount; i++)
        {
            _buckets[i] = new Evidence();
            _suffixes[i] = new Evidence();
        }
    }

    /// <summary>Length reported by the most recent <see cref="Observe"/> call, or zero.</summary>
    public int LastVanishedLengthBytes => _lastVanishedLengthBytes;

    /// <summary>Number of distinct length findings returned so far.</summary>
    public int EventCount => _eventCount;

    /// <summary>Forgets all accumulated evidence and the last report's finding.</summary>
    public void Reset()
    {
        foreach (Evidence evidence in _buckets) evidence.Clear();
        foreach (Evidence evidence in _suffixes) evidence.Clear();
        _lastVanishedLengthBytes = 0;
    }

    /// <summary>
    /// Classifies one acknowledgment span. Packets sent no later than
    /// <paramref name="toldAtMilliseconds"/> could already have been covered by the preceding
    /// report, so their loss is not counted as new evidence for a missing length. Delivered
    /// packets always clear evidence for their own range. Returns the shortest newly detected
    /// vanished length in bytes, or zero.
    /// </summary>
    public int Observe(IReadOnlyList<PathPacketOutcome> packets, long toldAtMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(packets);
        Array.Clear(_lostByBucket);
        Array.Clear(_deliveredByBucket);
        _lastVanishedLengthBytes = 0;
        if (packets.Count == 0) return 0;

        long lostTellTotal = 0;
        long deliveredTotal = 0;
        for (int i = 0; i < packets.Count; i++)
        {
            PathPacketOutcome packet = packets[i];
            int bucket = BucketOf(packet.Bytes);
            if (packet.Delivered)
            {
                deliveredTotal++;
                _deliveredByBucket[bucket]++;
                RecordDelivery(bucket);
            }
            else if (packet.SentAtMilliseconds > toldAtMilliseconds)
            {
                _lostByBucket[bucket]++;
                lostTellTotal++;
            }
        }
        if (lostTellTotal == 0) return 0;

        // First look for a complete upper tail that stopped arriving: every lost tell packet
        // from some lossy step upward, with shorter packets arriving at a measurable rate.
        long suffixLost = 0;
        long shorterLost = lostTellTotal;
        long shorterDelivered = deliveredTotal;
        long longerDelivered = 0;
        int vanished = 0;
        for (int bucket = BucketCount - 1; bucket >= 1; bucket--)
        {
            long lostHere = _lostByBucket[bucket];
            long deliveredHere = _deliveredByBucket[bucket];
            suffixLost += lostHere;
            shorterLost -= lostHere;
            shorterDelivered -= deliveredHere;
            if (lostHere == 0 || deliveredHere > 0 || longerDelivered > 0 || suffixLost == 0
                || shorterDelivered <= 0)
            {
                longerDelivered += deliveredHere;
                continue;
            }
            Evidence evidence = _suffixes[bucket];
            evidence.Reports++;
            evidence.Packets += suffixLost;
            evidence.OthersPackets += shorterDelivered + shorterLost;
            evidence.OthersLost += shorterLost;
            if (IsSignificant(evidence, requireDeliveredComparators: true, shorterDelivered))
                vanished = bucket * LengthStepBytes;
            longerDelivered += deliveredHere;
        }
        if (vanished > 0)
        {
            ClearAll(_suffixes);
            _lastVanishedLengthBytes = vanished;
            _eventCount++;
            return vanished;
        }

        // Next look for a narrow step whose packets disappear while both neighbours arrive.
        for (int bucket = 1; bucket < BucketCount; bucket++)
        {
            long lostHere = _lostByBucket[bucket];
            if (lostHere == 0 || _deliveredByBucket[bucket] > 0 || deliveredTotal == 0) continue;
            Evidence evidence = _buckets[bucket];
            evidence.Reports++;
            evidence.Packets += lostHere;
            evidence.OthersPackets += lostTellTotal - lostHere + deliveredTotal;
            evidence.OthersLost += lostTellTotal - lostHere;
        }
        for (int bucket = 1; bucket < BucketCount; bucket++)
        {
            long lostHere = _lostByBucket[bucket];
            if (lostHere == 0 || _deliveredByBucket[bucket] > 0 || deliveredTotal == 0) continue;
            Evidence evidence = _buckets[bucket];
            if (!IsSignificant(evidence, requireDeliveredComparators: true, deliveredTotal)) continue;
            evidence.Clear();
            vanished = bucket * LengthStepBytes;
            _lastVanishedLengthBytes = vanished;
            _eventCount++;
            return vanished;
        }
        return 0;
    }

    private static bool IsSignificant(Evidence evidence, bool requireDeliveredComparators, long deliveredComparators)
    {
        if (evidence.Reports < MinimumReports || evidence.Packets <= 0 || evidence.OthersPackets <= 0) return false;
        if (requireDeliveredComparators && deliveredComparators <= 0) return false;
        double probability = (evidence.OthersLost + 1.0) / (evidence.OthersPackets + 2.0);
        if (probability <= 0 || probability >= 1) return false;
        return evidence.Packets * Math.Log(probability) <= LogFloor;
    }

    private void RecordDelivery(int bucket)
    {
        _buckets[bucket].Clear();
        // A packet of this length contradicts every cutoff up to and including its bucket.
        for (int cutoff = 0; cutoff <= bucket; cutoff++) _suffixes[cutoff].Clear();
    }

    private static int BucketOf(long bytes)
    {
        if (bytes <= 0) return 0;
        long bucket = bytes / LengthStepBytes;
        return bucket >= BucketCount ? BucketCount - 1 : (int)bucket;
    }

    private static void ClearAll(Evidence[] entries)
    {
        for (int i = 0; i < entries.Length; i++) entries[i].Clear();
    }
}
