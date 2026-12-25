using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace TsubasaSharp.Dns.Tests;

internal sealed class ManualClock
{
    public long NowMs { get; set; }
    public long Now() => NowMs;
    public void Advance(long milliseconds) => NowMs += milliseconds;
}

internal sealed class FakeDnsTransport : IDnsTransport
{
    private readonly Func<DnsMessage, DnsMessage> _handler;
    private readonly object _gate = new();
    private readonly List<DnsMessage> _calls = new();

    public FakeDnsTransport(
        string name,
        DnsTransportTier tier,
        Func<DnsMessage, DnsMessage> handler,
        DnsTransportProtocol protocol = DnsTransportProtocol.Udp)
    {
        Name = name;
        Tier = tier;
        _handler = handler;
        Protocol = protocol;
    }

    public string Name { get; }
    public DnsTransportTier Tier { get; }
    public DnsTransportProtocol Protocol { get; }

    public int CallCount
    {
        get { lock (_gate) return _calls.Count; }
    }

    public IReadOnlyList<DnsMessage> Calls
    {
        get { lock (_gate) return _calls.ToArray(); }
    }

    public ValueTask<DnsMessage> SendAsync(DnsMessage query, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            _calls.Add(query);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_handler(query));
    }
}

internal static class DnsTestData
{
    public const string Server = "ns1.example.test.";
    public const string Mailbox = "hostmaster.example.test.";

    public static DnsMessage Query(string name = "example.test", DnsType type = DnsType.A, ushort id = 0x1234, bool edns = false) =>
        DnsMessage.CreateQuery(name, type, DnsClass.IN, id, recursionDesired: true, ednsUdpSize: edns ? (ushort)1232 : null);

    public static DnsMessage AResponse(DnsMessage query, uint ttl, params string[] addresses)
    {
        string owner = query.Questions[0].Name;
        var answers = new DnsResourceRecord[addresses.Length];
        for (int i = 0; i < addresses.Length; i++)
            answers[i] = DnsResourceRecord.A(owner, ttl, IPAddress.Parse(addresses[i]));
        return DnsMessage.CreateResponse(query, DnsRCode.NoError, answers);
    }

    public static DnsMessage AaaaResponse(DnsMessage query, uint ttl, params string[] addresses)
    {
        string owner = query.Questions[0].Name;
        var answers = new DnsResourceRecord[addresses.Length];
        for (int i = 0; i < addresses.Length; i++)
            answers[i] = DnsResourceRecord.Aaaa(owner, ttl, IPAddress.Parse(addresses[i]));
        return DnsMessage.CreateResponse(query, DnsRCode.NoError, answers);
    }

    public static DnsMessage Negative(DnsMessage query, DnsRCode rcode, uint soaTtl, uint minimum)
    {
        DnsResourceRecord soa = DnsResourceRecord.Soa(
            query.Questions[0].Name, soaTtl,
            new DnsSoaData(Server, Mailbox, 1, 3600, 600, 86400, minimum));
        return DnsMessage.CreateResponse(query, rcode, authorities: [soa]);
    }

    public static DnsMessage CnameLoopResponse(DnsMessage query)
    {
        string name = query.Questions[0].Name;
        return DnsMessage.CreateResponse(query, DnsRCode.NoError, [
            DnsResourceRecord.Cname(name, 30, "loop-b.example.test."),
            DnsResourceRecord.Cname("loop-b.example.test.", 30, name),
        ]);
    }

    public static DnsMessage TruncatedResponse(DnsMessage query) =>
        DnsMessage.CreateResponse(query, DnsRCode.NoError, [DnsResourceRecord.A(query.Questions[0].Name, 60, IPAddress.Parse("203.0.113.9"))]) with { Truncated = true };
}

/// <summary>In-memory bidirectional stream: reads a scripted response (optionally one byte at a time) and captures writes.</summary>
internal sealed class ScriptedDuplexStream : Stream
{
    private readonly byte[] _response;
    private readonly int _maxReadChunk;
    private readonly MemoryStream _written = new();
    private int _readPosition;
    private bool _disposed;

    public ScriptedDuplexStream(byte[] response, int maxReadChunk = int.MaxValue)
    {
        _response = response;
        _maxReadChunk = maxReadChunk;
    }

    public Exception? ReadFailure { get; init; }
    public Exception? WriteFailure { get; init; }
    public bool BlockReads { get; init; }
    public bool BlockWrites { get; init; }
    public bool Disposed => _disposed;
    public byte[] Written => _written.ToArray();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (ReadFailure is not null)
            throw ReadFailure;
        if (BlockReads)
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (_readPosition >= _response.Length)
            return 0;
        int count = Math.Min(Math.Min(buffer.Length, _maxReadChunk), _response.Length - _readPosition);
        _response.AsSpan(_readPosition, count).CopyTo(buffer.Span);
        _readPosition += count;
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (WriteFailure is not null)
            throw WriteFailure;
        if (BlockWrites)
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        _written.Write(buffer.Span);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) => _written.Write(buffer, offset, count);
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        base.Dispose(disposing);
    }
}

