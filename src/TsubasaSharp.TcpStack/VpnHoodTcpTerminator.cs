using System.Buffers;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using TsubasaSharp.Client.Net;
using VpnHood.Net.Packets;
using VpnHood.Net.TcpStack;
using VpnHood.Net.TcpStack.Abstractions;

namespace TsubasaSharp.TcpStack;

/// <summary>
/// Adapts a VpnHood user-space TCP stack to the Client.Net <see cref="ITcpTerminator"/>
/// boundary. Incoming TCP is fed to the stack; replies emitted through the stack callback
/// are copied into a bounded queue and written, in order, by one background writer.
/// </summary>
/// <remarks>
/// The terminator borrows the attached <see cref="ITcpPacketSink"/> and never disposes it.
/// The caller supplies an <see cref="ITcpConnectionHandler"/> that makes the routing decision
/// for each accepted flow. The adapter never opens outbound sockets or resolves names itself.
/// </remarks>
public sealed class VpnHoodTcpTerminator : ITcpTerminator, IAsyncDisposable
{
    private readonly ITcpConnectionHandler _handler;
    private readonly ITcpStack _stack;
    private readonly ITcpListener _listener;
    private readonly VpnHoodTcpTerminatorOptions _options;
    private readonly CancellationTokenSource _stopCts = new();
    private readonly CancellationTokenSource _emitCts = new();
    private readonly Task _acceptLoopTask;
    private readonly Task _emitWriterTask;
    private readonly Channel<byte[]> _emitQueue;
    private readonly ConcurrentDictionary<long, Task> _flowCompletions = new();
    private readonly object _emitGate = new();
    private readonly object _attachGate = new();
    private readonly object _disposeGate = new();

    private int _queuedCount;
    private int _queuedBytes;
    private int _emitClosed;
    private int _disposed;
    private ITcpPacketSink? _sink;
    private Task? _disposeTask;

    private long _nextFlowId;
    private long _activeConnections;
    private long _acceptedConnections;
    private long _completedConnections;
    private long _failedConnections;
    private long _rejectedConnections;
    private long _bytesClientToUpstream;
    private long _bytesUpstreamToClient;
    private long _emittedPacketsQueued;
    private long _emittedPacketsWritten;
    private long _emittedPacketsDropped;
    private long _emittedOverflowDrops;
    private long _emittedPacketsDroppedAfterStop;
    private long _emittedWriteFailures;
    private long _emitWriterErrors;
    private long _acceptLoopErrors;
    private long _handlerExceptions;
    private long _handlerTimeouts;
    private long _relayErrors;
    private long _tcpPacketsProcessed;
    private long _nonTcpPacketsIgnored;
    private long _invalidPacketsIgnored;
    private long _stackProcessingErrors;
    private long _packetsAfterDispose;

    /// <summary>Creates a terminator that owns a new VpnHood <see cref="LocalTcpStack"/>.</summary>
    /// <param name="handler">Routing/handling callback for every accepted flow.</param>
    /// <param name="options">Adapter limits; defaults are used when omitted.</param>
    /// <param name="stackOptions">VpnHood stack tuning; current-platform defaults are used when omitted.</param>
    public VpnHoodTcpTerminator(
        ITcpConnectionHandler handler,
        VpnHoodTcpTerminatorOptions? options = null,
        LocalTcpStackOptions? stackOptions = null)
        : this(handler, CreateLocalStack(stackOptions), sink: null, options)
    {
    }

    /// <summary>Creates a terminator that owns a new VpnHood stack and attaches the borrowed sink immediately.</summary>
    /// <param name="handler">Routing/handling callback for every accepted flow.</param>
    /// <param name="sink">Borrowed packet sink. It must outlive the terminator; the terminator does not dispose it.</param>
    /// <param name="options">Adapter limits; defaults are used when omitted.</param>
    /// <param name="stackOptions">VpnHood stack tuning; current-platform defaults are used when omitted.</param>
    public VpnHoodTcpTerminator(
        ITcpConnectionHandler handler,
        ITcpPacketSink sink,
        VpnHoodTcpTerminatorOptions? options = null,
        LocalTcpStackOptions? stackOptions = null)
        : this(handler, CreateLocalStack(stackOptions), sink, options)
    {
    }

