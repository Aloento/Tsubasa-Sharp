using System.Net;
using Xunit;

namespace TsubasaSharp.Dns.Tests;

public sealed class FakeIpAllocatorTests
{
    private static FakeIpOptions Options(
        string cidr = "198.18.0.0/24",
        int maxEntries = 16,
        double ttlSeconds = 10,
        double graceSeconds = 3,
        string[]? excluded = null) =>
        new()
        {
            Cidr = cidr,
            MaxEntries = maxEntries,
            Ttl = TimeSpan.FromSeconds(ttlSeconds),
            GracePeriod = TimeSpan.FromSeconds(graceSeconds),
            ExcludedCidrs = excluded ?? Array.Empty<string>(),
        };

    [Fact]
    public void Defaults_AllocateSequentiallyAndStayStablePerDomain()
    {
        var clock = new ManualClock();
        var allocator = new FakeIpAllocator(null, clock.Now);
        Assert.Equal("198.18.0.0/16", allocator.Options.Cidr);
        Assert.Equal(65_534, allocator.UsableAddressCount);
        Assert.Equal(4096, allocator.Capacity);
        Assert.Equal(4096, allocator.Options.MaxEntries);
        Assert.Equal(300u, allocator.Options.AnswerTtlSeconds);

        FakeIpLease first = allocator.Acquire("a.test");
        Assert.Equal("198.18.0.1", first.Address.ToString());
        Assert.Equal("a.test", first.Domain);
        Assert.False(first.IsReleased);

        FakeIpLease second = allocator.Acquire("B.TEST.");
        Assert.Equal("198.18.0.2", second.Address.ToString());
        Assert.Equal("b.test", second.Domain);

        FakeIpLease again = allocator.Acquire("A.TEST.");
        Assert.Equal(first.Address, again.Address);
        Assert.Equal(2, allocator.ReferenceCount("a.test"));
        Assert.Equal(2, allocator.Count);
        Assert.True(allocator.TryGetAddress("A.test.", out IPAddress? address));
        Assert.Equal(IPAddress.Parse("198.18.0.1"), address);

        first.Dispose();
        Assert.True(first.IsReleased);
        Assert.Equal(1, allocator.ReferenceCount("a.test"));
        first.Dispose();
        Assert.Equal(1, allocator.ReferenceCount("a.test"));
        again.Dispose();
        Assert.Equal(0, allocator.ReferenceCount("a.test"));
        Assert.True(allocator.TryGetAddress("a.test", out _));
        second.Dispose();
    }

    [Fact]
    public void Capacity_IsBoundedAndPinnedMappingsFailExplicitly()
    {
        var clock = new ManualClock();
        var allocator = new FakeIpAllocator(Options(maxEntries: 1), clock.Now);
        FakeIpLease first = allocator.Acquire("a.test");
        Assert.Equal("198.18.0.1", first.Address.ToString());

        Assert.Null(allocator.TryAcquire("b.test"));
        Assert.Throws<FakeIpCapacityException>(() => allocator.Acquire("b.test"));
        Assert.Equal(1, allocator.Count);
        Assert.True(allocator.TryGetAddress("a.test", out _));

        first.Dispose();
        // The released mapping is alive in its grace period, but it is unreferenced and may be evicted.
        FakeIpLease replacement = allocator.Acquire("b.test");
        Assert.Equal("198.18.0.2", replacement.Address.ToString());
        Assert.False(allocator.TryGetAddress("a.test", out _));
        Assert.True(allocator.TryGetAddress("b.test", out _));
        Assert.Equal(1, allocator.Count);

        replacement.Dispose();
        replacement.Dispose();
        Assert.Equal(0, allocator.ReferenceCount("b.test"));
    }

