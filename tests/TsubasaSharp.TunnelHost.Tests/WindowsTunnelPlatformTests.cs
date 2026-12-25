using System.Net;
using System.Text;
using System.Text.Json;
using TsubasaSharp.Tun.Runtime;
using Xunit;

namespace TsubasaSharp.TunnelHost.Tests;

public sealed class WindowsTunnelPlatformTests
{
    private static readonly string CleanCaptureJson = string.Concat("""
        {
          "interfaceName":"tsubasa0",
          "interfaceIndex":17,
          "dhcp":"Enabled",
          "mtu":1500,
          "addresses":[],
          "interfaceRoutes":[],
          "dnsServers":[],
          "defaultRoutes":[
            {"gateway":"192.0.2.1","interfaceIndex":4,"interfaceAlias":"Ethernet","routeMetric":25,"interfaceMetric":35,"connectionState":"Connected"},
            {"gateway":"198.51.100.1","interfaceIndex":5,"interfaceAlias":"Other","routeMetric":1,"interfaceMetric":1,"connectionState":"Disconnected"}
          ],
          "coveredBypass":["203.0.113.10"]
        }
        """.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(static line => line.Trim()));

    private static string B64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    private static string DecodeScript(RecordedTunnelProcess call, string expectedExecutable = WindowsTunnelPlatform.DefaultPowerShellExecutable)
    {
        Assert.Equal(expectedExecutable, call.FileName);
        Assert.Equal(7, call.Arguments.Length);
        Assert.Equal(
            new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand" },
            call.Arguments.Take(6).ToArray());
        string script = Encoding.Unicode.GetString(Convert.FromBase64String(call.Arguments[6]));
        Assert.Equal(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)), call.Arguments[6]);
        return script;
    }

    [Fact]
    public async Task Capture_parses_clean_adapter_selects_connected_upstream_and_passes_data_as_base64_in_constant_script()
    {
        var runner = new FakeTunnelProcessRunner { Handler = (_, _) => FakeTunnelProcessRunner.Ok(CleanCaptureJson) };
        var platform = new WindowsTunnelPlatform(runner);
        TunnelPlatformRequest request = TestPlatformRequests.Create();

        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);

        Assert.Equal(WindowsTunnelPlatform.PlatformName, platform.Id);
        Assert.Equal(WindowsTunnelPlatform.PlatformName, snapshot.PlatformId);
        Assert.Equal("tsubasa0", snapshot.InterfaceName);
        JsonElement original = snapshot.OriginalState;
        Assert.Equal(17, original.GetProperty("interfaceIndex").GetInt32());
        Assert.Equal("Enabled", original.GetProperty("dhcp").GetString());
        Assert.Equal(1500, original.GetProperty("mtu").GetInt32());
        Assert.Equal("192.0.2.1", original.GetProperty("upstreamGateway").GetString());
        Assert.Equal(4, original.GetProperty("upstreamInterfaceIndex").GetInt32());
        Assert.Equal(2, original.GetProperty("defaultRoutes").GetArrayLength());
        Assert.Equal(0, original.GetProperty("addresses").GetArrayLength());
        Assert.Equal(0, original.GetProperty("interfaceRoutes").GetArrayLength());
        Assert.Equal(0, original.GetProperty("dnsServers").GetArrayLength());
        Assert.Equal(new[] { "192.0.2.53", "203.0.113.10" }, original.GetProperty("bypassAddresses").EnumerateArray().Select(static e => e.GetString()).ToArray());
        Assert.Equal(new[] { "203.0.113.10" }, original.GetProperty("coveredBypass").EnumerateArray().Select(static e => e.GetString()).ToArray());

        RecordedTunnelProcess call = Assert.Single(runner.Calls);
        string script = DecodeScript(call);
        Assert.Contains("Get-NetAdapter", script);
        Assert.Contains("ConvertTo-Json", script);
        Assert.Contains(B64("tsubasa0"), script);
        Assert.Contains(B64("[\"192.0.2.53\",\"203.0.113.10\"]"), script);
        Assert.DoesNotContain("tsubasa0", script);
        Assert.DoesNotContain("192.0.2.53", script);
        Assert.DoesNotContain("__NAME_B64__", script);
        Assert.DoesNotContain("__BYPASS_B64__", script);
    }

    [Fact]
    public async Task Capture_script_uses_real_Get_NetIPInterface_property_and_ignores_builtin_link_local_routes()
    {
        var runner = new FakeTunnelProcessRunner { Handler = (_, _) => FakeTunnelProcessRunner.Ok(CleanCaptureJson) };
        var platform = new WindowsTunnelPlatform(runner);
        await platform.CaptureAsync(TestPlatformRequests.Create());

        string script = DecodeScript(Assert.Single(runner.Calls));
        Assert.Contains("mtu = [int]$ipInterface.NlMtu", script);
        Assert.DoesNotContain("NlMtuBytes", script);
        Assert.Contains("$adapter = @()", script);
        Assert.Contains("AddSeconds(10)", script);
        Assert.Contains("224.0.0.0/4", script);
        Assert.Contains("255.255.255.255/32", script);
        Assert.Contains("[string]$entry.Protocol -eq 'Local'", script);
        Assert.True(script.IndexOf("$ifIndex = [int]$adapter[0].ifIndex", StringComparison.Ordinal) < script.IndexOf("$addresses = @(", StringComparison.Ordinal));
        Assert.DoesNotContain("// A newly", script);
        Assert.DoesNotContain("// Every Windows", script);
        Assert.Contains("function Decode-B64StringArray", script);
        Assert.DoesNotContain("| ConvertFrom-Json", script);
    }

    [Fact]
    public async Task Apply_and_restore_construct_distinct_powershell_scripts_with_only_uncovered_bypass_payloads()
    {
        var runner = new FakeTunnelProcessRunner();
        runner.Handler = (_, _) => FakeTunnelProcessRunner.Ok(CleanCaptureJson);
        var platform = new WindowsTunnelPlatform(runner, "custom-powershell.exe");
        TunnelPlatformRequest request = TestPlatformRequests.Create();
        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);
        string captureScript = DecodeScript(runner.Calls[0], "custom-powershell.exe");
        Assert.Equal("custom-powershell.exe", runner.Calls[0].FileName);
        runner.Calls.Clear();
        runner.Handler = (_, arguments) =>
        {
            string script = Encoding.Unicode.GetString(Convert.FromBase64String(arguments[6]));
            if (script.Contains("Remove-NetRoute", StringComparison.Ordinal))
                return FakeTunnelProcessRunner.Ok("\uFEFFwarning line\r\n{\"ok\":true,\"interfacePresent\":true}\r\n");
            return FakeTunnelProcessRunner.Ok("noise\r\n{\"ok\":true}\r\n");
        };

        await platform.ApplyAsync(snapshot, request);

        RecordedTunnelProcess applyCall = Assert.Single(runner.Calls);
        string applyScript = DecodeScript(applyCall, "custom-powershell.exe");
        Assert.Contains("$dns = Decode-B64StringArray '", applyScript);
        Assert.Contains("$addBypass = Decode-B64StringArray '", applyScript);
        Assert.Contains("$tunnelPrefix = '10.111.222.0/30'", applyScript);
        Assert.Contains("New-NetRoute -DestinationPrefix $tunnelPrefix", applyScript);
        Assert.DoesNotContain("| ConvertFrom-Json", applyScript);
        Assert.Equal("custom-powershell.exe", applyCall.FileName);
        Assert.NotEqual(captureScript, applyScript);
        string bypassOnlyJson = B64("[\"192.0.2.53\"]");
        Assert.Contains("$prefix = 30", applyScript);
        Assert.Contains("$mtu = 1400", applyScript);
        Assert.Contains("$expectedIndex = 17", applyScript);
        Assert.Contains("$upIndex = 4", applyScript);
        Assert.Contains(B64("tsubasa0"), applyScript);
        Assert.Contains(B64("10.111.222.1"), applyScript);
        Assert.Contains(bypassOnlyJson, applyScript);
        Assert.Contains("Set-NetIPInterface", applyScript);
        Assert.Contains("New-NetIPAddress", applyScript);
        Assert.Contains("Set-DnsClientServerAddress", applyScript);
        Assert.Contains("New-NetRoute", applyScript);
        Assert.Contains("0.0.0.0/1", applyScript);
        Assert.Contains("128.0.0.0/1", applyScript);
        Assert.DoesNotContain("tsubasa0", applyScript);
        Assert.DoesNotContain("192.0.2.53", applyScript);
        Assert.DoesNotContain("203.0.113.10", applyScript);
        Assert.DoesNotContain("__", applyScript);

        runner.Calls.Clear();
        await platform.RestoreAsync(snapshot, request);

        RecordedTunnelProcess restoreCall = Assert.Single(runner.Calls);
        string restoreScript = DecodeScript(restoreCall, "custom-powershell.exe");
        Assert.Contains("Remove-NetRoute", restoreScript);
        Assert.Contains("$removeBypass = Decode-B64StringArray '", restoreScript);
        Assert.Contains("$tunnelPrefix = '10.111.222.0/30'", restoreScript);
        Assert.Contains("@('0.0.0.0/1', '128.0.0.0/1', $tunnelPrefix)", restoreScript);
        Assert.DoesNotContain("| ConvertFrom-Json", restoreScript);
        Assert.Contains("ResetServerAddresses", restoreScript);
        Assert.Contains("$originalMtu = 1500", restoreScript);
        Assert.Contains("$prefix = 30", restoreScript);
        Assert.Contains("$dhcpOriginal", restoreScript);
        Assert.Contains(B64("Enabled"), restoreScript);
        Assert.Contains(B64("tsubasa0"), restoreScript);
        Assert.Contains(B64("10.111.222.1"), restoreScript);
        Assert.Contains(B64("192.0.2.1"), restoreScript);
        Assert.Contains(bypassOnlyJson, restoreScript);
        Assert.Contains("if ($dhcpOriginal -eq 'Enabled')", restoreScript);
        Assert.DoesNotContain("tsubasa0", restoreScript);
        Assert.DoesNotContain("203.0.113.10", restoreScript);
        Assert.DoesNotContain("__", restoreScript);
    }

    [Fact]
    public async Task Dirty_adapter_is_rejected_without_apply_and_unsafe_request_is_rejected_before_process_start()
    {
        string dirty = CleanCaptureJson.Replace("\"addresses\":[]", "\"addresses\":[{\"address\":\"10.0.0.9\",\"prefixLength\":24}]", StringComparison.Ordinal);
        var dirtyRunner = new FakeTunnelProcessRunner { Handler = (_, _) => FakeTunnelProcessRunner.Ok(dirty) };
        var dirtyPlatform = new WindowsTunnelPlatform(dirtyRunner);

        TunnelPlatformException error = await Assert.ThrowsAsync<TunnelPlatformException>(async () => await dirtyPlatform.CaptureAsync(TestPlatformRequests.Create()));
        Assert.Contains("already has IPv4 addresses", error.Message);
        Assert.Single(dirtyRunner.Calls);

        var runner = new FakeTunnelProcessRunner { Handler = (_, _) => FakeTunnelProcessRunner.Ok(CleanCaptureJson) };
        var platform = new WindowsTunnelPlatform(runner);
        await Assert.ThrowsAsync<ArgumentException>(async () => await platform.CaptureAsync(TestPlatformRequests.Create("t0'; Remove-Item x")));
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task Nonzero_exit_and_malformed_or_incomplete_capture_become_typed_platform_failures()
    {
        var runner = new FakeTunnelProcessRunner { Handler = (_, _) => FakeTunnelProcessRunner.Ok(CleanCaptureJson) };
        var platform = new WindowsTunnelPlatform(runner);
        TunnelPlatformRequest request = TestPlatformRequests.Create();
        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);
        runner.Calls.Clear();

        runner.Handler = (_, _) => new TunnelProcessResult(5, "{\"ok\":false}", "Access is denied\r\nsecond line");
        TunnelPlatformException applyError = await Assert.ThrowsAsync<TunnelPlatformException>(async () => await platform.ApplyAsync(snapshot, request));
        Assert.Equal(WindowsTunnelPlatform.PlatformName, applyError.PlatformId);
        Assert.Contains("apply failed", applyError.Message);
        Assert.Contains("exited with code 5", applyError.Message);
        Assert.Contains("Access is denied", applyError.Message);
        Assert.Contains("second line", applyError.Message);
        Assert.DoesNotContain("\n", applyError.Message);
        Assert.DoesNotContain("\r", applyError.Message);
        Assert.Single(runner.Calls);
        Assert.Contains("New-NetIPAddress", DecodeScript(runner.Calls[0]));

        var malformedRunner = new FakeTunnelProcessRunner { Handler = (_, _) => FakeTunnelProcessRunner.Ok("not json at all") };
        var malformedPlatform = new WindowsTunnelPlatform(malformedRunner);
        TunnelPlatformException malformed = await Assert.ThrowsAsync<TunnelPlatformException>(async () => await malformedPlatform.CaptureAsync(request));
        Assert.Contains("returned no JSON object", malformed.Message);

        string missingDefaults = CleanCaptureJson.Replace("\"defaultRoutes\":[", "\"defaultRoutesX\":[", StringComparison.Ordinal);
        var incompleteRunner = new FakeTunnelProcessRunner { Handler = (_, _) => FakeTunnelProcessRunner.Ok(missingDefaults) };
        TunnelPlatformException incomplete = await Assert.ThrowsAsync<TunnelPlatformException>(async () => await new WindowsTunnelPlatform(incompleteRunner).CaptureAsync(request));
        Assert.Contains("missing defaultRoutes", incomplete.Message);
    }

    [Fact]
    public async Task Cancellation_before_capture_prevents_any_process_start()
    {
        var runner = new FakeTunnelProcessRunner { Handler = (_, _) => FakeTunnelProcessRunner.Ok(CleanCaptureJson) };
        var platform = new WindowsTunnelPlatform(runner);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await platform.CaptureAsync(TestPlatformRequests.Create(), cts.Token));
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task Capture_records_connected_upstream_local_addresses_and_builds_a_protector_from_the_snapshot()
    {
        const string withAddresses = "\"connectionState\":\"Connected\"}";
        string captureJson = CleanCaptureJson.Replace(
            withAddresses,
            "\"connectionState\":\"Connected\",\"localIPv4Addresses\":[\"192.0.2.20\",\"192.0.2.21\"],\"localIPv6Addresses\":[\"2001:db8::20\"]}",
            StringComparison.Ordinal);
        Assert.NotEqual(CleanCaptureJson, captureJson);
        var runner = new FakeTunnelProcessRunner { Handler = (_, _) => FakeTunnelProcessRunner.Ok(captureJson) };
        var platform = new WindowsTunnelPlatform(runner);
        TunnelPlatformRequest request = TestPlatformRequests.Create();

        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);

        JsonElement original = snapshot.OriginalState;
        Assert.Equal(
            new[] { "192.0.2.20", "192.0.2.21" },
            original.GetProperty("upstreamLocalIPv4Addresses").EnumerateArray().Select(static e => e.GetString()).ToArray());
        Assert.Equal(
            new[] { "2001:db8::20" },
            original.GetProperty("upstreamLocalIPv6Addresses").EnumerateArray().Select(static e => e.GetString()).ToArray());
        JsonElement route = original.GetProperty("defaultRoutes")[0];
        Assert.Equal("192.0.2.20", route.GetProperty("localIPv4Addresses")[0].GetString());
        Assert.Equal("2001:db8::20", route.GetProperty("localIPv6Addresses")[0].GetString());
        string script = DecodeScript(Assert.Single(runner.Calls));
        Assert.Contains("Get-NetIPAddress", script);
        Assert.Contains("Preferred", script);

        Assert.True(platform.SupportsSocketProtection);
        WindowsUpstreamSocketProtector protector = Assert.IsType<WindowsUpstreamSocketProtector>(platform.CreateSocketProtector(snapshot, request));
        Assert.Equal(4, protector.UpstreamInterfaceIndex);
        Assert.Equal(IPAddress.Parse("192.0.2.20"), protector.LocalIPv4Address);
        Assert.Equal(IPAddress.Parse("2001:db8::20"), protector.LocalIPv6Address);
        Assert.Single(runner.Calls);
    }

    [Fact]
    public async Task Snapshot_without_local_addresses_or_with_no_usable_ipv4_returns_no_protector()
    {
        var runner = new FakeTunnelProcessRunner { Handler = (_, _) => FakeTunnelProcessRunner.Ok(CleanCaptureJson) };
        var platform = new WindowsTunnelPlatform(runner);
        TunnelPlatformRequest request = TestPlatformRequests.Create();

        TunnelPlatformSnapshot legacyShape = await platform.CaptureAsync(request);

        Assert.False(legacyShape.OriginalState.TryGetProperty("upstreamLocalIPv4Addresses", out _));
        Assert.False(legacyShape.OriginalState.TryGetProperty("upstreamLocalIPv6Addresses", out _));
        Assert.True(platform.SupportsSocketProtection);
        Assert.Null(platform.CreateSocketProtector(legacyShape, request));
        Assert.Single(runner.Calls);

        const string connected = "\"connectionState\":\"Connected\"}";
        string noUsableIpv4 = CleanCaptureJson.Replace(
            connected,
            "\"connectionState\":\"Connected\",\"localIPv4Addresses\":[\"127.0.0.1\"]}",
            StringComparison.Ordinal);
        runner.Handler = (_, _) => FakeTunnelProcessRunner.Ok(noUsableIpv4);
        TunnelPlatformSnapshot unusable = await platform.CaptureAsync(request);
        Assert.Null(platform.CreateSocketProtector(unusable, request));
    }

    [Fact]
    public async Task Capture_rejects_malformed_local_addresses_and_linux_resolvconf_backend()
    {
        const string connected = "\"connectionState\":\"Connected\"}";
        string malformed = CleanCaptureJson.Replace(
            connected,
            "\"connectionState\":\"Connected\",\"localIPv4Addresses\":[\"not-an-address\"]}",
            StringComparison.Ordinal);
        var malformedRunner = new FakeTunnelProcessRunner { Handler = (_, _) => FakeTunnelProcessRunner.Ok(malformed) };
        TunnelPlatformException malformedError = await Assert.ThrowsAsync<TunnelPlatformException>(async () =>
            await new WindowsTunnelPlatform(malformedRunner).CaptureAsync(TestPlatformRequests.Create()));
        Assert.Contains("invalid", malformedError.Message, StringComparison.OrdinalIgnoreCase);

        var runner = new FakeTunnelProcessRunner { Handler = (_, _) => FakeTunnelProcessRunner.Ok(CleanCaptureJson) };
        var platform = new WindowsTunnelPlatform(runner);
        TunnelPlatformRequest resolvectl = TestPlatformRequests.Create();
        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(resolvectl);
        runner.Calls.Clear();
        TunnelPlatformRequest resolvConf = resolvectl with { LinuxDnsBackend = LinuxDnsBackend.ResolvConf };

        TunnelPlatformException captureError = await Assert.ThrowsAsync<TunnelPlatformException>(async () => await platform.CaptureAsync(resolvConf));
        Assert.Contains("resolv.conf DNS backend cannot be used on Windows", captureError.Message);
        TunnelPlatformException protectError = Assert.Throws<TunnelPlatformException>(() => platform.CreateSocketProtector(snapshot, resolvConf));
        Assert.Contains("resolv.conf DNS backend cannot be used on Windows", protectError.Message);
        TunnelPlatformException applyError = await Assert.ThrowsAsync<TunnelPlatformException>(async () => await platform.ApplyAsync(snapshot, resolvConf));
        Assert.Contains("resolv.conf DNS backend cannot be used on Windows", applyError.Message);
        TunnelPlatformException restoreError = await Assert.ThrowsAsync<TunnelPlatformException>(async () => await platform.RestoreAsync(snapshot, resolvConf));
        Assert.Contains("resolv.conf DNS backend cannot be used on Windows", restoreError.Message);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task Ipv6_capture_reads_dual_stack_state_ignores_disconnected_route_and_builds_protector()
    {
        var runner = new FakeTunnelProcessRunner { Handler = (_, _) => FakeTunnelProcessRunner.Ok(CaptureJsonWithIpv6()) };
        var platform = new WindowsTunnelPlatform(runner);
        TunnelPlatformRequest request = TestPlatformRequests.CreateIpv6();

        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);

        JsonElement original = snapshot.OriginalState;
        Assert.Equal("Disabled", original.GetProperty("ipv6Dhcp").GetString());
        Assert.Equal(1460, original.GetProperty("ipv6Mtu").GetInt32());
        Assert.Equal(0, original.GetProperty("ipv6Addresses").GetArrayLength());
        Assert.Equal(0, original.GetProperty("ipv6InterfaceRoutes").GetArrayLength());
        Assert.Equal(0, original.GetProperty("ipv6DnsServers").GetArrayLength());
        Assert.Equal(2, original.GetProperty("ipv6DefaultRoutes").GetArrayLength());
        Assert.Equal("fe80::1", original.GetProperty("ipv6UpstreamGateway").GetString());
        Assert.Equal(6, original.GetProperty("ipv6UpstreamInterfaceIndex").GetInt32());
        Assert.Equal(new[] { "192.0.2.20" }, original.GetProperty("upstreamLocalIPv4Addresses").EnumerateArray().Select(static e => e.GetString()).ToArray());
        Assert.Equal(new[] { "2001:db8:20::20" }, original.GetProperty("upstreamLocalIPv6Addresses").EnumerateArray().Select(static e => e.GetString()).ToArray());
        Assert.Equal(new[] { "203.0.113.10", "2001:db8::53" }, original.GetProperty("coveredBypass").EnumerateArray().Select(static e => e.GetString()).ToArray());
        Assert.Equal(new[] { "192.0.2.53", "203.0.113.10", "2001:db8::53", "2001:db8:1::10" }, original.GetProperty("bypassAddresses").EnumerateArray().Select(static e => e.GetString()).ToArray());

        string script = DecodeScript(Assert.Single(runner.Calls));
        Assert.Contains("$enableIpv6 = $true", script);
        Assert.Contains("Get-NetIPAddress -InterfaceIndex $ifIndex -AddressFamily IPv6", script);
        Assert.Contains("Get-NetRoute -DestinationPrefix '::/0' -AddressFamily IPv6", script);
        Assert.Contains(B64("""["192.0.2.53","203.0.113.10","2001:db8::53","2001:db8:1::10"]"""), script);
        Assert.DoesNotContain("__", script);

        Assert.True(platform.SupportsSocketProtection);
        WindowsUpstreamSocketProtector protector = Assert.IsType<WindowsUpstreamSocketProtector>(platform.CreateSocketProtector(snapshot, request));
        Assert.Equal(4, protector.UpstreamInterfaceIndex);
        Assert.Equal(IPAddress.Parse("192.0.2.20"), protector.LocalIPv4Address);
        Assert.Equal(6, protector.UpstreamIPv6InterfaceIndex);
        Assert.Equal(IPAddress.Parse("2001:db8:6::10"), protector.LocalIPv6Address);
        Assert.Single(runner.Calls);
    }

    [Fact]
    public async Task Ipv6_apply_and_restore_use_v6_prefix_gateway_index_half_routes_and_only_uncovered_bypass()
    {
        var runner = new FakeTunnelProcessRunner { Handler = (_, _) => FakeTunnelProcessRunner.Ok(CaptureJsonWithIpv6()) };
        var platform = new WindowsTunnelPlatform(runner);
        TunnelPlatformRequest request = TestPlatformRequests.CreateIpv6();
        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);
        string captureScript = DecodeScript(Assert.Single(runner.Calls));
        runner.Calls.Clear();
        runner.Handler = (_, arguments) =>
        {
            string script = Encoding.Unicode.GetString(Convert.FromBase64String(arguments[6]));
            if (script.Contains("Remove-NetRoute", StringComparison.Ordinal))
                return FakeTunnelProcessRunner.Ok("""{"ok":true,"interfacePresent":true}""");
            return FakeTunnelProcessRunner.Ok("""{"ok":true}""");
        };

        await platform.ApplyAsync(snapshot, request);

        string apply = DecodeScript(Assert.Single(runner.Calls));
        string bypass6 = B64("""["2001:db8:1::10"]""");
        Assert.NotEqual(captureScript, apply);
        Assert.Contains("$enableIpv6 = $true", apply);
        Assert.Contains("$address6 = Decode-B64 '" + B64("fd00:111:222::1") + "'", apply);
        Assert.Contains("$prefix6 = 126", apply);
        Assert.Contains("$tunnelPrefix6 = 'fd00:111:222::/126'", apply);
        Assert.Contains("$gateway6 = Decode-B64 '" + B64("fe80::1") + "'", apply);
        Assert.Contains("$upIndex6 = 6", apply);
        Assert.Contains("$addBypass6 = Decode-B64StringArray '" + bypass6 + "'", apply);
        Assert.Contains("New-NetRoute -DestinationPrefix $tunnelPrefix6", apply);
        Assert.Contains("'::/1'", apply);
        Assert.Contains("'8000::/1'", apply);
        Assert.Contains("AddressFamily IPv6", apply);
        Assert.DoesNotContain("__", apply);
        Assert.DoesNotContain("fd00:111:222::1", apply);
        Assert.DoesNotContain("2001:db8:1::10", apply);
        Assert.DoesNotContain("fe80::1", apply);

        runner.Calls.Clear();
        await platform.RestoreAsync(snapshot, request);

        string restore = DecodeScript(Assert.Single(runner.Calls));
        Assert.Contains("$enableIpv6 = $true", restore);
        Assert.Contains("$address6 = Decode-B64 '" + B64("fd00:111:222::1") + "'", restore);
        Assert.Contains("$prefix6 = 126", restore);
        Assert.Contains("$tunnelPrefix6 = 'fd00:111:222::/126'", restore);
        Assert.Contains("$gateway6 = Decode-B64 '" + B64("fe80::1") + "'", restore);
        Assert.Contains("$removeBypass6 = Decode-B64StringArray '" + bypass6 + "'", restore);
        Assert.Contains("$dhcp6Original = Decode-B64 '" + B64("Disabled") + "'", restore);
        Assert.Contains("$originalMtu6 = 1460", restore);
        Assert.Contains("'::/1'", restore);
        Assert.Contains("'8000::/1'", restore);
        Assert.Contains("AddressFamily IPv6 -Dhcp Disabled", restore);
        Assert.Contains("AddressFamily IPv6 -NlMtuBytes $originalMtu6", restore);
        Assert.DoesNotContain("__", restore);
        Assert.DoesNotContain("fd00:111:222::1", restore);
        Assert.DoesNotContain("2001:db8:1::10", restore);
        Assert.DoesNotContain("fe80::1", restore);
    }

    [Fact]
    public async Task Ipv6_capture_rejects_dirty_adapter_and_missing_or_dirty_routes()
    {
        string dirty = CaptureJsonWithIpv6().Replace(
            """ipv6Addresses":[]""",
            """ipv6Addresses":[{"address":"fd00:111:222::1","prefixLength":126}]""",
            StringComparison.Ordinal);
        var dirtyRunner = new FakeTunnelProcessRunner { Handler = (_, _) => FakeTunnelProcessRunner.Ok(dirty) };
        TunnelPlatformException addressesError = await Assert.ThrowsAsync<TunnelPlatformException>(async () =>
            await new WindowsTunnelPlatform(dirtyRunner).CaptureAsync(TestPlatformRequests.CreateIpv6()));
        Assert.Contains("already has IPv6 addresses", addressesError.Message);

        string dirtyRoutes = CaptureJsonWithIpv6().Replace(
            """ipv6InterfaceRoutes":[]""",
            """ipv6InterfaceRoutes":["2001:db8::/64"]""",
            StringComparison.Ordinal);
        var routesRunner = new FakeTunnelProcessRunner { Handler = (_, _) => FakeTunnelProcessRunner.Ok(dirtyRoutes) };
        TunnelPlatformException routesError = await Assert.ThrowsAsync<TunnelPlatformException>(async () =>
            await new WindowsTunnelPlatform(routesRunner).CaptureAsync(TestPlatformRequests.CreateIpv6()));
        Assert.Contains("already has active IPv6 routes", routesError.Message);

        string missing = CaptureJsonWithIpv6().Replace(
            """ipv6DefaultRoutes":[ """.TrimEnd(),
            """ipv6DefaultRoutesX":[ """.TrimEnd(),
            StringComparison.Ordinal);
        var missingRunner = new FakeTunnelProcessRunner { Handler = (_, _) => FakeTunnelProcessRunner.Ok(missing) };
        TunnelPlatformException missingError = await Assert.ThrowsAsync<TunnelPlatformException>(async () =>
            await new WindowsTunnelPlatform(missingRunner).CaptureAsync(TestPlatformRequests.CreateIpv6()));
        Assert.Contains("missing ipv6DefaultRoutes", missingError.Message);
    }

    private static string CaptureJsonWithIpv6()
    {
        string withLocal = CleanCaptureJson.Replace(
            "\"connectionState\":\"Connected\"}",
            "\"connectionState\":\"Connected\",\"localIPv4Addresses\":[\"192.0.2.20\"],\"localIPv6Addresses\":[\"2001:db8:20::20\"]}",
            StringComparison.Ordinal);
        Assert.NotEqual(CleanCaptureJson, withLocal);
        const string ipv6 = "\"ipv6Dhcp\":\"Disabled\",\"ipv6Mtu\":1460,\"ipv6Addresses\":[],\"ipv6InterfaceRoutes\":[],\"ipv6DnsServers\":[],\"ipv6DefaultRoutes\":[{\"gateway\":\"fe80::1\",\"interfaceIndex\":6,\"interfaceAlias\":\"Ethernet6\",\"routeMetric\":5,\"interfaceMetric\":15,\"connectionState\":\"Connected\",\"localIPv4Addresses\":[],\"localIPv6Addresses\":[\"2001:db8:6::10\"]},{\"gateway\":\"fe80::2\",\"interfaceIndex\":7,\"interfaceAlias\":\"Other6\",\"routeMetric\":1,\"interfaceMetric\":1,\"connectionState\":\"Disconnected\",\"localIPv4Addresses\":[],\"localIPv6Addresses\":[]}],";
        string withIpv6 = withLocal.Replace(
            "\"coveredBypass\":[\"203.0.113.10\"]",
            ipv6 + "\"coveredBypass\":[\"203.0.113.10\",\"2001:db8::53\"]",
            StringComparison.Ordinal);
        Assert.NotEqual(withLocal, withIpv6);
        return withIpv6;
    }
}
