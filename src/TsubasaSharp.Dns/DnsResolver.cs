using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Dns;

/// <summary>A static hosts entry. The name is a DNS name; addresses may mix IPv4 and IPv6.</summary>
public sealed record DnsHostEntry(string Name, IReadOnlyList<IPAddress> Addresses);

public sealed record DnsResolverOptions
{
    /// <summary>When true (default), policy-Proxy A questions are answered from the fake-IP allocator without an upstream query. Other policy-Proxy questions use configured proxy transports, or receive an empty NODATA response when the proxy transport pool is empty. Proxy answers returned in this mode are stripped of real A/AAAA records and SVCB/HTTPS IPv4/IPv6 hints so clients cannot obtain an address outside the fake-IP mapping.</summary>
    public bool FakeIpEnabled { get; init; } = true;

    /// <summary>IPv6 is off by default: every AAAA question gets a non-affirmative empty response and no transport is called.</summary>
    public bool Ipv6Enabled { get; init; }

    /// <summary>Policy applied when no rule matches. Default Proxy (fail-closed).</summary>
    public DnsPolicyAction DefaultPolicyAction { get; init; } = DnsPolicyAction.Proxy;

    /// <summary>Ordered first-match-wins DNS policy rules (DNS only; independent of packet routing).</summary>
    public IReadOnlyList<DnsPolicyRule> PolicyRules { get; init; } = Array.Empty<DnsPolicyRule>();

    public IReadOnlyList<DnsHostEntry> Hosts { get; init; } = Array.Empty<DnsHostEntry>();

    /// <summary>Transports used only for policy-Direct questions. Each must declare <see cref="DnsTransportTier.Direct"/>.</summary>
    public IReadOnlyList<IDnsTransport> DirectTransports { get; init; } = Array.Empty<IDnsTransport>();

    /// <summary>Transport used only for policy-Proxy questions. Each must declare <see cref="DnsTransportTier.Proxy"/>.</summary>
    public IReadOnlyList<IDnsTransport> ProxyTransports { get; init; } = Array.Empty<IDnsTransport>();

    public uint HostTtlSeconds { get; init; } = 60;

    /// <summary>Size of the metadata-only query log ring buffer; 0 disables the log.</summary>
    public int MaxQueryLogEntries { get; init; } = 256;

    /// <summary>Explicit, non-affirmative answer for Block rules. Only <see cref="DnsRCode.Refused"/> or <see cref="DnsRCode.NameError"/> are allowed.</summary>
    public DnsRCode BlockedRCode { get; init; } = DnsRCode.Refused;

    /// <summary>Maximum CNAME chain length followed while checking an upstream answer for a loop.</summary>
    public int MaxCnameHops { get; init; } = 16;
}

public enum DnsQueryOutcome
{
    /// <summary>Affirmative answer (at least one answer record).</summary>
    Success,
    /// <summary>Non-affirmative empty answer (NoError, no answer records).</summary>
    Empty,
    /// <summary>NXDOMAIN from an upstream server (or a cached negative response).</summary>
    NameError,
    /// <summary>Resolution could not produce an answer (no transport, all transports failed, malformed question, capacity exhausted).</summary>
    Failure,
    /// <summary>A DNS policy Block rule rejected the question.</summary>
    Blocked,
}

public enum DnsQuerySource
{
    Hosts,
    FakeIp,
    Cache,
    Direct,
    Proxy,
    Blocked,
    /// <summary>Locally produced without hosts/fake-IP/upstream (malformed request, IPv6-off AAAA filter).</summary>
    Local,
}

/// <summary>Metadata-only query log record: timestamp, QNAME, QTYPE, outcome and source. No payloads or client addresses.</summary>
public sealed record DnsQueryLogEntry(
    DateTimeOffset Timestamp, string Domain, DnsType Type, DnsQueryOutcome Outcome, DnsQuerySource Source);

/// <summary>Result of a single DNS resolution. <see cref="Response"/> is a complete wire-ready DNS response.</summary>
public sealed record DnsResolution(DnsMessage Response, DnsQueryOutcome Outcome, DnsQuerySource Source)
{
    public DnsRCode RCode => Response.RCode;

    /// <summary>True for explicit failures and policy blocks.</summary>
    public bool IsFailure => Outcome is DnsQueryOutcome.Failure or DnsQueryOutcome.Blocked;

    public bool IsBlocked => Outcome == DnsQueryOutcome.Blocked;
}

