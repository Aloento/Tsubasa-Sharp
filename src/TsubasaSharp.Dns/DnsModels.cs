using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TsubasaSharp.Dns;

public sealed record DnsQuestion(string Name, DnsType Type, DnsClass Class = DnsClass.IN);

public sealed record DnsSrvData(ushort Priority, ushort Weight, ushort Port, string Target);

public sealed record DnsMxData(ushort Preference, string Exchange);

public sealed record DnsSoaData(
    string PrimaryNameServer, string ResponsibleMailbox,
    uint Serial, uint Refresh, uint Retry, uint Expire, uint Minimum);

/// <summary>One EDNS0 option (code, opaque data). Unknown option codes are preserved.</summary>
public sealed record DnsEdnsOption(ushort Code, byte[] Data);

/// <summary>EDNS0 pseudo-record payload: UDP payload size, extended RCODE, version, DO flag and options.</summary>
public sealed record DnsEdns(
    ushort UdpPayloadSize = 1232,
    byte ExtendedRCode = 0,
    byte Version = 0,
    bool DnssecOk = false,
    IReadOnlyList<DnsEdnsOption>? Options = null)
{
    public static DnsEdns Default { get; } = new();
}

/// <summary>
/// One resource record. Known types carry a typed payload (Address, DomainName, Srv, Mx, Soa,
/// TxtChunks, Edns); unknown types carry RawRData verbatim. Setting RawRData writes those bytes
/// verbatim for any non-OPT type. Records are immutable by convention: payload arrays are
/// shared, and callers must replace rather than mutate them.
/// </summary>
public sealed record DnsResourceRecord
{
    public required string Name { get; init; }
    public required DnsType Type { get; init; }
    public DnsClass Class { get; init; } = DnsClass.IN;
    public uint Ttl { get; init; }

    /// <summary>A or AAAA payload.</summary>
    public IPAddress? Address { get; init; }

    /// <summary>Target name of NS, CNAME, PTR or DNAME.</summary>
    public string? DomainName { get; init; }

    public DnsSrvData? SrvData { get; init; }
    public DnsMxData? MxData { get; init; }
    public DnsSoaData? SoaData { get; init; }

    /// <summary>TXT character-strings as raw octets, each 0..255 bytes.</summary>
    public IReadOnlyList<byte[]>? TxtChunks { get; init; }

    /// <summary>OPT (EDNS0) payload when <see cref="Type"/> is OPT.</summary>
    public DnsEdns? Edns { get; init; }

    /// <summary>Opaque RDATA for types without a typed payload, preserved byte-for-byte.</summary>
    public byte[]? RawRData { get; init; }

    public bool IsOpt => Type == DnsType.OPT;

    public static DnsResourceRecord A(string name, uint ttl, IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("An A record requires an IPv4 address.", nameof(address));
        return new DnsResourceRecord { Name = CheckName(name), Type = DnsType.A, Ttl = ttl, Address = address };
    }

    public static DnsResourceRecord Aaaa(string name, uint ttl, IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            throw new ArgumentException("An AAAA record requires an IPv6 address.", nameof(address));
        return new DnsResourceRecord { Name = CheckName(name), Type = DnsType.AAAA, Ttl = ttl, Address = address };
    }

    public static DnsResourceRecord Ns(string name, uint ttl, string target) =>
        new() { Name = CheckName(name), Type = DnsType.NS, Ttl = ttl, DomainName = CheckName(target) };

    public static DnsResourceRecord Cname(string name, uint ttl, string target) =>
        new() { Name = CheckName(name), Type = DnsType.CNAME, Ttl = ttl, DomainName = CheckName(target) };

    public static DnsResourceRecord Ptr(string name, uint ttl, string target) =>
        new() { Name = CheckName(name), Type = DnsType.PTR, Ttl = ttl, DomainName = CheckName(target) };

    public static DnsResourceRecord Dname(string name, uint ttl, string target) =>
        new() { Name = CheckName(name), Type = DnsType.DNAME, Ttl = ttl, DomainName = CheckName(target) };

