using ClientIpAddress = TsubasaSharp.Client.Net.IpAddress;

namespace TsubasaSharp.Routing;

/// <summary>Reverse lookup from the destination address of a flow to its original domain name.</summary>
public interface IFakeIpDomainLookup
{
    /// <summary>
    /// Returns true and the original domain when <paramref name="address"/> is a live fake-IP mapping.
    /// Returns false when there is no mapping; the router then evaluates the flow without a domain.
    /// </summary>
    bool TryGetDomain(ClientIpAddress address, out string domain);
}