/// <summary>Sanitized record of the most recent proxy-tier DNS failure (no payload, no arbitrary exception text).</summary>
public sealed record DnsProxyDnsFailure(
    DateTimeOffset Timestamp,
    string Domain,
    DnsType Type,
    string? Transport,
    DnsTransportError? Error,
    DnsRCode? RCode,
    string Detail);

public sealed record DnsResolverStatistics(
    long Queries,
    long CacheHits,
    long Blocked,
    long FakeIpAnswers,
    long HostAnswers,
    long DirectAnswers,
    long ProxyAnswers,
    long EmptyAnswers,
    long Failures,
    DnsProxyDnsFailure? LastProxyDnsFailure);

/// <summary>
/// DNS resolver pipeline for both the TUN DNS responder and internal lookups.
/// Order of evaluation for each single-question IN-class query:
/// 1. malformed/unsupported request -> FORMERR/NOTIMP failure (no transport);
/// 2. AAAA while IPv6 is disabled -> non-affirmative empty (source Local);
/// 3. static hosts -> synthesized A/AAAA answer or NODATA;
/// 4. DNS policy -> Block returns an explicit failure (default REFUSED, never affirmative);
/// 5. fake-IP mode + policy Proxy + A -> fake-IP allocator answer, no upstream query;
/// 6. fake-IP mode + policy Proxy + non-A with no proxy transports configured -> NOERROR/NODATA (source FakeIp), no upstream query;
/// 7. positive/negative TTL cache (key = normalized name + qtype + qclass);
/// 8. upstream transports for the policy tier only (Direct -> DirectTransports, Proxy -> ProxyTransports).
/// Within a tier transports are tried in listed order on timeout/transport errors/truncation/retryable
/// RCODEs (SERVFAIL, REFUSED, FORMERR, NOTIMP); there is NO fallback from Proxy to Direct, ever.
/// An exhausted proxy tier yields SERVFAIL + <see cref="DnsQueryOutcome.Failure"/> and records
/// <see cref="DnsResolverStatistics.LastProxyDnsFailure"/>. Answers with CNAME loops are rejected
/// (not cached, treated as a failed transport attempt). Accepted upstream answers are cached when
/// cacheable per RFC 2308. Query coalescing is not implemented. Counters/log are thread-safe;
/// the query log is a fixed-size ring buffer holding metadata only.
/// </summary>
public sealed class DnsResolver
{
    private readonly DnsResolverOptions _options;
    private readonly DnsPolicy _policy;
    private readonly DnsCache _cache;
    private readonly FakeIpAllocator _allocator;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly IDnsTransport[] _direct;
    private readonly IDnsTransport[] _proxy;
    private readonly Dictionary<string, DnsHostEntry> _hosts;
    private readonly QueryLog? _log;
    private long _queries;
    private long _cacheHits;
    private long _blocked;
    private long _fakeIpAnswers;
    private long _hostAnswers;
    private long _directAnswers;
    private long _proxyAnswers;
    private long _emptyAnswers;
    private long _failures;
    private DnsProxyDnsFailure? _lastProxyFailure;

    public DnsResolver(
        DnsResolverOptions options,
        DnsCache? cache = null,
        FakeIpAllocator? allocator = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MaxQueryLogEntries is < 0 or > 1_000_000)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxQueryLogEntries must be between 0 and 1000000.");
        if (options.MaxCnameHops is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxCnameHops must be between 1 and 64.");
        if (options.BlockedRCode is not (DnsRCode.Refused or DnsRCode.NameError))
            throw new ArgumentOutOfRangeException(nameof(options), "BlockedRCode must be REFUSED or NXDOMAIN (never an affirmative RCODE).");
        _options = options;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        // The cache must use the same time source as the resolver: otherwise an injected clock
        // would produce a deterministic query timeline while TTL decrements followed real time.
        _cache = cache ?? new DnsCache(clock: () => _utcNow().ToUnixTimeMilliseconds());
        _allocator = allocator ?? new FakeIpAllocator();
        _policy = new DnsPolicy(options.PolicyRules ?? Array.Empty<DnsPolicyRule>(), options.DefaultPolicyAction);
        _direct = ValidateTransports(options.DirectTransports, DnsTransportTier.Direct);
        _proxy = ValidateTransports(options.ProxyTransports, DnsTransportTier.Proxy);
        _hosts = BuildHosts(options.Hosts);
        _log = options.MaxQueryLogEntries > 0 ? new QueryLog(options.MaxQueryLogEntries) : null;
    }

