using System.Diagnostics;

namespace TsubasaSharp.Client.Core.Tests;

internal static class ClientSessionTestKit
{
    internal static readonly TimeSpan DefaultReadyTimeout = TimeSpan.FromSeconds(5);
    internal const string DefaultProviderPassword = "unit-test-provider-password";

    internal static ClientProfile MakeProfile(string name = "unit-profile") => ClientProfile.Basic with
    {
        Name = name,
        ServerHost = "127.0.0.1",
        ServerPort = 443,
        PasswordEnvironmentVariable = "TSUBASA_TEST_PASSWORD",
    };

    internal static ClientSessionOptions MakeOptions(
        FakeEngineHost host,
        TempTestDirectory temp,
        string cliPath,
        TimeSpan? readyTimeout = null,
        int logCapacity = ClientSessionOptions.DefaultLogCapacity,
        int maxLogLength = ClientSessionOptions.DefaultMaxLogMessageLength,
        Func<ClientProfile, string?>? passwordProvider = null,
        int connectionCapacity = ClientSessionOptions.DefaultConnectionCapacity,
        Func<ClientProxyProtocol>? proxyProtocolProvider = null) => CreateOptions(
            host,
            temp,
            cliPath,
            readyTimeout,
            logCapacity,
            maxLogLength,
            passwordProvider ?? (static _ => DefaultProviderPassword),
            connectionCapacity,
            proxyProtocolProvider);

    internal static ClientSessionOptions MakeOptionsWithEnvironmentPassword(
        FakeEngineHost host,
        TempTestDirectory temp,
        string cliPath,
        TimeSpan? readyTimeout = null) => CreateOptions(
            host,
            temp,
            cliPath,
            readyTimeout,
            ClientSessionOptions.DefaultLogCapacity,
            ClientSessionOptions.DefaultMaxLogMessageLength,
            null,
            ClientSessionOptions.DefaultConnectionCapacity);

    private static ClientSessionOptions CreateOptions(
        FakeEngineHost host,
        TempTestDirectory temp,
        string cliPath,
        TimeSpan? readyTimeout,
        int logCapacity,
        int maxLogLength,
        Func<ClientProfile, string?>? passwordProvider,
        int connectionCapacity,
        Func<ClientProxyProtocol>? proxyProtocolProvider = null) => new()
        {
            EngineHost = host,
            CliPath = cliPath,
            TempDirectoryRoot = SessionsRoot(temp),
            ReadyTimeout = readyTimeout ?? DefaultReadyTimeout,
            // Real-time controller tests exercise explicit engine events, not the wall-clock health monitor.
            // Keep its background warning/revision bump out of their assertions when CI pauses for seconds;
            // the health timeout itself is covered deterministically with ManualTimeProvider in coordinator tests.
            HealthTimeout = TimeSpan.FromDays(1),
            StopTimeout = TimeSpan.FromMilliseconds(600),
            LogCapacity = logCapacity,
            MaxLogMessageLength = maxLogLength,
            PasswordProvider = passwordProvider,
            ProxyProtocolProvider = proxyProtocolProvider,
            ConnectionCapacity = connectionCapacity,
        };

    internal static string SessionsRoot(TempTestDirectory temp) => Path.Combine(temp.Root, "session temp folder");

    internal static async Task WaitUntilAsync(Func<bool> condition, string? because = null, int timeoutMs = 5000)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(
                stopwatch.ElapsedMilliseconds <= timeoutMs,
                because ?? "Timed out waiting for the client session condition.");
            await Task.Delay(10);
        }
    }
}
