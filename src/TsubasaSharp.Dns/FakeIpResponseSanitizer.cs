using System.Buffers.Binary;

namespace TsubasaSharp.Dns;

/// <summary>
/// Removes real address data from proxy-tier DNS answers returned while fake-IP mode is active.
/// Fake-IP can only map IPv4 A answers, so any other real address in a response (A/AAAA records or
/// SVCB/HTTPS address hints) would let a client bypass the fake-IP domain-to-flow association.
/// </summary>
internal static class FakeIpResponseSanitizer
{
    private const ushort SvcbType = 64;
    private const ushort HttpsType = 65;
    private const ushort SvcParamIpv4Hint = 4;
    private const ushort SvcParamIpv6Hint = 6;

    internal static DnsMessage StripRealAddresses(DnsMessage response)
    {
        IReadOnlyList<DnsResourceRecord> answers = FilterSection(response.Answers);
        IReadOnlyList<DnsResourceRecord> authorities = FilterSection(response.Authorities);
        IReadOnlyList<DnsResourceRecord> additionals = FilterSection(response.Additionals);
        if (ReferenceEquals(answers, response.Answers) &&
            ReferenceEquals(authorities, response.Authorities) &&
            ReferenceEquals(additionals, response.Additionals))
        {
            return response;
        }

        return response with { Answers = answers, Authorities = authorities, Additionals = additionals };
    }

    private static IReadOnlyList<DnsResourceRecord> FilterSection(IReadOnlyList<DnsResourceRecord> records)
    {
        List<DnsResourceRecord>? filtered = null;
        for (int index = 0; index < records.Count; index++)
        {
            DnsResourceRecord record = records[index];
            DnsResourceRecord? replacement = record;
            if (record.Type is DnsType.A or DnsType.AAAA)
            {
                replacement = null;
            }
            else if ((ushort)record.Type is SvcbType or HttpsType)
            {
                replacement = TryStripAddressHints(record, out DnsResourceRecord? sanitized) ? sanitized : null;
            }

            if (ReferenceEquals(replacement, record))
            {
                filtered?.Add(record);
                continue;
            }

            if (filtered is null)
            {
                filtered = new List<DnsResourceRecord>(records.Count);
                for (int previous = 0; previous < index; previous++)
                    filtered.Add(records[previous]);
            }
            if (replacement is not null)
                filtered.Add(replacement);
        }

        return filtered?.ToArray() ?? records;
    }

    /// <summary>
    /// SVCB/HTTPS RDATA is kept raw by the codec: priority, uncompressed target name, then SvcParams.
    /// Strip the ipv4hint/ipv6hint parameters (keys 4 and 6). A record whose raw RDATA cannot be
    /// structurally validated is omitted rather than passed through with potential hints.
    /// </summary>
    private static bool TryStripAddressHints(DnsResourceRecord record, out DnsResourceRecord? sanitized)
    {
        sanitized = null;
        byte[]? raw = record.RawRData;
        if (raw is null || raw.Length < 3)
            return false;

        int offset = 2;
        if (!TrySkipUncompressedName(raw, ref offset) || offset > raw.Length)
            return false;
        int parametersStart = offset;
        bool removed = false;
        var kept = new List<(int Start, int Length)>();
        while (offset < raw.Length)
        {
            if (raw.Length - offset < 4)
                return false;
            ushort key = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(offset, 2));
            ushort length = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(offset + 2, 2));
            int parameterStart = offset;
            offset += 4;
            if (length > raw.Length - offset)
                return false;
            offset += length;
            if (key is SvcParamIpv4Hint or SvcParamIpv6Hint)
                removed = true;
            else
                kept.Add((parameterStart, offset - parameterStart));
        }

        if (!removed)
        {
            sanitized = record;
            return true;
        }

        int lengthTotal = parametersStart;
        foreach ((int _, int parameterLength) in kept)
            lengthTotal += parameterLength;
        byte[] stripped = new byte[lengthTotal];
        raw.AsSpan(0, parametersStart).CopyTo(stripped);
        int destination = parametersStart;
        foreach ((int start, int parameterLength) in kept)
        {
            raw.AsSpan(start, parameterLength).CopyTo(stripped.AsSpan(destination));
            destination += parameterLength;
        }
        sanitized = record with { RawRData = stripped };
        return true;
    }

    private static bool TrySkipUncompressedName(byte[] rdata, ref int offset)
    {
        while (true)
        {
            if (offset >= rdata.Length)
                return false;
            int labelLength = rdata[offset++];
            if (labelLength == 0)
                return true;
            // SVCB target names must not use DNS compression pointers.
            if (labelLength > 63 || rdata.Length - offset < labelLength)
                return false;
            offset += labelLength;
        }
    }
}