    [Fact]
    public void Cidr_ExcludesNetworkBroadcastAndConfiguredRanges()
    {
        var clock = new ManualClock();
        var allocator = new FakeIpAllocator(
            Options(cidr: "198.18.0.0/29", excluded: ["198.18.0.2/31", "203.0.113.0/24"]), clock.Now);
        // /29 base usable: .1-.6. Excluding .2/.3 leaves .1, .4, .5, .6. The outside range is ignored.
        Assert.Equal(4, allocator.UsableAddressCount);
        Assert.Equal(4, allocator.Capacity);
        FakeIpLease a = allocator.Acquire("a.test");
        FakeIpLease b = allocator.Acquire("b.test");
        FakeIpLease c = allocator.Acquire("c.test");
        FakeIpLease d = allocator.Acquire("d.test");
        Assert.Equal("198.18.0.1", a.Address.ToString());
        Assert.Equal("198.18.0.4", b.Address.ToString());
        Assert.Equal("198.18.0.5", c.Address.ToString());
        Assert.Equal("198.18.0.6", d.Address.ToString());
        Assert.Null(allocator.TryAcquire("e.test"));
        Assert.Throws<FakeIpCapacityException>(() => allocator.Acquire("e.test"));
        a.Dispose(); b.Dispose(); c.Dispose(); d.Dispose();

        var nearStart = new FakeIpAllocator(
            Options(cidr: "198.18.0.0/24", maxEntries: 4096, excluded: ["198.18.0.0/30"]), clock.Now);
        Assert.Equal(251, nearStart.UsableAddressCount);
        Assert.Equal(251, nearStart.Capacity);
        FakeIpLease first = nearStart.Acquire("first.test");
        Assert.Equal("198.18.0.4", first.Address.ToString());
        first.Dispose();

        Assert.Throws<ArgumentException>(() => new FakeIpAllocator(
            Options(cidr: "198.18.0.0/30", excluded: ["198.18.0.0/30"]), clock.Now));
    }

    [Fact]
    public void Rfc3021PointToPointAndHostPrefixes_UseEveryAddress()
    {
        var clock = new ManualClock();
        var pointToPoint = new FakeIpAllocator(Options(cidr: "198.18.0.0/31", maxEntries: 8), clock.Now);
        Assert.Equal(2, pointToPoint.UsableAddressCount);
        FakeIpLease zero = pointToPoint.Acquire("zero.test");
        FakeIpLease one = pointToPoint.Acquire("one.test");
        Assert.Equal("198.18.0.0", zero.Address.ToString());
        Assert.Equal("198.18.0.1", one.Address.ToString());
        Assert.Null(pointToPoint.TryAcquire("two.test"));
        zero.Dispose();
        FakeIpLease reuse = pointToPoint.Acquire("three.test");
        Assert.Equal("198.18.0.0", reuse.Address.ToString());
        one.Dispose(); reuse.Dispose();

        var host = new FakeIpAllocator(Options(cidr: "198.18.0.7/32", maxEntries: 8), clock.Now);
        Assert.Equal(1, host.UsableAddressCount);
        FakeIpLease only = host.Acquire("only.test");
        Assert.Equal("198.18.0.7", only.Address.ToString());
        Assert.Null(host.TryAcquire("other.test"));
        only.Dispose();
        FakeIpLease other = host.Acquire("other.test");
        Assert.Equal("198.18.0.7", other.Address.ToString());
        other.Dispose();
    }

    [Fact]
    public void References_KeepMappingAlivePastTtlUntilAllLeasesAreReleased()
    {
        var clock = new ManualClock();
        var allocator = new FakeIpAllocator(Options(cidr: "198.18.0.0/24", ttlSeconds: 10, graceSeconds: 3), clock.Now);
        FakeIpLease lease = allocator.Acquire("pinned.test");

        clock.NowMs = 11_000;
        Assert.True(allocator.TryGetAddress("pinned.test", out _));
        Assert.Equal(1, allocator.ReferenceCount("pinned.test"));
        Assert.Equal(0, allocator.PurgeExpired());
        Assert.Equal(1, allocator.Count);
        FakeIpMappingInfo? pinned = allocator.GetMapping("pinned.test");
        Assert.NotNull(pinned);
        Assert.Equal(1, pinned!.ReferenceCount);
        Assert.Equal(10_000, pinned.ExpiresAtMs);
        Assert.Equal(long.MaxValue, pinned.GraceUntilMs);

        clock.NowMs = 20_000;
        Assert.True(allocator.TryGetAddress("pinned.test", out _));
        lease.Dispose();
        Assert.Equal(0, allocator.ReferenceCount("pinned.test"));
        FakeIpMappingInfo? released = allocator.GetMapping("pinned.test");
        Assert.Equal(0, released!.ReferenceCount);
        Assert.Equal(23_000, released.GraceUntilMs);
        Assert.Equal(10_000, released.ExpiresAtMs);

        clock.NowMs = 22_999;
        Assert.True(allocator.TryGetAddress("pinned.test", out _));
        clock.NowMs = 23_000;
        Assert.False(allocator.TryGetAddress("pinned.test", out _));
        Assert.Equal(0, allocator.Count);
    }

