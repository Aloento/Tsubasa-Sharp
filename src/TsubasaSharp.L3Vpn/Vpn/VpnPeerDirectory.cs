using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

using TsubasaSharp.L3Vpn;

namespace TsubasaSharp.Vpn;

/// <summary>
/// The immutable set of credentials a gateway accepts and the inner-address rules that
/// follow from them. Replacing the directory is the unit of a peer reload: validation
/// happens here, before the gateway ever sees the new set.
/// </summary>
public sealed class VpnPeerDirectory
{
    /// <summary>Maximum number of keys (shared credential included) one directory may hold.</summary>
    public const int MaxKeys = 1024;

    private readonly VpnPeer[] _keys;
    private readonly VpnPeer[] _peers;
    private readonly L3VpnCidr[] _reserved;
    private readonly VpnPeer? _shared;

    private VpnPeerDirectory(VpnPeer? shared, VpnPeer[] peers, bool streamsEnabled)
    {
        _shared = shared;
        _peers = peers;
        _keys = shared is null ? peers : [shared, .. peers];
        StreamsEnabled = streamsEnabled;

        var reserved = new List<L3VpnCidr>();
        foreach (VpnPeer peer in _keys) reserved.AddRange(peer.AllowedInnerPrefixes);
        _reserved = [.. reserved];
    }

    /// <summary>Named client credentials, in the order they were given.</summary>
    public IReadOnlyList<VpnPeer> Peers => _peers;

    /// <summary>True when the directory has an unnamed shared credential.</summary>
    public bool HasSharedKey => _shared is not null;

    /// <summary>True when this set of clients was validated for a gateway that serves streams.</summary>
    public bool StreamsEnabled { get; }

    /// <summary>Every inner prefix held by some credential, refused credentials included.</summary>
    public IReadOnlyList<L3VpnCidr> ReservedPrefixes => _reserved;

    internal VpnPeer? Shared => _shared;

    internal IReadOnlyList<VpnPeer> Keys => _keys;

    /// <summary>
    /// Validates and creates a directory from named peers and an optional shared credential.
    /// Key material is never included in an error message.
    /// </summary>
    /// <param name="peers">Named client credentials; may repeat a name when one client uses several keys.</param>
    /// <param name="sharedPsk">Optional shared pre-shared key; empty means no shared credential.</param>
    /// <param name="streamsEnabled">Whether the gateway serves streams-only clients.</param>
    public static VpnPeerDirectory Create(IEnumerable<VpnPeer>? peers, ReadOnlySpan<byte> sharedPsk = default, bool streamsEnabled = true)
    {
        if (sharedPsk.Length is not (0 or VpnPeer.PskSize))
            throw new ArgumentException($"A shared key must be {VpnPeer.PskSize} bytes.", nameof(sharedPsk));

        var named = new List<VpnPeer>();
        if (peers is not null)
        {
            foreach (VpnPeer? peer in peers)
            {
                if (peer is null) throw new ArgumentException("A client credential cannot be null.", nameof(peers));
                named.Add(peer);
            }
        }

        VpnPeer[] peerArray = [.. named];
        VpnPeer? shared = sharedPsk.Length == 0 ? null : VpnPeer.CreateShared(sharedPsk);
        var keys = new List<VpnPeer>(peerArray.Length + 1);
        if (shared is not null) keys.Add(shared);
        keys.AddRange(peerArray);
        if (keys.Count == 0)
            throw new ArgumentException("At least one client credential or a shared key is required.", nameof(peers));
        if (keys.Count > MaxKeys)
            throw new ArgumentException($"{keys.Count} client keys were given; at most {MaxKeys} are supported.", nameof(peers));

        for (int i = 0; i < peerArray.Length; i++)
        {
            VpnPeer p = peerArray[i];
            if (p.StreamsOnly && !streamsEnabled)
                throw new ArgumentException($"Client '{p.Name}' is served streams only, but this gateway does not serve streams.", nameof(peers));
            foreach (VpnPeer previous in keys)
            {
                if (ReferenceEquals(previous, p)) continue;
                if (CryptographicOperations.FixedTimeEquals(previous.PskSpan, p.PskSpan))
                    throw new ArgumentException($"Clients '{DisplayName(previous)}' and '{DisplayName(p)}' share the same key.", nameof(peers));
            }
            for (int j = 0; j < i; j++)
            {
                VpnPeer q = peerArray[j];
                if (string.Equals(p.Name, q.Name, StringComparison.Ordinal)) continue;
                foreach (L3VpnCidr a in p.AllowedInnerPrefixes)
                {
                    foreach (L3VpnCidr b in q.AllowedInnerPrefixes)
                    {
                        if (PrefixesOverlap(a, b))
                            throw new ArgumentException($"Clients '{q.Name}' and '{p.Name}' both hold {a}.", nameof(peers));
                    }
                }
            }
        }

        return new VpnPeerDirectory(shared, peerArray, streamsEnabled);
    }

