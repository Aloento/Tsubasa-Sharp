using TsubasaSharp.Dns;
using ClientIpAddress = TsubasaSharp.Client.Net.IpAddress;
using DnsIpAddress = System.Net.IPAddress;

namespace TsubasaSharp.Routing;

/// <summary>
/// Bridges <see cref="FakeIpAllocator.TryGetDomain"/> into the router's reverse-lookup contract.
/// Lookup is read-only: it never calls TryAcquire/Acquire and never creates, refreshes or releases a lease.
/// The allocator is thread-safe, so this wrapper is safe to share between concurrent flow decisions.
/// </summary>
public sealed class FakeIpDomainLookup : IFakeIpDomainLookup
{
    private readonly FakeIpAllocator _allocator;

    public FakeIpDomainLookup(FakeIpAllocator allocator)
    {
        ArgumentNullException.ThrowIfNull(allocator);
        _allocator = allocator;
    }

    /// <summary>Uses the allocator owned by <paramref name="resolver"/>.</summary>
    public FakeIpDomainLookup(DnsResolver resolver) : this(AllocatorOf(resolver))
    {
    }

    /// <summary>The allocator used for read-only reverse lookups.</summary>
    public FakeIpAllocator Allocator => _allocator;

    public bool TryGetDomain(ClientIpAddress address, out string domain)
    {
        // Build the system address from the raw bytes. This preserves both IPv4 and IPv6
        // (including ::ffff:a.b.c.d, which the allocator normalizes itself).
        byte[] bytes = address.GetAddressBytes();
        return _allocator.TryGetDomain(new DnsIpAddress(bytes), out domain);
    }

    private static FakeIpAllocator AllocatorOf(DnsResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        return resolver.Allocator;
    }
}
