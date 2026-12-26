using System.Net;

namespace TsubasaSharp.FakeTcp;

/// <summary>
/// Gathers the two TCP-style segments of a TLS ClientHello per remote endpoint,
/// answers through a TlsLookServer, and caches that answer for duplicate hello
/// segments. It never sends a reply for data, a second flight, a forgery or a
/// refused key, and forgets gathered/answered flights after ten seconds.
/// </summary>
public sealed class TlsLookSegmentAcceptor
{
    private const int MaxFlights = 1024;
    private const int MaxOtherSegments = 2;
    private static readonly TimeSpan Remember = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ResendGap = TimeSpan.FromMilliseconds(100);

    private sealed class Flight
    {
        public DateTimeOffset Born;
        public byte[]? Head;
        public List<byte[]> Others = new();
        public byte[][]? Answer;
        public byte[]? Hello;
        public DateTimeOffset SentAt;
        public bool Done;
    }

    private readonly TlsLookServer _server;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private readonly Dictionary<IPEndPoint, Flight> _flights = new();

    public TlsLookSegmentAcceptor(TlsLookServer server, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        _server = server;
        _timeProvider = timeProvider ?? server.TimeProvider;
    }

    public int Flights
    {
        get { lock (_gate) return _flights.Count; }
    }

    /// <summary>Offers a segment that is not established-session data. Thread-safe.</summary>
    public TlsLookSegmentOffer Offer(IPEndPoint from, ReadOnlySpan<byte> segment)
    {
        ArgumentNullException.ThrowIfNull(from);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (_flights.TryGetValue(from, out Flight? existing) && now - existing.Born > Remember)
            {
                _flights.Remove(from);
                existing = null;
            }
            if (existing is null)
            {
                if (_flights.Count >= MaxFlights)
                {
                    List<IPEndPoint>? expired = null;
                    foreach (KeyValuePair<IPEndPoint, Flight> pair in _flights)
                        if (now - pair.Value.Born > Remember) (expired ??= new()).Add(pair.Key);
                    if (expired is not null) foreach (IPEndPoint endpoint in expired) _flights.Remove(endpoint);
                    if (_flights.Count >= MaxFlights) return Wait();
                }
                existing = new Flight { Born = now };
                _flights[from] = existing;
            }
            Flight flight = existing;
            if (flight.Answer is not null)
            {
                bool prefix = IsHelloHead(segment) && flight.Hello is not null && flight.Hello.AsSpan().StartsWith(segment);
                if (!prefix || now - flight.SentAt < ResendGap) return Repeat();
                flight.SentAt = now;
                return new TlsLookSegmentOffer(TlsLookSegmentVerdict.Repeat, flight.Answer, null, -1, null, "",
                    TlsLookHandshakeError.None);
            }
            if (flight.Done) return Wait();
            if (IsHelloHead(segment))
            {
                flight.Head = segment.ToArray();
            }
            else if (flight.Others.Count < MaxOtherSegments)
            {
                flight.Others.Add(segment.ToArray());
            }
            if (flight.Head is null) return Wait();
            int recordLength = 5 + ((flight.Head[3] << 8) | flight.Head[4]);
            int wanted = recordLength - flight.Head.Length;
            byte[]? record = null;
            if (wanted == 0) record = flight.Head;
            else if (wanted > 0)
            {
                foreach (byte[] other in flight.Others)
                {
                    if (other.Length != wanted) continue;
                    record = new byte[flight.Head.Length + other.Length];
                    flight.Head.CopyTo(record, 0);
                    other.CopyTo(record, flight.Head.Length);
                    break;
                }
            }
            if (record is null) return Wait();
            flight.Head = null;
            flight.Others.Clear();
            TlsLookServerResult result = _server.AcceptClientHello(record);
            switch (result.Verdict)
            {
                case TlsLookServerVerdict.Refused:
                    flight.Done = true;
                    return new TlsLookSegmentOffer(TlsLookSegmentVerdict.Refused, [], null, result.KeyIndex, null, "",
                        TlsLookHandshakeError.RefusedKey);
                case TlsLookServerVerdict.Ignored:
                    flight.Done = true;
                    return new TlsLookSegmentOffer(TlsLookSegmentVerdict.Wait, [], null, -1, null, "", result.Error);
                case TlsLookServerVerdict.Answered:
                    TlsLookServerAnswer answer = result.Answer!;
                    byte[][] answerCopy = answer.Segments.ToArray();
                    flight.Answer = answerCopy;
                    flight.Hello = record;
                    flight.SentAt = now;
                    return new TlsLookSegmentOffer(TlsLookSegmentVerdict.Answered, answerCopy, answer.Session,
                        answer.KeyIndex, answer.Path, answer.ServerName, answer.Error);
                default:
                    return Wait();
            }
        }
    }

    /// <summary>Forgets gathered and answered flights older than the ten second window.</summary>
    public void Sweep()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            List<IPEndPoint>? expired = null;
            foreach (KeyValuePair<IPEndPoint, Flight> pair in _flights)
                if (now - pair.Value.Born > Remember) (expired ??= new()).Add(pair.Key);
            if (expired is not null) foreach (IPEndPoint endpoint in expired) _flights.Remove(endpoint);
        }
    }

    private static bool IsHelloHead(ReadOnlySpan<byte> segment) =>
        segment.Length >= 9 && segment[0] == TlsLookWire.ContentTypeHandshake && segment[1] == 3 &&
        segment[2] <= 3 && segment[5] == 1;

    private static TlsLookSegmentOffer Wait() =>
        new(TlsLookSegmentVerdict.Wait, [], null, -1, null, "", TlsLookHandshakeError.None);

    private static TlsLookSegmentOffer Repeat() =>
        new(TlsLookSegmentVerdict.Repeat, [], null, -1, null, "", TlsLookHandshakeError.None);
}
