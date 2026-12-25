using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace TsubasaSharp.Client.Core.Tests;

internal sealed class TempTestDirectory : IDisposable
{
    internal TempTestDirectory()
    {
        Root = Path.Combine(Path.GetTempPath(), "tsubasa client core tests " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    internal string Root { get; }

    internal string CreateDirectory(string relativePath)
    {
        string path = Path.Combine(Root, relativePath);
        Directory.CreateDirectory(path);
        return path;
    }

    internal string CreateFile(string relativePath)
    {
        string path = Path.Combine(Root, relativePath);
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, string.Empty);
        return path;
    }

    internal string CreateFakeCli() =>
        CreateFile(Path.Combine("fake cli", OperatingSystem.IsWindows() ? "tsubasa-sharp.exe" : "tsubasa-sharp"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

internal sealed class FakeEngineProcess : IClientEngineProcess
{
    private readonly Channel<string> _stdout = Channel.CreateUnbounded<string>();
    private readonly Channel<string> _stderr = Channel.CreateUnbounded<string>();
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopCalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _stopCalls;
    private int _disposeCalls;
    private long _lastStopGraceTicks = -1;

    public bool HasExited => _exited.Task.IsCompleted;

    public int? ExitCode => _exited.Task.IsCompletedSuccessfully ? _exited.Task.Result : null;

    public int StopCallCount => Volatile.Read(ref _stopCalls);

    public int DisposeCallCount => Volatile.Read(ref _disposeCalls);

    public bool IsDisposed { get; private set; }

    public TimeSpan LastStopGracePeriod => TimeSpan.FromTicks(Interlocked.Read(ref _lastStopGraceTicks));

    public Task StopCalled => _stopCalled.Task;

    public Task<int> WaitForExitAsync(CancellationToken cancellationToken = default) =>
        _exited.Task.WaitAsync(cancellationToken);

    public async IAsyncEnumerable<string> ReadStandardOutputLinesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (string line in _stdout.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return line;
        }
    }

    public async IAsyncEnumerable<string> ReadStandardErrorLinesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (string line in _stderr.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return line;
        }
    }

    public Task StopAsync(TimeSpan gracePeriod, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _stopCalls);
        Interlocked.Exchange(ref _lastStopGraceTicks, gracePeriod.Ticks);
        _stopCalled.TrySetResult();
        Exit(0);
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCalls);
        IsDisposed = true;
        if (!HasExited)
        {
            Exit(0);
        }

        return ValueTask.CompletedTask;
    }

    internal void EmitStdout(string line) => _stdout.Writer.TryWrite(line);

    internal void EmitReady(string listen = "127.0.0.1:41234") =>
        EmitStdout($$"""{"v":1,"event":"ready","command":"socks5","listen":"{{listen}}","server":"127.0.0.1:443"}""");

    internal void EmitStats(long active = 0, long total = 0, long up = 0, long down = 0, long timestampMs = 0) =>
        EmitStdout($$"""{"v":1,"event":"stats","timestampMs":{{timestampMs}},"activeConnections":{{active}},"totalConnections":{{total}},"bytesUp":{{up}},"bytesDown":{{down}}}""");

    internal void EmitHealth(bool reachable) =>
        EmitStdout(reachable
            ? """{"v":1,"event":"health","peerReachable":true}"""
            : """{"v":1,"event":"health","peerReachable":false}""");

    internal void EmitStderr(string line) => _stderr.Writer.TryWrite(line);

    internal void Exit(int exitCode)
    {
        if (_exited.TrySetResult(exitCode))
        {
            _stdout.Writer.TryComplete();
            _stderr.Writer.TryComplete();
        }
    }
}

internal sealed class FakeEngineHost : IClientEngineHost
{
    private readonly object _gate = new();
    private readonly List<ClientEngineStartInfo> _requests = new();
    private readonly Channel<FakeEngineProcess> _processes = Channel.CreateUnbounded<FakeEngineProcess>();

    internal Func<ClientEngineStartInfo, CancellationToken, Task<IClientEngineProcess>>? StartHandler { get; set; }

    internal IReadOnlyList<ClientEngineStartInfo> Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToArray();
            }
        }
    }

    public Task<IClientEngineProcess> StartAsync(ClientEngineStartInfo startInfo, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _requests.Add(startInfo);
        }

        if (StartHandler is { } handler)
        {
            return handler(startInfo, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var process = new FakeEngineProcess();
        _processes.Writer.TryWrite(process);
        return Task.FromResult<IClientEngineProcess>(process);
    }

    internal async Task<FakeEngineProcess> NextProcessAsync(int timeoutMs = 5000)
    {
        using var timeout = new CancellationTokenSource(timeoutMs);
        try
        {
            return await _processes.Reader.ReadAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("The fake engine host did not start a process in time.");
        }
    }
}
