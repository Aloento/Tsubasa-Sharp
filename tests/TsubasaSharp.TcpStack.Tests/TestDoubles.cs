using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using TsubasaSharp.Client.Net;
using TsubasaSharp.TcpStack;
using VpnHood.Net.Packets;
using VpnHood.Net.TcpStack.Abstractions;

namespace TsubasaSharp.TcpStack.Tests;

internal static class TestTimeout
{
    public static readonly TimeSpan Value = TimeSpan.FromSeconds(5);

    public static async Task WithTimeout(this Task task, string? what = null)
    {
        try
        {
            await task.WaitAsync(Value).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("Timed out waiting for " + (what ?? "an operation") + ".");
        }
    }

    public static async Task<T> WithTimeout<T>(this Task<T> task, string? what = null)
    {
        try
        {
            return await task.WaitAsync(Value).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("Timed out waiting for " + (what ?? "an operation") + ".");
        }
    }

    public static async Task UntilAsync(Func<bool> condition, string what)
    {
        DateTime deadline = DateTime.UtcNow + Value;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("Timed out waiting for " + what + ".");
            }

            await Task.Delay(5).ConfigureAwait(false);
        }
    }
}

internal sealed class FakeLog
{
    private readonly object _gate = new();
    private readonly List<string> _entries = [];

    public void Add(string entry)
    {
        lock (_gate)
        {
            _entries.Add(entry);
        }
    }

    public string[] Snapshot()
    {
        lock (_gate)
        {
            return [.. _entries];
        }
    }
}

internal static class TestEndpoints
{
    public static readonly IPEndPoint Destination = new(IPAddress.Parse("203.0.113.10"), 443);
    public static readonly IPEndPoint Source = new(IPAddress.Parse("10.0.0.2"), 50000);
}

internal static class TestPackets
{
    public static readonly IpAddress ClientAddress = IpAddress.Parse("10.0.0.2");
    public static readonly IpAddress ServerAddress = IpAddress.Parse("203.0.113.10");

    public static byte[] Tcp(
        TcpFlags flags = TcpFlags.Ack,
        uint sequence = 1,
        uint acknowledgment = 0,
        byte[]? payload = null,
        int sourcePort = 40000,
        int destinationPort = 443)
        => IpPacketWriter.BuildTcp(
            IpVersion.IPv4,
            ClientAddress,
            sourcePort,
            ServerAddress,
            destinationPort,
            sequence,
            acknowledgment,
            flags,
            payload: payload ?? []);

    public static byte[] Udp(byte[]? payload = null, int sourcePort = 40000, int destinationPort = 443)
        => IpPacketWriter.BuildUdp(
            IpVersion.IPv4,
            ClientAddress,
            sourcePort,
            ServerAddress,
            destinationPort,
            payload ?? [1, 2, 3, 4]);

    public static TcpPacketInfo TcpInfo(byte[] raw)
    {
        ParsedIpPacket ip = IpPacketCodec.Parse(raw);
        ParsedTcpSegment tcp = TcpCodec.Parse(raw, ip);
        return new TcpPacketInfo(raw, ip, tcp);
    }

    public static IpPacket OwnedPacket(byte[] raw) => PacketBuilder.Parse(raw);
}

internal sealed class DelegateHandler : ITcpConnectionHandler
{
    private readonly Func<TcpFlowContext, CancellationToken, ValueTask<Stream>> _handler;

    public DelegateHandler(Func<TcpFlowContext, CancellationToken, ValueTask<Stream>> handler)
    {
        _handler = handler;
    }

    public ValueTask<Stream> HandleAsync(TcpFlowContext context, CancellationToken cancellationToken)
        => _handler(context, cancellationToken);
}

internal sealed class RecordingSink : ITcpPacketSink
{
    private readonly Channel<byte[]> _packets = Channel.CreateUnbounded<byte[]>();
    private readonly object _gate = new();
    private readonly List<byte[]> _written = [];
    private int _writeCalls;
    private int _disposed;
    private int _disposeCalls;
    private int _activeWrites;
    private int _maxConcurrentWrites;

    public Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? OnWrite { get; set; }

    public int WriteCalls => Volatile.Read(ref _writeCalls);
    public int MaxConcurrentWrites => Volatile.Read(ref _maxConcurrentWrites);
    public bool Disposed => Volatile.Read(ref _disposed) != 0;
    public int DisposeCalls => Volatile.Read(ref _disposeCalls);