    public DnsPolicy Policy => _policy;
    public DnsCache Cache => _cache;
    public FakeIpAllocator Allocator => _allocator;

    public DnsResolverStatistics GetStatistics() => new(
        Interlocked.Read(ref _queries),
        Interlocked.Read(ref _cacheHits),
        Interlocked.Read(ref _blocked),
        Interlocked.Read(ref _fakeIpAnswers),
        Interlocked.Read(ref _hostAnswers),
        Interlocked.Read(ref _directAnswers),
        Interlocked.Read(ref _proxyAnswers),
        Interlocked.Read(ref _emptyAnswers),
        Interlocked.Read(ref _failures),
        Volatile.Read(ref _lastProxyFailure));

    /// <summary>Chronological snapshot (oldest first) of the bounded metadata-only query log.</summary>
    public IReadOnlyList<DnsQueryLogEntry> GetQueryLog() => _log?.Snapshot() ?? Array.Empty<DnsQueryLogEntry>();

    public void ClearQueryLog() => _log?.Clear();

    /// <summary>
    /// The "clear DNS" operation: drops every cached response and every fake-IP mapping. The
    /// allocator cursor is reset, existing fake-IP leases become inert, and the query log/counters are
    /// kept for diagnostics (clear those separately with <see cref="ClearQueryLog"/>).
    /// </summary>
    public void Clear()
    {
        _cache.Clear();
        _allocator.Clear();
    }

    /// <summary>Convenience overload: builds a recursive query with a random ID and EDNS UDP size 1232.</summary>
    public Task<DnsResolution> ResolveAsync(DnsQuestion question, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(question);
        ushort id = unchecked((ushort)Random.Shared.Next(0, 65536));
        DnsMessage query = DnsMessage.CreateQuery(question.Name, question.Type, question.Class, id, recursionDesired: true, ednsUdpSize: 1232);
        return ResolveAsync(query, cancellationToken);
    }

    /// <summary>Convenience overload for an IN-class question about <paramref name="name"/>.</summary>
    public Task<DnsResolution> ResolveAsync(string name, DnsType type, CancellationToken cancellationToken = default) =>
        ResolveAsync(new DnsQuestion(name, type), cancellationToken);

