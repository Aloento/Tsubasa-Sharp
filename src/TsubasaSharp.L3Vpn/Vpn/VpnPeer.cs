using System.Security.Cryptography;

using TsubasaSharp.L3Vpn;

namespace TsubasaSharp.Vpn;

/// <summary>
/// One client credential a Tsubasa gateway accepts: a pre-shared key, the inner-address
/// policy bound to it, and whether the client may send inner IP packets at all.
/// A peer with <see cref="StreamsOnly"/> set is served reliable streams and no inner packets.
/// Named peers live in a <see cref="VpnPeerDirectory"/>; the unnamed shared credential is created
/// by the directory itself and keeps the historical behaviour of an unbound key.
/// </summary>
public sealed class VpnPeer
{
    /// <summary>Length in bytes of every pre-shared key the gateway accepts.</summary>
    public const int PskSize = 32;

    /// <summary>Longest accepted client name.</summary>
    public const int MaxNameLength = 64;

    private readonly byte[] _psk;
    private readonly L3VpnCidr[] _allowedInnerPrefixes;

    /// <summary>Creates a named client credential.</summary>
    /// <param name="name">Client name: 1-64 ASCII letters, digits, '_' or '-'.</param>
    /// <param name="psk">Pre-shared key, exactly <see cref="PskSize"/> bytes.</param>
    /// <param name="allowedInnerAddresses">Inner source/destination prefixes the key may hold; empty for unbound keys.</param>
    /// <param name="streamsOnly">The client has no inner address and may send no inner packets.</param>
    /// <param name="refuseReason">When set, handshakes under this key are refused in silence and the reason is reported.</param>
    public VpnPeer(
        string name,
        ReadOnlySpan<byte> psk,
        IReadOnlyList<L3VpnCidr>? allowedInnerAddresses = null,
        bool streamsOnly = false,
        string? refuseReason = null)
    {
        if (!IsValidName(name))
            throw new ArgumentException("A client name must be 1-64 ASCII letters, digits, '_' or '-'.", nameof(name));
        if (psk.Length != PskSize)
            throw new ArgumentException($"A pre-shared key must be {PskSize} bytes.", nameof(psk));

        L3VpnCidr[] allowed = allowedInnerAddresses is null ? [] : [.. allowedInnerAddresses];
        foreach (L3VpnCidr? prefix in allowed)
        {
            if (prefix is null) throw new ArgumentException("An allowed inner address cannot be null.", nameof(allowedInnerAddresses));
        }
        if (allowed.Length > 1)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (L3VpnCidr prefix in allowed)
            {
                if (!seen.Add(prefix.ToString()))
                    throw new ArgumentException($"Client '{name}' repeats the inner prefix {prefix}.", nameof(allowedInnerAddresses));
            }
        }
        if (streamsOnly && allowed.Length > 0)
            throw new ArgumentException($"Client '{name}' is served streams only and cannot hold inner addresses.", nameof(allowedInnerAddresses));

        Name = name;
        _psk = psk.ToArray();
        _allowedInnerPrefixes = allowed;
        StreamsOnly = streamsOnly;
        RefuseReason = string.IsNullOrWhiteSpace(refuseReason) ? null : refuseReason.Trim();
    }

    private VpnPeer(ReadOnlySpan<byte> psk)
    {
        Name = string.Empty;
        _psk = psk.ToArray();
        _allowedInnerPrefixes = [];
    }

    /// <summary>Client name; empty for the shared credential.</summary>
    public string Name { get; }

    /// <summary>
    /// Pre-shared key bytes. This is a server-side secret: never log it or return it from
    /// a control interface. Transport code uses it to derive and authenticate the session.
    /// </summary>
    public ReadOnlyMemory<byte> Psk => _psk;

    /// <summary>Inner prefixes this key is bound to; empty means unbound (any address no peer holds).</summary>
    public IReadOnlyList<L3VpnCidr> AllowedInnerPrefixes => _allowedInnerPrefixes;

    /// <summary>True when the client is served streams only and may send no inner packets.</summary>
    public bool StreamsOnly { get; }

    /// <summary>Reason a key is refused in silence, or null when it is served.</summary>
    public string? RefuseReason { get; }

    /// <summary>True when handshakes under this key are refused in silence.</summary>
    public bool IsRefused => RefuseReason is not null;

    /// <summary>True when the key is bound to at least one inner prefix.</summary>
    public bool IsBound => _allowedInnerPrefixes.Length > 0;

    /// <summary>True when <paramref name="name"/> is a valid client name.</summary>
    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength) return false;
        foreach (char c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) return false;
        }
        return true;
    }

    internal static VpnPeer CreateShared(ReadOnlySpan<byte> psk) => new(psk);

    internal ReadOnlySpan<byte> PskSpan => _psk;

    /// <summary>True when both objects describe the same key and the same client policy.</summary>
    internal static bool HasSameDefinition(VpnPeer? a, VpnPeer? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (!string.Equals(a.Name, b.Name, StringComparison.Ordinal)) return false;
        if (a.StreamsOnly != b.StreamsOnly) return false;
        if (!string.Equals(a.RefuseReason, b.RefuseReason, StringComparison.Ordinal)) return false;
        if (!CryptographicOperations.FixedTimeEquals(a.PskSpan, b.PskSpan)) return false;
        if (a._allowedInnerPrefixes.Length != b._allowedInnerPrefixes.Length) return false;
        for (int i = 0; i < a._allowedInnerPrefixes.Length; i++)
        {
            L3VpnCidr x = a._allowedInnerPrefixes[i];
            L3VpnCidr y = b._allowedInnerPrefixes[i];
            if (x.PrefixLength != y.PrefixLength || x.AddressFamily != y.AddressFamily || !x.Network.Equals(y.Network)) return false;
        }
        return true;
    }

    internal static bool SamePrefix(L3VpnCidr x, L3VpnCidr y) =>
        x.PrefixLength == y.PrefixLength && x.AddressFamily == y.AddressFamily && x.Network.Equals(y.Network);
}
