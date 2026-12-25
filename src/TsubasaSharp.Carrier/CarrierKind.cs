namespace TsubasaSharp.Carrier;

/// <summary>The two high-speed carriers the coordinator may select. No fallback carrier exists.</summary>
public enum CarrierKind
{
    /// <summary>UDP datagram carrier; auto mode starts here.</summary>
    Udp = 0,

    /// <summary>Raw-TCP-shaped fake-TCP carrier; requires platform and privilege support.</summary>
    FakeTcp = 1,
}

/// <summary>Operator-selected carrier policy.</summary>
public enum CarrierSelectionMode
{
    /// <summary>Use only UDP. Lossy UDP is kept; silent UDP enters Blocked.</summary>
    Udp = 0,

    /// <summary>Use only fake-TCP. Silent fake-TCP enters Blocked; unsupported platforms start Blocked.</summary>
    FakeTcp = 1,

    /// <summary>Start on UDP and use AutoWire measured decisions to probe, trial, switch, fall back and block.</summary>
    Auto = 2,
}
