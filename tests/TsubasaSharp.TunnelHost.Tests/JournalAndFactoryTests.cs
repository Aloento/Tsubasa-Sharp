using System.Text.Json;
using Xunit;

namespace TsubasaSharp.TunnelHost.Tests;

public sealed class JournalAndFactoryTests
{
    [Fact]
    public void Journal_roundtrip_preserves_fields_replaces_atomically_and_deletes_idempotently()
    {
        using var folder = new TempFolder();
        var store = new TunnelJournalStore(folder.JournalPath);
        Assert.Null(store.Read());
        Assert.False(store.Exists);
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        TunnelHostOptions options = TestOptions.Create(platform, folder.JournalPath);
        TunnelPlatformRequest request = options.CreatePlatformRequest();
        DateTimeOffset created = new(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var journal = new TunnelJournal
        {
            CreatedAtUtc = created,
            Request = request,
            PlatformSnapshot = new TunnelPlatformSnapshot
            {
                PlatformId = "fake-journal-platform",
                InterfaceName = request.InterfaceName,
                OriginalState = JsonDocument.Parse("{\"marker\":\"original-state\",\"nested\":[1,2]}").RootElement.Clone(),
            },
        };

        store.Write(journal);

        Assert.True(store.Exists);
        string[] files = Directory.GetFiles(folder.Root);
        Assert.Equal(new[] { store.FilePath }, files);
        TunnelJournal? loaded = new TunnelJournalStore(folder.JournalPath).Read();
        Assert.NotNull(loaded);
        Assert.Equal(created, loaded.CreatedAtUtc);
        Assert.Equal("fake-journal-platform", loaded.PlatformSnapshot.PlatformId);
        Assert.Equal("tsubasa0", loaded.PlatformSnapshot.InterfaceName);
        Assert.Equal("original-state", loaded.PlatformSnapshot.OriginalState.GetProperty("marker").GetString());
        Assert.Equal(2, loaded.PlatformSnapshot.OriginalState.GetProperty("nested").GetArrayLength());
        Assert.Equal("tsubasa0", loaded.Request.InterfaceName);
        Assert.Equal("10.111.222.1", loaded.Request.TunnelAddress.ToString());
        Assert.Equal(30, loaded.Request.PrefixLength);
        Assert.Equal(1400, loaded.Request.Mtu);
        Assert.Equal(new[] { "192.0.2.53" }, loaded.Request.DnsServers.Select(static a => a.ToString()).ToArray());
        Assert.Equal(new[] { "192.0.2.53", "203.0.113.10" }, loaded.Request.BypassAddresses.Select(static a => a.ToString()).ToArray());
        string raw = File.ReadAllText(store.FilePath);
        Assert.Contains("\"schema\":\"tsubasa.tunnel-host.journal\"", raw);
        Assert.Contains("\"version\":2", raw);
        Assert.DoesNotContain(TestOptions.RejectAllRules, raw);

        TunnelJournal replacement = journal with
        {
            PlatformSnapshot = journal.PlatformSnapshot with
            {
                OriginalState = JsonDocument.Parse("{\"marker\":\"second-state\"}").RootElement.Clone(),
            },
        };
        store.Write(replacement);
        Assert.Equal("second-state", store.Read()!.PlatformSnapshot.OriginalState.GetProperty("marker").GetString());
        Assert.Equal(new[] { store.FilePath }, Directory.GetFiles(folder.Root));

        store.Delete();
        Assert.False(store.Exists);
        Assert.Null(store.Read());
        store.Delete();
        Assert.Null(store.Read());
    }

    [Fact]
    public void Corrupt_duplicate_schema_request_or_empty_journal_fails_with_typed_error()
    {
        using var folder = new TempFolder();
        var store = new TunnelJournalStore(folder.JournalPath);
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        TunnelHostOptions options = TestOptions.Create(platform, folder.JournalPath);
        store.Write(TestOptions.CreateStaleJournal(options, platform.Id));
        string valid = File.ReadAllText(folder.JournalPath);
        Assert.Contains("\"version\":2", valid);

        File.WriteAllText(folder.JournalPath, valid.Replace("\"version\":2", "\"version\":2,\"version\":2", StringComparison.Ordinal));
        TunnelHostException duplicate = Assert.Throws<TunnelHostException>(() => store.Read());
        Assert.Equal(TunnelHostErrorCode.JournalCorrupt, duplicate.Code);
        Assert.Contains("defined more than once", duplicate.Message);

        File.WriteAllText(folder.JournalPath, valid.Replace("tsubasa.tunnel-host.journal", "other.schema", StringComparison.Ordinal));
        TunnelHostException schema = Assert.Throws<TunnelHostException>(() => store.Read());
        Assert.Equal(TunnelHostErrorCode.JournalCorrupt, schema.Code);
        Assert.Contains("unsupported schema", schema.Message);

        File.WriteAllText(folder.JournalPath, valid.Replace("\"mtu\":1400", "\"mtu\":575", StringComparison.Ordinal));
        Assert.NotEqual(valid, File.ReadAllText(folder.JournalPath));
        TunnelHostException invalidRequest = Assert.Throws<TunnelHostException>(() => store.Read());
        Assert.Equal(TunnelHostErrorCode.JournalCorrupt, invalidRequest.Code);
        Assert.Contains("journal is invalid", invalidRequest.Message);

        File.WriteAllText(folder.JournalPath, string.Empty);
        TunnelHostException empty = Assert.Throws<TunnelHostException>(() => store.Read());
        Assert.Equal(TunnelHostErrorCode.JournalCorrupt, empty.Code);
        Assert.Contains("empty", empty.Message);
    }

    [Fact]
    public void Journal_write_rejects_mismatched_snapshot_or_invalid_request_without_replacing_existing_file()
    {
        using var folder = new TempFolder();
        var store = new TunnelJournalStore(folder.JournalPath);
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        TunnelHostOptions options = TestOptions.Create(platform, folder.JournalPath);
        TunnelJournal valid = TestOptions.CreateStaleJournal(options, platform.Id);
        store.Write(valid);
        string before = File.ReadAllText(folder.JournalPath);

        TunnelJournal wrongInterface = valid with
        {
            PlatformSnapshot = valid.PlatformSnapshot with { InterfaceName = "other0" },
        };
        Assert.Throws<ArgumentException>(() => store.Write(wrongInterface));
        Assert.Equal(before, File.ReadAllText(folder.JournalPath));

        TunnelJournal invalidMtu = valid with
        {
            Request = valid.Request with { Mtu = 575 },
        };
        Assert.ThrowsAny<ArgumentException>(() => store.Write(invalidMtu));
        Assert.Equal(before, File.ReadAllText(folder.JournalPath));
        Assert.Equal(new[] { store.FilePath }, Directory.GetFiles(folder.Root));
    }

    [Fact]
    public void Journal_lock_is_exclusive_and_can_be_reacquired_after_dispose()
    {
        using var folder = new TempFolder();
        var store = new TunnelJournalStore(folder.JournalPath);

        using (TunnelJournalLock held = store.AcquireLock())
        {
            Assert.True(File.Exists(store.LockPath));
            TunnelHostException locked = Assert.Throws<TunnelHostException>(() => store.AcquireLock());
            Assert.Equal(TunnelHostErrorCode.JournalLocked, locked.Code);
        }

        using (TunnelJournalLock reacquired = store.AcquireLock())
        {
            Assert.NotNull(reacquired);
        }
    }

    [Fact]
    public void Platform_factory_prefers_injected_platform_and_selects_current_os_without_starting_processes()
    {
        using var folder = new TempFolder();
        var runner = new FakeTunnelProcessRunner();
        var options = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary],
            RuleText = TestOptions.RejectAllRules,
            ProcessRunner = runner,
            JournalPath = folder.JournalPath,
        };
        options.Validate();

