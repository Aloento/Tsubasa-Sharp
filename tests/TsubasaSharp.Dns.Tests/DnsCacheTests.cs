using System.Net;
using Xunit;

namespace TsubasaSharp.Dns.Tests;

public sealed class DnsCacheTests
{
    private static DnsMessage Positive(string name, DnsType type = DnsType.A, uint ttl = 300, ushort id = 1) =>
        DnsTestData.AResponse(DnsTestData.Query(name, type, id), ttl, "192.0.2.1");

    [Fact]
    public void Key_NormalizesCaseAndTrailingDot()
    {
        DnsCacheKey key = DnsCacheKey.Create("WWW.Example.TEST", DnsType.AAAA, DnsClass.IN);
        Assert.Equal("www.example.test.", key.Name);
        Assert.Equal(DnsType.AAAA, key.Type);
        Assert.Equal(DnsClass.IN, key.Class);
        Assert.Equal(DnsCacheKey.Create("www.example.test", DnsType.AAAA), key);
        Assert.NotEqual(DnsCacheKey.Create("www.example.test", DnsType.A), key);
        Assert.NotEqual(DnsCacheKey.Create("www.example.test", DnsType.AAAA, DnsClass.CH), key);
    }

    [Fact]
    public void PositiveEntry_ServesDecrementedTtlAndExpiresAtBoundary()
    {
        var clock = new ManualClock();
        var cache = new DnsCache(options: null, clock.Now);
        DnsMessage response = Positive("example.test", ttl: 300);

        Assert.True(cache.TryStore("Example.TEST", DnsType.A, response));
        DnsCacheStatistics afterStore = cache.GetStatistics();
        Assert.Equal(new DnsCacheStatistics(1, 0, 0, 1, 0, 0, 0), afterStore);

        Assert.True(cache.TryGet(new DnsCacheKey("EXAMPLE.test", DnsType.A), out DnsMessage first));
        Assert.Equal(300u, first.Answers[0].Ttl);
        Assert.Equal(300u, response.Answers[0].Ttl);
        Assert.Equal("example.test.", first.Questions[0].Name);

        clock.NowMs = 5_000;
        Assert.True(cache.TryGet("example.test.", DnsType.A, out DnsMessage hit));
        Assert.Equal(295u, hit.Answers[0].Ttl);
        Assert.Equal(IPAddress.Parse("192.0.2.1"), hit.Answers[0].Address);
        Assert.Equal(300u, response.Answers[0].Ttl);

        clock.NowMs = 240_000;
        Assert.True(cache.TryGet("example.test", DnsType.A, out DnsMessage later));
        Assert.Equal(60u, later.Answers[0].Ttl);

        clock.NowMs = 300_000;
        Assert.False(cache.TryGet("example.test", DnsType.A, out DnsMessage expired));
        Assert.Null(expired);
        Assert.Equal(0, cache.Count);

        DnsCacheStatistics stats = cache.GetStatistics();
        Assert.Equal(new DnsCacheStatistics(0, 3, 1, 1, 0, 1, 0), stats);
    }

    [Fact]
    public void DifferentTypesAndClasses_AreSeparateEntries()
    {
        var cache = new DnsCache();
        Assert.True(cache.TryStore("example.test", DnsType.A, Positive("example.test", ttl: 60)));
        Assert.False(cache.TryGet("example.test", DnsType.AAAA, out _));
        Assert.False(cache.TryGet("example.test", DnsType.A, out _, DnsClass.CH));

        DnsMessage aaaa = DnsTestData.AaaaResponse(DnsTestData.Query("example.test", DnsType.AAAA), 60, "2001:db8::1");
        Assert.True(cache.TryStore("example.test", DnsType.AAAA, aaaa));
        DnsMessage cha = DnsTestData.AResponse(DnsTestData.Query("example.test", DnsType.A, 2, edns: false) with { Questions = [new DnsQuestion("example.test.", DnsType.A, DnsClass.CH)] }, 60, "192.0.2.2");
        Assert.True(cache.TryStore("example.test", DnsType.A, cha, DnsClass.CH));

        Assert.Equal(3, cache.Count);
        Assert.True(cache.TryGet("example.test", DnsType.A, out DnsMessage hitA));
        Assert.Equal(IPAddress.Parse("192.0.2.1"), hitA.Answers[0].Address);
        Assert.True(cache.TryGet("example.test", DnsType.AAAA, out DnsMessage hitAaaa));
        Assert.Equal(IPAddress.Parse("2001:db8::1"), hitAaaa.Answers[0].Address);
        Assert.True(cache.TryGet("example.test", DnsType.A, out DnsMessage hitCh, DnsClass.CH));
        Assert.Equal(IPAddress.Parse("192.0.2.2"), hitCh.Answers[0].Address);
    }

