namespace TsubasaSharp.Protocol;

/// <summary>
/// Answers PROBEREQ frames for this end of a link: emits the requested number of PROBE
/// frames padded to the requested wire sizes, in shuffled order, and can send the three
/// generation-0 probes that tell the peer to look. Works the same in both directions.
/// </summary>
public sealed class SizeProbeResponder
{
    public const int DefaultMaxProbesPerRequest = 1024;
    public const int LookNoticeProbes = 3;
    private readonly Action<byte[]> _send;
    private readonly int _overhead;
    private readonly int _maxProbesPerRequest;
    private readonly Random _rng;
    private readonly object _gate = new();

    /// <summary>
    /// Builds a responder. <paramref name="sendPlaintextFrame"/> receives one unsealed
    /// inner frame per PROBE; its length is the requested wire size minus
    /// <paramref name="overhead"/> (the bytes the transport adds before the frame).
    /// <paramref name="maxProbesPerRequest"/> bounds the probes one PROBEREQ can cause.
    /// </summary>
    public SizeProbeResponder(
        Action<byte[]> sendPlaintextFrame,
        int overhead = PacketSizing.DefaultOverhead,
        int maxProbesPerRequest = DefaultMaxProbesPerRequest,
        Random? random = null)
    {
        ArgumentNullException.ThrowIfNull(sendPlaintextFrame);
        if (overhead < 0 || overhead > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(overhead), overhead, "overhead must be in 0..65535");
        if (maxProbesPerRequest <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxProbesPerRequest), maxProbesPerRequest, "must be positive");
        _send = sendPlaintextFrame;
        _overhead = overhead;
        _maxProbesPerRequest = maxProbesPerRequest;
        _rng = random ?? new Random();
    }

    /// <summary>Emits the PROBE frames one PROBEREQ asks for, shuffled; returns how many were emitted.</summary>
    public int Respond(SizeProbeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Specs is null) throw new ArgumentException("PROBEREQ specs must not be null", nameof(request));
        var sizes = new List<ushort>(Math.Min(_maxProbesPerRequest, request.Specs.Length * 4));
        foreach (SizeProbeSpec spec in request.Specs)
        {
            for (int i = 0; i < spec.Count && sizes.Count < _maxProbesPerRequest; i++) sizes.Add(spec.Size);
        }
        ushort[] probeSizes = sizes.ToArray();
        lock (_gate)
        {
            for (int i = probeSizes.Length - 1; i > 0; i--)
            {
                int j = _rng.Next(i + 1);
                (probeSizes[i], probeSizes[j]) = (probeSizes[j], probeSizes[i]);
            }
        }
        var frames = new List<byte[]>(probeSizes.Length);
        foreach (ushort size in probeSizes)
        {
            byte[]? frame = BuildProbeFrame(request.Generation, size);
            if (frame is not null) frames.Add(frame);
        }
        foreach (byte[] frame in frames) _send(frame);
        return frames.Count;
    }

    /// <summary>
    /// Emits generation-0 PROBE frames sized 100..199 wire bytes; the peer answers with a
    /// Look. Called for a path on which lengths vanish while others arrive.
    /// </summary>
    public int SendLookNotice(int count = LookNoticeProbes)
    {
        if (count <= 0 || count > _maxProbesPerRequest)
            throw new ArgumentOutOfRangeException(nameof(count), count, $"must be in 1..{_maxProbesPerRequest}");
        var frames = new List<byte[]>(count);
        lock (_gate)
        {
            for (int i = 0; i < count; i++)
            {
                ushort target = (ushort)(100 + _rng.Next(100));
                byte[]? frame = BuildProbeFrame(0, target);
                if (frame is not null) frames.Add(frame);
            }
        }
        foreach (byte[] frame in frames) _send(frame);
        return frames.Count;
    }

    private byte[]? BuildProbeFrame(uint generation, ushort targetWire)
    {
        int plain = targetWire - _overhead;
        if (plain < 0) return null;
        return SizeProbeCodec.BuildProbe(generation, targetWire, plain);
    }
}
