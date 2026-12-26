namespace TsubasaSharp.RelayPaths;

public readonly record struct RelayPathSnapshot(ulong High, ulong Packets, ulong Bytes, TimeSpan HighAt, TimeSpan ToldAt, ulong ToldPackets, ulong ToldBytes, bool HasReceived);

/// <summary>
/// Receive totals for each of the 16 paths: the full newest counter and the time its packet
/// arrived, cumulative authenticated packets/wire bytes, and the last report baseline.
/// Not thread-safe; the caller serialises arrivals and report generation.
/// </summary>
public sealed class RelayPathLedger
{
    private sealed class State
    {
        public bool HasReceived;
        public ulong High;
        public ulong Packets;
        public ulong Bytes;
        public TimeSpan HighAt;
        public TimeSpan ToldAt;
        public ulong ToldPackets;
        public ulong ToldBytes;
    }

    private readonly State[] _paths = new State[RelayWireConstants.MaxPaths];

    public RelayPathLedger(TimeSpan epoch = default)
    {
        Epoch = epoch;
        for (int i = 0; i < _paths.Length; i++) _paths[i] = new State();
    }

    public TimeSpan Epoch { get; }
    public TimeSpan ReportEvery { get; } = TimeSpan.FromMilliseconds(250);
    public const ulong WorthTellingBytes = 3200;

    /// <summary>Records one newly admitted authenticated arrival. Overtaken arrivals count but never move High.</summary>
    public void RecordArrival(int path, ulong counter, int wireBytes, TimeSpan now)
    {
        State state = Path(path);
        if (wireBytes < 0) throw new ArgumentOutOfRangeException(nameof(wireBytes));
        state.Packets++;
        state.Bytes += (ulong)wireBytes;
        if (!state.HasReceived || counter > state.High)
        {
            state.HasReceived = true;
            state.High = counter;
            state.HighAt = now;
        }
    }

    public bool WorthTelling(int path, TimeSpan now, long everyMicroseconds, out TimeSpan since)
    {
        State state = Path(path);
        since = now - state.ToldAt;
        return everyMicroseconds > 0
            && since >= TimeSpan.FromTicks(everyMicroseconds * 10)
            && (state.Bytes - state.ToldBytes >= WorthTellingBytes || since >= ReportEvery);
    }

    public RelayPathSnapshot Snapshot(int path)
    {
        State state = Path(path);
        return new RelayPathSnapshot(state.High, state.Packets, state.Bytes, state.HighAt, state.ToldAt, state.ToldPackets, state.ToldBytes, state.HasReceived);
    }

    internal bool TryTakeReport(int path, TimeSpan now, out PathReport report)
    {
        State state = Path(path);
        if (!state.HasReceived || state.Packets == 0)
        {
            report = default;
            return false;
        }

        long receivedMicroseconds = (state.HighAt - Epoch).Ticks / 10;
        ulong receivedAt = receivedMicroseconds <= 0 ? 0UL : (ulong)receivedMicroseconds;
        long heldMicroseconds = (now - state.HighAt).Ticks / 10;
        uint held = heldMicroseconds <= 0 ? 0U : heldMicroseconds >= uint.MaxValue ? uint.MaxValue : (uint)heldMicroseconds;
        state.ToldAt = now;
        state.ToldPackets = state.Packets;
        state.ToldBytes = state.Bytes;
        report = new PathReport(path, state.High, state.Packets, state.Bytes, receivedAt, held);
        return true;
    }

    private State Path(int path)
    {
        if ((uint)path >= RelayWireConstants.MaxPaths) throw new ArgumentOutOfRangeException(nameof(path));
        return _paths[path];
    }
}