    public byte[][] Written
    {
        get
        {
            lock (_gate)
            {
                return [.. _written];
            }
        }
    }

    public async ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        int active = Interlocked.Increment(ref _activeWrites);
        int observed;
        while (active > (observed = Volatile.Read(ref _maxConcurrentWrites)))
        {
            if (Interlocked.CompareExchange(ref _maxConcurrentWrites, active, observed) == observed)
            {
                break;
            }
        }

        try
        {
            Interlocked.Increment(ref _writeCalls);
            if (OnWrite is not null)
            {
                await OnWrite(packet, cancellationToken).ConfigureAwait(false);
            }

            byte[] copy = packet.ToArray();
            lock (_gate)
            {
                _written.Add(copy);
            }

            _packets.Writer.TryWrite(copy);
        }
        finally
        {
            Interlocked.Decrement(ref _activeWrites);
        }
    }

    public async Task<byte[]> ReadPacketAsync()
    {
        Task<byte[]> read = _packets.Reader.ReadAsync().AsTask();
        return await read.WithTimeout("a sink write").ConfigureAwait(false);
    }

    public bool TryReadPacket(out byte[]? packet) => _packets.Reader.TryRead(out packet);

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCalls);
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _packets.Writer.TryComplete();
        }

        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeTcpListener : ITcpListener
{
    private readonly Channel<ITcpClient> _clients = Channel.CreateUnbounded<ITcpClient>();
    private readonly TaskCompletionSource _accepting = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly FakeLog _log;
    private int _acceptAllCalls;
    private int _acceptCalls;
    private int _stopCalls;
    private int _disposeCalls;

    public FakeTcpListener(FakeLog log)
    {
        _log = log;
    }

    public Task Accepting => _accepting.Task;
    public Task Exited => _exited.Task;
    public int AcceptAllCalls => Volatile.Read(ref _acceptAllCalls);
    public int AcceptCalls => Volatile.Read(ref _acceptCalls);
    public int StopCalls => Volatile.Read(ref _stopCalls);
    public int DisposeCalls => Volatile.Read(ref _disposeCalls);

    public IAsyncEnumerable<ITcpClient> AcceptAllAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _acceptAllCalls);
        return AcceptAllCoreAsync(cancellationToken);
    }

    private async IAsyncEnumerable<ITcpClient> AcceptAllCoreAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        _accepting.TrySetResult();
        try
        {
            await foreach (ITcpClient client in _clients.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return client;
            }
        }
        finally
        {
            _exited.TrySetResult();
        }
    }

    public async ValueTask<ITcpClient> AcceptAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _acceptCalls);
        return await _clients.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Enqueue(ITcpClient client)
    {
        if (!_clients.Writer.TryWrite(client))
        {
            throw new InvalidOperationException("The fake listener's accept channel is closed.");
        }
    }

    public void Stop()
    {
        Interlocked.Increment(ref _stopCalls);
        _log.Add("listener.stop");
        _clients.Writer.TryComplete();
    }

    public void Dispose()
    {
        Interlocked.Increment(ref _disposeCalls);
        _log.Add("listener.dispose");
        _clients.Writer.TryComplete();
    }
}

internal sealed class FakeTcpStack : ITcpStack
{
    private readonly object _gate = new();
    private readonly List<byte[]> _received = [];
    private readonly FakeLog _log;
    private IpPacket? _lastPacket;
    private int _processIncomingCalls;
    private int _listenAnyCalls;
    private int _dropAllConnectionsCalls;
    private int _disposeCalls;

    public FakeTcpStack(FakeLog? log = null)
    {
        _log = log ?? new FakeLog();
        Listener = new FakeTcpListener(_log);
    }

    public FakeTcpListener Listener { get; }
    public Action<IpPacket>? OnPacketSend { get; set; }
    public Action<IpPacket>? OnProcessIncoming { get; set; }

    public int ProcessIncomingCalls => Volatile.Read(ref _processIncomingCalls);
    public int ListenAnyCalls => Volatile.Read(ref _listenAnyCalls);
    public int DropAllConnectionsCalls => Volatile.Read(ref _dropAllConnectionsCalls);
    public int DisposeCalls => Volatile.Read(ref _disposeCalls);

    public byte[][] Received
    {
        get
        {
            lock (_gate)
            {
                return _received.ConvertAll(static packet => packet.ToArray()).ToArray();
            }
        }
    }