    public async Task<DnsResolution> ResolveAsync(DnsMessage query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        Interlocked.Increment(ref _queries);
        DateTimeOffset now = _utcNow();

        if (query.IsResponse || query.OpCode != DnsOpCode.Query)
        {
            DnsMessage unsupported = DnsMessage.CreateResponse(query, DnsRCode.NotImplemented, includeEdns: false);
            return Finish(now, "", DnsType.A, DnsQueryOutcome.Failure, DnsQuerySource.Local, unsupported);
        }
        if (query.Questions.Count != 1)
        {
            DnsMessage malformed = DnsMessage.CreateResponse(query, DnsRCode.FormatError, includeEdns: false);
            string fallbackName = string.Empty;
            DnsType fallbackType = DnsType.A;
            if (query.Questions.Count > 0)
            {
                DnsQuestion first = query.Questions[0];
                DnsName.TryNormalize(first.Name, out fallbackName);
                fallbackType = first.Type;
            }
            return Finish(now, fallbackName, fallbackType, DnsQueryOutcome.Failure, DnsQuerySource.Local, malformed);
        }

        DnsQuestion question = query.Questions[0];
        if (!DnsName.TryNormalize(question.Name, out string domain))
        {
            DnsMessage malformed = DnsMessage.CreateResponse(query, DnsRCode.FormatError, includeEdns: false);
            return Finish(now, question.Name ?? string.Empty, question.Type, DnsQueryOutcome.Failure, DnsQuerySource.Local, malformed);
        }
        if (question.Class != DnsClass.IN)
        {
            DnsMessage unsupported = DnsMessage.CreateResponse(query, DnsRCode.NotImplemented, includeEdns: false);
            return Finish(now, domain, question.Type, DnsQueryOutcome.Failure, DnsQuerySource.Local, unsupported);
        }

        // IPv6 is off by default: AAAA never leaves the process and is answered non-affirmatively.
        if (question.Type == DnsType.AAAA && !_options.Ipv6Enabled)
        {
            DnsMessage empty = DnsMessage.CreateResponse(query, DnsRCode.NoError);
            return Finish(now, domain, question.Type, DnsQueryOutcome.Empty, DnsQuerySource.Local, empty);
        }

        // Static hosts always win (after the IPv6 gate), before policy/block rules and upstream.
        if (_hosts.TryGetValue(domain, out DnsHostEntry? host))
        {
            var hostAnswers = new List<DnsResourceRecord>();
            if (question.Type is DnsType.A or DnsType.AAAA)
            {
                foreach (IPAddress address in host.Addresses)
                {
                    bool ipv4 = address.AddressFamily == AddressFamily.InterNetwork;
                    if (question.Type == DnsType.A && ipv4)
                        hostAnswers.Add(DnsResourceRecord.A(domain, _options.HostTtlSeconds, address));
                    else if (question.Type == DnsType.AAAA && !ipv4)
                        hostAnswers.Add(DnsResourceRecord.Aaaa(domain, _options.HostTtlSeconds, address));
                }
            }
            DnsMessage hostResponse = DnsMessage.CreateResponse(query, DnsRCode.NoError, hostAnswers) with { AuthoritativeAnswer = true };
            Interlocked.Increment(ref _hostAnswers);
            return Finish(now, domain, question.Type, hostAnswers.Count > 0 ? DnsQueryOutcome.Success : DnsQueryOutcome.Empty, DnsQuerySource.Hosts, hostResponse);
        }

        DnsPolicyDecision decision = _policy.Evaluate(domain, question.Type);
        if (decision.Action == DnsPolicyAction.Block)
        {
            DnsMessage blocked = DnsMessage.CreateResponse(query, _options.BlockedRCode);
            Interlocked.Increment(ref _blocked);
            return Finish(now, domain, question.Type, DnsQueryOutcome.Blocked, DnsQuerySource.Blocked, blocked);
        }

        if (decision.Action == DnsPolicyAction.Proxy && _options.FakeIpEnabled && question.Type == DnsType.A)
        {
            // Acquire + dispose refreshes the mapping TTL without keeping the resolver as a lease holder;
            // flow layers may hold their own lease via FakeIpAllocator.TryAcquire to pin the mapping.
            FakeIpLease? lease = _allocator.TryAcquire(domain);
            if (lease is null)
            {
                var capacityFailure = new DnsProxyDnsFailure(
                    now, domain, question.Type, null, null, DnsRCode.ServerFailure, "fake-IP capacity exhausted");
                Volatile.Write(ref _lastProxyFailure, capacityFailure);
                DnsMessage exhausted = DnsMessage.CreateResponse(query, DnsRCode.ServerFailure);
                return Finish(now, domain, question.Type, DnsQueryOutcome.Failure, DnsQuerySource.FakeIp, exhausted);
            }
            IPAddress address = lease.Address;
            lease.Dispose();
            DnsMessage fake = DnsMessage.CreateResponse(
                query, DnsRCode.NoError, [DnsResourceRecord.A(domain, _allocator.Options.AnswerTtlSeconds, address)]);
            Interlocked.Increment(ref _fakeIpAnswers);
            return Finish(now, domain, question.Type, DnsQueryOutcome.Success, DnsQuerySource.FakeIp, fake);
        }

        if (decision.Action == DnsPolicyAction.Proxy && _options.FakeIpEnabled && _proxy.Length == 0 && question.Type != DnsType.A)
        {
            // Fake-IP mode allocates IPv4 only. Proxy-domain AAAA (when IPv6 is enabled) and other
            // non-address queries use configured proxy transports normally; only when that tier is empty
            // do they get a local NODATA response. Never synthesize a non-A address, cache it, or touch
            // the direct tier.
            DnsMessage filtered = DnsMessage.CreateResponse(query, DnsRCode.NoError);
            return Finish(now, domain, question.Type, DnsQueryOutcome.Empty, DnsQuerySource.FakeIp, filtered);
        }

        var key = new DnsCacheKey(domain, question.Type, question.Class);
        if (_cache.TryGet(key, out DnsMessage cached))
        {
            DnsMessage adapted = AdaptResponse(query, cached);
            Interlocked.Increment(ref _cacheHits);
            return Finish(now, domain, question.Type, Classify(adapted), DnsQuerySource.Cache, adapted);
        }

        bool direct = decision.Action == DnsPolicyAction.Direct;
        IDnsTransport[] transports = direct ? _direct : _proxy;
        UpstreamResult upstream = await QueryUpstreamAsync(transports, query, cancellationToken).ConfigureAwait(false);
        if (upstream.Response is null)
        {
            DnsQuerySource failureSource = direct ? DnsQuerySource.Direct : DnsQuerySource.Proxy;
            if (!direct)
            {
                var failure = new DnsProxyDnsFailure(
                    now, domain, question.Type, upstream.Transport, upstream.Error, upstream.RCode, upstream.Detail);
                Volatile.Write(ref _lastProxyFailure, failure);
            }
            DnsMessage failed = DnsMessage.CreateResponse(query, DnsRCode.ServerFailure);
            return Finish(now, domain, question.Type, DnsQueryOutcome.Failure, failureSource, failed);
        }

        DnsMessage accepted = AdaptResponse(query, upstream.Response);
        if (!direct && _options.FakeIpEnabled)
        {
            // Fake-IP only maps IPv4 A answers. Any real address in a proxy-tier answer would let the
            // client bypass that mapping and the associated domain rules, so remove address data before
            // caching or returning the response.
            accepted = FakeIpResponseSanitizer.StripRealAddresses(accepted);
        }
        _cache.TryStore(key, accepted);
        if (direct)
            Interlocked.Increment(ref _directAnswers);
        else
            Interlocked.Increment(ref _proxyAnswers);
        return Finish(now, domain, question.Type, Classify(accepted), direct ? DnsQuerySource.Direct : DnsQuerySource.Proxy, accepted);
    }

