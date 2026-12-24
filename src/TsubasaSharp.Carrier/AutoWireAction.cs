namespace TsubasaSharp.Carrier;

/// <summary>Actions the caller carries out after a state-machine step.</summary>
public enum AutoWireAction
{
    None = 0,
    StartProbe = 1,
    StopProbe = 2,
    ToFakeTcp = 3,
    ToUdp = 4,
}

/// <summary>The phase of the auto-wire selector.</summary>
public enum AutoWirePhase
{
    Steady = 0,
    Probing = 1,
    Trial = 2,
    Confirm = 3,
}
