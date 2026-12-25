using TsubasaSharp.Protocol;

namespace TsubasaSharp.Client.Relay;

/// <summary>The relay explicitly rejected a UDP OPEN request with a <see cref="RelayDatagramOpenError"/> code.</summary>
public sealed class RelayUdpOpenException : Exception
{
    public RelayUdpOpenException(uint flowId, string targetHost, int targetPort, RelayDatagramOpenError error)
        : base($"The relay rejected UDP flow {flowId} to {targetHost}:{targetPort} ({error}).")
    {
        FlowId = flowId;
        TargetHost = targetHost;
        TargetPort = targetPort;
        Error = error;
    }

    /// <summary>The rejected client flow identifier.</summary>
    public uint FlowId { get; }

    /// <summary>The requested target host.</summary>
    public string TargetHost { get; }

    /// <summary>The requested target UDP port.</summary>
    public int TargetPort { get; }

    /// <summary>The relay's rejection code.</summary>
    public RelayDatagramOpenError Error { get; }
}