    [Fact]
    public void UnreferencedMapping_LivesUntilBothTtlAndGraceExpire()
    {
        var clock = new ManualClock();
        var ttlWins = new FakeIpAllocator(Options(ttlSeconds: 10, graceSeconds: 1), clock.Now);
        FakeIpLease a = ttlWins.Acquire("ttl-wins.test");
        a.Dispose();
        clock.NowMs = 2_000;
        Assert.True(ttlWins.TryGetAddress("ttl-wins.test", out _));
        FakeIpMappingInfo? mapping = ttlWins.GetMapping("ttl-wins.test");
        Assert.Equal(0, mapping!.ReferenceCount);
        Assert.Equal(10_000, mapping.ExpiresAtMs);
        Assert.Equal(1_000, mapping.GraceUntilMs);
        Assert.Equal(0, ttlWins.PurgeExpired());
        clock.NowMs = 9_999;
        Assert.True(ttlWins.TryGetAddress("ttl-wins.test", out _));
        clock.NowMs = 10_000;
        Assert.False(ttlWins.TryGetAddress("ttl-wins.test", out _));
        Assert.Equal(0, ttlWins.Count);

        clock.NowMs = 0;
        var graceWins = new FakeIpAllocator(Options(ttlSeconds: 10, graceSeconds: 3), clock.Now);
        FakeIpLease b = graceWins.Acquire("grace-wins.test");
        clock.NowMs = 9_000;
        b.Dispose();
        clock.NowMs = 10_500;
        Assert.True(graceWins.TryGetAddress("grace-wins.test", out _));
        Assert.Equal(0, graceWins.PurgeExpired());
        clock.NowMs = 11_999;
        Assert.True(graceWins.TryGetAddress("grace-wins.test", out _));
        clock.NowMs = 12_000;
        Assert.False(graceWins.TryGetAddress("grace-wins.test", out _));
        Assert.Equal(0, graceWins.Count);
    }

    [Fact]
    public void Reacquire_SlidesTtlAndReusesAddressAfterGrace()
    {
        var clock = new ManualClock();
        var allocator = new FakeIpAllocator(Options(ttlSeconds: 10, graceSeconds: 1), clock.Now);
        FakeIpLease first = allocator.Acquire("slide.test");
        clock.NowMs = 8_000;
        FakeIpLease second = allocator.Acquire("slide.test");
        Assert.Equal(first.Address, second.Address);
        Assert.Equal(2, allocator.ReferenceCount("slide.test"));
        FakeIpMappingInfo? sliding = allocator.GetMapping("slide.test");
        Assert.Equal(18_000, sliding!.ExpiresAtMs);
        Assert.Equal(long.MaxValue, sliding.GraceUntilMs);

        clock.NowMs = 12_000;
        first.Dispose();
        second.Dispose();
        Assert.Equal(0, allocator.ReferenceCount("slide.test"));
        Assert.True(allocator.TryGetAddress("slide.test", out _));
        clock.NowMs = 17_999;
        Assert.True(allocator.TryGetAddress("slide.test", out _));
        clock.NowMs = 18_000;
        Assert.False(allocator.TryGetAddress("slide.test", out _));
        Assert.Equal(0, allocator.Count);

        clock.NowMs = 0;
        var inGrace = new FakeIpAllocator(Options(ttlSeconds: 10, graceSeconds: 3), clock.Now);
        FakeIpLease original = inGrace.Acquire("grace.test");
        IPAddress originalAddress = original.Address;
        original.Dispose();
        clock.NowMs = 2_000;
        FakeIpLease revived = inGrace.Acquire("grace.test");
        Assert.Equal(originalAddress, revived.Address);
        Assert.Equal(1, inGrace.ReferenceCount("grace.test"));
        FakeIpMappingInfo? revivedMapping = inGrace.GetMapping("grace.test");
        Assert.Equal(12_000, revivedMapping!.ExpiresAtMs);
        Assert.Equal(long.MaxValue, revivedMapping.GraceUntilMs);
        revived.Dispose();
        clock.NowMs = 5_000;
        Assert.Equal(0, inGrace.ReferenceCount("grace.test"));
        Assert.True(inGrace.TryGetAddress("grace.test", out _));
    }