    private async ValueTask<UpstreamResult> QueryUpstreamAsync(
        IDnsTransport[] transports, DnsMessage request, CancellationToken cancellationToken)
    {
        if (transports.Length == 0)
            return new UpstreamResult(null, null, null, null, "No DNS transports are configured for this tier");

        string? lastTransport = null;
        DnsTransportError? lastError = null;
        DnsRCode? lastRCode = null;
        string lastDetail = "All DNS transports in this tier failed";

        foreach (IDnsTransport transport in transports)
        {
            lastTransport = transport.Name;
            lastError = null;
            lastRCode = null;
            try
            {
                DnsMessage response = await transport.SendAsync(request, cancellationToken).ConfigureAwait(false);
                DnsTransportValidator.EnsureValidResponse(request, response);
                if (response.Truncated)
                {
                    lastError = DnsTransportError.Protocol;
                    lastDetail = "Upstream response is truncated (TC set) and no stream transport followed";
                    continue;
                }
                if (response.RCode is not (DnsRCode.NoError or DnsRCode.NameError))
                {
                    lastRCode = response.RCode;
                    lastDetail = "Upstream DNS server returned RCODE " + ((int)response.RCode).ToString(CultureInfo.InvariantCulture);
                    continue;
                }
                if (response.HasCnameLoop(request.Questions[0].Name, _options.MaxCnameHops))
                {
                    lastError = DnsTransportError.Protocol;
                    lastDetail = "Upstream answer contains a CNAME loop";
                    continue;
                }
                return new UpstreamResult(response, transport.Name, null, response.RCode, string.Empty);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (DnsTransportException ex)
            {
                lastError = ex.Error;
                lastDetail = DescribeTransportError(ex.Error);
            }
            catch (OperationCanceledException)
            {
                lastError = DnsTransportError.Timeout;
                lastDetail = "DNS transport was canceled before returning an answer";
            }
            catch (IOException)
            {
                lastError = DnsTransportError.Io;
                lastDetail = "DNS transport I/O error";
            }
        }

        return new UpstreamResult(null, lastTransport, lastError, lastRCode, lastDetail);
    }

    private DnsResolution Finish(
        DateTimeOffset now, string domain, DnsType type, DnsQueryOutcome outcome, DnsQuerySource source, DnsMessage response)
    {
        _log?.Add(new DnsQueryLogEntry(now, domain, type, outcome, source));
        if (outcome == DnsQueryOutcome.Failure)
            Interlocked.Increment(ref _failures);
        else if (outcome == DnsQueryOutcome.Empty)
            Interlocked.Increment(ref _emptyAnswers);
        return new DnsResolution(response, outcome, source);
    }

    private static string DescribeTransportError(DnsTransportError error) => error switch
    {
        DnsTransportError.Timeout => "DNS transport timed out",
        DnsTransportError.ConnectionFailed => "DNS transport connection failed",
        DnsTransportError.Io => "DNS transport I/O error",
        DnsTransportError.Protocol => "DNS transport protocol error",
        DnsTransportError.HttpStatus => "DNS transport HTTP error",
        DnsTransportError.TlsAuthentication => "DNS transport TLS authentication failed",
        _ => "DNS transport error",
    };

    private static DnsQueryOutcome Classify(DnsMessage response)
    {
        if (response.RCode == DnsRCode.NameError)
            return DnsQueryOutcome.NameError;
        return response.Answers.Count == 0 ? DnsQueryOutcome.Empty : DnsQueryOutcome.Success;
    }

    private static DnsMessage AdaptResponse(DnsMessage request, DnsMessage response) => response with
    {
        Id = request.Id,
        IsResponse = true,
        RecursionDesired = request.RecursionDesired,
        CheckingDisabled = request.CheckingDisabled,
        RecursionAvailable = true,
        Questions = request.Questions.ToArray(),
    };

    private static IDnsTransport[] ValidateTransports(IReadOnlyList<IDnsTransport>? transports, DnsTransportTier expected)
    {
        if (transports is null)
            return [];
        var copy = new IDnsTransport[transports.Count];
        for (int i = 0; i < transports.Count; i++)
        {
            IDnsTransport? transport = transports[i];
            if (transport is null)
                throw new ArgumentException("Transport lists cannot contain null entries.", nameof(transports));
            if (transport.Tier != expected)
                throw new ArgumentException(
                    "Transport '" + transport.Name + "' declares tier " + transport.Tier + " and cannot be registered in the " + expected + " DNS transport pool.",
                    nameof(transports));
            copy[i] = transport;
        }
        return copy;
    }

    private static Dictionary<string, DnsHostEntry> BuildHosts(IReadOnlyList<DnsHostEntry>? entries)
    {
        var merged = new Dictionary<string, List<IPAddress>>(StringComparer.Ordinal);
        if (entries is not null)
        {
            foreach (DnsHostEntry? entry in entries)
            {
                if (entry is null)
                    throw new ArgumentException("Hosts cannot contain null entries.", nameof(entries));
                if (!DnsName.TryNormalize(entry.Name, out string name) || name == ".")
                    throw new ArgumentException("Host name '" + entry.Name + "' is not a valid non-root DNS name.", nameof(entries));
                if (entry.Addresses is null)
                    throw new ArgumentException("Host entries need an Addresses list (use an empty list for an explicit NODATA name).", nameof(entries));
                if (!merged.TryGetValue(name, out List<IPAddress>? addresses))
                {
                    addresses = new List<IPAddress>();
                    merged.Add(name, addresses);
                }
                foreach (IPAddress? address in entry.Addresses)
                {
                    if (address is null)
                        throw new ArgumentException("Host addresses cannot be null.", nameof(entries));
                    if (address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
                        throw new ArgumentException("Host addresses must be IPv4 or IPv6.", nameof(entries));
                    if (!addresses.Contains(address))
                        addresses.Add(address);
                }
            }
        }
        var result = new Dictionary<string, DnsHostEntry>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, List<IPAddress>> pair in merged)
            result.Add(pair.Key, new DnsHostEntry(pair.Key, pair.Value.ToArray()));
        return result;
    }

    private sealed record UpstreamResult(
        DnsMessage? Response, string? Transport, DnsTransportError? Error, DnsRCode? RCode, string Detail);

    /// <summary>Fixed-size metadata ring buffer.</summary>
    private sealed class QueryLog
    {
        private readonly DnsQueryLogEntry[] _items;
        private readonly object _gate = new();
        private int _next;
        private int _count;

        public QueryLog(int capacity) => _items = new DnsQueryLogEntry[capacity];

        public void Add(DnsQueryLogEntry entry)
        {
            lock (_gate)
            {
                _items[_next] = entry;
                _next = (_next + 1) % _items.Length;
                if (_count < _items.Length)
                    _count++;
            }
        }

        public DnsQueryLogEntry[] Snapshot()
        {
            lock (_gate)
            {
                var copy = new DnsQueryLogEntry[_count];
                int start = _next - _count;
                if (start < 0)
                    start += _items.Length;
                for (int i = 0; i < _count; i++)
                    copy[i] = _items[(start + i) % _items.Length];
                return copy;
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                Array.Clear(_items);
                _next = 0;
                _count = 0;
            }
        }
    }
}