    /// <summary>Creates a terminator over an injected stack (for tests or a custom stack instance).</summary>
    /// <param name="handler">Routing/handling callback for every accepted flow.</param>
    /// <param name="stack">Stack owned by the terminator after construction; it is disposed in <see cref="DisposeAsync"/>.</param>
    /// <param name="sink">Borrowed sink, or <see langword="null"/> when <see cref="AttachSink"/> will be used later.</param>
    /// <param name="options">Adapter limits; defaults are used when omitted.</param>
    public VpnHoodTcpTerminator(
        ITcpConnectionHandler handler,
        ITcpStack stack,
        ITcpPacketSink? sink,
        VpnHoodTcpTerminatorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(stack);
        options ??= new VpnHoodTcpTerminatorOptions();
        options.Validate();
        _handler = handler;
        _stack = stack;
        _options = options;
        _sink = sink;
        _emitQueue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(options.MaxEmittedPackets)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });

        _emitWriterTask = Task.Run(RunEmitWriterAsync);
        try
        {
            _stack.OnPacketSend = OnPacketSend;
            ITcpListener listener = _stack.ListenAny();
            _listener = listener;
            _acceptLoopTask = Task.Run(() => RunAcceptLoopAsync(listener, _stopCts.Token));
        }
        catch
        {
            Volatile.Write(ref _disposed, 1);
            try
            {
                _stack.OnPacketSend = null;
            }
            catch (Exception)
            {
                // The constructor is already failing; continue releasing everything we own.
            }

            lock (_emitGate)
            {
                _emitClosed = 1;
                _emitQueue.Writer.TryComplete();
            }

            try
            {
                _emitCts.Cancel();
                _emitWriterTask.GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                // Do not hide the constructor failure.
            }

            try
            {
                _listener?.Dispose();
            }
            catch (Exception)
            {
                // Do not hide the constructor failure.
            }

            try
            {
                _stack.Dispose();
            }
            catch (Exception)
            {
                // Do not hide the constructor failure.
            }

            _stopCts.Dispose();
            _emitCts.Dispose();
            throw;
        }
    }

    private static LocalTcpStack CreateLocalStack(LocalTcpStackOptions? stackOptions)
        => new(stackOptions ?? LocalTcpStackOptions.ForCurrentPlatform());

    /// <summary>
    /// Attaches the borrowed packet sink that receives every emitted packet. Exactly one sink
    /// can be attached. Attaching the same instance again is a no-op. Call this after
    /// construction and before feeding traffic; it is allowed until disposal begins.
    /// </summary>
    public void AttachSink(ITcpPacketSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (_attachGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ITcpPacketSink? existing = Volatile.Read(ref _sink);
            if (existing is not null)
            {
                if (ReferenceEquals(existing, sink))
                {
                    return;
                }

                throw new InvalidOperationException("A packet sink is already attached to this terminator.");
            }

            Volatile.Write(ref _sink, sink);
        }
    }

    /// <summary>Returns a thread-safe snapshot of cumulative counters and the current active-flow count.</summary>
    public TcpTerminatorStatistics GetStatistics() => new()
    {
        AcceptedConnections = Interlocked.Read(ref _acceptedConnections),
        ActiveConnections = Interlocked.Read(ref _activeConnections),
        CompletedConnections = Interlocked.Read(ref _completedConnections),
        FailedConnections = Interlocked.Read(ref _failedConnections),
        RejectedConnections = Interlocked.Read(ref _rejectedConnections),
        BytesClientToUpstream = Interlocked.Read(ref _bytesClientToUpstream),
        BytesUpstreamToClient = Interlocked.Read(ref _bytesUpstreamToClient),
        EmittedPacketsQueued = Interlocked.Read(ref _emittedPacketsQueued),
        EmittedPacketsWritten = Interlocked.Read(ref _emittedPacketsWritten),
        EmittedPacketsDropped = Interlocked.Read(ref _emittedPacketsDropped),
        EmittedOverflowDrops = Interlocked.Read(ref _emittedOverflowDrops),
        EmittedPacketsDroppedAfterStop = Interlocked.Read(ref _emittedPacketsDroppedAfterStop),
        EmittedWriteFailures = Interlocked.Read(ref _emittedWriteFailures),
        EmitWriterErrors = Interlocked.Read(ref _emitWriterErrors),
        AcceptLoopErrors = Interlocked.Read(ref _acceptLoopErrors),
        HandlerExceptions = Interlocked.Read(ref _handlerExceptions),
        HandlerTimeouts = Interlocked.Read(ref _handlerTimeouts),
        RelayErrors = Interlocked.Read(ref _relayErrors),
        TcpPacketsProcessed = Interlocked.Read(ref _tcpPacketsProcessed),
        NonTcpPacketsIgnored = Interlocked.Read(ref _nonTcpPacketsIgnored),
        InvalidPacketsIgnored = Interlocked.Read(ref _invalidPacketsIgnored),
        StackProcessingErrors = Interlocked.Read(ref _stackProcessingErrors),
        PacketsAfterDispose = Interlocked.Read(ref _packetsAfterDispose),
    };

    /// <inheritdoc />
    /// <remarks>
    /// The raw input is copied by the VpnHood parser, so the adapter never retains or disposes
    /// the caller's buffer. VpnHood replies are emitted through its callback, not the returned
    /// value, so a successfully accepted packet always yields <see cref="TcpTerminationResult.Empty"/>.
    /// Once disposal starts, packets are rejected without touching the stack.
    /// </remarks>
    public ValueTask<TcpTerminationResult> HandlePacketAsync(TcpPacketInfo packet, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            Interlocked.Increment(ref _packetsAfterDispose);
            return ValueTask.FromResult(TcpTerminationResult.Reject);
        }

        ct.ThrowIfCancellationRequested();
        IpPacket? ipPacket = null;
        try
        {
            // PacketBuilder.Parse copies the bytes into an IpPacket that this method owns.
            // A fresh owned packet is also what makes the handoff to ProcessIncoming unambiguous.
            try
            {
                ipPacket = PacketBuilder.Parse(packet.RawPacket.Span);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _invalidPacketsIgnored);
                return ValueTask.FromResult(TcpTerminationResult.Empty);
            }

            if (ipPacket.Protocol != VpnHood.Net.Toolkit.Net.IpProtocol.Tcp)
            {
                Interlocked.Increment(ref _nonTcpPacketsIgnored);
                return ValueTask.FromResult(TcpTerminationResult.Empty);
            }

            try
            {
                _stack.ProcessIncoming(ipPacket);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _stackProcessingErrors);
                return ValueTask.FromResult(TcpTerminationResult.Empty);
            }

            Interlocked.Increment(ref _tcpPacketsProcessed);
            return ValueTask.FromResult(TcpTerminationResult.Empty);
        }
        finally
        {
            try
            {
                ipPacket?.Dispose();
            }
            catch (Exception)
            {
                // A failed dispose must not fail the pipeline.
            }
        }
    }

    private void OnPacketSend(IpPacket packet)
    {
        if (packet is null)
        {
            return;
        }

        bool dropCounted = false;
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _emitClosed) != 0)
            {
                CountDrop(EmitEnqueueResult.Closed);
                dropCounted = true;
                return;
            }

            if (Volatile.Read(ref _sink) is null)
            {
                Interlocked.Increment(ref _emittedPacketsDropped);
                dropCounted = true;
                return;
            }

            int length = packet.Buffer.Length;
            if (length <= 0)
            {
                Interlocked.Increment(ref _emittedPacketsDropped);
                dropCounted = true;
                return;
            }

            EmitEnqueueResult capacity = CheckEmitCapacity(length);
            if (capacity != EmitEnqueueResult.Enqueued)
            {
                CountDrop(capacity);
                dropCounted = true;
                return;
            }

            byte[]? copy = null;
            try
            {
                copy = GC.AllocateUninitializedArray<byte>(length);
                packet.Buffer.Span.CopyTo(copy);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _emittedPacketsDropped);
                dropCounted = true;
                return;
            }

            EmitEnqueueResult result = TryEnqueueEmit(copy);
            if (result != EmitEnqueueResult.Enqueued)
            {
                CountDrop(result);
                dropCounted = true;
            }
        }
        catch (Exception)
        {
            if (!dropCounted)
            {
                Interlocked.Increment(ref _emittedPacketsDropped);
            }
        }
        finally
        {
            try
            {
                // VpnHood transfers ownership of the emitted packet to this callback.
                packet.Dispose();
            }
            catch (Exception)
            {
                // Never let a callback failure escape into the stack.
            }
        }
    }

    private EmitEnqueueResult CheckEmitCapacity(int length)
    {
        lock (_emitGate)
        {
            if (_emitClosed != 0 || Volatile.Read(ref _disposed) != 0)
            {
                return EmitEnqueueResult.Closed;
            }

            if (_queuedCount >= _options.MaxEmittedPackets || length > _options.MaxEmittedBytes - _queuedBytes)
            {
                return EmitEnqueueResult.Full;
            }

            return EmitEnqueueResult.Enqueued;
        }
    }

    private EmitEnqueueResult TryEnqueueEmit(byte[] bytes)
    {
        lock (_emitGate)
        {
            if (_emitClosed != 0 || Volatile.Read(ref _disposed) != 0)
            {
                return EmitEnqueueResult.Closed;
            }

            if (_queuedCount >= _options.MaxEmittedPackets || bytes.Length > _options.MaxEmittedBytes - _queuedBytes)
            {
                return EmitEnqueueResult.Full;
            }

            if (!_emitQueue.Writer.TryWrite(bytes))
            {
                return EmitEnqueueResult.Closed;
            }

            _queuedCount++;
            _queuedBytes += bytes.Length;
            Interlocked.Increment(ref _emittedPacketsQueued);
            return EmitEnqueueResult.Enqueued;
        }
    }

    private void CountDrop(EmitEnqueueResult reason)
    {
        Interlocked.Increment(ref _emittedPacketsDropped);
        if (reason == EmitEnqueueResult.Full)
        {
            Interlocked.Increment(ref _emittedOverflowDrops);
        }
        else if (reason == EmitEnqueueResult.Closed)
        {
            Interlocked.Increment(ref _emittedPacketsDroppedAfterStop);
        }
    }

    private void ReleaseEmitSlot(int length)
    {
        lock (_emitGate)
        {
            _queuedCount--;
            _queuedBytes -= length;
        }
    }

    private async Task RunEmitWriterAsync()
    {
        try
        {
            while (await _emitQueue.Reader.WaitToReadAsync(_emitCts.Token).ConfigureAwait(false))
            {
                while (_emitQueue.Reader.TryRead(out byte[]? bytes))
                {
                    // The in-flight packet keeps its slot until the sink finishes with it,
                    // so the limits cover every emitted byte buffer owned by the adapter.
                    try
                    {
                        ITcpPacketSink? sink = Volatile.Read(ref _sink);
                        if (sink is null)
                        {
                            Interlocked.Increment(ref _emittedPacketsDropped);
                            continue;
                        }

                        try
                        {
                            await sink.WritePacketAsync(bytes, _emitCts.Token).ConfigureAwait(false);
                            Interlocked.Increment(ref _emittedPacketsWritten);
                        }
                        catch (OperationCanceledException) when (_emitCts.IsCancellationRequested)
                        {
                            Interlocked.Increment(ref _emittedPacketsDropped);
                            return;
                        }
                        catch (Exception)
                        {
                            Interlocked.Increment(ref _emittedWriteFailures);
                            Interlocked.Increment(ref _emittedPacketsDropped);
                        }
                    }
                    finally
                    {
                        ReleaseEmitSlot(bytes.Length);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_emitCts.IsCancellationRequested)
        {
            // Disposal cancels the writer; the finally block accounts for every queued packet.
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _emitWriterErrors);
        }
        finally
        {
            DrainEmitQueue();
        }
    }

    private void DrainEmitQueue()
    {
        while (_emitQueue.Reader.TryRead(out _))
        {
        }

        int remaining;
        lock (_emitGate)
        {
            remaining = _queuedCount;
            _queuedCount = 0;
            _queuedBytes = 0;
        }

        if (remaining > 0)
        {
            Interlocked.Add(ref _emittedPacketsDropped, remaining);
        }
    }

    private async Task StopEmitWriterAsync()
    {
        lock (_emitGate)
        {
            _emitClosed = 1;
            _emitQueue.Writer.TryComplete();
        }

        _emitCts.Cancel();
        await _emitWriterTask.ConfigureAwait(false);
    }

    private async Task RunAcceptLoopAsync(ITcpListener listener, CancellationToken ct)
    {
        try
        {
            await foreach (ITcpClient client in listener.AcceptAllAsync(ct).WithCancellation(ct).ConfigureAwait(false))
            {
                await AdmitClientAsync(client, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _acceptLoopErrors);
        }
    }

    private async Task AdmitClientAsync(ITcpClient client, CancellationToken ct)
    {
        Interlocked.Increment(ref _acceptedConnections);
        if (ct.IsCancellationRequested || !TryEnterFlowSlot())
        {
            Interlocked.Increment(ref _rejectedConnections);
            await DisposeRejectedClientAsync(client).ConfigureAwait(false);
            return;
        }

        long flowId = Interlocked.Increment(ref _nextFlowId);
        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Publish the completion before starting the task so disposal cannot miss a flow.
        _flowCompletions[flowId] = completion.Task;
        _ = ExecuteFlowAsync(client, flowId, completion, ct);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static async ValueTask DisposeRejectedClientAsync(ITcpClient client)
    {
        try
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            try
            {
                client.Dispose();
            }
            catch (Exception)
            {
                // A rejected, already-broken client cannot be cleaned up any further.
            }
        }
    }

    private bool TryEnterFlowSlot()
    {
        while (true)
        {
            long current = Interlocked.Read(ref _activeConnections);
            if (current >= _options.MaxConcurrentConnections)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _activeConnections, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    private async Task ExecuteFlowAsync(
        ITcpClient client,
        long flowId,
        TaskCompletionSource completion,
        CancellationToken flowToken)
    {
        Stream? clientStream = null;
        StrongBox<Stream?> upstreamHolder = new();
        AsyncOnceDisposer clientDisposal = new();
        AsyncOnceDisposer upstreamDisposal = new();
        bool failed = false;

        async ValueTask DisposeClientOnceAsync()
        {
            try
            {
                await clientDisposal.DisposeAsync(async () =>
                {
                    try
                    {
                        await client.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        Interlocked.Increment(ref _relayErrors);
                    }
                }).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // AsyncOnceDisposer only faults if the callback above somehow escaped its catch.
            }
        }

        async ValueTask DisposeUpstreamOnceAsync()
        {
            Stream? stream = Volatile.Read(ref upstreamHolder.Value);
            if (stream is null)
            {
                return;
            }

            try
            {
                await upstreamDisposal.DisposeAsync(async () =>
                {
                    try
                    {
                        await stream.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        Interlocked.Increment(ref _relayErrors);
                    }
                }).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // AsyncOnceDisposer only faults if the callback above somehow escaped its catch.
            }
        }

        try
        {
            using CancellationTokenRegistration cancellationRegistration = flowToken.Register(() =>
            {
                _ = DisposeClientOnceAsync().AsTask();
            });

            try
            {
                clientStream = client.Stream;
            }
            catch (Exception)
            {
                failed = true;
                Interlocked.Increment(ref _relayErrors);
                return;
            }

            using (CancellationTokenSource handlerCts = CancellationTokenSource.CreateLinkedTokenSource(flowToken))
            {
                handlerCts.CancelAfter(_options.HandlerTimeout);
                TcpFlowContext context = new(flowId, client.LocalEndPoint, client.RemoteEndPoint, clientStream, handlerCts.Token);
                Task<Stream> handlerTask;
                try
                {
                    handlerTask = _handler.HandleAsync(context, handlerCts.Token).AsTask();
                }
                catch (Exception)
                {
                    if (!flowToken.IsCancellationRequested)
                    {
                        Interlocked.Increment(ref _handlerExceptions);
                    }

                    failed = true;
                    return;
                }

                try
                {
                    Stream? returned = await handlerTask.WaitAsync(handlerCts.Token).ConfigureAwait(false);
                    if (handlerCts.IsCancellationRequested)
                    {
                        if (returned is not null && !ReferenceEquals(returned, clientStream))
                        {
                            upstreamHolder.Value = returned;
                        }

                        if (!flowToken.IsCancellationRequested)
                        {
                            Interlocked.Increment(ref _handlerTimeouts);
                        }

                        failed = true;
                        return;
                    }

                    if (returned is null || ReferenceEquals(returned, clientStream))
                    {
                        if (!flowToken.IsCancellationRequested)
                        {
                            Interlocked.Increment(ref _handlerExceptions);
                        }

                        failed = true;
                        return;
                    }

                    upstreamHolder.Value = returned;
                }
                catch (OperationCanceledException) when (handlerCts.IsCancellationRequested)
                {
                    if (!flowToken.IsCancellationRequested)
                    {
                        Interlocked.Increment(ref _handlerTimeouts);
                    }

                    failed = true;
                    _ = ObserveLateHandlerAsync(handlerTask, clientStream);
                    return;
                }
                catch (Exception)
                {
                    if (!flowToken.IsCancellationRequested)
                    {
                        Interlocked.Increment(ref _handlerExceptions);
                    }

                    failed = true;
                    return;
                }
            }

            Stream? upstream = Volatile.Read(ref upstreamHolder.Value);
            if (upstream is null)
            {
                failed = true;
                return;
            }

            using CancellationTokenRegistration upstreamCancellationRegistration = flowToken.Register(() =>
            {
                _ = DisposeUpstreamOnceAsync().AsTask();
            });
            if (flowToken.IsCancellationRequested)
            {
                failed = true;
                return;
            }

            bool relayedCleanly = await RelayAsync(
                clientStream,
                upstream,
                flowToken,
                DisposeClientOnceAsync).ConfigureAwait(false);
            failed = !relayedCleanly;
        }
        catch (Exception)
        {
            failed = true;
            if (!flowToken.IsCancellationRequested)
            {
                Interlocked.Increment(ref _relayErrors);
            }
        }
        finally
        {
            await DisposeUpstreamOnceAsync().ConfigureAwait(false);
            await DisposeClientOnceAsync().ConfigureAwait(false);
            Interlocked.Decrement(ref _activeConnections);
            if (failed || flowToken.IsCancellationRequested)
            {
                Interlocked.Increment(ref _failedConnections);
            }
            else
            {
                Interlocked.Increment(ref _completedConnections);
            }

            completion.TrySetResult();
            _flowCompletions.TryRemove(flowId, out _);
        }
    }

    private static async Task ObserveLateHandlerAsync(Task<Stream> handlerTask, Stream clientStream)
    {
        try
        {
            Stream? lateStream = await handlerTask.ConfigureAwait(false);
            if (lateStream is null || ReferenceEquals(lateStream, clientStream))
            {
                return;
            }

            await lateStream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The flow already failed on timeout; a late handler result is drained here.
        }
    }

    private async Task<bool> RelayAsync(
        Stream clientStream,
        Stream upstream,
        CancellationToken flowToken,
        Func<ValueTask> disposeClientAsync)
    {
        int failed = 0;
        using CancellationTokenSource relayCts = CancellationTokenSource.CreateLinkedTokenSource(flowToken);
        byte[] clientToUpstreamBuffer = ArrayPool<byte>.Shared.Rent(_options.RelayBufferSize);
        byte[] upstreamToClientBuffer = ArrayPool<byte>.Shared.Rent(_options.RelayBufferSize);
        try
        {
            Task clientPump = PumpClientToUpstreamAsync();
            Task upstreamPump = PumpUpstreamToClientAsync();
            await Task.WhenAll(clientPump, upstreamPump).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(clientToUpstreamBuffer);
            ArrayPool<byte>.Shared.Return(upstreamToClientBuffer);
        }

        return Volatile.Read(ref failed) == 0 && !flowToken.IsCancellationRequested;

        async Task PumpClientToUpstreamAsync()
        {
            try
            {
                while (true)
                {
                    int read = await clientStream.ReadAsync(
                        clientToUpstreamBuffer.AsMemory(0, _options.RelayBufferSize),
                        relayCts.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        // Propagate the client write EOF to the upstream write side. Streams that
                        // cannot half-close have no portable EOF signal; FlushAsync is the best effort.
                        await TrySignalWriteEofAsync(upstream, relayCts.Token).ConfigureAwait(false);
                        return;
                    }

                    await upstream.WriteAsync(
                        clientToUpstreamBuffer.AsMemory(0, read),
                        relayCts.Token).ConfigureAwait(false);
                    Interlocked.Add(ref _bytesClientToUpstream, read);
                }
            }
            catch (Exception) when (relayCts.IsCancellationRequested || flowToken.IsCancellationRequested)
            {
                // Cancellation (including disposal) is an expected pump exit.
            }
            catch (Exception)
            {
                Interlocked.Exchange(ref failed, 1);
                Interlocked.Increment(ref _relayErrors);
                CancelRelay();
            }
        }

        async Task PumpUpstreamToClientAsync()
        {
            try
            {
                while (true)
                {
                    int read = await upstream.ReadAsync(
                        upstreamToClientBuffer.AsMemory(0, _options.RelayBufferSize),
                        relayCts.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        bool halfClosed = await TrySignalWriteEofAsync(clientStream, relayCts.Token).ConfigureAwait(false);
                        if (!halfClosed)
                        {
                            // Without a writable half-close, ending the upstream read must end the
                            // whole client flow: close it and wake the other pump.
                            CancelRelay();
                            await disposeClientAsync().ConfigureAwait(false);
                        }

                        return;
                    }

                    await clientStream.WriteAsync(
                        upstreamToClientBuffer.AsMemory(0, read),
                        relayCts.Token).ConfigureAwait(false);
                    Interlocked.Add(ref _bytesUpstreamToClient, read);
                }
            }
            catch (Exception) when (relayCts.IsCancellationRequested || flowToken.IsCancellationRequested)
            {
                // Cancellation (including disposal) is an expected pump exit.
            }
            catch (Exception)
            {
                Interlocked.Exchange(ref failed, 1);
                Interlocked.Increment(ref _relayErrors);
                CancelRelay();
            }
        }

        void CancelRelay()
        {
            try
            {
                relayCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static async ValueTask<bool> TrySignalWriteEofAsync(Stream stream, CancellationToken cancellationToken)
    {
        if (stream is IHalfCloseableStream halfCloseable)
        {
            await halfCloseable.CompleteWritingAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (stream is NetworkStream networkStream)
        {
            networkStream.Socket.Shutdown(SocketShutdown.Send);
            return true;
        }

        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        return false;
    }

    /// <summary>
    /// Stops accepting, cancels and drains active flows, stops the emit writer, and disposes
    /// the listener and stack in that order. The borrowed sink is not disposed. Idempotent.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? owner = null;
        Task disposeTask;
        lock (_disposeGate)
        {
            if (_disposeTask is null)
            {
                owner = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _disposeTask = owner.Task;
            }

            disposeTask = _disposeTask;
        }

        if (owner is not null)
        {
            _ = RunDisposalAsync(owner);
        }

        return new ValueTask(disposeTask);
    }

    private async Task RunDisposalAsync(TaskCompletionSource completion)
    {
        try
        {
            await DisposeCoreAsync().ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
    }

    private async Task DisposeCoreAsync()
    {
        Volatile.Write(ref _disposed, 1);
        try
        {
            _stack.OnPacketSend = null;
        }
        catch (Exception)
        {
            // Continue shutdown even if an injected stack rejects callback detachment.
        }

        _stopCts.Cancel();
        try
        {
            _listener.Stop();
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _acceptLoopErrors);
        }

        await IgnoreFailuresAsync(_acceptLoopTask).ConfigureAwait(false);
        Task[] flows = _flowCompletions.Values.ToArray();
        if (flows.Length > 0)
        {
            await IgnoreFailuresAsync(Task.WhenAll(flows)).ConfigureAwait(false);
        }

        try
        {
            _stack.DropAllConnections();
        }
        catch (Exception)
        {
            // Best effort: the listener/stack disposal below is authoritative.
        }

        Exception? firstError = null;
        try
        {
            await StopEmitWriterAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            firstError = exception;
        }

        try
        {
            _listener.Dispose();
        }
        catch (Exception exception)
        {
            firstError ??= exception;
        }

        try
        {
            _stack.Dispose();
        }
        catch (Exception exception)
        {
            firstError ??= exception;
        }

        _stopCts.Dispose();
        _emitCts.Dispose();
        if (firstError is not null)
        {
            ExceptionDispatchInfo.Capture(firstError).Throw();
        }
    }

    private static async Task IgnoreFailuresAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The accept loop and flow tasks record their own failures in counters.
        }
    }

    private enum EmitEnqueueResult
    {
        Enqueued,
        Full,
        Closed,
    }
}