    [Fact]
    public void Eviction_PicksEarliestExpiryThenLowestSequence()
    {
        // Same expiry: the older allocation sequence (a) is evicted first.
        var clock = new ManualClock();
        var allocator = new FakeIpAllocator(Options(cidr: "198.18.0.0/24", maxEntries: 2), clock.Now);
        FakeIpLease a = allocator.Acquire("a.test");
        FakeIpLease b = allocator.Acquire("b.test");
        a.Dispose(); b.Dispose();
        FakeIpLease c = allocator.Acquire("c.test");
        Assert.Equal("198.18.0.3", c.Address.ToString());
        Assert.False(allocator.TryGetAddress("a.test", out _));
        Assert.True(allocator.TryGetAddress("b.test", out _));
        Assert.True(allocator.TryGetAddress("c.test", out _));
        FakeIpLease d = allocator.Acquire("d.test");
        Assert.False(allocator.TryGetAddress("b.test", out _));
        Assert.True(allocator.TryGetAddress("c.test", out _));
        Assert.True(allocator.TryGetAddress("d.test", out _));
        c.Dispose(); d.Dispose();

        // Different expiry: the earlier expiry (b) loses even though its sequence is newer.
        clock.NowMs = 0;
        var byExpiry = new FakeIpAllocator(Options(cidr: "198.18.0.0/24", maxEntries: 2), clock.Now);
        FakeIpLease older = byExpiry.Acquire("older.test");
        clock.NowMs = 1_000;
        FakeIpLease newer = byExpiry.Acquire("newer.test");
        clock.NowMs = 2_000;
        FakeIpLease olderAgain = byExpiry.Acquire("older.test");
        older.Dispose();
        olderAgain.Dispose();
        newer.Dispose();
        clock.NowMs = 3_000;
        FakeIpLease replacement = byExpiry.Acquire("replacement.test");
        Assert.True(byExpiry.TryGetAddress("older.test", out _));
        Assert.False(byExpiry.TryGetAddress("newer.test", out _));
        Assert.True(byExpiry.TryGetAddress("replacement.test", out _));
        Assert.Equal("198.18.0.3", replacement.Address.ToString());
        replacement.Dispose();
    }

    [Fact]
    public void PinnedMappings_AreNeverEvicted()
    {
        var clock = new ManualClock();
        var allocator = new FakeIpAllocator(Options(maxEntries: 2), clock.Now);
        FakeIpLease pinnedA = allocator.Acquire("a.test");
        FakeIpLease pinnedB = allocator.Acquire("b.test");
        Assert.Null(allocator.TryAcquire("c.test"));
        Assert.Throws<FakeIpCapacityException>(() => allocator.Acquire("c.test"));
        pinnedA.Dispose();
        FakeIpLease replacement = allocator.Acquire("c.test");
        Assert.NotNull(replacement);
        Assert.False(allocator.TryGetAddress("a.test", out _));
        Assert.True(allocator.TryGetAddress("b.test", out _));
        Assert.True(allocator.TryGetAddress("c.test", out _));
        Assert.Equal(1, allocator.ReferenceCount("b.test"));
        pinnedB.Dispose();
        replacement.Dispose();
    }