    public static DnsResourceRecord Mx(string name, uint ttl, ushort preference, string exchange) =>
        new() { Name = CheckName(name), Type = DnsType.MX, Ttl = ttl, MxData = new DnsMxData(preference, CheckName(exchange)) };

    public static DnsResourceRecord Srv(string name, uint ttl, ushort priority, ushort weight, ushort port, string target) =>
        new() { Name = CheckName(name), Type = DnsType.SRV, Ttl = ttl, SrvData = new DnsSrvData(priority, weight, port, CheckName(target)) };

    public static DnsResourceRecord Soa(string name, uint ttl, DnsSoaData soa)
    {
        ArgumentNullException.ThrowIfNull(soa);
        CheckName(soa.PrimaryNameServer);
        CheckName(soa.ResponsibleMailbox);
        return new DnsResourceRecord { Name = CheckName(name), Type = DnsType.SOA, Ttl = ttl, SoaData = soa };
    }

    /// <summary>Builds a TXT record from UTF-8 strings. Each string must fit in one 255-byte character-string.</summary>
    public static DnsResourceRecord Txt(string name, uint ttl, params string[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        byte[][] chunks = new byte[values.Length][];
        for (int i = 0; i < values.Length; i++)
        {
            ArgumentNullException.ThrowIfNull(values[i], nameof(values));
            byte[] bytes = Encoding.UTF8.GetBytes(values[i]);
            if (bytes.Length > 255)
                throw new ArgumentException("A TXT character-string cannot exceed 255 bytes.", nameof(values));
            chunks[i] = bytes;
        }
        return TxtBytes(name, ttl, chunks);
    }

    public static DnsResourceRecord TxtBytes(string name, uint ttl, params byte[][] chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        var copy = new byte[chunks.Length][];
        for (int i = 0; i < chunks.Length; i++)
        {
            ArgumentNullException.ThrowIfNull(chunks[i], nameof(chunks));
            if (chunks[i].Length > 255)
                throw new ArgumentException("A TXT character-string cannot exceed 255 bytes.", nameof(chunks));
            copy[i] = chunks[i].ToArray();
        }
        return new DnsResourceRecord { Name = CheckName(name), Type = DnsType.TXT, Ttl = ttl, TxtChunks = copy };
    }

    public static DnsResourceRecord Opt(DnsEdns? edns = null)
    {
        DnsEdns value = edns ?? DnsEdns.Default;
        uint ttl = ((uint)value.ExtendedRCode << 24) | ((uint)value.Version << 16) | (value.DnssecOk ? 0x8000u : 0u);
        return new DnsResourceRecord
        {
            Name = ".",
            Type = DnsType.OPT,
            Class = (DnsClass)value.UdpPayloadSize,
            Ttl = ttl,
            Edns = value,
        };
    }

    public static DnsResourceRecord Opt(ushort udpPayloadSize, bool dnssecOk = false, params DnsEdnsOption[]? options) =>
        Opt(new DnsEdns(udpPayloadSize, 0, 0, dnssecOk, options));

    /// <summary>Builds a record whose RDATA bytes are preserved verbatim (e.g. a type this library does not parse).</summary>
    public static DnsResourceRecord Raw(string name, DnsType type, uint ttl, ReadOnlySpan<byte> rdata, DnsClass @class = DnsClass.IN)
    {
        if (type == DnsType.OPT)
            throw new ArgumentException("Use the Opt factory for OPT records.", nameof(type));
        return new DnsResourceRecord { Name = CheckName(name), Type = type, Class = @class, Ttl = ttl, RawRData = rdata.ToArray() };
    }

    private static string CheckName(string name)
    {
        if (!DnsName.IsValid(name))
            throw new DnsFormatException(DnsFormatError.InvalidName, "The DNS name is not a valid ASCII presentation name.");
        return name;
    }
}

/// <summary>
/// An immutable-by-convention DNS message. Lists are treated as read-only by the codec; the
/// parser always produces arrays. Unknown RRs are preserved; see <see cref="DnsResourceRecord"/>.
/// </summary>
public sealed record DnsMessage
{
    public ushort Id { get; init; }
    public bool IsResponse { get; init; }
    public DnsOpCode OpCode { get; init; } = DnsOpCode.Query;
    public bool AuthoritativeAnswer { get; init; }
    public bool Truncated { get; init; }
    public bool RecursionDesired { get; init; } = true;
    public bool RecursionAvailable { get; init; }
    public bool AuthenticatedData { get; init; }
    public bool CheckingDisabled { get; init; }
    public DnsRCode RCode { get; init; } = DnsRCode.NoError;