    [Fact]
    public void EntryLifetime_UsesMinimumRecordTtlAcrossTheAnswerSet()
    {
        var clock = new ManualClock();
        var cache = new DnsCache(clock: clock.Now);
        DnsMessage query = DnsTestData.Query("example.test", DnsType.A);
        DnsMessage response = DnsMessage.CreateResponse(query, DnsRCode.NoError,
        [
            DnsResourceRecord.Cname("example.test.", 10, "cdn.example.test."),
            DnsResourceRecord.A("cdn.example.test.", 300, IPAddress.Parse("192.0.2.5")),
        ]);
        Assert.True(cache.TryStore("example.test", DnsType.A, response));

        clock.NowMs = 4_000;
        Assert.True(cache.TryGet("example.test", DnsType.A, out DnsMessage hit));
        Assert.Equal(6u, hit.Answers[0].Ttl);
        Assert.Equal(6u, hit.Answers[1].Ttl);

        clock.NowMs = 10_000;
        Assert.False(cache.TryGet("example.test", DnsType.A, out _));
    }

    [Fact]
    public void MaxTtl_CapsServedTtlAndLifetime()
    {
        var clock = new ManualClock();
        var cache = new DnsCache(new DnsCacheOptions { MaxTtlSeconds = 60 }, clock.Now);
        Assert.True(cache.TryStore("long.example.test", DnsType.A, Positive("long.example.test", ttl: 100_000)));

        Assert.True(cache.TryGet("long.example.test", DnsType.A, out DnsMessage start));
        Assert.Equal(60u, start.Answers[0].Ttl);
        clock.NowMs = 30_000;
        Assert.True(cache.TryGet("long.example.test", DnsType.A, out DnsMessage middle));
        Assert.Equal(30u, middle.Answers[0].Ttl);
        clock.NowMs = 60_000;
        Assert.False(cache.TryGet("long.example.test", DnsType.A, out _));
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void LruEviction_EvictsLeastRecentlyUsedEntry()
    {
        var cache = new DnsCache(new DnsCacheOptions { MaxEntries = 2 });
        Assert.True(cache.TryStore("a.example.test", DnsType.A, Positive("a.example.test", ttl: 100)));
        Assert.True(cache.TryStore("b.example.test", DnsType.A, Positive("b.example.test", ttl: 100)));
        Assert.True(cache.TryGet("a.example.test", DnsType.A, out _));
        Assert.True(cache.TryStore("c.example.test", DnsType.A, Positive("c.example.test", ttl: 100)));

        Assert.False(cache.TryGet("b.example.test", DnsType.A, out _));
        Assert.True(cache.TryGet("a.example.test", DnsType.A, out _));
        Assert.True(cache.TryGet("c.example.test", DnsType.A, out _));
        DnsCacheStatistics stats = cache.GetStatistics();
        Assert.Equal(2, stats.Entries);
        Assert.Equal(1, stats.Evictions);
        Assert.Equal(3, stats.Stores);
    }

    [Fact]
    public void ExpiredEntries_AreRemovedOnLookupPurgeAndStore()
    {
        var clock = new ManualClock();
        var cache = new DnsCache(new DnsCacheOptions { MaxEntries = 2 }, clock.Now);
        Assert.True(cache.TryStore("short.example.test", DnsType.A, Positive("short.example.test", ttl: 10)));
        Assert.True(cache.TryStore("long.example.test", DnsType.A, Positive("long.example.test", ttl: 100)));
        clock.NowMs = 10_000;

        Assert.False(cache.TryGet("short.example.test", DnsType.A, out _));
        Assert.Equal(1, cache.Count);
        Assert.Equal(1, cache.GetStatistics().Expirations);

        Assert.True(cache.TryStore("new.example.test", DnsType.A, Positive("new.example.test", ttl: 100)));
        Assert.Equal(2, cache.Count);
        Assert.True(cache.TryGet("long.example.test", DnsType.A, out _));
        Assert.True(cache.TryGet("new.example.test", DnsType.A, out _));

        // "long" was stored at 0s (expires 100s); "new" was stored at 10s (expires 110s).
        clock.NowMs = 110_000;
        Assert.Equal(2, cache.PurgeExpired());
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, cache.PurgeExpired());
        Assert.Equal(3, cache.GetStatistics().Expirations);

        // A store sweeps expired entries even when MaxEntries has not been exceeded.
        var sweepClock = new ManualClock();
        var sweep = new DnsCache(new DnsCacheOptions { MaxEntries = 8 }, sweepClock.Now);
        Assert.True(sweep.TryStore("old.example.test", DnsType.A, Positive("old.example.test", ttl: 5)));
        sweepClock.NowMs = 6_000;
        Assert.True(sweep.TryStore("fresh.example.test", DnsType.A, Positive("fresh.example.test", ttl: 60)));
        Assert.Equal(1, sweep.Count);
        Assert.False(sweep.TryGet("old.example.test", DnsType.A, out _));
        Assert.True(sweep.TryGet("fresh.example.test", DnsType.A, out _));
    }

