using System.Net;
using System.Text;
using System.Text.Json;
using TsubasaSharp.Tun.Runtime;
using Xunit;

namespace TsubasaSharp.TunnelHost.Tests;

public sealed class LinuxResolvConfBackendTests
{
    private sealed class FakeResolvConfStore : ILinuxResolvConfStore
    {
        public LinuxResolvConfState Original { get; set; } = new()
        {
            Kind = LinuxResolvConfKinds.File,
            ContentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("nameserver 192.0.2.53\nsearch corp.example\n")),
            UnixFileMode = 420,
        };
        public int CaptureCalls { get; private set; }
        public int WriteCalls { get; private set; }
        public int RestoreCalls { get; private set; }
        public IPAddress[]? WrittenServers { get; private set; }
        public LinuxResolvConfState? RestoredState { get; private set; }
        public Exception? CaptureException { get; set; }
        public Exception? WriteException { get; set; }
        public Exception? RestoreException { get; set; }

        public LinuxResolvConfState Capture()
        {
            CaptureCalls++;
            if (CaptureException is not null) throw CaptureException;
            return Original;
        }

        public void WriteTunnelDns(IReadOnlyList<IPAddress> nameservers)
        {
            WriteCalls++;
            if (WriteException is not null) throw WriteException;
            WrittenServers = nameservers.ToArray();
        }