    public IReadOnlyList<DnsQuestion> Questions { get; init; } = Array.Empty<DnsQuestion>();
    public IReadOnlyList<DnsResourceRecord> Answers { get; init; } = Array.Empty<DnsResourceRecord>();
    public IReadOnlyList<DnsResourceRecord> Authorities { get; init; } = Array.Empty<DnsResourceRecord>();
    public IReadOnlyList<DnsResourceRecord> Additionals { get; init; } = Array.Empty<DnsResourceRecord>();

    /// <summary>The first OPT record in the additional section, if any.</summary>
    public DnsResourceRecord? FindOpt()
    {
        foreach (DnsResourceRecord record in Additionals)
        {
            if (record.Type == DnsType.OPT)
                return record;
        }
        return null;
    }

    /// <summary>Header RCODE combined with the OPT extended RCODE: (extended &lt;&lt; 4) | header.</summary>
    public int FullRCode
    {
        get
        {
            int extended = FindOpt()?.Edns?.ExtendedRCode ?? 0;
            return ((int)RCode & 0xF) | (extended << 4);
        }
    }

    /// <summary>First answer record of the given type, or null.</summary>
    public DnsResourceRecord? FirstAnswer(DnsType type)
    {
        foreach (DnsResourceRecord record in Answers)
        {
            if (record.Type == type)
                return record;
        }
        return null;
    }

    public IReadOnlyList<DnsResourceRecord> AnswersOfType(DnsType type)
    {
        var matches = new List<DnsResourceRecord>();
        foreach (DnsResourceRecord record in Answers)
        {
            if (record.Type == type)
                matches.Add(record);
        }
        return matches;
    }

    /// <summary>Addresses of A or AAAA answers (no CNAME following; use <see cref="GetCnameChain"/> for that).</summary>
    public IReadOnlyList<IPAddress> GetAddresses(DnsType type = DnsType.A)
    {
        var addresses = new List<IPAddress>();
        foreach (DnsResourceRecord record in Answers)
        {
            if (record.Type == type && record.Address is not null)
                addresses.Add(record.Address);
        }
        return addresses;
    }

    /// <summary>Target of the first CNAME answer owned by <paramref name="name"/>, or null.</summary>
    public string? FindCnameTarget(string name)
    {
        if (!DnsName.TryNormalize(name, out string wanted))
            return null;
        foreach (DnsResourceRecord record in Answers)
        {
            if (record.Type != DnsType.CNAME || record.DomainName is null)
                continue;
            if (DnsName.TryNormalize(record.Name, out string owner) && string.Equals(owner, wanted, StringComparison.Ordinal))
                return record.DomainName;
        }
        return null;
    }

    /// <summary>
    /// Follows CNAME answers from <paramref name="startName"/> in order. Stops at the hop limit,
    /// at a missing link, or before a target that would repeat (so a CNAME loop cannot spin).
    /// </summary>
    public IReadOnlyList<string> GetCnameChain(string startName, int maxHops = 16)
    {
        if (maxHops < 0)
            throw new ArgumentOutOfRangeException(nameof(maxHops));
        var chain = new List<string>();
        if (!DnsName.TryNormalize(startName, out string current))
            return chain;
        var visited = new HashSet<string>(StringComparer.Ordinal) { current };
        for (int hop = 0; hop < maxHops; hop++)
        {
            string? target = FindCnameTarget(current);
            if (target is null || !DnsName.TryNormalize(target, out string next) || !visited.Add(next))
                break;
            chain.Add(target);
            current = next;
        }
        return chain;
    }