    [Fact]
    public void NegativeNameError_IsCachedPerRfc2308()
    {
        var clock = new ManualClock();
        var cache = new DnsCache(clock: clock.Now);
        DnsMessage query = DnsTestData.Query("missing.example.test", DnsType.A);
        DnsMessage negative = DnsTestData.Negative(query, DnsRCode.NameError, soaTtl: 900, minimum: 60);

        Assert.True(cache.TryStore("missing.example.test", DnsType.A, negative));
        Assert.True(cache.TryGet("MISSING.example.test.", DnsType.A, out DnsMessage hit));
        Assert.Equal(DnsRCode.NameError, hit.RCode);
        Assert.Empty(hit.Answers);
        DnsResourceRecord soa = Assert.Single(hit.Authorities);
        Assert.Equal(DnsType.SOA, soa.Type);
        Assert.Equal(60u, soa.Ttl);

        clock.NowMs = 30_000;
        Assert.True(cache.TryGet("missing.example.test", DnsType.A, out DnsMessage later));
        Assert.Equal(DnsRCode.NameError, later.RCode);
        Assert.Equal(30u, later.Authorities[0].Ttl);

        clock.NowMs = 60_000;
        Assert.False(cache.TryGet("missing.example.test", DnsType.A, out _));
        Assert.Equal(0, cache.Count);
        Assert.Equal(1, cache.GetStatistics().Expirations);

        // A different QTYPE is a different cache entry, even for the same NXDOMAIN name.
        Assert.False(cache.TryGet("missing.example.test", DnsType.AAAA, out _));
    }

    [Fact]
    public void NegativeNoData_IsCachedUsingSoaMinimum()
    {
        var clock = new ManualClock();
        var cache = new DnsCache(clock: clock.Now);
        DnsMessage query = DnsTestData.Query("plain.example.test", DnsType.AAAA);
        DnsMessage noData = DnsTestData.Negative(query, DnsRCode.NoError, soaTtl: 300, minimum: 120);

        Assert.True(cache.TryStore("plain.example.test", DnsType.AAAA, noData));
        Assert.True(cache.TryGet("plain.example.test", DnsType.AAAA, out DnsMessage hit));
        Assert.Equal(DnsRCode.NoError, hit.RCode);
        Assert.Empty(hit.Answers);
        Assert.Equal(120u, hit.Authorities[0].Ttl);

        clock.NowMs = 20_000;
        Assert.True(cache.TryGet("plain.example.test", DnsType.AAAA, out DnsMessage later));
        Assert.Equal(100u, later.Authorities[0].Ttl);
        clock.NowMs = 120_000;
        Assert.False(cache.TryGet("plain.example.test", DnsType.AAAA, out _));
    }