    public void ProcessIncoming(IpPacket packet)
    {
        Interlocked.Increment(ref _processIncomingCalls);
        byte[] copy = packet.Buffer.ToArray();
        lock (_gate)
        {
            _received.Add(copy);
        }

        Volatile.Write(ref _lastPacket, packet);
        OnProcessIncoming?.Invoke(packet);
    }

    public int ReadLastPacketLength() => Volatile.Read(ref _lastPacket)!.Buffer.Length;

    public ITcpListener ListenAny()
    {
        Interlocked.Increment(ref _listenAnyCalls);
        return Listener;
    }

    public ITcpListener Listen(IPEndPoint endPoint) => throw new NotSupportedException("The adapter must use ListenAny.");

    public void Emit(byte[] rawPacket)
    {
        Action<IpPacket>? callback = OnPacketSend;
        IpPacket packet = PacketBuilder.Parse(rawPacket);
        if (callback is null)
        {
            packet.Dispose();
            return;
        }

        callback(packet);
    }

    public void DropAllConnections()
    {
        Interlocked.Increment(ref _dropAllConnectionsCalls);
        _log.Add("stack.drop");
    }

    public void Dispose()
    {
        Interlocked.Increment(ref _disposeCalls);
        _log.Add("stack.dispose");
    }

}

internal sealed class FakeTcpClient : ITcpClient
{
    private readonly Stream _stream;
    private readonly FakeLog? _log;
    private readonly string _name;
    private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposeAsyncCalls;
    private int _disposeCalls;
    private int _isDisposed;

    public FakeTcpClient(Stream stream, IPEndPoint destination, IPEndPoint source, FakeLog? log = null, string name = "flow-client")
    {
        _stream = stream;
        _log = log;
        _name = name;
        LocalEndPoint = destination;
        RemoteEndPoint = source;
    }

    public IPEndPoint LocalEndPoint { get; }
    public IPEndPoint RemoteEndPoint { get; }
    public Stream Stream => _stream;
    public int DisposeAsyncCalls => Volatile.Read(ref _disposeAsyncCalls);
    public int DisposeCalls => Volatile.Read(ref _disposeCalls);
    public bool IsDisposed => Volatile.Read(ref _isDisposed) != 0;
    public Task Disposed => _disposed.Task;

    public async ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeAsyncCalls);
        try
        {
            if (_stream is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                _stream.Dispose();
            }
        }
        finally
        {
            MarkDisposed();
        }
    }

    public void Dispose()
    {
        Interlocked.Increment(ref _disposeCalls);
        try
        {
            _stream.Dispose();
        }
        finally
        {
            MarkDisposed();
        }
    }

    private void MarkDisposed()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) == 0)
        {
            _log?.Add(_name + ".dispose");
            _disposed.TrySetResult();
        }
    }
}

internal sealed class AdapterHarness : IAsyncDisposable
{
    private AdapterHarness(ITcpConnectionHandler handler, RecordingSink? sink, VpnHoodTcpTerminatorOptions? options)
    {
        Log = new FakeLog();
        Stack = new FakeTcpStack(Log);
        Sink = sink;
        Terminator = new VpnHoodTcpTerminator(handler, Stack, sink, options);
    }

    public FakeLog Log { get; }
    public FakeTcpStack Stack { get; }
    public RecordingSink? Sink { get; }
    public VpnHoodTcpTerminator Terminator { get; }
    public FakeTcpListener Listener => Stack.Listener;

    public static async Task<AdapterHarness> StartAsync(
        ITcpConnectionHandler handler,
        RecordingSink? sink = null,
        VpnHoodTcpTerminatorOptions? options = null)
    {
        AdapterHarness harness = new(handler, sink, options);
        await harness.Listener.Accepting.WithTimeout("the accept loop to start").ConfigureAwait(false);
        return harness;
    }

    public ValueTask DisposeAsync() => Terminator.DisposeAsync();
}

internal sealed class DuplexStreamPair
{
    private DuplexStreamPair(PipeDuplexStream a, PipeDuplexStream b)
    {
        A = a;
        B = b;
    }

    public PipeDuplexStream A { get; }
    public PipeDuplexStream B { get; }

    public static DuplexStreamPair Create()
    {
        Pipe first = new();
        Pipe second = new();
        return new DuplexStreamPair(
            new PipeDuplexStream(first.Reader, second.Writer),
            new PipeDuplexStream(second.Reader, first.Writer));
    }
}