    /// <summary>
    /// True when following CNAME answers from <paramref name="startName"/> revisits a name or exceeds
    /// <paramref name="maxHops"/>. Useful to reject looping upstream answers before caching them.
    /// </summary>
    public bool HasCnameLoop(string startName, int maxHops = 32)
    {
        if (maxHops < 0)
            throw new ArgumentOutOfRangeException(nameof(maxHops));
        if (!DnsName.TryNormalize(startName, out string current))
            return false;
        var visited = new HashSet<string>(StringComparer.Ordinal) { current };
        int hops = 0;
        while (true)
        {
            string? target = FindCnameTarget(current);
            if (target is null)
                return false;
            if (!DnsName.TryNormalize(target, out string next))
                return false;
            if (!visited.Add(next))
                return true;
            if (++hops > maxHops)
                return true;
            current = next;
        }
    }

    /// <summary>Minimum TTL among answer records, or null if there are no answers.</summary>
    public uint? MinimumAnswerTtl()
    {
        uint? minimum = null;
        foreach (DnsResourceRecord record in Answers)
        {
            if (record.Type == DnsType.OPT)
                continue;
            minimum = minimum is null ? record.Ttl : Math.Min(minimum.Value, record.Ttl);
        }
        return minimum;
    }

    /// <summary>Copies the section list containers so later edits to this message's lists do not affect the copy.</summary>
    public DnsMessage Copy() => this with
    {
        Questions = Questions.ToArray(),
        Answers = Answers.ToArray(),
        Authorities = Authorities.ToArray(),
        Additionals = Additionals.ToArray(),
    };

    /// <summary>Builds a recursive query. A trailing dot in <paramref name="name"/> is accepted; the question name is normalized.</summary>
    public static DnsMessage CreateQuery(
        string name, DnsType type, DnsClass @class = DnsClass.IN, ushort id = 0,
        bool recursionDesired = true, ushort? ednsUdpSize = null, bool dnssecOk = false)
    {
        string normalized = DnsName.Normalize(name);
        IReadOnlyList<DnsResourceRecord> additionals = ednsUdpSize is ushort udpSize
            ? [DnsResourceRecord.Opt(udpSize, dnssecOk)]
            : Array.Empty<DnsResourceRecord>();
        return new DnsMessage
        {
            Id = id,
            IsResponse = false,
            OpCode = DnsOpCode.Query,
            RecursionDesired = recursionDesired,
            Questions = [new DnsQuestion(normalized, type, @class)],
            Additionals = additionals,
        };
    }

    /// <summary>
    /// Builds a recursive response for <paramref name="query"/>: echoes ID, opcode and questions,
    /// mirrors RD/CD, sets QR and RA, and (if the query carried OPT and <paramref name="includeEdns"/>
    /// is true and <paramref name="additionals"/> has no OPT) appends a bare OPT record.
    /// </summary>
    public static DnsMessage CreateResponse(
        DnsMessage query, DnsRCode rcode = DnsRCode.NoError,
        IReadOnlyList<DnsResourceRecord>? answers = null,
        IReadOnlyList<DnsResourceRecord>? authorities = null,
        IReadOnlyList<DnsResourceRecord>? additionals = null,
        bool includeEdns = true, ushort ednsUdpSize = 1232)
    {
        ArgumentNullException.ThrowIfNull(query);
        var extras = new List<DnsResourceRecord>();
        bool hasOpt = false;
        if (additionals is not null)
        {
            foreach (DnsResourceRecord record in additionals)
            {
                extras.Add(record);
                if (record.Type == DnsType.OPT)
                    hasOpt = true;
            }
        }
        if (includeEdns && !hasOpt && query.FindOpt() is not null)
            extras.Add(DnsResourceRecord.Opt(ednsUdpSize));
        return new DnsMessage
        {
            Id = query.Id,
            IsResponse = true,
            OpCode = query.OpCode,
            RecursionDesired = query.RecursionDesired,
            RecursionAvailable = true,
            CheckingDisabled = query.CheckingDisabled,
            RCode = rcode,
            Questions = query.Questions.ToArray(),
            Answers = answers?.ToArray() ?? Array.Empty<DnsResourceRecord>(),
            Authorities = authorities?.ToArray() ?? Array.Empty<DnsResourceRecord>(),
            Additionals = extras.ToArray(),
        };
    }
}