    [Fact]
    public void ReverseLookup_MapsIpv4AndMappedIpv4BackToDomain()
    {
        var clock = new ManualClock();
        var allocator = new FakeIpAllocator(Options(cidr: "198.18.0.0/24", ttlSeconds: 10, graceSeconds: 3), clock.Now);
        FakeIpLease a = allocator.Acquire("a.test");
        FakeIpLease b = allocator.Acquire("b.test");
        a.Dispose(); b.Dispose();

        Assert.True(allocator.TryGetDomain(IPAddress.Parse("198.18.0.1"), out string domain));
        Assert.Equal("a.test", domain);
        Assert.Equal("b.test", allocator.FindDomain(IPAddress.Parse("198.18.0.2")));
        Assert.Null(allocator.FindDomain(IPAddress.Parse("198.18.0.77")));
        Assert.False(allocator.TryGetDomain(IPAddress.Parse("192.0.2.1"), out _));
        Assert.False(allocator.TryGetDomain(IPAddress.Parse("2001:db8::1"), out _));
        Assert.True(allocator.TryGetDomain(IPAddress.Parse("::ffff:198.18.0.2"), out string mapped));
        Assert.Equal("b.test", mapped);

        FakeIpMappingInfo? mapping = allocator.GetMapping("A.TEST.");
        Assert.NotNull(mapping);
        Assert.Equal(IPAddress.Parse("198.18.0.1"), mapping!.Address);
        Assert.Equal(0, mapping.ReferenceCount);
        Assert.Equal(0, allocator.ReferenceCount("A.test."));
        Assert.Null(allocator.GetMapping("missing.test"));
        Assert.False(allocator.TryGetAddress("bad..name", out _));
        Assert.False(allocator.TryGetAddress("", out _));
        Assert.False(allocator.TryGetAddress(".", out _));
        Assert.Equal(0, allocator.ReferenceCount("bad..name"));

        clock.NowMs = 10_000;
        Assert.False(allocator.TryGetDomain(IPAddress.Parse("198.18.0.1"), out _));
        Assert.Equal(1, allocator.Count);
    }

    [Fact]
    public void Clear_DropsAllMappingsAndInvalidatesOutstandingLeases()
    {
        var clock = new ManualClock();
        var allocator = new FakeIpAllocator(Options(cidr: "198.18.0.0/29", ttlSeconds: 10, graceSeconds: 1), clock.Now);
        FakeIpLease a = allocator.Acquire("a.test");
        FakeIpLease b = allocator.Acquire("b.test");
        Assert.Equal("198.18.0.1", a.Address.ToString());
        Assert.Equal("198.18.0.2", b.Address.ToString());

        allocator.Clear();
        Assert.Equal(0, allocator.Count);
        Assert.False(allocator.TryGetAddress("a.test", out _));
        Assert.False(allocator.TryGetAddress("b.test", out _));
        Assert.False(allocator.TryGetDomain(a.Address, out _));
        Assert.Equal(0, allocator.ReferenceCount("a.test"));
        Assert.Null(allocator.GetMapping("a.test"));

        FakeIpLease c = allocator.Acquire("c.test");
        Assert.Equal("198.18.0.1", c.Address.ToString());
        a.Dispose();
        b.Dispose();
        Assert.Equal(1, allocator.ReferenceCount("c.test"));
        Assert.True(allocator.TryGetAddress("c.test", out IPAddress? address));
        Assert.Equal(c.Address, address);
        c.Dispose();
        Assert.Equal(0, allocator.ReferenceCount("c.test"));
    }

    [Fact]
    public void StaleLease_AfterEvictionCannotReleaseRecreatedMapping()
    {
        var clock = new ManualClock();
        var allocator = new FakeIpAllocator(Options(maxEntries: 1), clock.Now);
        FakeIpLease original = allocator.Acquire("same.test");
        original.Dispose();
        FakeIpLease other = allocator.Acquire("other.test");
        Assert.False(allocator.TryGetAddress("same.test", out _));
        other.Dispose();
        FakeIpLease current = allocator.Acquire("same.test");
        Assert.Equal(1, allocator.ReferenceCount("same.test"));

        original.Dispose();
        other.Dispose();
        Assert.Equal(1, allocator.ReferenceCount("same.test"));
        Assert.True(allocator.TryGetAddress("same.test", out _));
        current.Dispose();
        Assert.Equal(0, allocator.ReferenceCount("same.test"));
    }

