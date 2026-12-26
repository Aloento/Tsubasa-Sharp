using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace TsubasaSharp.Obfs;

/// <summary>
/// Upstream-compatible outer obfuscation for Tsubasa wire datagrams.
/// </summary>
/// <remarks>
/// <para>
/// A wrapped datagram is <c>prefix[5] | nonce[12] | body</c>, where <c>body</c> is
/// the original payload XORed with the AES-256-CTR keystream of <c>nonce</c>. The
/// prefix is decorative: <see cref="ObfsPrefixStyle.Random"/> fills it with random
/// bytes, and <see cref="ObfsPrefixStyle.TlsRecord"/> writes the header of a TLS
/// application-data record. Receivers always strip 17 bytes and ignore the prefix,
/// so the two styles may be mixed freely.
/// </para>
/// <para>
/// This layer hides the inner header. It is <b>not</b> authenticated and does not
/// pad: it adds exactly 17 bytes per datagram and leaves authentication (and
/// confidentiality) to the session AEAD inside it. Tampered ciphertext produces
/// different plaintext rather than an error from this layer.
/// </para>
/// <para>Instances are safe for concurrent use.</para>
/// </remarks>
public sealed class ObfsCodec : IDisposable
{
    /// <summary>Length of the decorative prefix, in bytes.</summary>
    public const int PrefixLength = 5;

    /// <summary>Length of the per-datagram AES-CTR nonce, in bytes.</summary>
    public const int NonceLength = 12;

    /// <summary>Bytes added to every datagram: <see cref="PrefixLength"/> + <see cref="NonceLength"/>.</summary>
    public const int Overhead = PrefixLength + NonceLength;

    /// <summary>The largest datagram this codec accepts, and the default maximum.</summary>
    public const int DefaultMaxDatagramSize = 65535;

    /// <summary>Short-header packet header bytes; its nonce is the first twelve sealed bytes.</summary>
    public const int ShortHeaderLength = 8;

    /// <summary>Shortest acceptable packet: header plus the sixteen-byte AEAD tag.</summary>
    public const int ShortMinimumLength = ShortHeaderLength + 16;

    private const int BlockSize = 16;

    private static ReadOnlySpan<byte> KeyDomain => "tsubasa-obfs-v1\0"u8;

    private readonly Aes _aes;
    private readonly object _aesGate = new();
    private int _prefixStyle;
    private int _disposed;

