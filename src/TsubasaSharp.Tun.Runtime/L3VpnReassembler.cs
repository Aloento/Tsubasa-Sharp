using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using TsubasaSharp.L3Vpn;

namespace TsubasaSharp.Tun.Runtime;

public enum L3VpnReassemblyStatus
{
    /// <summary>The packet was not a fragment and passes through unchanged.</summary>
    NotFragmented = 0,
    /// <summary>The fragment completed a datagram; the reassembled packet is returned.</summary>
    Completed,
    /// <summary>The fragment was stored and more fragments are needed.</summary>
    Pending,
    /// <summary>The fragment or its datagram was invalid, oversized, overlapping or over a bound and was dropped.</summary>
    Dropped,
}

public readonly record struct L3VpnReassemblyResult(L3VpnReassemblyStatus Status, byte[]? Packet)
{
    public static L3VpnReassemblyResult PassThrough => new(L3VpnReassemblyStatus.NotFragmented, null);
    public static L3VpnReassemblyResult Pending => new(L3VpnReassemblyStatus.Pending, null);
    public static L3VpnReassemblyResult Dropped => new(L3VpnReassemblyStatus.Dropped, null);
}

public readonly record struct L3VpnReassemblySnapshot(
    int PendingDatagrams,
    long CompletedDatagrams,
    long DroppedDatagrams,
    long ExpiredDatagrams,
    long DuplicateOverlapDrops);

/// <summary>
/// Bounded IPv4/IPv6 fragment reassembly for the userspace Layer 3 forwarder. Assemblies are keyed by
/// source, destination, protocol and identification; overlapping fragments drop the whole datagram
/// (RFC 5722 style), the maximum reassembled size is bounded, and inactive entries expire after the
/// configured lifetime or when the datagram/fragment budget is exceeded. All methods are thread-safe.
/// </summary>
public sealed class L3VpnReassembler
{
    public const int DefaultMaxDatagrams = 64;
    public const int DefaultMaxFragmentsPerDatagram = 128;
    public const int DefaultLifetimeSeconds = 30;

    private sealed class Assembly
    {
        public required FragmentKey Key;
        public required DateTimeOffset CreatedAt;
        public readonly List<(int Offset, byte[] Data)> Parts = [];
        public byte[]? FirstPacket;
        public int? TotalPayloadLength;
        public int FragmentCount;
        public int PayloadBytes;
    }

    private readonly record struct FragmentKey(
        AddressFamily Family,
        IPAddress Source,
        IPAddress Destination,
        byte Protocol,
        uint Identification);

    private readonly object _gate = new();
    private readonly Dictionary<FragmentKey, Assembly> _assemblies = new();
    private readonly int _maxDatagrams;
    private readonly int _maxFragments;
    private readonly int _maxPacketBytes;
    private readonly TimeSpan _lifetime;
    private readonly TimeProvider _time;
    private long _completed;
    private long _dropped;
    private long _expired;
    private long _overlapDrops;

    public L3VpnReassembler(
        int maxPacketBytes = L3VpnProtocol.MaxPacketBytes,
        int maxDatagrams = DefaultMaxDatagrams,
        int maxFragmentsPerDatagram = DefaultMaxFragmentsPerDatagram,
        TimeSpan? lifetime = null,
        TimeProvider? time = null)
    {
        if (maxPacketBytes is < L3VpnProtocol.MinPacketBytes or > L3VpnProtocol.MaxPacketBytes)
            throw new ArgumentOutOfRangeException(nameof(maxPacketBytes));
        if (maxDatagrams < 1) throw new ArgumentOutOfRangeException(nameof(maxDatagrams));
        if (maxFragmentsPerDatagram < 1) throw new ArgumentOutOfRangeException(nameof(maxFragmentsPerDatagram));
        TimeSpan effectiveLifetime = lifetime ?? TimeSpan.FromSeconds(DefaultLifetimeSeconds);
        if (effectiveLifetime <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(lifetime));
        _maxPacketBytes = maxPacketBytes;
        _maxDatagrams = maxDatagrams;
        _maxFragments = maxFragmentsPerDatagram;
        _lifetime = effectiveLifetime;
        _time = time ?? TimeProvider.System;
    }

