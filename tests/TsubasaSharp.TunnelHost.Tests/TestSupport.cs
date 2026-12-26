using System.Net;
using System.Text.Json;
using TsubasaSharp.Client.Net;
using TsubasaSharp.Tun;
using TsubasaSharp.Tun.Runtime;

namespace TsubasaSharp.TunnelHost.Tests;

internal sealed class TempFolder : IDisposable
{
    public TempFolder()
    {
        Root = Path.Combine(Path.GetTempPath(), "tsubasa-tunnelhost-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }
    public string JournalPath => Path.Combine(Root, "journal.json");

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

internal sealed class TestTrace
{
    private readonly object _gate = new();
    private readonly List<string> _items = new();

    public void Add(string item)
    {
        lock (_gate)
            _items.Add(item);
    }

    public string[] ToArray()
    {
        lock (_gate)
            return _items.ToArray();
    }

    public int IndexOf(string item)
    {
        lock (_gate)
            return _items.IndexOf(item);
    }

    public int CountOf(string item)
    {
        lock (_gate)
            return _items.Count(i => i == item);
    }
}

internal static class TestWait
{
    public static async Task<TunnelHostSnapshot> ForStateAsync(TunnelHost host, TunnelHostState state, int timeoutMs = 5000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            TunnelHostSnapshot snapshot = host.GetSnapshot();
            if (snapshot.State == state)
                return snapshot;
            await Task.Delay(10).ConfigureAwait(false);
        }
        throw new TimeoutException($"Tunnel host did not reach {state}; current state is {host.GetSnapshot().State}.");
    }
}

internal static class TestOptions
{
    public static readonly IPAddress DnsPrimary = IPAddress.Parse("192.0.2.53");
    public static readonly IPAddress RelayAddress = IPAddress.Parse("203.0.113.10");
    public const string RejectAllRules = "RULE MATCH,REJECT";

    public static TunnelJournal CreateStaleJournal(TunnelHostOptions options, string platformId, string marker = "stale-original")
    {
        TunnelPlatformRequest request = options.CreatePlatformRequest();
        return new TunnelJournal
        {
            CreatedAtUtc = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
            Request = request,
            PlatformSnapshot = new TunnelPlatformSnapshot
            {
                PlatformId = platformId,
                InterfaceName = request.InterfaceName,
                OriginalState = JsonDocument.Parse("{\"marker\":\"" + marker + "\"}").RootElement.Clone(),
            },
        };
    }

    public static TunnelHostOptions Create(
        ITunnelPlatform platform,
        string journalPath,
        Func<TunDeviceOptions, ITunDevice>? deviceFactory = null,
        string ruleText = RejectAllRules,
        int logCapacity = TunnelHostOptions.DefaultLogCapacity)
    {
        return new TunnelHostOptions
        {
            InterfaceName = "tsubasa0",
            TunnelAddress = IPAddress.Parse("10.111.222.1"),
            PrefixLength = 30,
            Mtu = 1400,
            DnsServers = [DnsPrimary],
            RelayBypassAddresses = [RelayAddress],
            RuleText = ruleText,
            Platform = platform,
            DeviceFactory = deviceFactory ?? (static _ => new FakeTunDevice()),
            JournalPath = journalPath,
            LogCapacity = logCapacity,
        };
    }
}

internal sealed class FakeTunDevice : ITunDevice
{
    private readonly TestTrace? _trace;
    private readonly string _name;
    private readonly bool _exitImmediately;
    private int _disposeCount;

    public FakeTunDevice(TestTrace? trace = null, string name = "device", bool exitImmediately = false)
    {
        _trace = trace;
        _name = name;
        _exitImmediately = exitImmediately;
    }

    public TaskCompletionSource<bool> ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int DisposeCount => Volatile.Read(ref _disposeCount);
    public bool ThrowOnDispose { get; set; }
    public string? InterfaceName { get; init; }

    public async ValueTask<int> ReadPacketAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ReadStarted.TrySetResult(true);
        _trace?.Add(_name + ".read");
        if (_exitImmediately)
            return 0;
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException)
        {
            _trace?.Add(_name + ".readCancelled");
            throw;
        }
    }

    public ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCount);
        _trace?.Add(_name + ".dispose");
        return ThrowOnDispose ? ValueTask.FromException(new IOException("device close failed")) : ValueTask.CompletedTask;
    }
}

internal sealed class FakeTunnelPlatform : ITunnelPlatform
{
    private readonly object _gate = new();
    private readonly string? _journalPath;
    private readonly TestTrace? _trace;
    private readonly List<string> _calls = new();
    private readonly List<TunnelPlatformRequest> _restoreRequests = new();
    private int _captureCalls;
    private int _applyCalls;
    private int _restoreCalls;
    private int _restoreFailuresRemaining;
    private int _createSocketProtectorCalls;

