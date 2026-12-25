namespace TsubasaSharp.Carrier;

/// <summary>Low-level carrier identifiers used by the experimental coordinator library.</summary>
public enum CarrierKind
{
    /// <summary>UDP datagram carrier; auto mode starts here.</summary>
    Udp = 0,

    /// <summary>Raw-TCP-shaped fake-TCP carrier; requires platform and privilege support.</summary>
    FakeTcp = 1,
}

/// <summary>Operator-selected carrier policy for relay client connections.</summary>
public enum CarrierSelectionMode
{
    /// <summary>Use only UDP for relay connections; there is no automatic carrier fallback.</summary>
    Udp = 0,

    /// <summary>Use only fake-TCP for relay connections; an unsupported platform or failed capability probe fails at start.</summary>
    FakeTcp = 1,

    /// <summary>Try UDP first, then fake-TCP when the platform supports it, within the relay handshake deadline. An established carrier is not migrated live.</summary>
    Auto = 2,
}