    public L3VpnReassemblyResult Process(ReadOnlyMemory<byte> packet, in L3VpnPacket parsed)
    {
        if (!parsed.IsFragmented)
            return L3VpnReassemblyResult.PassThrough;
        lock (_gate)
        {
            DateTimeOffset now = _time.GetUtcNow();
            PurgeExpired(now);
            return ProcessCore(packet, parsed, now);
        }
    }

    public L3VpnReassemblySnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return new L3VpnReassemblySnapshot(
                _assemblies.Count,
                Interlocked.Read(ref _completed),
                Interlocked.Read(ref _dropped),
                Interlocked.Read(ref _expired),
                Interlocked.Read(ref _overlapDrops));
        }
    }

    private void PurgeExpired(DateTimeOffset now)
    {
        List<FragmentKey>? expired = null;
        foreach (KeyValuePair<FragmentKey, Assembly> pair in _assemblies)
        {
            if (now - pair.Value.CreatedAt >= _lifetime)
                (expired ??= []).Add(pair.Key);
        }
        if (expired is null) return;
        foreach (FragmentKey key in expired)
        {
            _assemblies.Remove(key);
            Interlocked.Increment(ref _expired);
            Interlocked.Increment(ref _dropped);
        }
    }

    private L3VpnReassemblyResult ProcessCore(ReadOnlyMemory<byte> packet, in L3VpnPacket parsed, DateTimeOffset now)
    {
        bool ipv4 = parsed.AddressFamily == AddressFamily.InterNetwork;
        ReadOnlySpan<byte> bytes = packet.Span;
        int payloadOffset;
        int payloadLength;
        if (ipv4)
        {
            payloadOffset = parsed.HeaderLength;
            payloadLength = parsed.TotalLength - parsed.HeaderLength;
        }
        else
        {
            if (parsed.Ipv6FragmentHeaderOffset < 0) return Drop();
            payloadOffset = parsed.Ipv6FragmentHeaderOffset + 8;
            payloadLength = parsed.TotalLength - payloadOffset;
        }
        if (payloadOffset < 0 || payloadOffset > parsed.TotalLength || parsed.TotalLength != bytes.Length)
            return Drop();
        int fragmentOffset = parsed.FragmentOffset;
        if (fragmentOffset < 0 || fragmentOffset + payloadLength > 65535)
            return Drop();
        if (payloadLength == 0 && parsed.MoreFragments)
            return Drop();

        var key = new FragmentKey(parsed.AddressFamily, parsed.Source, parsed.Destination, parsed.Protocol, parsed.Identification);
        if (!_assemblies.TryGetValue(key, out Assembly? assembly))
        {
            if (_assemblies.Count >= _maxDatagrams)
                return Drop();
            assembly = new Assembly { Key = key, CreatedAt = now };
            _assemblies.Add(key, assembly);
        }
        if (assembly.FragmentCount >= _maxFragments)
            return DropAssembly(key, assembly);

        // Overlapping fragments (including conflicting duplicates) drop the whole datagram. A
        // byte-for-byte duplicate of an existing part is tolerated only when it adds no coverage.
        foreach ((int offset, byte[] data) in assembly.Parts)
        {
            int existingStart = offset;
            int existingEnd = offset + data.Length;
            int newStart = fragmentOffset;
            int newEnd = fragmentOffset + payloadLength;
            if (newStart < existingEnd && existingStart < newEnd)
            {
                bool identical = newStart == existingStart && payloadLength == data.Length
                    && bytes.Slice(payloadOffset, payloadLength).SequenceEqual(data);
                if (!identical)
                {
                    Interlocked.Increment(ref _overlapDrops);
                    return DropAssembly(key, assembly);
                }
                return L3VpnReassemblyResult.Pending;
            }
        }

        byte[] fragment = bytes.Slice(payloadOffset, payloadLength).ToArray();
        assembly.Parts.Add((fragmentOffset, fragment));
        assembly.FragmentCount++;
        assembly.PayloadBytes += fragment.Length;
        if (fragmentOffset == 0)
            assembly.FirstPacket = bytes.ToArray();
        if (!parsed.MoreFragments)
            assembly.TotalPayloadLength = fragmentOffset + payloadLength;

        int? total = assembly.TotalPayloadLength;
        if (total is null || assembly.PayloadBytes < total.Value)
            return L3VpnReassemblyResult.Pending;

        // Without overlaps, coverage equals total length exactly. A total longer than what arrived
        // cannot happen (the payload bound is checked below) but guard anyway.
        if (assembly.PayloadBytes != total.Value)
            return DropAssembly(key, assembly);
        if (assembly.FirstPacket is null)
            return DropAssembly(key, assembly);
        if (!TryBuild(assembly, parsed, out byte[]? completed))
            return DropAssembly(key, assembly);

        _assemblies.Remove(key);
        Interlocked.Increment(ref _completed);
        return new L3VpnReassemblyResult(L3VpnReassemblyStatus.Completed, completed);
    }

    private bool TryBuild(Assembly assembly, in L3VpnPacket last, out byte[]? completed)
    {
        completed = null;
        byte[] first = assembly.FirstPacket!;
        int total = assembly.TotalPayloadLength!.Value;
        var payload = new byte[total];
        foreach ((int offset, byte[] data) in assembly.Parts)
            data.CopyTo(payload, offset);

        if (assembly.Key.Family == AddressFamily.InterNetwork)
        {
            int headerLength = (first[0] & 0x0F) * 4;
            if (headerLength < 20 || headerLength > first.Length) return false;
            long length = (long)headerLength + total;
            if (length > _maxPacketBytes || length > 65535) return false;
            byte[] result = new byte[(int)length];
            first.AsSpan(0, headerLength).CopyTo(result);
            payload.CopyTo(result, headerLength);
            // Clear MF and fragment offset, keep the DF bit, and recompute the header checksum.
            result[6] = (byte)(first[6] & 0x40);
            result[7] = 0;
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(2, 2), (ushort)result.Length);
            result[10] = 0;
            result[11] = 0;
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(10, 2), L3VpnPacketCodec.ComputeChecksum(result.AsSpan(0, headerLength)));
            completed = result;
            return true;
        }
        else
        {
            int fragmentHeaderOffset = last.Ipv6FragmentHeaderOffset;
            if (fragmentHeaderOffset < 40 || fragmentHeaderOffset + 8 > first.Length) return false;
            long length = (long)fragmentHeaderOffset + total;
            if (length > _maxPacketBytes || length > 65535) return false;
            byte[] result = new byte[(int)length];
            first.AsSpan(0, fragmentHeaderOffset).CopyTo(result);
            payload.CopyTo(result, fragmentHeaderOffset);
            byte fragmentNextHeader = first[fragmentHeaderOffset];

            // Replace the Next Header value that pointed at the fragment header with the fragment's
            // own Next Header. When no extension header precedes it this is the fixed IPv6 field.
            int previousFieldOffset = 6;
            int cursor = 40;
            byte next = result[6];
            bool located = false;
            for (int guard = 0; guard < 32; guard++)
            {
                if (cursor == fragmentHeaderOffset)
                {
                    located = true;
                    break;
                }
                if (cursor > fragmentHeaderOffset || cursor >= result.Length) break;
                switch (next)
                {
                    case 0:
                    case 43:
                    case 60:
                        if (cursor + 2 > fragmentHeaderOffset) break;
                        previousFieldOffset = cursor;
                        next = result[cursor];
                        cursor += (result[cursor + 1] + 1) * 8;
                        break;
                    case 51:
                        if (cursor + 2 > fragmentHeaderOffset) break;
                        previousFieldOffset = cursor;
                        next = result[cursor];
                        cursor += (result[cursor + 1] + 2) * 4;
                        break;
                    default:
                        guard = int.MaxValue;
                        break;
                }
            }
            if (!located) return false;
            result[previousFieldOffset] = fragmentNextHeader;
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(4, 2), (ushort)(result.Length - 40));
            completed = result;
            return true;
        }
    }

    private L3VpnReassemblyResult DropAssembly(FragmentKey key, Assembly assembly)
    {
        _assemblies.Remove(key);
        return Drop();
    }

    private L3VpnReassemblyResult Drop()
    {
        Interlocked.Increment(ref _dropped);
        return L3VpnReassemblyResult.Dropped;
    }
}