    /// <summary>
    /// Creates a codec for the given pre-shared key.
    /// </summary>
    /// <param name="psk">Pre-shared key; any length, including empty, is accepted like upstream.</param>
    /// <param name="prefixStyle">Initial prefix style used by <see cref="Wrap"/>; may be changed later.</param>
    /// <param name="maxDatagramSize">Largest wrapped datagram accepted or produced; 17..65535, default 65535.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="prefixStyle"/> is undefined or <paramref name="maxDatagramSize"/> is outside 17..65535.</exception>
    public ObfsCodec(ReadOnlySpan<byte> psk, ObfsPrefixStyle prefixStyle = ObfsPrefixStyle.Random, int maxDatagramSize = DefaultMaxDatagramSize)
    {
        ValidatePrefixStyle(prefixStyle, nameof(prefixStyle));
        if (maxDatagramSize < Overhead || maxDatagramSize > DefaultMaxDatagramSize)
            throw new ArgumentOutOfRangeException(nameof(maxDatagramSize), maxDatagramSize, $"obfs: maximum datagram size must be between {Overhead} and {DefaultMaxDatagramSize} bytes.");

        MaxDatagramSize = maxDatagramSize;
        _prefixStyle = (int)prefixStyle;

        Aes aes = Aes.Create();
        byte[] key = DeriveKey(psk);
        try
        {
            aes.Key = key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
        _aes = aes;
    }

    /// <summary>Largest wrapped datagram accepted by this instance, in bytes (17..65535).</summary>
    public int MaxDatagramSize { get; }

    /// <summary>Largest plaintext payload accepted by <see cref="Wrap"/>: <see cref="MaxDatagramSize"/> - 17.</summary>
    public int MaxPayloadSize => MaxDatagramSize - Overhead;

    /// <summary>
    /// Prefix style written by the next <see cref="Wrap"/> call. May be changed at any time;
    /// the receiver is mode-agnostic, so no negotiation is needed.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined <see cref="ObfsPrefixStyle"/>.</exception>
    public ObfsPrefixStyle PrefixStyle
    {
        get => (ObfsPrefixStyle)Volatile.Read(ref _prefixStyle);
        set
        {
            ValidatePrefixStyle(value, nameof(value));
            Volatile.Write(ref _prefixStyle, (int)value);
        }
    }

    /// <summary>
    /// Wraps one datagram with a fresh random nonce and the configured prefix style.
    /// </summary>
    /// <param name="datagram">Original UDP payload (handshake or data), at most <see cref="MaxPayloadSize"/> bytes.</param>
    /// <returns>The wrapped datagram, exactly 17 bytes longer than <paramref name="datagram"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="datagram"/> is larger than <see cref="MaxPayloadSize"/>.</exception>
    /// <exception cref="ObjectDisposedException">The codec has been disposed.</exception>
    public byte[] Wrap(ReadOnlySpan<byte> datagram)
    {
        ThrowIfDisposed();
        if (datagram.Length > MaxPayloadSize)
            throw new ArgumentException($"obfs: datagram of {datagram.Length} bytes exceeds the maximum payload of {MaxPayloadSize} bytes.", nameof(datagram));

        ObfsPrefixStyle style = PrefixStyle;
        byte[] wrapped = GC.AllocateUninitializedArray<byte>(Overhead + datagram.Length);
        if (style == ObfsPrefixStyle.TlsRecord)
        {
            RandomNumberGenerator.Fill(wrapped.AsSpan(PrefixLength, NonceLength));
            WriteTlsPrefix(wrapped.AsSpan(0, PrefixLength), datagram.Length);
        }
        else
        {
            RandomNumberGenerator.Fill(wrapped.AsSpan(0, Overhead));
        }
        XorKeystream(wrapped.AsSpan(PrefixLength, NonceLength), datagram, wrapped.AsSpan(Overhead));
        return wrapped;
    }

    /// <summary>
    /// Unwraps a datagram. Invalid lengths return <c>false</c> without throwing; the
    /// prefix is ignored and not validated, matching upstream.
    /// </summary>
    /// <param name="datagram">Candidate wrapped datagram.</param>
    /// <param name="payload">The recovered payload, or an empty array when this returns <c>false</c>.</param>
    /// <returns><c>true</c> when 17 &lt;= length &lt;= <see cref="MaxDatagramSize"/>.</returns>
    /// <exception cref="ObjectDisposedException">The codec has been disposed.</exception>
    public bool TryUnwrap(ReadOnlySpan<byte> datagram, out byte[] payload)
    {
        ThrowIfDisposed();
        if (!IsValidDatagramLength(datagram.Length))
        {
            payload = [];
            return false;
        }

        int payloadLength = datagram.Length - Overhead;
        if (payloadLength == 0)
        {
            payload = [];
            return true;
        }

        byte[] plaintext = GC.AllocateUninitializedArray<byte>(payloadLength);
        XorKeystream(datagram.Slice(PrefixLength, NonceLength), datagram[Overhead..], plaintext);
        payload = plaintext;
        return true;
    }

    /// <summary>
    /// Unwraps a datagram into <paramref name="destination"/>. Returns <c>false</c> without
    /// throwing when the datagram length is invalid or <paramref name="destination"/> is too small.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The codec has been disposed.</exception>
    public bool TryUnwrap(ReadOnlySpan<byte> datagram, Span<byte> destination, out int bytesWritten)
    {
        ThrowIfDisposed();
        bytesWritten = 0;
        if (!IsValidDatagramLength(datagram.Length))
            return false;

        int payloadLength = datagram.Length - Overhead;
        if (destination.Length < payloadLength)
            return false;
        if (payloadLength == 0)
            return true;

        XorKeystream(datagram.Slice(PrefixLength, NonceLength), datagram[Overhead..], destination[..payloadLength]);
        bytesWritten = payloadLength;
        return true;
    }

    /// <summary>
    /// Unwraps a datagram, throwing when its length is invalid.
    /// </summary>
    /// <exception cref="FormatException">The datagram is shorter than 17 bytes or longer than <see cref="MaxDatagramSize"/>.</exception>
    /// <exception cref="ObjectDisposedException">The codec has been disposed.</exception>
    public byte[] Unwrap(ReadOnlySpan<byte> datagram)
    {
        ThrowIfDisposed();
        if (datagram.Length < Overhead)
            throw new FormatException("obfs: datagram shorter than header");
        if (datagram.Length > MaxDatagramSize)
            throw new FormatException($"obfs: datagram of {datagram.Length} bytes exceeds the configured maximum of {MaxDatagramSize} bytes.");
        return TryUnwrap(datagram, out byte[] payload) ? payload : throw new FormatException("obfs: invalid datagram");
    }

    /// <summary>
    /// Decrypts only the first four inner bytes, like upstream's <c>PeekSID</c> (a server
    /// holding several keys uses it to pick which key wrapped a datagram).
    /// </summary>
    /// <returns><c>true</c> when the datagram has a valid length and at least four inner bytes.</returns>
    /// <exception cref="ObjectDisposedException">The codec has been disposed.</exception>
    public bool TryPeekSessionId(ReadOnlySpan<byte> datagram, out uint sessionId)
    {
        ThrowIfDisposed();
        sessionId = 0;
        if (datagram.Length < Overhead + sizeof(uint) || datagram.Length > MaxDatagramSize)
            return false;

        Span<byte> first = stackalloc byte[sizeof(uint)];
        XorKeystream(datagram.Slice(PrefixLength, NonceLength), datagram.Slice(Overhead, sizeof(uint)), first);
        sessionId = BinaryPrimitives.ReadUInt32BigEndian(first);
        return true;
    }

    /// <summary>
    /// Wraps a session packet that uses short headers by hiding only its eight-byte header.
    /// The first twelve sealed bytes serve as the AES-CTR nonce; the ciphertext and tag are
    /// carried verbatim. In <see cref="ObfsPrefixStyle.TlsRecord"/> mode a five-byte TLS
    /// application-data record header precedes the short packet; in Random mode there is no
    /// prefix. Receivers recognize the record header by its exact length.
    /// </summary>
    /// <param name="packet">Short-header session packet, at least <see cref="ShortMinimumLength"/> bytes.</param>
    /// <returns>The bare short packet in Random mode, or the record prefixed packet in TlsRecord mode.</returns>
    /// <exception cref="ArgumentException">The packet is too short, or the wrapped datagram would exceed <see cref="MaxDatagramSize"/>.</exception>
    /// <exception cref="ObjectDisposedException">The codec has been disposed.</exception>
    public byte[] WrapShort(ReadOnlySpan<byte> packet)
    {
        ThrowIfDisposed();
        if (packet.Length < ShortMinimumLength)
            throw new ArgumentException($"obfs: short-header packet must be at least {ShortMinimumLength} bytes.", nameof(packet));

        ObfsPrefixStyle style = PrefixStyle;
        int prefix = style == ObfsPrefixStyle.TlsRecord ? PrefixLength : 0;
        if (packet.Length > MaxDatagramSize - prefix)
            throw new ArgumentException($"obfs: wrapped short-header packet of {packet.Length + prefix} bytes exceeds the maximum of {MaxDatagramSize} bytes.", nameof(packet));

        byte[] wrapped = GC.AllocateUninitializedArray<byte>(prefix + packet.Length);
        if (prefix != 0)
        {
            Span<byte> header = wrapped.AsSpan(0, PrefixLength);
            header[0] = 0x17;
            header[1] = 0x03;
            header[2] = 0x03;
            BinaryPrimitives.WriteUInt16BigEndian(header[3..], checked((ushort)packet.Length));
        }
        packet.CopyTo(wrapped.AsSpan(prefix));
        Span<byte> zeros = stackalloc byte[BlockSize];
        Span<byte> mask = stackalloc byte[BlockSize];
        XorKeystream(wrapped.AsSpan(prefix + ShortHeaderLength, NonceLength), zeros, mask);
        for (int i = 0; i < ShortHeaderLength; i++)
            wrapped[prefix + i] ^= mask[i];
        return wrapped;
    }

    /// <summary>
    /// Unwraps a short-header packet, backing out a TLS record prefix when present. Like
    /// upstream, any datagram that does not carry the exact record shape is treated as bare.
    /// This layer does not authenticate: tampered packets still unmask and fail at the AEAD.
    /// </summary>
    /// <returns><c>true</c> when the wrapped datagram has a valid length and at least <see cref="ShortMinimumLength"/> packet bytes.</returns>
    /// <exception cref="ObjectDisposedException">The codec has been disposed.</exception>
    public bool TryUnwrapShort(ReadOnlySpan<byte> datagram, out byte[] packet)
    {
        ThrowIfDisposed();
        packet = [];
        if (datagram.Length > MaxDatagramSize)
            return false;
        ReadOnlySpan<byte> body = BehindShortRecord(datagram);
        if (body.Length < ShortMinimumLength)
            return false;

        byte[] plaintext = body.ToArray();
        Span<byte> zeros = stackalloc byte[BlockSize];
        Span<byte> mask = stackalloc byte[BlockSize];
        XorKeystream(plaintext.AsSpan(ShortHeaderLength, NonceLength), zeros, mask);
        for (int i = 0; i < ShortHeaderLength; i++)
            plaintext[i] ^= mask[i];
        packet = plaintext;
        return true;
    }

    /// <summary>
    /// Reads the session id of a wrapped short-header packet without changing the input.
    /// </summary>
    /// <returns><c>true</c> when the wrapped datagram has a valid length and at least <see cref="ShortMinimumLength"/> packet bytes.</returns>
    /// <exception cref="ObjectDisposedException">The codec has been disposed.</exception>
    public bool TryPeekSessionIdShort(ReadOnlySpan<byte> datagram, out uint sessionId)
    {
        ThrowIfDisposed();
        sessionId = 0;
        if (datagram.Length > MaxDatagramSize)
            return false;
        ReadOnlySpan<byte> body = BehindShortRecord(datagram);
        if (body.Length < ShortMinimumLength)
            return false;

        Span<byte> zeros = stackalloc byte[BlockSize];
        Span<byte> mask = stackalloc byte[BlockSize];
        XorKeystream(body.Slice(ShortHeaderLength, NonceLength), zeros, mask);
        Span<byte> first = stackalloc byte[sizeof(uint)];
        for (int i = 0; i < first.Length; i++)
            first[i] = (byte)(body[i] ^ mask[i]);
        sessionId = BinaryPrimitives.ReadUInt32BigEndian(first);
        return true;
    }

    /// <summary>Releases the underlying AES handle. The instance cannot be used afterwards.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        lock (_aesGate)
            _aes.Dispose();
    }