internal sealed class PipeDuplexStream : Stream, IHalfCloseableStream
{
    private readonly PipeReader _reader;
    private readonly PipeWriter _writer;
    private int _writeCompleted;
    private int _disposed;

    public PipeDuplexStream(PipeReader reader, PipeWriter writer)
    {
        _reader = reader;
        _writer = writer;
    }

    public override bool CanRead => Volatile.Read(ref _disposed) == 0;
    public override bool CanSeek => false;
    public override bool CanWrite => Volatile.Read(ref _disposed) == 0;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => ReadCoreAsync(buffer, cancellationToken);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadCoreAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private async ValueTask<int> ReadCoreAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (buffer.IsEmpty)
        {
            return 0;
        }

        ReadResult result = await _reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        ReadOnlySequence<byte> sequence = result.Buffer;
        if (sequence.IsEmpty)
        {
            _reader.AdvanceTo(sequence.Start, sequence.Start);
            return 0;
        }

        int count = (int)Math.Min(buffer.Length, sequence.Length);
        if (sequence.IsSingleSegment)
        {
            sequence.FirstSpan[..count].CopyTo(buffer.Span);
        }
        else
        {
            sequence.Slice(0, count).CopyTo(buffer.Span);
        }

        _reader.AdvanceTo(sequence.GetPosition(count));
        return count;
    }

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return;
        }

        await _writer.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public ValueTask CompleteWritingAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _writeCompleted, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        return _writer.CompleteAsync();
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (Interlocked.Exchange(ref _writeCompleted, 1) == 0)
            {
                try
                {
                    await _writer.CompleteAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }
        }
        finally
        {
            try
            {
                await _reader.CompleteAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            if (Interlocked.Exchange(ref _writeCompleted, 1) == 0)
            {
                try
                {
                    _writer.Complete();
                }
                catch (Exception)
                {
                }
            }

            try
            {
                _reader.Complete();
            }
            catch (Exception)
            {
            }
        }

        base.Dispose(disposing);
    }
}

internal sealed class NonHalfCloseableStream : Stream
{
    private readonly Stream _inner;

    public NonHalfCloseableStream(Stream inner)
    {
        _inner = inner;
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => _inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => _inner.ReadAsync(buffer, offset, count, cancellationToken);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => _inner.ReadAsync(buffer, cancellationToken);
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => _inner.WriteAsync(buffer, offset, count, cancellationToken);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => _inner.WriteAsync(buffer, cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override ValueTask DisposeAsync() => _inner.DisposeAsync();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }
}

internal static class TestIo
{
    public static async Task<byte[]> ReadToEndAsync(Stream stream)
    {
        using MemoryStream collected = new();
        byte[] buffer = new byte[4096];
        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            collected.Write(buffer, 0, read);
        }

        return collected.ToArray();
    }

    public static async Task WriteAndCompleteAsync(PipeDuplexStream stream, byte[] data, int chunkSize = 4096)
    {
        for (int offset = 0; offset < data.Length; offset += chunkSize)
        {
            int count = Math.Min(chunkSize, data.Length - offset);
            await stream.WriteAsync(data.AsMemory(offset, count)).ConfigureAwait(false);
        }

        await stream.CompleteWritingAsync().ConfigureAwait(false);
    }
}

internal sealed class DirectRouter : IFlowRouter
{
    public FlowDecision Decide(FlowKey flow, string? domain) => FlowDecision.Direct();
}

internal sealed class FakeTunDevice : ITunDevice
{
    private readonly Channel<byte[]> _writes = Channel.CreateUnbounded<byte[]>();
    private int _writeCalls;
    private int _disposed;

    public int WriteCalls => Volatile.Read(ref _writeCalls);
    public bool Disposed => Volatile.Read(ref _disposed) != 0;

    public ValueTask<int> ReadPacketAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("The smoke test drives TunPipeline.ProcessPacketAsync directly.");

    public ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _writeCalls);
        _writes.Writer.TryWrite(packet.ToArray());
        return ValueTask.CompletedTask;
    }

    public async Task<byte[]> ReadWrittenAsync()
    {
        Task<byte[]> read = _writes.Reader.ReadAsync().AsTask();
        return await read.WithTimeout("a packet written through TunPipeline to the fake TUN device").ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _writes.Writer.TryComplete();
        }

        return ValueTask.CompletedTask;
    }
}