internal static class Framing
{
    public static byte[] Frame(byte[] message)
    {
        byte[] framed = new byte[message.Length + 2];
        BinaryPrimitives.WriteUInt16BigEndian(framed, (ushort)message.Length);
        message.CopyTo(framed, 2);
        return framed;
    }

    public static byte[] Frame(DnsMessage message) => Frame(DnsCodec.Serialize(message));

    public static byte[] Unframe(ReadOnlySpan<byte> written)
    {
        if (written.Length < 2)
            throw new InvalidOperationException("No length prefix was written.");
        int declared = BinaryPrimitives.ReadUInt16BigEndian(written);
        if (declared != written.Length - 2)
            throw new InvalidOperationException("Framed length does not match the written payload.");
        return written[2..].ToArray();
    }
}

internal sealed class ScriptedDatagramSocket : IDnsDatagramSocket
{
    private readonly Queue<Func<Memory<byte>, CancellationToken, ValueTask<DnsDatagram>>> _receives;
    private readonly object _gate = new();
    private readonly List<(byte[] Data, IPEndPoint Remote)> _sent = new();

    public ScriptedDatagramSocket(params Func<Memory<byte>, CancellationToken, ValueTask<DnsDatagram>>[] receives)
        => _receives = new Queue<Func<Memory<byte>, CancellationToken, ValueTask<DnsDatagram>>>(receives);

    public Func<ReadOnlyMemory<byte>, IPEndPoint, CancellationToken, ValueTask<int>>? OnSend { get; init; }
    public int Disposed { get; private set; }

    public IReadOnlyList<(byte[] Data, IPEndPoint Remote)> Sent
    {
        get { lock (_gate) return _sent.ToArray(); }
    }

    public ValueTask<int> SendToAsync(ReadOnlyMemory<byte> datagram, IPEndPoint remoteEndPoint, CancellationToken cancellationToken)
    {
        lock (_gate)
            _sent.Add((datagram.ToArray(), remoteEndPoint));
        if (OnSend is not null)
            return OnSend(datagram, remoteEndPoint, cancellationToken);
        return ValueTask.FromResult(datagram.Length);
    }

    public ValueTask<DnsDatagram> ReceiveFromAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        Func<Memory<byte>, CancellationToken, ValueTask<DnsDatagram>> next;
        lock (_gate)
        {
            if (_receives.Count == 0)
                throw new InvalidOperationException("The test script has no further datagrams.");
            next = _receives.Dequeue();
        }
        return next(buffer, cancellationToken);
    }

    public void Dispose() => Disposed++;

    public static Func<Memory<byte>, CancellationToken, ValueTask<DnsDatagram>> Reply(byte[] payload, IPEndPoint remote)
        => (buffer, _) =>
        {
            payload.AsSpan().CopyTo(buffer.Span);
            return ValueTask.FromResult(new DnsDatagram(payload.Length, remote));
        };

    public static Func<Memory<byte>, CancellationToken, ValueTask<DnsDatagram>> Reply(DnsMessage message, IPEndPoint remote)
        => Reply(DnsCodec.Serialize(message), remote);

    public static Func<Memory<byte>, CancellationToken, ValueTask<DnsDatagram>> Hanging()
        => async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("unreachable");
        };

    public static Func<Memory<byte>, CancellationToken, ValueTask<DnsDatagram>> Failing(Exception exception)
        => (_, _) => ValueTask.FromException<DnsDatagram>(exception);
}

internal sealed record CapturedHttpRequest(string Method, Uri? Uri, string? ContentType, string? Accept, byte[]? Body);

internal sealed class ScriptedHttpMessageHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _responses = new();
    private readonly object _gate = new();
    private readonly List<CapturedHttpRequest> _requests = new();

    public IReadOnlyList<CapturedHttpRequest> Requests
    {
        get { lock (_gate) return _requests.ToArray(); }
    }

    public void Enqueue(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        => _responses.Enqueue(responder);

    public void Enqueue(Func<HttpResponseMessage> responder)
        => _responses.Enqueue((_, _) => Task.FromResult(responder()));

    public void EnqueueStatus(HttpStatusCode status, string body = "", string contentType = "application/dns-message")
        => Enqueue(() =>
        {
            var response = new HttpResponseMessage(status)
            {
                Content = new ByteArrayContent(Encoding.ASCII.GetBytes(body)),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            return response;
        });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        byte[]? body = request.Content is null
            ? null
            : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder;
        lock (_gate)
        {
            _requests.Add(new CapturedHttpRequest(
                request.Method.Method,
                request.RequestUri,
                request.Content?.Headers.ContentType?.MediaType,
                request.Headers.Accept.Count > 0 ? request.Headers.Accept.ToString() : null,
                body));
            responder = _responses.Count > 0
                ? _responses.Dequeue()
                : throw new InvalidOperationException("The test script has no further HTTP responses.");
        }
        return await responder(request, cancellationToken).ConfigureAwait(false);
    }

    public static HttpResponseMessage DnsResponse(DnsMessage message, HttpStatusCode status = HttpStatusCode.OK, string contentType = "application/dns-message")
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new ByteArrayContent(DnsCodec.Serialize(message)),
        };
        response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        return response;
    }

    public static HttpResponseMessage RawResponse(byte[] body, string contentType = "application/dns-message")
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return response;
    }
}