    /// <summary>
    /// Derives the obfuscation key: <c>SHA-256("tsubasa-obfs-v1" || 0x00 || psk)</c>.
    /// </summary>
    internal static byte[] DeriveKey(ReadOnlySpan<byte> psk)
    {
        ReadOnlySpan<byte> domain = KeyDomain;
        byte[] input = new byte[domain.Length + psk.Length];
        domain.CopyTo(input);
        psk.CopyTo(input.AsSpan(domain.Length));
        byte[] key = SHA256.HashData(input);
        CryptographicOperations.ZeroMemory(input);
        return key;
    }

    /// <summary>
    /// Test hook: fixed prefix and nonce instead of random bytes, for known-answer vectors only.
    /// With <see cref="ObfsPrefixStyle.TlsRecord"/> the prefix is computed from the payload
    /// length and <paramref name="randomPrefix"/> is validated but not written.
    /// </summary>
    internal byte[] WrapDeterministic(ReadOnlySpan<byte> datagram, ObfsPrefixStyle prefixStyle, ReadOnlySpan<byte> randomPrefix, ReadOnlySpan<byte> nonce)
    {
        ThrowIfDisposed();
        ValidatePrefixStyle(prefixStyle, nameof(prefixStyle));
        if (randomPrefix.Length != PrefixLength)
            throw new ArgumentException($"obfs: a prefix is exactly {PrefixLength} bytes.", nameof(randomPrefix));
        if (nonce.Length != NonceLength)
            throw new ArgumentException($"obfs: a nonce is exactly {NonceLength} bytes.", nameof(nonce));
        if (datagram.Length > MaxPayloadSize)
            throw new ArgumentException($"obfs: datagram of {datagram.Length} bytes exceeds the maximum payload of {MaxPayloadSize} bytes.", nameof(datagram));

        byte[] wrapped = GC.AllocateUninitializedArray<byte>(Overhead + datagram.Length);
        if (prefixStyle == ObfsPrefixStyle.TlsRecord)
            WriteTlsPrefix(wrapped.AsSpan(0, PrefixLength), datagram.Length);
        else
            randomPrefix.CopyTo(wrapped.AsSpan(0, PrefixLength));
        nonce.CopyTo(wrapped.AsSpan(PrefixLength, NonceLength));
        XorKeystream(wrapped.AsSpan(PrefixLength, NonceLength), datagram, wrapped.AsSpan(Overhead));
        return wrapped;
    }

