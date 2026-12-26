namespace TsubasaSharp.Transport;

/// <summary>Monotonic counters for one client session or a whole server.</summary>
public sealed record TransportCounters
{
    public long DatagramsSent { get; init; }
    public long DatagramsReceived { get; init; }
    public long BytesSent { get; init; }
    public long BytesReceived { get; init; }
    public long DataFramesSent { get; init; }
    public long DataFramesReceived { get; init; }
    public long FragFramesSent { get; init; }
    public long FragFramesReceived { get; init; }
    public long FragsReassembled { get; init; }
    public long FecSourcesSent { get; init; }
    public long FecRepairsSent { get; init; }
    public long FecSourcesReceived { get; init; }
    public long FecRepairsReceived { get; init; }
    public long FecRecovered { get; init; }
    public long FecFlushes { get; init; }
    public long NacksSent { get; init; }
    public long NacksReceived { get; init; }
    public long HarqRepairsSent { get; init; }
    public long HarqRequestsIgnored { get; init; }
    public long HandshakeInitiations { get; init; }
    public long HandshakeRetransmits { get; init; }
    public long SessionsAccepted { get; init; }
    public long SessionsRejected { get; init; }
    public long HandshakesCompleted { get; init; }
    public long AuthFailures { get; init; }
    public long ReplayRejected { get; init; }
    public long WrongPhaseRejected { get; init; }
    public long MalformedFrames { get; init; }
    public long ReorderSkipped { get; init; }
    public long ReorderLateDelivered { get; init; }
    public long FragmentsDropped { get; init; }
    public long PolicyDropped { get; init; }
    public long KeepalivesSent { get; init; }
}

internal sealed class Counters
{
    public long DatagramsSent, DatagramsReceived, BytesSent, BytesReceived;
    public long DataFramesSent, DataFramesReceived, FragFramesSent, FragFramesReceived, FragsReassembled;
    public long FecSourcesSent, FecRepairsSent, FecSourcesReceived, FecRepairsReceived, FecRecovered, FecFlushes;
    public long NacksSent, NacksReceived, HarqRepairsSent, HarqRequestsIgnored;
    public long HandshakeInitiations, HandshakeRetransmits, SessionsAccepted, SessionsRejected, HandshakesCompleted;
    public long AuthFailures, ReplayRejected, WrongPhaseRejected, MalformedFrames;
    public long ReorderSkipped, ReorderLateDelivered, FragmentsDropped, PolicyDropped, KeepalivesSent;

    public static void Inc(ref long field) => Interlocked.Increment(ref field);
    public static void Add(ref long field, long amount) => Interlocked.Add(ref field, amount);

    private static long Read(ref long field) => Interlocked.Read(ref field);

    public void AddSnapshot(TransportCounters other)
    {
        Add(ref DatagramsSent, other.DatagramsSent);
        Add(ref DatagramsReceived, other.DatagramsReceived);
        Add(ref BytesSent, other.BytesSent);
        Add(ref BytesReceived, other.BytesReceived);
        Add(ref DataFramesSent, other.DataFramesSent);
        Add(ref DataFramesReceived, other.DataFramesReceived);
        Add(ref FragFramesSent, other.FragFramesSent);
        Add(ref FragFramesReceived, other.FragFramesReceived);
        Add(ref FragsReassembled, other.FragsReassembled);
        Add(ref FecSourcesSent, other.FecSourcesSent);
        Add(ref FecRepairsSent, other.FecRepairsSent);
        Add(ref FecSourcesReceived, other.FecSourcesReceived);
        Add(ref FecRepairsReceived, other.FecRepairsReceived);
        Add(ref FecRecovered, other.FecRecovered);
        Add(ref FecFlushes, other.FecFlushes);
        Add(ref NacksSent, other.NacksSent);
        Add(ref NacksReceived, other.NacksReceived);
        Add(ref HarqRepairsSent, other.HarqRepairsSent);
        Add(ref HarqRequestsIgnored, other.HarqRequestsIgnored);
        Add(ref HandshakeInitiations, other.HandshakeInitiations);
        Add(ref HandshakeRetransmits, other.HandshakeRetransmits);
        Add(ref SessionsAccepted, other.SessionsAccepted);
        Add(ref SessionsRejected, other.SessionsRejected);
        Add(ref HandshakesCompleted, other.HandshakesCompleted);
        Add(ref AuthFailures, other.AuthFailures);
        Add(ref ReplayRejected, other.ReplayRejected);
        Add(ref WrongPhaseRejected, other.WrongPhaseRejected);
        Add(ref MalformedFrames, other.MalformedFrames);
        Add(ref ReorderSkipped, other.ReorderSkipped);
        Add(ref ReorderLateDelivered, other.ReorderLateDelivered);
        Add(ref FragmentsDropped, other.FragmentsDropped);
        Add(ref PolicyDropped, other.PolicyDropped);
        Add(ref KeepalivesSent, other.KeepalivesSent);
    }

    public TransportCounters Snapshot() => new()
    {
        DatagramsSent = Read(ref DatagramsSent),
        DatagramsReceived = Read(ref DatagramsReceived),
        BytesSent = Read(ref BytesSent),
        BytesReceived = Read(ref BytesReceived),
        DataFramesSent = Read(ref DataFramesSent),
        DataFramesReceived = Read(ref DataFramesReceived),
        FragFramesSent = Read(ref FragFramesSent),
        FragFramesReceived = Read(ref FragFramesReceived),
        FragsReassembled = Read(ref FragsReassembled),
        FecSourcesSent = Read(ref FecSourcesSent),
        FecRepairsSent = Read(ref FecRepairsSent),
        FecSourcesReceived = Read(ref FecSourcesReceived),
        FecRepairsReceived = Read(ref FecRepairsReceived),
        FecRecovered = Read(ref FecRecovered),
        FecFlushes = Read(ref FecFlushes),
        NacksSent = Read(ref NacksSent),
        NacksReceived = Read(ref NacksReceived),
        HarqRepairsSent = Read(ref HarqRepairsSent),
        HarqRequestsIgnored = Read(ref HarqRequestsIgnored),
        HandshakeInitiations = Read(ref HandshakeInitiations),
        HandshakeRetransmits = Read(ref HandshakeRetransmits),
        SessionsAccepted = Read(ref SessionsAccepted),
        SessionsRejected = Read(ref SessionsRejected),
        HandshakesCompleted = Read(ref HandshakesCompleted),
        AuthFailures = Read(ref AuthFailures),
        ReplayRejected = Read(ref ReplayRejected),
        WrongPhaseRejected = Read(ref WrongPhaseRejected),
        MalformedFrames = Read(ref MalformedFrames),
        ReorderSkipped = Read(ref ReorderSkipped),
        ReorderLateDelivered = Read(ref ReorderLateDelivered),
        FragmentsDropped = Read(ref FragmentsDropped),
        PolicyDropped = Read(ref PolicyDropped),
        KeepalivesSent = Read(ref KeepalivesSent),
    };
}