    /// <summary>Rebuilds the directory with another set of named peers, keeping the shared credential.</summary>
    public VpnPeerDirectory WithPeers(IEnumerable<VpnPeer>? peers)
    {
        ReadOnlySpan<byte> shared = _shared is null ? default : _shared.PskSpan;
        return Create(peers, shared, StreamsEnabled);
    }

    /// <summary>
    /// Finds the credential with exactly this key. Every key is compared without early exit,
    /// so the time taken does not say which client (if any) matched.
    /// </summary>
    public bool TryAuthenticate(ReadOnlySpan<byte> psk, out VpnPeer? credential)
    {
        Span<byte> padded = stackalloc byte[VpnPeer.PskSize];
        psk[..Math.Min(psk.Length, padded.Length)].CopyTo(padded);
        bool lengthMatches = psk.Length == VpnPeer.PskSize;

        VpnPeer? match = null;
        for (int i = 0; i < _keys.Length; i++)
        {
            VpnPeer key = _keys[i];
            bool equal = CryptographicOperations.FixedTimeEquals(key.PskSpan, padded);
            if (equal && lengthMatches) match = key;
        }
        credential = match;
        return match is not null;
    }

    /// <summary>True when an equal credential is part of this directory right now.</summary>
    public bool Accepts(VpnPeer? credential)
    {
        if (credential is null) return false;
        foreach (VpnPeer key in _keys)
        {
            if (VpnPeer.HasSameDefinition(key, credential)) return true;
        }
        return false;
    }

    /// <summary>
    /// Source admission and address ownership: a streams-only client holds nothing;
    /// when any prefix is reserved a bound key may hold only its own prefixes and an
    /// unbound key only addresses no key holds; with no reserved prefix everything is open.
    /// </summary>
    public bool MayHoldAddress(VpnPeer credential, IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(address);
        if (credential.StreamsOnly) return false;
        if (address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)) return false;

        IPAddress candidate = VpnAddress.Normalize(address);
        if (_reserved.Length == 0) return true;
        if (credential.IsBound) return Contains(credential.AllowedInnerPrefixes, candidate);
        return !Contains(_reserved, candidate);
    }

    internal static bool Contains(IReadOnlyList<L3VpnCidr> prefixes, IPAddress address)
    {
        foreach (L3VpnCidr prefix in prefixes)
        {
            if (prefix.Contains(address)) return true;
        }
        return false;
    }

    private static bool PrefixesOverlap(L3VpnCidr a, L3VpnCidr b)
    {
        if (a.AddressFamily != b.AddressFamily) return false;
        if (a.PrefixLength <= b.PrefixLength) return a.Contains(b.Network);
        return b.Contains(a.Network);
    }

    private static string DisplayName(VpnPeer peer) => peer.Name.Length == 0 ? "<shared>" : peer.Name;
}

internal static class VpnAddress
{
    /// <summary>Canonical form used for maps: IPv4-mapped addresses unmapped, IPv6 scope dropped.</summary>
    public static IPAddress Normalize(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0)
            return new IPAddress(address.GetAddressBytes());
        return address;
    }
}