    [Fact]
    public void NegativeCaching_HonorsCapAndMinimumAndRequiresSoa()
    {
        var clock = new ManualClock();
        var cache = new DnsCache(new DnsCacheOptions { MaxNegativeTtlSeconds = 20 }, clock.Now);
        DnsMessage query = DnsTestData.Query("nx.example.test", DnsType.A);
        DnsMessage capped = DnsTestData.Negative(query, DnsRCode.NameError, soaTtl: 900, minimum: 60);
        Assert.True(cache.TryStore("nx.example.test", DnsType.A, capped));
        Assert.True(cache.TryGet("nx.example.test", DnsType.A, out DnsMessage hit));
        Assert.Equal(20u, hit.Authorities[0].Ttl);
        clock.NowMs = 10_000;
        Assert.True(cache.TryGet("nx.example.test", DnsType.A, out DnsMessage later));
        Assert.Equal(10u, later.Authorities[0].Ttl);
        clock.NowMs = 20_000;
        Assert.False(cache.TryGet("nx.example.test", DnsType.A, out _));

        var fresh = new DnsCache(clock: clock.Now);
        DnsMessage nx = DnsTestData.Negative(query, DnsRCode.NameError, soaTtl: 900, minimum: 60);
        Assert.True(fresh.TryStore("nx.example.test", DnsType.A, nx));
        Assert.True(fresh.TryGet("nx.example.test", DnsType.A, out DnsMessage byMinimum));
        Assert.Equal(60u, byMinimum.Authorities[0].Ttl);

        DnsMessage zeroMinimum = DnsTestData.Negative(query, DnsRCode.NameError, soaTtl: 900, minimum: 0);
        Assert.False(fresh.TryStore("zero.example.test", DnsType.A, zeroMinimum));
        Assert.False(fresh.TryStore("no-soa.example.test", DnsType.A, DnsMessage.CreateResponse(query, DnsRCode.NameError)));
        Assert.False(fresh.TryStore("nodata-no-soa.example.test", DnsType.A, DnsMessage.CreateResponse(query, DnsRCode.NoError)));
    }

    [Fact]
    public void UncacheableResponses_AreRejected()
    {
        var cache = new DnsCache();
        DnsMessage query = DnsTestData.Query("reject.example.test", DnsType.A);

        Assert.False(cache.TryStore("reject.example.test", DnsType.A, DnsTestData.Negative(query, DnsRCode.ServerFailure, 300, 60)));
        Assert.False(cache.TryStore("reject.example.test", DnsType.A, DnsTestData.Negative(query, DnsRCode.Refused, 300, 60)));
        Assert.False(cache.TryStore("reject.example.test", DnsType.A, DnsTestData.TruncatedResponse(query)));
        Assert.False(cache.TryStore("reject.example.test", DnsType.A, query));
        Assert.False(cache.TryStore("reject.example.test", DnsType.A, DnsTestData.AResponse(query, 60, "192.0.2.1") with { OpCode = DnsOpCode.Update }));
        Assert.False(cache.TryStore("reject.example.test", DnsType.A, DnsTestData.AResponse(query, 0, "192.0.2.1")));
        Assert.False(cache.TryStore("reject.example.test", DnsType.A, DnsTestData.CnameLoopResponse(query)));

        // CNAME-only answer without SOA is NODATA without a negative TTL: RFC 2308 says do not cache.
        DnsMessage cnameOnly = DnsMessage.CreateResponse(query, DnsRCode.NoError, [DnsResourceRecord.Cname("reject.example.test.", 60, "target.example.test.")]);
        Assert.False(cache.TryStore("reject.example.test", DnsType.A, cnameOnly));
        // ... but it is cacheable once an SOA supplies the negative TTL.
        DnsMessage cnameWithSoa = cnameOnly with
        {
            Authorities = [DnsResourceRecord.Soa("example.test.", 300, new DnsSoaData("ns1.example.test.", "hostmaster.example.test.", 1, 3600, 600, 86400, 45))],
        };
        Assert.True(cache.TryStore("reject.example.test", DnsType.A, cnameWithSoa));
        Assert.Equal(1, cache.Count);
        DnsCacheStatistics stats = cache.GetStatistics();
        Assert.Equal(1, stats.Stores);
        Assert.Equal(8, stats.Rejected);
    }

