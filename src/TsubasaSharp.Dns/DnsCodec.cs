using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Text;

namespace TsubasaSharp.Dns;

/// <summary>
/// DNS wire codec (RFC 1035 message format plus EDNS0 OPT records). Parsing is strictly bounded:
/// every read is range-checked, compression pointers must point backwards (so loops cannot
/// occur), and names are limited to 255 wire bytes / 63-byte labels. Serialization uses
/// deterministic name compression and refuses messages larger than 65535 bytes.
/// </summary>
public static class DnsCodec
{
    public const int HeaderLength = 12;
    public const int MaxMessageLength = 65535;
    private const int MaxCompressionOffset = 0x3FFF;

    public static DnsMessage Parse(ReadOnlySpan<byte> packet)
    {
        if (TryParse(packet, out DnsMessage? message, out DnsFormatException? error))
            return message;
        throw error!;
    }

    /// <summary>Parses without throwing for malformed input; returns false and an error instead.</summary>
    public static bool TryParse(
        ReadOnlySpan<byte> packet,
        [NotNullWhen(true)] out DnsMessage? message,
        [NotNullWhen(false)] out DnsFormatException? error)
    {
        try
        {
            message = ParseCore(packet);
            error = null;
            return true;
        }
        catch (DnsFormatException ex)
        {
            message = null;
            error = ex;
            return false;
        }
    }

    public static byte[] Serialize(DnsMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var writer = new Writer();
        writer.Write(message);
        return writer.ToArray();
    }

    private static DnsMessage ParseCore(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < HeaderLength)
            throw new DnsFormatException(DnsFormatError.HeaderTooShort, "The DNS message is shorter than the 12-byte header.", packet.Length);