        if (OperatingSystem.IsWindows())
        {
            ITunnelPlatform created = TunnelPlatformFactory.Create(options);
            Assert.IsType<WindowsTunnelPlatform>(created);
            Assert.Equal(WindowsTunnelPlatform.PlatformName, created.Id);
        }
        else if (OperatingSystem.IsLinux())
        {
            ITunnelPlatform created = TunnelPlatformFactory.Create(options);
            Assert.IsType<LinuxTunnelPlatform>(created);
            Assert.Equal(LinuxTunnelPlatform.PlatformName, created.Id);
        }
        else if (OperatingSystem.IsMacOS())
        {
            ITunnelPlatform created = TunnelPlatformFactory.Create(options);
            Assert.IsType<MacOsTunnelPlatform>(created);
            Assert.Equal(MacOsTunnelPlatform.PlatformName, created.Id);
        }
        else
        {
            TunnelHostException unsupported = Assert.Throws<TunnelHostException>(() => TunnelPlatformFactory.Create(options));
            Assert.Equal(TunnelHostErrorCode.UnsupportedPlatform, unsupported.Code);
        }
        Assert.Empty(runner.Calls);

        var fake = new FakeTunnelPlatform(folder.JournalPath);
        var overridden = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary],
            RuleText = TestOptions.RejectAllRules,
            ProcessRunner = runner,
            Platform = fake,
            JournalPath = folder.JournalPath,
        };
        overridden.Validate();
        Assert.Same(fake, TunnelPlatformFactory.Create(overridden));
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public void Process_runner_validates_timeout_and_cancellation_before_starting_anything()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TunnelProcessRunner(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TunnelProcessRunner(TimeSpan.FromSeconds(-1)));
        var runner = new TunnelProcessRunner(TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.FromSeconds(2), runner.Timeout);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => runner.RunAsync("tsubasa-command-that-must-never-start", ["--version"], cts.Token).AsTask().GetAwaiter().GetResult());
    }

    [Fact]
    public void Journal_roundtrips_the_linux_dns_backend_and_treats_a_missing_field_as_resolvectl()
    {
        using var folder = new TempFolder();
        var store = new TunnelJournalStore(folder.JournalPath);
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        TunnelHostOptions options = TestOptions.Create(platform, folder.JournalPath);
        TunnelJournal baseline = TestOptions.CreateStaleJournal(options, platform.Id);
        Assert.Equal(LinuxDnsBackend.Resolvectl, baseline.Request.LinuxDnsBackend);

        store.Write(baseline);
        string resolvectlRaw = File.ReadAllText(store.FilePath);
        Assert.Contains("\"linuxDnsBackend\":0", resolvectlRaw);
        store.Write(baseline with { Request = baseline.Request with { LinuxDnsBackend = LinuxDnsBackend.ResolvConf } });
        string resolvConfRaw = File.ReadAllText(store.FilePath);
        Assert.Contains("\"linuxDnsBackend\":1", resolvConfRaw);
        TunnelJournal? roundtripped = store.Read();
        Assert.NotNull(roundtripped);
        Assert.Equal(LinuxDnsBackend.ResolvConf, roundtripped.Request.LinuxDnsBackend);
        Assert.Equal(baseline.Request.InterfaceName, roundtripped.Request.InterfaceName);
        Assert.Equal(baseline.Request.DnsServers.Select(static a => a.ToString()), roundtripped.Request.DnsServers.Select(static a => a.ToString()));

        File.WriteAllText(store.FilePath, resolvectlRaw.Replace(",\"linuxDnsBackend\":0", string.Empty, StringComparison.Ordinal));
        TunnelJournal? legacy = store.Read();
        Assert.NotNull(legacy);
        Assert.Equal(LinuxDnsBackend.Resolvectl, legacy.Request.LinuxDnsBackend);

        File.WriteAllText(store.FilePath, resolvectlRaw.Replace("\"linuxDnsBackend\":0", "\"linuxDnsBackend\":99", StringComparison.Ordinal));
        TunnelHostException corrupt = Assert.Throws<TunnelHostException>(() => store.Read());
        Assert.Equal(TunnelHostErrorCode.JournalCorrupt, corrupt.Code);
        Assert.Contains("journal is invalid", corrupt.Message);
    }
}