    public FakeTunnelPlatform(string? journalPath = null, TestTrace? trace = null, string id = "fake-platform")
    {
        _journalPath = journalPath;
        _trace = trace;
        Id = id;
    }

    public string Id { get; set; }
    public string? SnapshotPlatformId { get; set; }
    public string? SnapshotInterfaceName { get; set; }
    public Exception? CaptureException { get; set; }
    public Exception? ApplyException { get; set; }
    public Exception? RestoreException { get; set; }
    public bool CaptureWaitsForCancellation { get; set; }
    public bool ApplyWaitsForCancellation { get; set; }
    public TaskCompletionSource<bool> CaptureEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<bool> ApplyEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool JournalExistedAtApply { get; private set; }
    public int CaptureFailuresRemaining { get; set; }
    public int ApplyFailuresRemaining { get; set; }
    public bool SupportsSocketProtection { get; set; }
    public Func<TunnelPlatformSnapshot, TunnelPlatformRequest, ISocketProtector?>? SocketProtectorFactory { get; set; }
    public Exception? SocketProtectorException { get; set; }
    public TunnelPlatformRequest? LastCaptureRequest { get; private set; }
    public int CreateSocketProtectorCalls => Volatile.Read(ref _createSocketProtectorCalls);

    public int RestoreFailuresRemaining
    {
        get
        {
            lock (_gate)
                return _restoreFailuresRemaining;
        }
        set
        {
            lock (_gate)
                _restoreFailuresRemaining = value;
        }
    }

    public int CaptureCalls => Volatile.Read(ref _captureCalls);
    public int ApplyCalls => Volatile.Read(ref _applyCalls);
    public int RestoreCalls => Volatile.Read(ref _restoreCalls);

    public string[] Calls
    {
        get
        {
            lock (_gate)
                return _calls.ToArray();
        }
    }

    public TunnelPlatformRequest[] RestoreRequests
    {
        get
        {
            lock (_gate)
                return _restoreRequests.ToArray();
        }
    }

    public ValueTask<TunnelPlatformSnapshot> CaptureAsync(TunnelPlatformRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _captureCalls++;
            _calls.Add("capture");
            _trace?.Add("platform.capture");
            LastCaptureRequest = request;
        }
        if (CaptureWaitsForCancellation)
            return CaptureCancelledAsync(cancellationToken);
        if (CaptureException is not null)
            throw CaptureException;
        if (CaptureFailuresRemaining > 0)
        {
            CaptureFailuresRemaining--;
            throw new InvalidOperationException("capture unavailable");
        }
        JsonElement original = JsonDocument.Parse("{\"marker\":\"captured-original\",\"interfaceName\":\"" + request.InterfaceName + "\"}").RootElement.Clone();
        return ValueTask.FromResult(new TunnelPlatformSnapshot
        {
            PlatformId = SnapshotPlatformId ?? Id,
            InterfaceName = SnapshotInterfaceName ?? request.InterfaceName,
            OriginalState = original,
        });
    }

    private async ValueTask<TunnelPlatformSnapshot> CaptureCancelledAsync(CancellationToken cancellationToken)
    {
        CaptureEntered.TrySetResult(true);
        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        throw new InvalidOperationException("unreachable");
    }

    public ValueTask ApplyAsync(TunnelPlatformSnapshot original, TunnelPlatformRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _applyCalls++;
            _calls.Add("apply");
            _trace?.Add("platform.apply");
            JournalExistedAtApply = _journalPath is not null && File.Exists(_journalPath);
        }
        if (ApplyWaitsForCancellation)
            return ApplyCancelledAsync(cancellationToken);
        if (ApplyException is not null)
            throw ApplyException;
        if (ApplyFailuresRemaining > 0)
        {
            ApplyFailuresRemaining--;
            throw new InvalidOperationException("apply unavailable");
        }
        return ValueTask.CompletedTask;
    }

    private async ValueTask ApplyCancelledAsync(CancellationToken cancellationToken)
    {
        ApplyEntered.TrySetResult(true);
        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask RestoreAsync(TunnelPlatformSnapshot original, TunnelPlatformRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _restoreCalls++;
            _calls.Add("restore");
            _restoreRequests.Add(request);
            _trace?.Add("platform.restore");
            if (_restoreFailuresRemaining > 0)
            {
                _restoreFailuresRemaining--;
                throw RestoreException ?? new IOException("restore unavailable");
            }
        }
        return ValueTask.CompletedTask;
    }

    public ISocketProtector? CreateSocketProtector(TunnelPlatformSnapshot original, TunnelPlatformRequest request)
    {
        Interlocked.Increment(ref _createSocketProtectorCalls);
        if (SocketProtectorException is not null)
            throw SocketProtectorException;
        return SocketProtectorFactory?.Invoke(original, request);
    }
}