        ushort id = BinaryPrimitives.ReadUInt16BigEndian(packet);
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2));
        int questionCount = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(4));
        int answerCount = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(6));
        int authorityCount = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(8));
        int additionalCount = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(10));

        // Minimum wire sizes: a question is a root name (1) + type + class (4) = 5 bytes;
        // a resource record is a root name (1) + type/class/ttl/rdlength (10) = 11 bytes.
        // Rejecting counts whose minimum cannot fit bounds every loop and allocation below.
        long minimumBytes = (long)questionCount * 5 + (long)(answerCount + authorityCount + additionalCount) * 11;
        if (HeaderLength + minimumBytes > packet.Length)
            throw new DnsFormatException(DnsFormatError.Truncated, "The header section counts cannot fit in the DNS message.");

        int offset = HeaderLength;
        var questions = new List<DnsQuestion>(questionCount);
        for (int i = 0; i < questionCount; i++)
        {
            string name = ReadName(packet, ref offset);
            EnsureAvailable(packet, offset, 4, "question");
            DnsType type = (DnsType)BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset));
            DnsClass @class = (DnsClass)BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset + 2));
            offset += 4;
            questions.Add(new DnsQuestion(name, type, @class));
        }

        DnsResourceRecord[] answers = ReadRecords(packet, ref offset, answerCount);
        DnsResourceRecord[] authorities = ReadRecords(packet, ref offset, authorityCount);
        DnsResourceRecord[] additionals = ReadRecords(packet, ref offset, additionalCount);

        if (offset != packet.Length)
            throw new DnsFormatException(DnsFormatError.TrailingData, "The DNS message contains trailing bytes after the last section.", offset);

        return new DnsMessage
        {
            Id = id,
            IsResponse = (flags & 0x8000) != 0,
            OpCode = (DnsOpCode)((flags >> 11) & 0xF),
            AuthoritativeAnswer = (flags & 0x0400) != 0,
            Truncated = (flags & 0x0200) != 0,
            RecursionDesired = (flags & 0x0100) != 0,
            RecursionAvailable = (flags & 0x0080) != 0,
            AuthenticatedData = (flags & 0x0020) != 0,
            CheckingDisabled = (flags & 0x0010) != 0,
            RCode = (DnsRCode)(flags & 0xF),
            Questions = questions.ToArray(),
            Answers = answers,
            Authorities = authorities,
            Additionals = additionals,
        };
    }

    private static DnsResourceRecord[] ReadRecords(ReadOnlySpan<byte> packet, ref int offset, int count)
    {
        if (count == 0)
            return [];
        var records = new List<DnsResourceRecord>(count);
        for (int i = 0; i < count; i++)
            records.Add(ReadRecord(packet, ref offset));
        return records.ToArray();
    }

    private static DnsResourceRecord ReadRecord(ReadOnlySpan<byte> packet, ref int offset)
    {
        int recordStart = offset;
        string name = ReadName(packet, ref offset);
        EnsureAvailable(packet, offset, 10, "resource record header");
        DnsType type = (DnsType)BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset));
        DnsClass @class = (DnsClass)BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset + 2));
        uint ttl = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(offset + 4));
        int rdLength = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset + 8));
        offset += 10;
        int rdataStart = offset;
        if (rdLength > packet.Length - offset)
            throw new DnsFormatException(DnsFormatError.Truncated, "RDATA extends past the end of the DNS message.", offset);
        int rdataEnd = offset + rdLength;

        DnsResourceRecord record;
        switch (type)
        {
            case DnsType.A:
                if (rdLength != 4)
                    throw RDataError(type, rdataStart, "An A record must carry exactly 4 bytes of RDATA.");
                record = DnsResourceRecord.A(name, ttl, new IPAddress(packet.Slice(rdataStart, 4))) with { Class = @class };
                break;

            case DnsType.AAAA:
                if (rdLength != 16)
                    throw RDataError(type, rdataStart, "An AAAA record must carry exactly 16 bytes of RDATA.");
                record = DnsResourceRecord.Aaaa(name, ttl, new IPAddress(packet.Slice(rdataStart, 16))) with { Class = @class };
                break;

            case DnsType.NS:
            case DnsType.CNAME:
            case DnsType.PTR:
            case DnsType.DNAME:
            {
                string target = ReadName(packet, ref rdataStart);
                if (rdataStart != rdataEnd)
                    throw RDataError(type, rdataStart, "A name-bearing record has trailing RDATA bytes.");
                record = type switch
                {
                    DnsType.NS => DnsResourceRecord.Ns(name, ttl, target),
                    DnsType.CNAME => DnsResourceRecord.Cname(name, ttl, target),
                    DnsType.PTR => DnsResourceRecord.Ptr(name, ttl, target),
                    _ => DnsResourceRecord.Dname(name, ttl, target),
                };
                record = record with { Class = @class };
                break;
            }

            case DnsType.MX:
            {
                if (rdLength < 3)
                    throw RDataError(type, rdataStart, "An MX record must carry a 2-byte preference and an exchange name.");
                ushort preference = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(rdataStart, 2));
                int position = rdataStart + 2;
                string exchange = ReadName(packet, ref position);
                if (position != rdataEnd)
                    throw RDataError(type, position, "An MX record has trailing RDATA bytes.");
                record = DnsResourceRecord.Mx(name, ttl, preference, exchange) with { Class = @class };
                break;
            }

            case DnsType.SRV:
            {
                if (rdLength < 7)
                    throw RDataError(type, rdataStart, "An SRV record must carry priority, weight, port and a target name.");
                ushort priority = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(rdataStart, 2));
                ushort weight = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(rdataStart + 2, 2));
                ushort port = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(rdataStart + 4, 2));
                int position = rdataStart + 6;
                string target = ReadName(packet, ref position);
                if (position != rdataEnd)
                    throw RDataError(type, position, "An SRV record has trailing RDATA bytes.");
                record = DnsResourceRecord.Srv(name, ttl, priority, weight, port, target) with { Class = @class };
                break;
            }

            case DnsType.SOA:
            {
                int position = rdataStart;
                string primary = ReadName(packet, ref position);
                string mailbox = ReadName(packet, ref position);
                if (position > rdataEnd - 20)
                    throw RDataError(type, position, "An SOA record must carry five 32-bit fields after its two names.");
                if (position + 20 != rdataEnd)
                    throw RDataError(type, position + 20, "An SOA record has trailing RDATA bytes.");
                uint serial = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(position, 4));
                uint refresh = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(position + 4, 4));
                uint retry = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(position + 8, 4));
                uint expire = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(position + 12, 4));
                uint minimum = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(position + 16, 4));
                record = DnsResourceRecord.Soa(name, ttl, new DnsSoaData(primary, mailbox, serial, refresh, retry, expire, minimum)) with { Class = @class };
                break;
            }

            case DnsType.TXT:
            {
                var chunks = new List<byte[]>();
                int position = rdataStart;
                while (position < rdataEnd)
                {
                    int length = packet[position];
                    position++;
                    if (length > rdataEnd - position)
                        throw RDataError(type, position, "A TXT character-string extends past the RDATA boundary.");
                    chunks.Add(packet.Slice(position, length).ToArray());
                    position += length;
                }
                record = DnsResourceRecord.TxtBytes(name, ttl, chunks.ToArray()) with { Class = @class };
                break;
            }

            case DnsType.OPT:
            {
                if (name != ".")
                    throw RDataError(type, recordStart, "The owner name of an OPT record must be the root.");
                var options = new List<DnsEdnsOption>();
                int position = rdataStart;
                while (position < rdataEnd)
                {
                    if (rdataEnd - position < 4)
                        throw RDataError(type, position, "An EDNS option header is truncated.");
                    ushort code = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(position, 2));
                    ushort length = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(position + 2, 2));
                    position += 4;
                    if (length > rdataEnd - position)
                        throw RDataError(type, position, "An EDNS option value extends past the RDATA boundary.");
                    options.Add(new DnsEdnsOption(code, packet.Slice(position, length).ToArray()));
                    position += length;
                }
                var edns = new DnsEdns(
                    UdpPayloadSize: (ushort)@class,
                    ExtendedRCode: (byte)(ttl >> 24),
                    Version: (byte)(ttl >> 16),
                    DnssecOk: (ttl & 0x8000) != 0,
                    Options: options.ToArray());
                record = DnsResourceRecord.Opt(edns) with { Class = @class, Ttl = ttl };
                break;
            }

            default:
                record = DnsResourceRecord.Raw(name, type, ttl, packet.Slice(rdataStart, rdLength), @class);
                break;
        }

        offset = rdataEnd;
        return record;
    }

    /// <summary>
    /// Reads a possibly compressed name starting at <paramref name="offset"/> and advances the
    /// offset past the name's on-wire encoding in the original stream. A pointer must target a
    /// strictly earlier byte, which makes every pointer chain finite; the jump counter is a
    /// second, independent guard.
    /// </summary>
    private static string ReadName(ReadOnlySpan<byte> packet, ref int offset)
    {
        int start = offset;
        int position = start;
        int end = -1;
        int total = 0;
        int jumps = 0;
        var labels = new List<byte[]>(4);

        while (true)
        {
            if (position >= packet.Length)
                throw new DnsFormatException(DnsFormatError.Truncated, "A DNS name extends past the end of the message.", position);
            int length = packet[position];
            if (length == 0)
            {
                total += 1;
                if (total > DnsName.MaxWireLength)
                    throw new DnsFormatException(DnsFormatError.NameTooLong, "The DNS name exceeds 255 wire bytes.", start);
                position += 1;
                if (end < 0)
                    end = position;
                break;
            }
            int labelKind = length & 0xC0;
            if (labelKind == 0xC0)
            {
                if (position + 1 >= packet.Length)
                    throw new DnsFormatException(DnsFormatError.Truncated, "A compression pointer is truncated.", position);
                int pointer = ((length & 0x3F) << 8) | packet[position + 1];
                if (pointer >= packet.Length)
                    throw new DnsFormatException(DnsFormatError.CompressionPointer, "A compression pointer points outside the message.", position);
                if (pointer >= position)
                    throw new DnsFormatException(DnsFormatError.CompressionLoop, "A compression pointer does not point to an earlier byte.", position);
                if (end < 0)
                    end = position + 2;
                jumps++;
                if (jumps > 127)
                    throw new DnsFormatException(DnsFormatError.CompressionLoop, "The DNS name uses too many compression pointers.", position);
                position = pointer;
                continue;
            }
            if (labelKind != 0)
                throw new DnsFormatException(DnsFormatError.InvalidLabel, "A DNS label uses a reserved length prefix.", position);
            if (length > DnsName.MaxLabelLength || position + 1 + length > packet.Length)
                throw new DnsFormatException(DnsFormatError.Truncated, "A DNS label extends past the end of the message.", position);
            total += length + 1;
            if (total + 1 > DnsName.MaxWireLength)
                throw new DnsFormatException(DnsFormatError.NameTooLong, "The DNS name exceeds 255 wire bytes.", start);
            labels.Add(packet.Slice(position + 1, length).ToArray());
            if (labels.Count > 127)
                throw new DnsFormatException(DnsFormatError.NameTooLong, "The DNS name has too many labels.", start);
            position += 1 + length;
        }

        offset = end;
        return DnsName.Format(labels);
    }

    private static void EnsureAvailable(ReadOnlySpan<byte> packet, int offset, int count, string what)
    {
        if (offset < 0 || count > packet.Length - offset)
            throw new DnsFormatException(DnsFormatError.Truncated, "The DNS message is truncated inside a " + what + ".", offset);
    }

    private static DnsFormatException RDataError(DnsType type, int offset, string message) =>
        new(DnsFormatError.MalformedRData, message + " (" + type + ")", offset);

    private sealed class Writer
    {
        private byte[] _buffer = new byte[512];
        private int _length;
        private readonly Dictionary<string, int> _compression = new(StringComparer.Ordinal);

        public byte[] ToArray() => _buffer.AsSpan(0, _length).ToArray();

        public void Write(DnsMessage message)
        {
            int questionCount = message.Questions?.Count ?? 0;
            int answerCount = message.Answers?.Count ?? 0;
            int authorityCount = message.Authorities?.Count ?? 0;
            int additionalCount = message.Additionals?.Count ?? 0;
            if (questionCount > ushort.MaxValue || answerCount > ushort.MaxValue
                || authorityCount > ushort.MaxValue || additionalCount > ushort.MaxValue)
                throw new DnsFormatException(DnsFormatError.TooManyRecords, "A DNS section cannot contain more than 65535 entries.");

            Ensure(HeaderLength);
            _length = HeaderLength;
            ushort flags = 0;
            if (message.IsResponse) flags |= 0x8000;
            flags |= (ushort)(((int)message.OpCode & 0xF) << 11);
            if (message.AuthoritativeAnswer) flags |= 0x0400;
            if (message.Truncated) flags |= 0x0200;
            if (message.RecursionDesired) flags |= 0x0100;
            if (message.RecursionAvailable) flags |= 0x0080;
            if (message.AuthenticatedData) flags |= 0x0020;
            if (message.CheckingDisabled) flags |= 0x0010;
            flags |= (ushort)((int)message.RCode & 0xF);
            BinaryPrimitives.WriteUInt16BigEndian(_buffer.AsSpan(0, 2), message.Id);
            BinaryPrimitives.WriteUInt16BigEndian(_buffer.AsSpan(2, 2), flags);
            BinaryPrimitives.WriteUInt16BigEndian(_buffer.AsSpan(4, 2), (ushort)questionCount);
            BinaryPrimitives.WriteUInt16BigEndian(_buffer.AsSpan(6, 2), (ushort)answerCount);
            BinaryPrimitives.WriteUInt16BigEndian(_buffer.AsSpan(8, 2), (ushort)authorityCount);
            BinaryPrimitives.WriteUInt16BigEndian(_buffer.AsSpan(10, 2), (ushort)additionalCount);

            if (message.Questions is not null)
            {
                foreach (DnsQuestion question in message.Questions)
                {
                    if (question is null)
                        throw new DnsFormatException(DnsFormatError.MalformedRecord, "A null question is not allowed.");
                    WriteName(DnsName.Parse(question.Name), compress: true);
                    WriteUInt16((ushort)question.Type);
                    WriteUInt16((ushort)question.Class);
                }
            }
            if (message.Answers is not null)
            {
                foreach (DnsResourceRecord record in message.Answers)
                    WriteRecord(record);
            }
            if (message.Authorities is not null)
            {
                foreach (DnsResourceRecord record in message.Authorities)
                    WriteRecord(record);
            }
            if (message.Additionals is not null)
            {
                foreach (DnsResourceRecord record in message.Additionals)
                    WriteRecord(record);
            }
        }

        private void WriteRecord(DnsResourceRecord? record)
        {
            if (record is null)
                throw new DnsFormatException(DnsFormatError.MalformedRecord, "A null resource record is not allowed.");
            if (record.Type == DnsType.OPT)
            {
                if (record.Name is null || DnsName.Parse(record.Name).Length != 0)
                    throw new DnsFormatException(DnsFormatError.MalformedRData, "The owner name of an OPT record must be the root.");
                WriteByte(0);
            }
            else
            {
                WriteName(DnsName.Parse(record.Name), compress: true);
            }
            WriteUInt16((ushort)record.Type);

            if (record.Type == DnsType.OPT)
            {
                DnsEdns edns = record.Edns
                    ?? throw new DnsFormatException(DnsFormatError.MalformedRData, "An OPT record requires an Edns payload.");
                WriteUInt16(edns.UdpPayloadSize);
                uint ttl = ((uint)edns.ExtendedRCode << 24) | ((uint)edns.Version << 16) | (edns.DnssecOk ? 0x8000u : 0u);
                WriteUInt32(ttl);
                int lengthPosition = _length;
                WriteUInt16(0);
                int rdataStart = _length;
                if (edns.Options is not null)
                {
                    foreach (DnsEdnsOption? option in edns.Options)
                    {
                        if (option is null || option.Data is null)
                            throw new DnsFormatException(DnsFormatError.MalformedRData, "An EDNS option cannot be null and must carry a data array.");
                        if (option.Data.Length > ushort.MaxValue)
                            throw new DnsFormatException(DnsFormatError.MalformedRData, "An EDNS option cannot exceed 65535 bytes.");
                        WriteUInt16(option.Code);
                        WriteUInt16((ushort)option.Data.Length);
                        WriteBytes(option.Data);
                    }
                }
                PatchRDataLength(lengthPosition, rdataStart);
                return;
            }

            WriteUInt16((ushort)record.Class);
            WriteUInt32(record.Ttl);
            int rdLengthPosition = _length;
            WriteUInt16(0);
            int dataStart = _length;

            if (record.RawRData is not null)
            {
                WriteBytes(record.RawRData);
            }
            else
            {
                switch (record.Type)
                {
                    case DnsType.A:
                    {
                        IPAddress address = record.Address
                            ?? throw new DnsFormatException(DnsFormatError.MalformedRData, "An A record requires an IPv4 Address.");
                        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                            throw new DnsFormatException(DnsFormatError.MalformedRData, "An A record requires an IPv4 Address.");
                        WriteBytes(address.GetAddressBytes());
                        break;
                    }
                    case DnsType.AAAA:
                    {
                        IPAddress address = record.Address
                            ?? throw new DnsFormatException(DnsFormatError.MalformedRData, "An AAAA record requires an IPv6 Address.");
                        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                            throw new DnsFormatException(DnsFormatError.MalformedRData, "An AAAA record requires an IPv6 Address.");
                        WriteBytes(address.GetAddressBytes());
                        break;
                    }
                    case DnsType.NS:
                    case DnsType.CNAME:
                    case DnsType.PTR:
                        WriteName(DnsName.Parse(RequireDomain(record)), compress: true);
                        break;
                    case DnsType.DNAME:
                        // RFC 6672: the DNAME target must not be compressed.
                        WriteName(DnsName.Parse(RequireDomain(record)), compress: false);
                        break;
                    case DnsType.MX:
                    {
                        DnsMxData mx = record.MxData
                            ?? throw new DnsFormatException(DnsFormatError.MalformedRData, "An MX record requires Mx data.");
                        WriteUInt16(mx.Preference);
                        WriteName(DnsName.Parse(mx.Exchange), compress: true);
                        break;
                    }
                    case DnsType.SRV:
                    {
                        DnsSrvData srv = record.SrvData
                            ?? throw new DnsFormatException(DnsFormatError.MalformedRData, "An SRV record requires Srv data.");
                        WriteUInt16(srv.Priority);
                        WriteUInt16(srv.Weight);
                        WriteUInt16(srv.Port);
                        // RFC 2782: the target name must not be compressed.
                        WriteName(DnsName.Parse(srv.Target), compress: false);
                        break;
                    }
                    case DnsType.SOA:
                    {
                        DnsSoaData soa = record.SoaData
                            ?? throw new DnsFormatException(DnsFormatError.MalformedRData, "An SOA record requires Soa data.");
                        WriteName(DnsName.Parse(soa.PrimaryNameServer), compress: true);
                        WriteName(DnsName.Parse(soa.ResponsibleMailbox), compress: true);
                        WriteUInt32(soa.Serial);
                        WriteUInt32(soa.Refresh);
                        WriteUInt32(soa.Retry);
                        WriteUInt32(soa.Expire);
                        WriteUInt32(soa.Minimum);
                        break;
                    }
                    case DnsType.TXT:
                    {
                        IReadOnlyList<byte[]> chunks = record.TxtChunks
                            ?? throw new DnsFormatException(DnsFormatError.MalformedRData, "A TXT record requires TxtChunks.");
                        foreach (byte[]? chunk in chunks)
                        {
                            if (chunk is null || chunk.Length > 255)
                                throw new DnsFormatException(DnsFormatError.MalformedRData, "A TXT character-string must be 0 to 255 bytes.");
                            WriteByte((byte)chunk.Length);
                            WriteBytes(chunk);
                        }
                        break;
                    }
                    default:
                        throw new DnsFormatException(DnsFormatError.MalformedRData, "No RDATA was supplied for a " + record.Type + " record.");
                }
            }
            PatchRDataLength(rdLengthPosition, dataStart);
        }

        private static string RequireDomain(DnsResourceRecord record) =>
            record.DomainName ?? throw new DnsFormatException(DnsFormatError.MalformedRData, record.Type + " record requires DomainName.");

        private void PatchRDataLength(int lengthPosition, int dataStart)
        {
            int length = _length - dataStart;
            if (length > ushort.MaxValue)
                throw new DnsFormatException(DnsFormatError.MessageTooLarge, "RDATA cannot exceed 65535 bytes.");
            BinaryPrimitives.WriteUInt16BigEndian(_buffer.AsSpan(lengthPosition, 2), (ushort)length);
        }

        private void WriteName(byte[][] labels, bool compress)
        {
            for (int i = 0; i < labels.Length; i++)
            {
                if (compress)
                {
                    string key = SuffixKey(labels, i);
                    if (_compression.TryGetValue(key, out int pointer))
                    {
                        WriteUInt16((ushort)(0xC000 | pointer));
                        return;
                    }
                    if (_length <= MaxCompressionOffset)
                        _compression[key] = _length;
                }
                byte[] label = labels[i];
                if (label.Length is 0 or > DnsName.MaxLabelLength)
                    throw new DnsFormatException(DnsFormatError.InvalidLabel, "A DNS label must contain 1 to 63 bytes.");
                WriteByte((byte)label.Length);
                WriteBytes(label);
            }
            WriteByte(0);
        }

        private static string SuffixKey(byte[][] labels, int from)
        {
            var builder = new StringBuilder();
            for (int i = from; i < labels.Length; i++)
            {
                if (i > from)
                    builder.Append('.');
                builder.Append(DnsName.EscapeLabel(labels[i], lowercase: true));
            }
            return builder.ToString();
        }

        private void Ensure(int needed)
        {
            long required = (long)_length + needed;
            if (required > MaxMessageLength)
                throw new DnsFormatException(DnsFormatError.MessageTooLarge, "The DNS message exceeds 65535 bytes.");
            if (required <= _buffer.Length)
                return;
            int capacity = _buffer.Length;
            while (capacity < required)
                capacity = (int)Math.Min(MaxMessageLength, (long)capacity * 2);
            Array.Resize(ref _buffer, capacity);
        }

        private void WriteByte(byte value)
        {
            Ensure(1);
            _buffer[_length++] = value;
        }

        private void WriteUInt16(ushort value)
        {
            Ensure(2);
            BinaryPrimitives.WriteUInt16BigEndian(_buffer.AsSpan(_length, 2), value);
            _length += 2;
        }

        private void WriteUInt32(uint value)
        {
            Ensure(4);
            BinaryPrimitives.WriteUInt32BigEndian(_buffer.AsSpan(_length, 4), value);
            _length += 4;
        }

        private void WriteBytes(ReadOnlySpan<byte> value)
        {
            if (value.Length == 0)
                return;
            Ensure(value.Length);
            value.CopyTo(_buffer.AsSpan(_length, value.Length));
            _length += value.Length;
        }
    }
}