        public void Restore(LinuxResolvConfState original)
        {
            RestoreCalls++;
            if (RestoreException is not null) throw RestoreException;
            RestoredState = original;
        }
    }

    private sealed class IpOnlyFakeState
    {
        private const string Iface = "tsubasa0";
        private const string TunnelCidr = "10.111.222.1/30";
        private const string DnsBypass = "192.0.2.53";
        private const string RelayBypass = "203.0.113.10";
        private const string Gateway = "192.0.2.1";
        private const string UpstreamDev = "eth0";
        private const string DefaultRoutesJson = "[{\"dst\":\"default\",\"gateway\":\"198.51.100.1\",\"dev\":\"eth9\",\"metric\":200},{\"dst\":\"default\",\"gateway\":\"192.0.2.1\",\"dev\":\"eth0\",\"metric\":100}]";

        public readonly HashSet<string> HalfRoutes = new(StringComparer.Ordinal);
        public readonly HashSet<string> AppliedBypass = new(StringComparer.Ordinal);
        public readonly HashSet<string> CoveredBypass = new(StringComparer.Ordinal) { RelayBypass };
        public bool AddressAssigned;
        public bool InterfaceExists = true;
        public FakeTunnelProcessRunner Runner { get; } = new();

        public IpOnlyFakeState() => Runner.Handler = Handle;

        private string AddressesJson() => AddressAssigned
            ? "[{\"ifname\":\"tsubasa0\",\"addr_info\":[{\"family\":\"inet\",\"local\":\"10.111.222.1\",\"prefixlen\":30}]}]"
            : "[]";

        private string ExactRoutesJson(string prefix)
        {
            if (prefix is "0.0.0.0/1" or "128.0.0.0/1")
                return HalfRoutes.Contains(prefix) ? "[{\"dst\":\"" + prefix + "\",\"dev\":\"tsubasa0\"}]" : "[]";
            string address = prefix.EndsWith("/32", StringComparison.Ordinal) ? prefix[..^3] : prefix;
            if (AppliedBypass.Contains(address) || CoveredBypass.Contains(address))
                return "[{\"dst\":\"" + address + "\",\"dev\":\"eth0\",\"gateway\":\"192.0.2.1\"}]";
            return "[]";
        }

        private static TunnelProcessResult Unexpected(string fileName, IReadOnlyList<string> arguments) =>
            new(97, string.Empty, "unexpected command: " + fileName + " " + string.Join(" ", arguments));

        private TunnelProcessResult Handle(string fileName, IReadOnlyList<string> arguments)
        {
            if (fileName != LinuxTunnelPlatform.IpExecutable)
                return Unexpected(fileName, arguments);
            IReadOnlyList<string> a = arguments;
            if (a.SequenceEqual(["-j", "-4", "address", "show", "dev", Iface]))
                return FakeTunnelProcessRunner.Ok(AddressesJson());
            if (a.SequenceEqual(["-j", "-4", "route", "show", "dev", Iface, "table", "main"]))
                return FakeTunnelProcessRunner.Ok("[]");
            if (a.SequenceEqual(["-j", "-4", "route", "show", "default"]))
                return FakeTunnelProcessRunner.Ok(DefaultRoutesJson);
            if (a.Count == 6 && a[0] == "-j" && a[1] == "-4" && a[2] == "route" && a[3] == "show" && a[4] == "exact")
                return FakeTunnelProcessRunner.Ok(ExactRoutesJson(a[5]));
            if (a.SequenceEqual(["link", "set", "dev", Iface, "mtu", "1400"]))
                return FakeTunnelProcessRunner.Ok();
            if (a.SequenceEqual(["-4", "address", "add", TunnelCidr, "dev", Iface]))
            {
                AddressAssigned = true;
                return FakeTunnelProcessRunner.Ok();
            }
            if (a.SequenceEqual(["link", "set", "dev", Iface, "up"]))
                return FakeTunnelProcessRunner.Ok();
            if (a.Count == 6 && a[0] == "-4" && a[1] == "route" && a[2] == "add" && a[4] == "dev" && a[5] == Iface && a[3] is "0.0.0.0/1" or "128.0.0.0/1")
            {
                HalfRoutes.Add(a[3]);
                return FakeTunnelProcessRunner.Ok();
            }
            if (a.SequenceEqual(["-4", "route", "add", DnsBypass + "/32", "via", Gateway, "dev", UpstreamDev]))
            {
                AppliedBypass.Add(DnsBypass);
                return FakeTunnelProcessRunner.Ok();
            }
            if (a.Count == 6 && a[0] == "-4" && a[1] == "route" && a[2] == "del" && a[4] == "dev" && a[5] == Iface && a[3] is "0.0.0.0/1" or "128.0.0.0/1")
            {
                HalfRoutes.Remove(a[3]);
                return FakeTunnelProcessRunner.Ok();
            }
            if (a.SequenceEqual(["-4", "address", "del", TunnelCidr, "dev", Iface]))
            {
                AddressAssigned = false;
                return FakeTunnelProcessRunner.Ok();
            }
            if (a.SequenceEqual(["-4", "route", "del", DnsBypass + "/32", "via", Gateway, "dev", UpstreamDev]))
            {
                AppliedBypass.Remove(DnsBypass);
                return FakeTunnelProcessRunner.Ok();
            }
            if (a.SequenceEqual(["link", "set", "dev", Iface, "down"]))
                return FakeTunnelProcessRunner.Ok();
            return Unexpected(fileName, arguments);
        }
    }

    private static TunnelPlatformRequest ResolvConfRequest(IPAddress? sink = null) =>
        TestPlatformRequests.Create() with
        {
            LinuxDnsBackend = LinuxDnsBackend.ResolvConf,
            DnsServers = sink is null ? TestPlatformRequests.Create().DnsServers : [sink],
        };

    [Fact]
    public async Task Resolvconf_backend_capture_journals_original_state_and_skips_resolvectl()
    {
        var state = new IpOnlyFakeState();
        var store = new FakeResolvConfStore();
        var platform = new LinuxTunnelPlatform(state.Runner, _ => state.InterfaceExists, LinuxDnsBackend.ResolvConf, store);
        TunnelPlatformRequest request = ResolvConfRequest(IPAddress.Parse("10.111.222.2"));

        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);

        Assert.Equal(1, store.CaptureCalls);
        Assert.Equal(0, store.WriteCalls);
        Assert.Equal(0, store.RestoreCalls);
        Assert.DoesNotContain(state.Runner.Calls, call => call.FileName == LinuxTunnelPlatform.ResolvectlExecutable);
        LinuxPlatformState parsed = snapshot.OriginalState.Deserialize(TunnelHostJsonContext.Default.LinuxPlatformState)!;
        Assert.Equal(LinuxDnsBackend.ResolvConf, parsed.DnsBackend);
        Assert.Equal(store.Original, parsed.OriginalResolvConf);
        Assert.Equal("eth0", parsed.UpstreamInterface);
        Assert.Equal("192.0.2.1", parsed.UpstreamGateway);
        Assert.True(platform.SupportsSocketProtection);

        LinuxInterfaceSocketProtector protector = Assert.IsType<LinuxInterfaceSocketProtector>(
            platform.CreateSocketProtector(snapshot, request));
        Assert.Equal("eth0", protector.UpstreamInterface);
    }

    [Fact]
    public async Task Resolvconf_backend_apply_writes_the_os_sink_and_restore_runs_even_after_interface_loss()
    {
        var state = new IpOnlyFakeState();
        var store = new FakeResolvConfStore();
        var platform = new LinuxTunnelPlatform(state.Runner, _ => state.InterfaceExists, LinuxDnsBackend.ResolvConf, store);
        TunnelPlatformRequest request = ResolvConfRequest(IPAddress.Parse("10.111.222.2"));
        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);
        state.Runner.Calls.Clear();

        await platform.ApplyAsync(snapshot, request);

        Assert.Equal(1, store.WriteCalls);
        Assert.Equal(new[] { "10.111.222.2" }, store.WrittenServers!.Select(static address => address.ToString()).ToArray());
        Assert.Equal(0, store.RestoreCalls);
        Assert.True(state.AddressAssigned);
        Assert.Equal(2, state.HalfRoutes.Count);
        Assert.Contains("192.0.2.53", state.AppliedBypass);
        Assert.DoesNotContain(state.Runner.Calls, call => call.FileName == LinuxTunnelPlatform.ResolvectlExecutable);
        Assert.Contains(state.Runner.Calls, call => call.Render() == "ip -4 route add 0.0.0.0/1 dev tsubasa0");

        state.Runner.Calls.Clear();
        await platform.RestoreAsync(snapshot, request);

        Assert.Equal(1, store.RestoreCalls);
        Assert.Equal(store.Original, store.RestoredState);
        Assert.False(state.AddressAssigned);
        Assert.Empty(state.HalfRoutes);
        Assert.Empty(state.AppliedBypass);
        Assert.DoesNotContain(state.Runner.Calls, call => call.FileName == LinuxTunnelPlatform.ResolvectlExecutable);

        state.InterfaceExists = false;
        state.Runner.Calls.Clear();
        await platform.RestoreAsync(snapshot, request);
        Assert.Equal(2, store.RestoreCalls);
        Assert.Equal(store.Original, store.RestoredState);
        Assert.DoesNotContain(state.Runner.Calls, call => call.FileName == LinuxTunnelPlatform.ResolvectlExecutable);
        Assert.DoesNotContain(state.Runner.Calls, call => call.Arguments.Contains("set") || call.Arguments.Contains("del"));
    }

    [Fact]
    public async Task Resolvconf_backend_rejects_mismatched_backend_before_capture_apply_or_restore()
    {
        var state = new IpOnlyFakeState();
        var store = new FakeResolvConfStore();
        var platform = new LinuxTunnelPlatform(state.Runner, _ => state.InterfaceExists, LinuxDnsBackend.ResolvConf, store);
        TunnelPlatformRequest request = ResolvConfRequest();

        TunnelPlatformException captureMismatch = await Assert.ThrowsAsync<TunnelPlatformException>(
            () => platform.CaptureAsync(TestPlatformRequests.Create()).AsTask());
        Assert.Contains("request DNS backend does not match", captureMismatch.Message);
        Assert.Equal(0, store.CaptureCalls);
        Assert.Empty(state.Runner.Calls);

        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);
        state.Runner.Calls.Clear();
        TunnelPlatformException applyMismatch = await Assert.ThrowsAsync<TunnelPlatformException>(
            () => platform.ApplyAsync(snapshot, TestPlatformRequests.Create()).AsTask());
        Assert.Contains("request DNS backend does not match", applyMismatch.Message);
        Assert.Equal(0, store.WriteCalls);
        Assert.Empty(state.Runner.Calls);
        TunnelPlatformException restoreMismatch = await Assert.ThrowsAsync<TunnelPlatformException>(
            () => platform.RestoreAsync(snapshot, TestPlatformRequests.Create()).AsTask());
        Assert.Contains("request DNS backend does not match", restoreMismatch.Message);
        Assert.Equal(0, store.RestoreCalls);
        Assert.Empty(state.Runner.Calls);
        Assert.Throws<TunnelPlatformException>(() => platform.CreateSocketProtector(snapshot, TestPlatformRequests.Create()));

        var resolvectlPlatform = new LinuxTunnelPlatform(new FakeTunnelProcessRunner(), _ => true, LinuxDnsBackend.Resolvectl, store);
        TunnelPlatformException otherMismatch = await Assert.ThrowsAsync<TunnelPlatformException>(
            () => resolvectlPlatform.CaptureAsync(request).AsTask());
        Assert.Contains("request DNS backend does not match", otherMismatch.Message);
        Assert.Equal(1, store.CaptureCalls);
    }

    [Fact]
    public async Task Resolvconf_backend_wraps_store_failure_with_backend_context()
    {
        var state = new IpOnlyFakeState();
        var store = new FakeResolvConfStore { WriteException = new IOException("storage-denied-marker") };
        var platform = new LinuxTunnelPlatform(state.Runner, _ => state.InterfaceExists, LinuxDnsBackend.ResolvConf, store);
        TunnelPlatformRequest request = ResolvConfRequest();
        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);

        TunnelPlatformException error = await Assert.ThrowsAsync<TunnelPlatformException>(() => platform.ApplyAsync(snapshot, request).AsTask());
        Assert.Contains("apply failed: could not write /etc/resolv.conf", error.Message);
        Assert.Contains("storage-denied-marker", error.Message);
        Assert.IsType<IOException>(error.InnerException);

        store.RestoreException = new IOException("restore-denied-marker");
        TunnelPlatformException restoreError = await Assert.ThrowsAsync<TunnelPlatformException>(() => platform.RestoreAsync(snapshot, request).AsTask());
        Assert.Contains("restore failed: could not restore /etc/resolv.conf", restoreError.Message);
        Assert.IsType<IOException>(restoreError.InnerException);
    }

    [Fact]
    public void Public_linux_platform_constructor_rejects_resolvconf_only_outside_linux()
    {
        var runner = new FakeTunnelProcessRunner();
        _ = new LinuxTunnelPlatform(runner, _ => true);
        _ = new LinuxTunnelPlatform(runner, _ => true, LinuxDnsBackend.Resolvectl);
        if (OperatingSystem.IsLinux())
            _ = new LinuxTunnelPlatform(runner, _ => true, LinuxDnsBackend.ResolvConf);
        else
            Assert.Throws<PlatformNotSupportedException>(() => new LinuxTunnelPlatform(runner, _ => true, LinuxDnsBackend.ResolvConf));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LinuxTunnelPlatform(runner, _ => true, (LinuxDnsBackend)99));
    }

    [Fact]
    public void File_store_roundtrips_absent_and_regular_file_atomically_without_temp_leaks()
    {
        using var folder = new TempFolder();
        string path = Path.Combine(folder.Root, "resolv.conf");
        var store = new LinuxResolvConfFileStore(path);

        LinuxResolvConfState absent = store.Capture();
        Assert.Equal(LinuxResolvConfKinds.Absent, absent.Kind);
        Assert.Null(absent.ContentBase64);
        Assert.Null(absent.SymlinkTarget);
        Assert.Null(absent.UnixFileMode);

        store.WriteTunnelDns([IPAddress.Parse("10.111.222.2"), IPAddress.Parse("10.111.222.3")]);
        Assert.True(File.Exists(path));
        Assert.Equal(
            "# Generated by TsubasaSharp desktop TUN; restored on stop.\nnameserver 10.111.222.2\nnameserver 10.111.222.3\n",
            File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.Equal(new[] { path }, Directory.GetFiles(folder.Root));

        store.Restore(absent);
        Assert.False(File.Exists(path));
        store.Restore(absent);
        Assert.False(File.Exists(path));
        Assert.Empty(Directory.GetFiles(folder.Root));

        byte[] original = Encoding.UTF8.GetBytes("nameserver 192.0.2.53\nsearch corp.example\n");
        File.WriteAllBytes(path, original);
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        LinuxResolvConfState file = store.Capture();
        Assert.Equal(LinuxResolvConfKinds.File, file.Kind);
        Assert.Null(file.SymlinkTarget);
        Assert.Equal(Convert.ToBase64String(original), file.ContentBase64);
        if (OperatingSystem.IsLinux())
            Assert.Equal((int)(UnixFileMode.UserRead | UnixFileMode.UserWrite), file.UnixFileMode);

        store.WriteTunnelDns([IPAddress.Parse("10.111.222.2")]);
        Assert.NotEqual(original, File.ReadAllBytes(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(folder.Root));

        store.Restore(file);
        Assert.Equal(original, File.ReadAllBytes(path));
        if (OperatingSystem.IsLinux())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        store.Restore(file);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(folder.Root));
    }

    [Fact]
    public void File_store_rejects_invalid_nameservers_and_invalid_snapshot_states_without_touching_the_file()
    {
        using var folder = new TempFolder();
        string path = Path.Combine(folder.Root, "resolv.conf");
        File.WriteAllText(path, "nameserver 192.0.2.53\n");
        var store = new LinuxResolvConfFileStore(path);

        Assert.Throws<ArgumentException>(() => store.WriteTunnelDns([]));
        Assert.Throws<ArgumentException>(() => store.WriteTunnelDns([IPAddress.Parse("10.111.222.2"), null!]));
        Assert.Equal("nameserver 192.0.2.53\n", File.ReadAllText(path));

        Assert.Throws<ArgumentException>(() => LinuxResolvConfValidation.Validate(null));
        Assert.Throws<ArgumentException>(() => LinuxResolvConfValidation.Validate(new LinuxResolvConfState { Kind = "bogus" }));
        Assert.Throws<ArgumentException>(() => LinuxResolvConfValidation.Validate(new LinuxResolvConfState { Kind = LinuxResolvConfKinds.File, ContentBase64 = "not-base64" }));
        Assert.Throws<ArgumentException>(() => LinuxResolvConfValidation.Validate(new LinuxResolvConfState { Kind = LinuxResolvConfKinds.File }));
        Assert.Throws<ArgumentException>(() => LinuxResolvConfValidation.Validate(new LinuxResolvConfState { Kind = LinuxResolvConfKinds.File, ContentBase64 = "AA==", UnixFileMode = 4096 }));
        Assert.Throws<ArgumentException>(() => LinuxResolvConfValidation.Validate(new LinuxResolvConfState { Kind = LinuxResolvConfKinds.File, ContentBase64 = "AA==", SymlinkTarget = "x" }));
        Assert.Throws<ArgumentException>(() => LinuxResolvConfValidation.Validate(new LinuxResolvConfState { Kind = LinuxResolvConfKinds.Symlink }));
        Assert.Throws<ArgumentException>(() => LinuxResolvConfValidation.Validate(new LinuxResolvConfState { Kind = LinuxResolvConfKinds.Symlink, SymlinkTarget = "x", ContentBase64 = "AA==" }));
        Assert.Throws<ArgumentException>(() => LinuxResolvConfValidation.Validate(new LinuxResolvConfState { Kind = LinuxResolvConfKinds.Absent, SymlinkTarget = "x" }));
        Assert.Throws<ArgumentException>(() => LinuxResolvConfValidation.Validate(new LinuxResolvConfState { Kind = LinuxResolvConfKinds.File, ContentBase64 = Convert.ToBase64String(new byte[LinuxResolvConfValidation.MaximumFileBytes + 1]) }));
        Assert.Throws<ArgumentException>(() => store.Restore(new LinuxResolvConfState { Kind = "bogus" }));
        Assert.Equal("nameserver 192.0.2.53\n", File.ReadAllText(path));
    }

    [Fact]
    public void File_store_writes_ipv4_and_ipv6_nameservers_and_restores_the_original_file()
    {
        using var folder = new TempFolder();
        string path = Path.Combine(folder.Root, "resolv.conf");
        byte[] original = Encoding.UTF8.GetBytes("nameserver 192.0.2.53\n");
        File.WriteAllBytes(path, original);
        var store = new LinuxResolvConfFileStore(path);
        LinuxResolvConfState snapshot = store.Capture();

        store.WriteTunnelDns([IPAddress.Parse("10.111.222.2"), IPAddress.Parse("2001:db8::53")]);
        string written = File.ReadAllText(path);
        Assert.Contains("nameserver 10.111.222.2\n", written);
        Assert.Contains("nameserver 2001:db8::53\n", written);

        store.Restore(snapshot);
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void File_store_capture_and_restore_preserve_a_symlink_target_without_modifying_its_file()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var folder = new TempFolder();
        string targetPath = Path.Combine(folder.Root, "resolved.conf");
        string path = Path.Combine(folder.Root, "resolv.conf");
        const string targetContent = "nameserver 192.0.2.53\nsearch original.example\n";
        File.WriteAllText(targetPath, targetContent);
        File.CreateSymbolicLink(path, "resolved.conf");
        var store = new LinuxResolvConfFileStore(path);

        LinuxResolvConfState original = store.Capture();
        Assert.Equal(LinuxResolvConfKinds.Symlink, original.Kind);
        Assert.Equal("resolved.conf", original.SymlinkTarget);
        Assert.Null(original.ContentBase64);

        store.WriteTunnelDns([IPAddress.Parse("10.111.222.2")]);
        Assert.Null(new FileInfo(path).LinkTarget);
        Assert.Contains("nameserver 10.111.222.2", File.ReadAllText(path));
        Assert.Equal(targetContent, File.ReadAllText(targetPath));

        store.Restore(original);
        Assert.Equal("resolved.conf", new FileInfo(path).LinkTarget);
        Assert.Equal(targetContent, File.ReadAllText(path));
        Assert.Equal(targetContent, File.ReadAllText(targetPath));
        store.Restore(original);
        Assert.Equal("resolved.conf", new FileInfo(path).LinkTarget);
        Assert.Equal(targetContent, File.ReadAllText(targetPath));
        Assert.Equal(2, Directory.GetFileSystemEntries(folder.Root).Length);
    }
}
