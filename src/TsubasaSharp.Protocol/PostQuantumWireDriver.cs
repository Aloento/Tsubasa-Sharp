namespace TsubasaSharp.Protocol;

/// <summary>
/// Initiator-side adapter from raw wire datagrams to <see cref="PostQuantumExchange"/>.
/// It opens each datagram with the session and feeds only authenticated plaintexts
/// to the exchange. Its replies are sealed wire datagrams ready to send.
/// </summary>
public sealed class PostQuantumInitiatorDriver
{
    /// <summary>How often a waiting initiator calls <see cref="Tick"/> to repeat key symbols and report progress.</summary>
    public const int DefaultTickMilliseconds = 250;

    /// <summary>How long a runtime should wait for the in-session exchange to finish.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(8);

    private readonly Session _session;
    private readonly PostQuantumExchange _exchange;

    /// <summary>Creates the driver for a handshake initiator session that negotiated CapPq and has not upgraded yet.</summary>
    public PostQuantumInitiatorDriver(Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!session.IsInitiator) throw new ArgumentException("the driver requires the handshake initiator session", nameof(session));
        _session = session;
        _exchange = new PostQuantumExchange(session);
    }

    public PostQuantumExchange Exchange => _exchange;
    public bool IsComplete => _exchange.IsComplete;
    public bool IsFailed => _exchange.IsFailed;
    public string? Failure => _exchange.Failure;

    /// <summary>Starts the exchange and returns the first key flight as sealed wire datagrams.</summary>
    public IReadOnlyList<byte[]> Start() => _exchange.StartInitiator();

    /// <summary>Returns the retransmissions and progress report to send when a wait ran out; empty once complete.</summary>
    public IReadOnlyList<byte[]> Tick() => _exchange.Tick();

    /// <summary>
    /// Opens one wire datagram and feeds its plaintext to the exchange. Returns the
    /// exchange result whose <see cref="PostQuantumInboundResult.Replies"/> are sealed
    /// wire datagrams to send. Datagrams that do not open are ignored and reported as
    /// <see cref="PostQuantumInboundAction.Consumed"/> with no replies.
    /// </summary>
    public PostQuantumInboundResult HandleWireDatagram(ReadOnlySpan<byte> datagram)
    {
        SessionOpenResult opened = _session.Open(datagram);
        if (opened.Status != SessionOpenStatus.Ok || opened.Plaintext == null)
            return new PostQuantumInboundResult(PostQuantumInboundAction.Consumed, Array.Empty<byte[]>());
        return _exchange.Handle(opened.Plaintext, opened.Header.Phase);
    }
}

/// <summary>
/// Responder-side adapter from raw wire datagrams to <see cref="PostQuantumExchange"/>.
/// Use it only until <see cref="IsComplete"/> turns true; data-plane handling then
/// continues with the session's normal receiver. Replies are sealed wire datagrams.
/// </summary>
public sealed class PostQuantumResponderDriver
{
    private readonly Session _session;
    private readonly PostQuantumExchange _exchange;

    /// <summary>Creates the driver for a handshake responder session that negotiated CapPq and has not upgraded yet.</summary>
    public PostQuantumResponderDriver(Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.IsInitiator) throw new ArgumentException("the driver requires the handshake responder session", nameof(session));
        _session = session;
        _exchange = new PostQuantumExchange(session);
    }

    public PostQuantumExchange Exchange => _exchange;
    public bool IsComplete => _exchange.IsComplete;
    public bool IsFailed => _exchange.IsFailed;
    public string? Failure => _exchange.Failure;

    /// <summary>
    /// Opens one wire datagram and feeds its plaintext to the exchange. Returns the
    /// exchange result whose <see cref="PostQuantumInboundResult.Replies"/> are sealed
    /// wire datagrams to send. Datagrams that do not open are ignored and reported as
    /// <see cref="PostQuantumInboundAction.Consumed"/> with no replies.
    /// </summary>
    public PostQuantumInboundResult HandleWireDatagram(ReadOnlySpan<byte> datagram)
    {
        SessionOpenResult opened = _session.Open(datagram);
        if (opened.Status != SessionOpenStatus.Ok || opened.Plaintext == null)
            return new PostQuantumInboundResult(PostQuantumInboundAction.Consumed, Array.Empty<byte[]>());
        return _exchange.Handle(opened.Plaintext, opened.Header.Phase);
    }
}