    [Fact]
    public void OptionsAndCidr_AreValidated()
    {
        Assert.Equal(300u, new FakeIpOptions().AnswerTtlSeconds);
        Assert.Equal(1u, new FakeIpOptions { Ttl = TimeSpan.FromMilliseconds(1) }.AnswerTtlSeconds);
        Assert.Equal(2u, new FakeIpOptions { Ttl = TimeSpan.FromMilliseconds(1_500) }.AnswerTtlSeconds);
        Assert.Equal(4096, new FakeIpOptions().MaxEntries);

        Assert.Throws<ArgumentOutOfRangeException>(() => new FakeIpAllocator(new FakeIpOptions { Ttl = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FakeIpAllocator(new FakeIpOptions { Ttl = TimeSpan.FromSeconds(-1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FakeIpAllocator(new FakeIpOptions { GracePeriod = TimeSpan.FromSeconds(-1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FakeIpAllocator(new FakeIpOptions { MaxEntries = 0 }));
        Assert.Throws<FormatException>(() => new FakeIpAllocator(new FakeIpOptions { Cidr = "not-a-cidr" }));
        Assert.Throws<FormatException>(() => new FakeIpAllocator(new FakeIpOptions { Cidr = "2001:db8::/32" }));
        Assert.Throws<FormatException>(() => new FakeIpAllocator(new FakeIpOptions { Cidr = "198.18.0.0/33" }));
        Assert.Throws<FormatException>(() => new FakeIpAllocator(new FakeIpOptions { ExcludedCidrs = ["not-a-cidr"] }));

        Ipv4Cidr parsed = Ipv4Cidr.Parse("198.18.0.7/24");
        Assert.Equal("198.18.0.0/24", parsed.ToString());
        Assert.Equal(24, parsed.PrefixLength);
        Assert.Equal(0xC6120000u, parsed.Network);
        Assert.True(parsed.Contains(IPAddress.Parse("198.18.0.200")));
        Assert.True(parsed.Contains(IPAddress.Parse("::ffff:198.18.0.5")));
        Assert.False(parsed.Contains(IPAddress.Parse("198.18.1.1")));
        Assert.False(parsed.Contains(IPAddress.Parse("2001:db8::1")));
        Assert.True(Ipv4Cidr.TryParse("198.18.0.0/16", out Ipv4Cidr parsed16));
        Assert.Equal("198.18.0.0/16", parsed16.ToString());
        Assert.False(Ipv4Cidr.TryParse("not-a-cidr", out _));
        Assert.False(Ipv4Cidr.TryParse(null, out _));
    }

    [Fact]
    public async Task ThreadSafety_SameDomainSharesOneAddressWithRefCountedLeases()
    {
        var clock = new ManualClock();
        var allocator = new FakeIpAllocator(Options(cidr: "198.18.0.0/24", maxEntries: 500, ttlSeconds: 60, graceSeconds: 1), clock.Now);
        const int workers = 64;
        var leases = new FakeIpLease[workers];
        await Task.WhenAll(Enumerable.Range(0, workers).Select(i => Task.Run(() =>
        {
            leases[i] = allocator.Acquire("shared.test");
        })).ToArray());

        Assert.All(leases, lease => Assert.Equal("198.18.0.1", lease.Address.ToString()));
        Assert.Equal(workers, allocator.ReferenceCount("shared.test"));
        Assert.Equal(1, allocator.Count);

        await Task.WhenAll(leases.Select(lease => Task.Run(() => lease.Dispose())).ToArray());
        Assert.Equal(0, allocator.ReferenceCount("shared.test"));
        Assert.Equal(1, allocator.Count);
        clock.NowMs = 60_000;
        Assert.Equal(1, allocator.PurgeExpired());
        Assert.Equal(0, allocator.Count);
    }

    [Fact]
    public async Task ThreadSafety_ConcurrentDomainsGetDistinctAddresses()
    {
        var clock = new ManualClock();
        const int workers = 200;
        var allocator = new FakeIpAllocator(Options(cidr: "198.18.0.0/24", maxEntries: 500, ttlSeconds: 60, graceSeconds: 1), clock.Now);
        var leases = new FakeIpLease[workers];
        await Task.WhenAll(Enumerable.Range(0, workers).Select(i => Task.Run(() =>
        {
            leases[i] = allocator.Acquire("host-" + i + ".example.test");
        })).ToArray());

        Assert.Equal(workers, allocator.Count);
        Assert.Equal(workers, leases.Select(lease => lease.Address.ToString()).Distinct(StringComparer.Ordinal).Count());
        Assert.All(leases, lease => Assert.True(Ipv4Cidr.Parse("198.18.0.0/24").Contains(lease.Address)));
        Assert.Equal(1, allocator.ReferenceCount("host-0.example.test"));

        await Task.WhenAll(leases.Select(lease => Task.Run(() => lease.Dispose())).ToArray());
        clock.NowMs = 61_000;
        Assert.Equal(workers, allocator.PurgeExpired());
        Assert.Equal(0, allocator.Count);
    }
}