    private static void WriteTlsPrefix(Span<byte> prefix, int payloadLength)
    {
        prefix[0] = 0x17;
        prefix[1] = 0x03;
        prefix[2] = 0x03;
        BinaryPrimitives.WriteUInt16BigEndian(prefix[3..], checked((ushort)(NonceLength + payloadLength)));
    }

    private static ReadOnlySpan<byte> BehindShortRecord(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length > PrefixLength && datagram[0] == 0x17 && datagram[1] == 0x03 && datagram[2] == 0x03
            && BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(3, 2)) == datagram.Length - PrefixLength)
            return datagram[PrefixLength..];
        return datagram;
    }

    private bool IsValidDatagramLength(int length) => length >= Overhead && length <= MaxDatagramSize;

    private static void ValidatePrefixStyle(ObfsPrefixStyle style, string paramName)
    {
        if (style is not (ObfsPrefixStyle.Random or ObfsPrefixStyle.TlsRecord))
            throw new ArgumentOutOfRangeException(paramName, style, "obfs: prefix style must be Random or TlsRecord.");
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>
    /// XORs <paramref name="source"/> with the AES-256-CTR keystream into <paramref name="destination"/>.
    /// Counter block i is <c>nonce || u32be(i)</c>; the block counter increments big-endian.
    /// </summary>
    private void XorKeystream(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> source, Span<byte> destination)
    {
        if (source.Length == 0)
            return;

        int paddedLength = (source.Length + BlockSize - 1) & ~(BlockSize - 1);
        // One pooled buffer holds the counter blocks and their encrypted keystream side by side.
        byte[] scratch = ArrayPool<byte>.Shared.Rent(paddedLength * 2);
        try
        {
            Span<byte> blocks = scratch.AsSpan(0, paddedLength);
            Span<byte> keystream = scratch.AsSpan(paddedLength, paddedLength);
            int blockCount = paddedLength / BlockSize;
            for (int i = 0; i < blockCount; i++)
            {
                Span<byte> block = blocks.Slice(i * BlockSize, BlockSize);
                nonce.CopyTo(block);
                BinaryPrimitives.WriteUInt32BigEndian(block[NonceLength..], (uint)i);
            }

            lock (_aesGate)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                _aes.EncryptEcb(blocks, keystream, PaddingMode.None);
            }

            for (int i = 0; i < source.Length; i++)
                destination[i] = (byte)(source[i] ^ keystream[i]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(scratch);
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }
}
