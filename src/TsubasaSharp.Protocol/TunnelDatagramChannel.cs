using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace TsubasaSharp.Protocol;

/// <summary>
/// Bounded, unreliable whole-datagram channel over one existing encrypted v2 <see cref="Session"/>.
/// Every message is passed unchanged to the shared <see cref="TunnelDatagramSender"/>,
/// which fragments it when needed and applies the configured outer FEC/HARQ protection.
/// Opened plaintext frames are routed here by <see cref="TunnelDatagramProtocol.IsRailFrame"/>
/// and decoded by the shared <see cref="TunnelDatagramReceiver"/> (reorder, FEC, NACK answers).
/// The channel never re-transmits an application datagram as a whole; delivery is unreliable and
/// bounded at both ends (a full inbound queue drops and counts; a full outbound queue waits or
/// refuses). With every protection switch off it sends exactly one DATA (or FRAG) wire datagram
/// per message, matching the direct basic tunnel.
/// </summary>
public sealed class TunnelDatagramChannel : IAsyncDisposable
{
    /// <summary>Default bound of each completed-message queue.</summary>
    public const int DefaultQueueCapacity = 256;

    /// <summary>Largest whole message accepted by this channel (the sender's fragmentable limit).</summary>
    public const int MaxDatagramBytes = TunnelDatagramProtocol.MaxDatagramBytes;

    private readonly TunnelDatagramSender _sender;
    private readonly TunnelDatagramReceiver _receiver;
    private readonly AdaptivePathMonitor? _adaptive;
    private readonly Channel<byte[]> _inbound;
    private readonly Channel<byte[]> _outbound;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _deliveryGate = new();
    private readonly object _disposeGate = new();
    private readonly TimeSpan _reorderInterval;
    private Task _runner = Task.CompletedTask;
    private Task? _disposeTask;
    private CancellationTokenRegistration _registration;
    private int _started;
    private int _closed;
    private long _droppedInbound;
    private long _rejectedOutbound;

