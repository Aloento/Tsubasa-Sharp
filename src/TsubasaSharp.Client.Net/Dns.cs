namespace TsubasaSharp.Client.Net;

/// <summary>One intercepted UDP DNS query.</summary>
public readonly struct DnsInterceptRequest
{
    public DnsInterceptRequest(FlowKey flow, ReadOnlyMemory<byte> payload)
    {
        if (flow.Protocol != IpProtocol.Udp) throw new ArgumentException("DNS interception currently handles UDP flows only.", nameof(flow));
        Flow = flow;
        Payload = payload;
    }

    /// <summary>Client-to-resolver flow (original addresses and ports).</summary>
    public FlowKey Flow { get; }
    /// <summary>Complete DNS message (UDP payload). Valid only for the duration of the callback.</summary>
    public ReadOnlyMemory<byte> Payload { get; }
    public IpVersion Version => Flow.Family == System.Net.Sockets.AddressFamily.InterNetwork ? IpVersion.IPv4 : IpVersion.IPv6;
}

/// <summary>
/// DNS interception hook. The pipeline hands it every UDP port-53 packet addressed to any
/// destination before routing. Return the DNS response message to send back as a UDP reply from
/// the original destination, or null to send nothing. Throwing is caught and counted as
/// <see cref="DropReason.DnsFailed"/>.
/// </summary>
public interface IDnsInterceptor
{
    ValueTask<ReadOnlyMemory<byte>?> InterceptAsync(DnsInterceptRequest request, CancellationToken cancellationToken = default);
}
