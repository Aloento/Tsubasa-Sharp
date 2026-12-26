using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using TsubasaSharp.Carrier;
using TsubasaSharp.Cli;
using TsubasaSharp.Client.Core;
using TsubasaSharp.SystemProxy;
using TsubasaSharp.Socks5;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliSocks5SystemProxySessionTests
{
    private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task RunSocks5Async_SystemProxy_AppliesBoundEndpointBeforeReady_AndRestoresOnShutdown()
    {
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk("system-proxy-session-value-01");
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, relayCts.Token));
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();
        var store = new SystemProxyLedgerStore(dir.DirectoryPath);
        using var proxyCts = new CancellationTokenSource();
        var capture = new ControlEventCaptureStream();
        Task<int> proxyTask = Task.Run(() => StreamRelayRuntime.RunSocks5Async(
            new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, relayPort), psk,
            proxyCts.Token, obfs: null, control: true, controlStream: capture, carrier: CarrierSelectionMode.Auto,
            systemProxy: true, systemProxyDataDirectory: dir.DirectoryPath,
            systemProxyFactory: () => new SystemProxyManager(backend, store)));
        try
        {
            await WaitUntilAsync(
                () => ParseControlEvents(capture.Text).Any(root => EventName(root) == "ready"),
                EventTimeout, () => "no ready event on the injected control stream: " + capture.Text);
            List<JsonElement> initial = ParseControlEvents(capture.Text);
            Assert.Equal("ready", EventName(initial[0]));
            Assert.Equal("stats", EventName(initial[1]));
            IPEndPoint listenEndPoint = IPEndPoint.Parse(initial[0].GetProperty("listen").GetString()!);
            var expectedEndpoint = new SystemProxyEndpoint("127.0.0.1", listenEndPoint.Port);

            // The OS proxy is already applied when the ready event is emitted.
            Assert.Equal(1, backend.ApplyCount);
            Assert.Equal(expectedEndpoint, backend.LastAppliedEndpoint);
            Assert.True(store.Exists);
            Assert.Equal(FakeSystemProxyBackend.AppliedSettings(expectedEndpoint), backend.Settings);

            proxyCts.Cancel();
            Assert.Equal(0, await proxyTask.WaitAsync(ExitTimeout));
            Assert.Equal(1, backend.RestoreCount);
            Assert.Equal(FakeSystemProxyBackend.InitialSettings, backend.Settings);
            Assert.False(store.Exists);
            List<JsonElement> events = ParseControlEvents(capture.Text);
            Assert.Equal("stopped", EventName(events[^1]));
        }
        finally
        {
            proxyCts.Cancel();
            await WaitQuietlyAsync(proxyTask);
            relayCts.Cancel();
            await WaitQuietlyAsync(relayTask);
        }
    }

    [Fact]
    public async Task RunSocks5Async_SystemProxyApplyFailure_FailsTheSession_WithoutReadyOrLedger()
    {
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk("system-proxy-session-value-02");
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, relayCts.Token));
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend { FailOnApply = true };
        var store = new SystemProxyLedgerStore(dir.DirectoryPath);
        using var proxyCts = new CancellationTokenSource();
        var capture = new ControlEventCaptureStream();
        Task<int> proxyTask = Task.Run(() => StreamRelayRuntime.RunSocks5Async(
            new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, relayPort), psk,
            proxyCts.Token, obfs: null, control: true, controlStream: capture, carrier: CarrierSelectionMode.Auto,
            systemProxy: true, systemProxyDataDirectory: dir.DirectoryPath,
            systemProxyFactory: () => new SystemProxyManager(backend, store)));
        try
        {
            CliOperationException error = await Assert.ThrowsAsync<CliOperationException>(
                () => proxyTask.WaitAsync(EventTimeout));
            Assert.Equal("E_SYSTEM_PROXY_FAILED", error.Code);
            Assert.Contains("applyFailed", error.Message);
            Assert.Contains("fake apply failure", error.Message);
            Assert.Equal(1, backend.ApplyCount);
            Assert.Equal(FakeSystemProxyBackend.InitialSettings, backend.Settings);
            Assert.False(store.Exists);
            Assert.DoesNotContain("\"event\":\"ready\"", capture.Text);
        }
        finally
        {
            proxyCts.Cancel();
            await WaitQuietlyAsync(proxyTask);
            relayCts.Cancel();
            await WaitQuietlyAsync(relayTask);
        }
    }

    [Fact]
    public async Task RunSocks5Async_SystemProxyRestoreFailure_ReturnsNonZero_AndKeepsLedgerForRecover()
    {
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk("system-proxy-session-value-03");
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, relayCts.Token));
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();
        var store = new SystemProxyLedgerStore(dir.DirectoryPath);
        using var proxyCts = new CancellationTokenSource();
        var capture = new ControlEventCaptureStream();
        Task<int> proxyTask = Task.Run(() => StreamRelayRuntime.RunSocks5Async(
            new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, relayPort), psk,
            proxyCts.Token, obfs: null, control: true, controlStream: capture, carrier: CarrierSelectionMode.Auto,
            systemProxy: true, systemProxyDataDirectory: dir.DirectoryPath,
            systemProxyFactory: () => new SystemProxyManager(backend, store)));
        try
        {
            await WaitUntilAsync(
                () => ParseControlEvents(capture.Text).Any(root => EventName(root) == "ready"),
                EventTimeout, () => "no ready event on the injected control stream: " + capture.Text);
            IPEndPoint listenEndPoint = IPEndPoint.Parse(ParseControlEvents(capture.Text)[0].GetProperty("listen").GetString()!);
            var expectedEndpoint = new SystemProxyEndpoint("127.0.0.1", listenEndPoint.Port);

            backend.FailOnRestore = true;
            proxyCts.Cancel();
            Assert.Equal(1, await proxyTask.WaitAsync(ExitTimeout));
            Assert.True(store.Exists);
            Assert.Equal(FakeSystemProxyBackend.AppliedSettings(expectedEndpoint), backend.Settings);
            List<JsonElement> events = ParseControlEvents(capture.Text);
            Assert.Equal("stopped", EventName(events[^1]));
            Assert.True(backend.RestoreCount >= 1);

            // The kept ledger lets a later CLI invocation restore the original settings.
            backend.FailOnRestore = false;
            SystemProxyCliRun recovered = await SystemProxyCliTestHost.RunAsync(backend, dir.DirectoryPath, "recover", "--json");
            Assert.Equal(0, recovered.ExitCode);
            Assert.Equal("restored", recovered.Json().GetProperty("outcome").GetString());
            Assert.False(store.Exists);
            Assert.Equal(FakeSystemProxyBackend.InitialSettings, backend.Settings);
        }
        finally
        {
            proxyCts.Cancel();
            await WaitQuietlyAsync(proxyTask);
            relayCts.Cancel();
            await WaitQuietlyAsync(relayTask);
        }
    }

    [Fact]
    public async Task RunSocks5Async_SystemProxy_RecoversLeftoverAppliedLedger_BeforeApplyingBoundEndpoint()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();
        var store = new SystemProxyLedgerStore(dir.DirectoryPath);
        var leftoverEndpoint = SystemProxyEndpoint.Loopback(1111);
        var priorManager = new SystemProxyManager(backend, store);
        await priorManager.EnableAsync(leftoverEndpoint, CancellationToken.None);
        Assert.True(store.Exists);
        Assert.Equal(FakeSystemProxyBackend.AppliedSettings(leftoverEndpoint), backend.Settings);

        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk("system-proxy-session-value-04");
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, relayCts.Token));
        using var proxyCts = new CancellationTokenSource();
        var capture = new ControlEventCaptureStream();
        Task<int> proxyTask = Task.Run(() => StreamRelayRuntime.RunSocks5Async(
            new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, relayPort), psk,
            proxyCts.Token, obfs: null, control: true, controlStream: capture, carrier: CarrierSelectionMode.Auto,
            systemProxy: true, systemProxyDataDirectory: dir.DirectoryPath,
            systemProxyFactory: () => new SystemProxyManager(backend, store)));
        try
        {
            await WaitUntilAsync(
                () => ParseControlEvents(capture.Text).Any(root => EventName(root) == "ready"),
                EventTimeout, () => "no ready event on the injected control stream: " + capture.Text);
            IPEndPoint listenEndPoint = IPEndPoint.Parse(ParseControlEvents(capture.Text)[0].GetProperty("listen").GetString()!);
            var expectedEndpoint = new SystemProxyEndpoint("127.0.0.1", listenEndPoint.Port);

            // The leftover proxy is restored before the session's own endpoint is applied.
            Assert.Equal(1, backend.RestoreCount);
            Assert.Equal(2, backend.ApplyCount);
            Assert.Equal(expectedEndpoint, backend.LastAppliedEndpoint);
            Assert.NotEqual(leftoverEndpoint, backend.LastAppliedEndpoint);
            Assert.Equal(FakeSystemProxyBackend.AppliedSettings(expectedEndpoint), backend.Settings);

            proxyCts.Cancel();
            Assert.Equal(0, await proxyTask.WaitAsync(ExitTimeout));
            Assert.Equal(2, backend.RestoreCount);
            Assert.Equal(FakeSystemProxyBackend.InitialSettings, backend.Settings);
            Assert.False(store.Exists);
        }
        finally
        {
            proxyCts.Cancel();
            await WaitQuietlyAsync(proxyTask);
            relayCts.Cancel();
            await WaitQuietlyAsync(relayTask);
        }
    }

    [Fact]
    public async Task RunSocks5Async_WithoutSystemProxy_LeavesBackendUntouched()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk("system-proxy-session-value-05");
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, relayCts.Token));
        using var proxyCts = new CancellationTokenSource();
        Task<int> proxyTask = Task.Run(() => StreamRelayRuntime.RunSocks5Async(
            new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, relayPort), psk,
            proxyCts.Token, obfs: null, control: false, controlStream: null, carrier: CarrierSelectionMode.Auto,
            systemProxy: false, systemProxyDataDirectory: null,
            systemProxyFactory: () => new SystemProxyManager(backend, new SystemProxyLedgerStore(dir.DirectoryPath))));
        try
        {
            await Task.Delay(400);
            Assert.False(proxyTask.IsCompleted);
            Assert.Equal(0, backend.ApplyCount + backend.CaptureCount + backend.CompareCount + backend.RestoreCount);
            Assert.Equal(FakeSystemProxyBackend.InitialSettings, backend.Settings);
            Assert.False(new SystemProxyLedgerStore(dir.DirectoryPath).Exists);
            proxyCts.Cancel();
            Assert.Equal(0, await proxyTask.WaitAsync(ExitTimeout));
            Assert.Equal(0, backend.ApplyCount + backend.CaptureCount + backend.CompareCount + backend.RestoreCount);
        }
        finally
        {
            proxyCts.Cancel();
            await WaitQuietlyAsync(proxyTask);
            relayCts.Cancel();
            await WaitQuietlyAsync(relayTask);
        }
    }

    [Fact]
    public async Task RunSocks5Async_HttpOnlyWithHttpRoleBackend_AppliesAndRestoresSystemProxy()
    {
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk("http-role-system-value-02");
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, relayCts.Token));
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();
        var store = new SystemProxyLedgerStore(dir.DirectoryPath);
        using var proxyCts = new CancellationTokenSource();
        var capture = new ControlEventCaptureStream();
        Task<int> proxyTask = Task.Run(() => StreamRelayRuntime.RunSocks5Async(
            new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, relayPort), psk,
            proxyCts.Token, obfs: null, control: true, controlStream: capture,
            systemProxy: true, systemProxyDataDirectory: dir.DirectoryPath,
            systemProxyFactory: () => new SystemProxyManager(backend, store),
            protocol: ProxyProtocolMode.HttpOnly, commandName: "http"));
        try
        {
            await WaitUntilAsync(
                () => ParseControlEvents(capture.Text).Any(root => EventName(root) == "ready"),
                EventTimeout, () => "no ready event on the injected control stream: " + capture.Text);
            List<JsonElement> events = ParseControlEvents(capture.Text);
            Assert.Equal("http", events[0].GetProperty("command").GetString());
            IPEndPoint listenEndPoint = IPEndPoint.Parse(events[0].GetProperty("listen").GetString()!);
            Assert.Equal(1, backend.ApplyCount);
            Assert.Equal(new SystemProxyEndpoint("127.0.0.1", listenEndPoint.Port), backend.LastAppliedEndpoint);
            proxyCts.Cancel();
            Assert.Equal(0, await proxyTask.WaitAsync(ExitTimeout));
            Assert.Equal(1, backend.RestoreCount);
            Assert.Equal(FakeSystemProxyBackend.InitialSettings, backend.Settings);
            Assert.False(store.Exists);
        }
        finally
        {
            proxyCts.Cancel();
            await WaitQuietlyAsync(proxyTask);
            relayCts.Cancel();
            await WaitQuietlyAsync(relayTask);
        }
    }

    [Fact]
    public async Task RunSocks5Async_HttpOnlyWithCombinedRoleBackend_RejectsBeforeApply()
    {
        using var timeout = new CancellationTokenSource(EventTimeout);
        using var dir = new SystemProxyTempDir();
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk("http-combined-role-value");
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, relayCts.Token));
        var backend = new FakeSystemProxyBackend { RolesOverride = SystemProxyRole.All };
        var store = new SystemProxyLedgerStore(dir.DirectoryPath);
        Assert.True(backend.SupportedRoles.HasFlag(SystemProxyRole.Socks));
        using (var probeManager = new SystemProxyManager(backend, store))
            Assert.True(probeManager.SupportedRoles.HasFlag(SystemProxyRole.Socks));
        try
        {
            CliOperationException error = await Assert.ThrowsAsync<CliOperationException>(() =>
                StreamRelayRuntime.RunSocks5Async(
                    new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, relayPort), psk,
                    timeout.Token, obfs: null, control: false, controlStream: null, systemProxy: true,
                    systemProxyDataDirectory: dir.DirectoryPath,
                    systemProxyFactory: () => new SystemProxyManager(backend, store),
                    protocol: ProxyProtocolMode.HttpOnly, commandName: "http"));
            Assert.Contains("--protocol mixed", error.Message);
            Assert.Equal(0, backend.ApplyCount + backend.CaptureCount + backend.RestoreCount);
            Assert.False(store.Exists);
        }
        finally
        {
            relayCts.Cancel();
            await WaitQuietlyAsync(relayTask);
        }
    }

    private static List<JsonElement> ParseControlEvents(string text)
    {
        var events = new List<JsonElement>();
        foreach (string line in text.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            using JsonDocument document = JsonDocument.Parse(trimmed);
            events.Add(document.RootElement.Clone());
        }
        return events;
    }

    private static string EventName(JsonElement element)
        => element.TryGetProperty("event", out JsonElement value) ? value.GetString() ?? string.Empty : string.Empty;

    private static int GetFreeUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private static async Task WaitQuietlyAsync(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
        catch (Exception) { }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, Func<string> describe)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed >= timeout) throw new TimeoutException(describe());
            await Task.Delay(20).ConfigureAwait(false);
        }
    }
}