    private TunnelDatagramChannel(
        TunnelDatagramSender sender,
        TunnelDatagramReceiver receiver,
        AdaptivePathMonitor? adaptive,
        int inboundCapacity,
        int outboundCapacity,
        TimeSpan reorderInterval)
    {
        _sender = sender;
        _receiver = receiver;
        _adaptive = adaptive;
        _reorderInterval = reorderInterval;
        _inbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(inboundCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
        _outbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(outboundCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
    }

    /// <summary>
    /// Creates a rail for <paramref name="session"/> using the one shared datagram rail code
    /// (<see cref="TunnelDatagramSender"/> / <see cref="TunnelDatagramReceiver"/> /
    /// <see cref="AdaptivePathMonitor"/>). The shared sender seals each complete wire datagram with
    /// <paramref name="session"/> before invoking <paramref name="sendWire"/>; that callback only
    /// applies outer obfs and sends the already sealed bytes on the selected carrier. It is invoked
    /// from the channel's send loop (and from the NACK/adaptive answer path) and must not block.
    /// <paramref name="role"/> is used
    /// only for log messages. Call <see cref="Start"/> to run the send, flush, NACK, reorder and
    /// adaptive loops. The channel takes ownership of <paramref name="session"/> send state for the
    /// lifetime of the rail: no other writer may send on the same session while frames are routed here.
    /// </summary>
    public static TunnelDatagramChannel Create(
        Session session,
        Action<byte[]> sendWire,
        TunnelDatagramRailOptions options,
        string role = "relay",
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sendWire);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(role);
        options.Validate();

        bool receiverHarq = options.Harq || options.Adaptive || options.ContinuousAdaptive;
        int signalingRepairs = options.FecRepairs > 0 ? options.FecRepairs : AdaptivePathMonitor.DefaultRepairs;
        // Continuous adaptation carries declarations on every outer frame; the fixed NACK
        // signaling field is only for explicit fixed FEC and the probe-latch mode.
        byte[] nackFields = !options.ContinuousAdaptive && receiverHarq
            ? FecFieldConfig.Build(signalingRepairs, harq: true, keep: true)
            : Array.Empty<byte>();
        var receiver = new TunnelDatagramReceiver(receiverHarq, null, nackFields, options.Reorder);
        TimeSpan flushInterval = options.FlushInterval ?? TimeSpan.FromMilliseconds(options.ContinuousAdaptive ? 25 : 20);
        var sender = new TunnelDatagramSender(
            session,
            sendWire,
            options.FecRepairs,
            options.FecGeneration,
            options.Harq,
            sendWireFast: null,
            adaptive: options.Adaptive)
        {
            FlushInterval = flushInterval,
        };
        if (options.ContinuousAdaptive)
        {
            if (!sender.EnableContinuousAdaptiveFec(new FecAdaptiveOptions
                {
                    MaxGeneration = options.FecGeneration,
                    FlushInterval = flushInterval,
                    Harq = true,
                }))
                throw new InvalidOperationException("continuous adaptive FEC requires a sender without fixed FEC or probe-latch adaptation");
            sender.AttachAdaptivePeer(receiver);
        }
        AdaptivePathMonitor? adaptive = sender.AdaptiveEnabled
            ? new AdaptivePathMonitor(
                sender,
                receiver,
                role,
                options.AdaptiveProbeInterval,
                options.AdaptiveResponseTimeout,
                options.AdaptiveResponseSpacing,
                log)
            : null;
        TimeSpan reorderInterval = options.Reorder is { } reorder
            ? TimeSpan.FromMilliseconds(Math.Clamp(reorder.Hold.TotalMilliseconds / 4.0, 1.0, 5.0))
            : TimeSpan.FromMilliseconds(5);
        return new TunnelDatagramChannel(
            sender,
            receiver,
            adaptive,
            options.InboundQueueCapacity,
            options.OutboundQueueCapacity,
            reorderInterval);
    }

    /// <summary>Current outer-FEC sender; exposed for diagnostics and tests.</summary>
    public TunnelDatagramSender Sender => _sender;

    /// <summary>Current datagram receiver; exposed for diagnostics and tests.</summary>
    public TunnelDatagramReceiver Receiver => _receiver;

    /// <summary>The shared adaptive controller when <see cref="TunnelDatagramRailOptions.Adaptive"/> is set, otherwise null.</summary>
    public AdaptivePathMonitor? AdaptiveMonitor => _adaptive;

    /// <summary>True after <see cref="Start"/> was called; repeated calls return the same task.</summary>
    public bool IsStarted => Volatile.Read(ref _started) != 0;

    /// <summary>True once shutdown was requested; new sends are refused, queued inbound messages can still drain.</summary>
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>Number of complete messages waiting for <see cref="ReceiveAsync"/>.</summary>
    public int InboundQueueLength => _inbound.Reader.Count;

    /// <summary>Number of messages waiting for the send loop to hand to <see cref="TunnelDatagramSender"/>.</summary>
    public int OutboundQueueLength => _outbound.Reader.Count;

    /// <summary>Complete messages dropped because the inbound queue was full while the channel was open.</summary>
    public long DroppedInboundDatagrams => Interlocked.Read(ref _droppedInbound);

    /// <summary>Calls to <see cref="TrySendAsync"/> refused because the outbound queue was full or the channel was closed.</summary>
    public long RejectedOutboundDatagrams => Interlocked.Read(ref _rejectedOutbound);

    /// <summary>The single task running all rail loops; complete when <see cref="DisposeAsync"/> has shut it down.</summary>
    public Task Completion => _runner;

    /// <summary>
    /// Starts the rail loops once (send, and only when configured: flush, NACK, reorder, adaptive).
    /// Cancelling <paramref name="ct"/> requests shutdown; it does not cancel the returned task.
    /// </summary>
    public Task Start(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
        {
            if (Volatile.Read(ref _closed) == 0)
            {
                _registration = ct.Register(static state => ((TunnelDatagramChannel)state!).RequestStop(), this);
                _runner = Task.Run(RunAsync);
            }
        }
        return _runner;
    }

    /// <summary>
    /// Queues one whole application datagram, waiting when the outbound queue is full. The caller's
    /// memory is copied before returning. An empty or oversized message (above 65575 bytes) is an
    /// <see cref="ArgumentOutOfRangeException"/>; a closed channel is an <see cref="ObjectDisposedException"/>.
    /// </summary>
    public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct = default)
    {
        ValidateMessage(datagram.Length);
        ct.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _closed) != 0) return ValueTask.FromException(new ObjectDisposedException(nameof(TunnelDatagramChannel)));
        return WriteSlowAsync(datagram.ToArray(), ct);
    }

    private async ValueTask WriteSlowAsync(byte[] copy, CancellationToken ct)
    {
        try
        {
            await _outbound.Writer.WriteAsync(copy, ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            throw new ObjectDisposedException(nameof(TunnelDatagramChannel));
        }
    }

    /// <summary>
    /// Non-blocking form of <see cref="SendAsync"/>: returns false (and counts the refusal) when
    /// the outbound queue is full or the channel is closed. The caller's memory is copied.
    /// </summary>
    public ValueTask<bool> TrySendAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct = default)
    {
        ValidateMessage(datagram.Length);
        ct.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _closed) != 0)
        {
            Interlocked.Increment(ref _rejectedOutbound);
            return ValueTask.FromResult(false);
        }
        if (_outbound.Writer.TryWrite(datagram.ToArray())) return ValueTask.FromResult(true);
        Interlocked.Increment(ref _rejectedOutbound);
        return ValueTask.FromResult(false);
    }

    /// <summary>
    /// Receives the next complete message in order. Returns null once the channel is closed and
    /// every queued message has been drained. Only cancellation of <paramref name="ct"/> throws
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    public async ValueTask<byte[]?> ReceiveAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            return await _inbound.Reader.ReadAsync(ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }

    /// <summary>Attempts to take the next complete message without waiting.</summary>
    public bool TryReceive(out byte[]? datagram) => _inbound.Reader.TryRead(out datagram);

    /// <summary>
    /// Routes one already-opened (authenticated and decrypted) plaintext tunnel frame through the
    /// shared rail receiver. Only call this for frames classified by <see cref="TunnelDatagramProtocol.IsRailFrame"/>.
    /// Decoded complete messages are enqueued for <see cref="ReceiveAsync"/> under the delivery
    /// gate, so reorder releases and replies keep their order. Answers to peer NACKs are emitted
    /// immediately on this session. Returns the messages decoded by this frame (also queued).
    /// </summary>
    public IReadOnlyList<byte[]> RouteOpenedPlaintext(ReadOnlySpan<byte> plaintext)
    {
        if (Volatile.Read(ref _closed) != 0) return Array.Empty<byte[]>();
        IReadOnlyList<byte[]> messages;
        lock (_deliveryGate)
        {
            messages = _receiver.AcceptOpenedPlaintext(plaintext);
            for (int i = 0; i < messages.Count; i++) DeliverLocked(messages[i]);
        }
        if (_receiver.HarqEnabled)
        {
            IReadOnlyList<NackEntry> nacks = _receiver.TakeReceivedNacks();
            if (nacks.Count > 0) _sender.AnswerNack(nacks as NackEntry[] ?? nacks.ToArray());
        }
        return messages;
    }

    /// <summary>
    /// Requests graceful shutdown and releases the caller's cancellation registration. Idempotent
    /// and safe to call while a send/receive is waiting. Loop failures are deliberately swallowed
    /// here (the owner observes <see cref="Completion"/> for diagnostics); disposal never throws.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            _disposeTask ??= DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        RequestStop();
        try
        {
            await _runner.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        try
        {
            _registration.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
        _stop.Dispose();
    }

    private static void ValidateMessage(int length)
    {
        if (length is < 1 or > MaxDatagramBytes)
            throw new ArgumentOutOfRangeException(nameof(length), length, "A raw datagram must contain 1..65575 bytes (IPv6 maximum whole packet).");
    }

    private void RequestStop()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _outbound.Writer.TryComplete();
        _inbound.Writer.TryComplete();
        try
        {
            _stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task RunAsync()
    {
        CancellationToken token = _stop.Token;
        var loops = new List<Task>(5) { SendLoopAsync(token) };
        if (_sender.FecEnabled || _sender.AdaptiveEnabled) loops.Add(_sender.FlushLoopAsync(token));
        if (_receiver.HarqEnabled || _sender.AdaptiveEnabled) loops.Add(NackLoopAsync(token));
        if (_receiver.ReorderEnabled) loops.Add(ReorderLoopAsync(token));
        if (_adaptive is not null) loops.Add(_adaptive.RunAsync(token));

        Exception? failure = null;
        try
        {
            Task first = await Task.WhenAny(loops).ConfigureAwait(false);
            await first.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            RequestStop();
        }
        try
        {
            await Task.WhenAll(loops).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (failure is null)
        {
            failure = ex;
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private async Task SendLoopAsync(CancellationToken ct)
    {
        try
        {
            while (await _outbound.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (_outbound.Reader.TryRead(out byte[]? message)) _sender.Send(message);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task NackLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                TimeSpan now = TimeSpan.FromMilliseconds(Environment.TickCount64);
                IReadOnlyList<NackEntry> entries = _receiver.CollectDueNacks(now);
                if (entries.Count == 0) continue;
                IReadOnlyList<byte[]> frames = _receiver.BuildNackFrames(entries);
                _sender.SendPlaintextFrames(frames);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task ReorderLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_reorderInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                lock (_deliveryGate)
                {
                    IReadOnlyList<byte[]> released = _receiver.ReleaseDue();
                    for (int i = 0; i < released.Count; i++) DeliverLocked(released[i]);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void DeliverLocked(byte[] message)
    {
        if (!_inbound.Writer.TryWrite(message) && Volatile.Read(ref _closed) == 0)
            Interlocked.Increment(ref _droppedInbound);
    }
}