    [Fact]
    public void RemoveClearAndDisabledCache_BehaveAsDocumented()
    {
        var cache = new DnsCache();
        Assert.True(cache.TryStore("a.example.test", DnsType.A, Positive("a.example.test", ttl: 60)));
        Assert.True(cache.TryStore("b.example.test", DnsType.A, Positive("b.example.test", ttl: 60)));
        Assert.True(cache.Remove("A.EXAMPLE.TEST", DnsType.A));
        Assert.False(cache.Remove("a.example.test", DnsType.A));
        Assert.False(cache.TryGet("a.example.test", DnsType.A, out _));
        Assert.Equal(1, cache.Count);

        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.False(cache.TryGet("b.example.test", DnsType.A, out _));
        Assert.Equal(2, cache.GetStatistics().Stores);

        var disabled = new DnsCache(new DnsCacheOptions { Enabled = false });
        Assert.False(disabled.TryStore("a.example.test", DnsType.A, Positive("a.example.test")));
        Assert.False(disabled.TryGet("a.example.test", DnsType.A, out DnsMessage none));
        Assert.Null(none);
        Assert.Equal(new DnsCacheStatistics(0, 0, 1, 0, 0, 0, 1), disabled.GetStatistics());
    }

    [Fact]
    public void Options_DefaultsAndValidation()
    {
        var defaults = new DnsCacheOptions();
        Assert.Equal(1024, defaults.MaxEntries);
        Assert.Equal(86_400u, defaults.MaxTtlSeconds);
        Assert.Equal(3_600u, defaults.MaxNegativeTtlSeconds);
        Assert.True(defaults.Enabled);
        Assert.Throws<ArgumentOutOfRangeException>(() => new DnsCache(new DnsCacheOptions { MaxEntries = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DnsCache(new DnsCacheOptions { MaxTtlSeconds = 0 }));
    }

    [Fact]
    public void BoundedGrowth_KeepsAtMostMaxEntries()
    {
        var cache = new DnsCache(new DnsCacheOptions { MaxEntries = 8 });
        for (int i = 0; i < 200; i++)
        {
            string name = "host-" + i + ".example.test";
            Assert.True(cache.TryStore(name, DnsType.A, Positive(name, ttl: 60, id: (ushort)i)));
            Assert.True(cache.Count <= 8);
        }
        DnsCacheStatistics stats = cache.GetStatistics();
        Assert.Equal(8, stats.Entries);
        Assert.Equal(8, cache.Count);
        Assert.Equal(200, stats.Stores);
        Assert.True(stats.Evictions >= 192);
        Assert.False(cache.TryGet("host-0.example.test", DnsType.A, out _));
        Assert.True(cache.TryGet("host-199.example.test", DnsType.A, out _));
    }

    [Fact]
    public async Task ConcurrentStoresAndReads_StayBoundedAndConsistent()
    {
        var clock = new ManualClock();
        var cache = new DnsCache(new DnsCacheOptions { MaxEntries = 32 }, clock.Now);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (int i = 0; i < 250; i++)
            {
                string name = "w" + worker + "-h" + (i % 100) + ".example.test";
                DnsMessage response = Positive(name, ttl: 100, id: (ushort)i);
                bool stored = cache.TryStore(name, DnsType.A, response);
                Assert.True(stored);
                cache.TryGet(name, DnsType.A, out _);
                cache.GetStatistics();
            }
        })).ToArray());

        DnsCacheStatistics stats = cache.GetStatistics();
        Assert.Equal(2000, stats.Stores);
        Assert.Equal(32, cache.Count);
        Assert.True(cache.Count <= 32);
        Assert.Equal(2000, stats.Hits + stats.Misses);
    }
}
