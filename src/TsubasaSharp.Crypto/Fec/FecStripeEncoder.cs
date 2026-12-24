using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace TsubasaSharp.Crypto.Fec;

/// <summary>
/// Systematic GF(256) stripe encoder for Tsubasa v2's baseline repair scheme.
/// Each source symbol is the two-byte big-endian payload length followed by the
/// payload, zero-extended to the stripe's symbol length E = max(payload)+2 and
/// padded to a 64-byte multiple for the SIMD kernels. A repair is a seed-selected
/// random linear combination of the source symbols: seed = repairSeed(generation,
/// repairIndex), coefficients from xorshift64 with zero mapped to one. This
/// matches internal/fec of the upstream reference so a repair symbol can be
/// checked byte-for-byte. The seeded/'mixed' upgrade is not part of M0 baseline.
/// All buffers are allocated in the constructor; AddSource/Seal allocate nothing.
/// </summary>
public sealed class FecStripeEncoder
{
    private const int LengthPrefixSize = 2;
    private const int SimdStride = 64;

    private readonly int _maxSources;
    private readonly int _maxRepairs;
    private readonly int _maxPayloadLength;
    private readonly int _maxSymbolLength;
    private readonly int _stride;
    private readonly int[] _sourceLengths;
    private readonly nint[] _externalPointers;
    private readonly nint[] _sealPointers;
    private readonly byte[] _sourceSlab;
    private readonly byte[] _repairSlab;
    private readonly byte[] _coefficients;
    private readonly byte[] _groupCoefficients;

    private int _count;
    private int _sealedSymbolLength;
    private uint _generation;

    public FecStripeEncoder(int maxSources, int maxRepairs, int maxPayloadLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSources, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRepairs, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxPayloadLength, 65533);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPayloadLength, 0);

        _maxSources = maxSources;
        _maxRepairs = maxRepairs;
        _maxPayloadLength = maxPayloadLength;
        _maxSymbolLength = maxPayloadLength + LengthPrefixSize;
        _stride = Align64(_maxSymbolLength);
        _sourceLengths = new int[maxSources];
        _externalPointers = new nint[maxSources];
        _sealPointers = new nint[maxSources];
        _sourceSlab = new byte[maxSources * _stride];
        _repairSlab = new byte[maxRepairs * _stride];
        _coefficients = new byte[maxSources];
        _groupCoefficients = new byte[4 * maxSources];
    }

    public int Pending => _count;
    public uint Generation => _generation;
    public int MaxSources => _maxSources;
    public int MaxRepairs => _maxRepairs;
    public int MaxPayloadLength => _maxPayloadLength;

    /// <summary>Padded byte stride needed for a pinned pre-prefixed source buffer.</summary>
    public static int GetPaddedSymbolLength(int maxPayloadLength) => Align64(maxPayloadLength + LengthPrefixSize);

    /// <summary>Which FEC kernel the current process will use; reported by the M0 benchmark.</summary>
    public static string ActivePath => GfniMatrices is not null ? "gfni512" : Avx2.IsSupported ? "avx2-pshufb" : "scalar-table";

    private static int Align64(int value) => (value + SimdStride - 1) & ~(SimdStride - 1);

    /// <summary>Copies a payload into the open generation and returns its source index.</summary>
    public int AddSource(ReadOnlySpan<byte> payload)
    {
        if (_count >= _maxSources)
            throw new InvalidOperationException("the open generation is full; call Seal before adding more sources");
        if (payload.Length > _maxPayloadLength)
            throw new ArgumentException($"payload of {payload.Length} bytes exceeds the configured {_maxPayloadLength}", nameof(payload));

        var slot = _count;
        var symbol = _sourceSlab.AsSpan(slot * _stride, _stride);
        BinaryPrimitives.WriteUInt16BigEndian(symbol, (ushort)payload.Length);
        payload.CopyTo(symbol[LengthPrefixSize..]);
        // Zero-extension and SIMD padding are part of the symbol: the kernels
        // multiply all padded bytes of every source slot.
        symbol[(LengthPrefixSize + payload.Length)..].Clear();
        _sourceLengths[slot] = payload.Length;
        _externalPointers[slot] = 0;
        _count++;
        return slot;
    }

    /// <summary>
    /// Adds a source without copying. <paramref name="symbol"/> must point at a
    /// big-endian two-byte payload length followed by the payload, with at least
    /// <see cref="GetPaddedSymbolLength"/> readable bytes that stay pinned until
    /// Seal returns and are zero beyond the symbol's actual length.
    /// </summary>
    public unsafe int AddPrefixedSource(byte* symbol, int symbolLength)
    {
        if (_count >= _maxSources)
            throw new InvalidOperationException("the open generation is full; call Seal before adding more sources");
        if (symbol == null) throw new ArgumentNullException(nameof(symbol));
        if (symbolLength < LengthPrefixSize || symbolLength > _maxSymbolLength)
            throw new ArgumentOutOfRangeException(nameof(symbolLength), "symbol length is outside the configured range");
        var prefix = BinaryPrimitives.ReadUInt16BigEndian(new ReadOnlySpan<byte>(symbol, LengthPrefixSize));
        if (prefix != symbolLength - LengthPrefixSize)
            throw new ArgumentException("the first two bytes must equal the big-endian payload length", nameof(symbol));
        var slot = _count;
        _sourceLengths[slot] = symbolLength - LengthPrefixSize;
        _externalPointers[slot] = (nint)symbol;
        _count++;
        return slot;
    }

    /// <summary>Closes the open generation and writes the requested repairs into the internal slab.</summary>
    public unsafe int Seal(int repairCount)
    {
        if (repairCount < 0) throw new ArgumentOutOfRangeException(nameof(repairCount));
        if (repairCount > _maxRepairs)
            throw new ArgumentOutOfRangeException(nameof(repairCount), $"at most {_maxRepairs} repairs are configured");
        if (_count == 0) return 0;

        var sourceCount = _count;
        var symbolLength = 0;
        for (var j = 0; j < sourceCount; j++)
        {
            var length = _sourceLengths[j] + LengthPrefixSize;
            if (length > symbolLength) symbolLength = length;
        }
        _sealedSymbolLength = symbolLength;
        var paddedLength = Align64(symbolLength);

        var useAvx2 = Avx2.IsSupported;
        var useGfni = GfniMatrices is not null;
        fixed (byte* sourceBase = _sourceSlab)
        fixed (byte* repairBase = _repairSlab)
        fixed (byte* groupCoefficients = _groupCoefficients)
        fixed (nint* sealPointers = _sealPointers)
        {
            for (var j = 0; j < sourceCount; j++)
                sealPointers[j] = _externalPointers[j] != 0 ? _externalPointers[j] : (nint)(sourceBase + (nint)j * _stride);

            // The grouped GFNI kernel stores every padded byte, so only the
            // single-repair remainder rows need an explicit zero destination.
            var gfniRepairs = useGfni ? (repairCount / 4) * 4 : 0;
            for (var r = gfniRepairs; r < repairCount; r++)
                new Span<byte>(repairBase + (nint)r * _stride, paddedLength).Clear();

            var nextRepair = 0;
            if (useGfni)
            {
                var matrices = GfniMatrices!;
                for (; nextRepair + 4 <= repairCount; nextRepair += 4)
                {
                    for (var k = 0; k < 4; k++)
                    {
                        var row = groupCoefficients + (nint)k * _maxSources;
                        FillCoefficients(new Span<byte>(row, sourceCount), RepairSeed(_generation, nextRepair + k));
                    }
                    AddFourRepairsGfni(
                        repairBase + (nint)nextRepair * _stride,
                        sealPointers, sourceCount, paddedLength, _stride, groupCoefficients, _maxSources, matrices);
                }
            }

            // Remainders of fewer than four repairs use the single-repair kernel.
            for (var r = nextRepair; r < repairCount; r++)
            {
                var seed = RepairSeed(_generation, r);
                FillCoefficients(_coefficients.AsSpan(0, sourceCount), seed);

                var repair = repairBase + (nint)r * _stride;
                for (var j = 0; j < sourceCount; j++)
                {
                    var coefficient = _coefficients[j];
                    var source = (byte*)sealPointers[j];
                    if (useAvx2)
                    {
                        var low = LowNibbleLuts![coefficient];
                        var high = HighNibbleLuts![coefficient];
                        AddScaledAvx2(repair, source, paddedLength, coefficient, low, high);
                    }
                    else
                    {
                        AddScaledScalar(repair, source, paddedLength, coefficient);
                    }
                }
            }
        }

        _generation++;
        _count = 0;
        return repairCount;
    }

    /// <summary>The repair written by the last Seal call. The span is reused by the next Seal.</summary>
    public ReadOnlySpan<byte> GetRepair(int repairIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(repairIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(repairIndex, _maxRepairs);
        return _repairSlab.AsSpan(repairIndex * _stride, _sealedSymbolLength);
    }

    /// <summary>Upstream repairSeed: a hash of (generation, repair index) into a 32-bit coefficient seed.</summary>
    public static uint RepairSeed(uint generation, int repairIndex)
    {
        unchecked
        {
            var z = ((ulong)generation << 32) | (uint)repairIndex;
            z = (z ^ (z >> 33)) * 0xff51afd7ed558ccdUL;
            z = (z ^ (z >> 33)) * 0xc4ceb9fe1a85ec53UL;
            z ^= z >> 33;
            return (uint)z;
        }
    }

    /// <summary>Baseline (non-mixed) coefficient stream: xorshift64 with zero bytes mapped to one.</summary>
    public static void FillCoefficients(Span<byte> destination, uint seed)
    {
        unchecked
        {
            var state = ((ulong)seed << 1) | 1UL;
            for (var i = 0; i < destination.Length; i++)
            {
                state ^= state << 13;
                state ^= state >> 7;
                state ^= state << 17;
                var c = (byte)state;
                destination[i] = c == 0 ? (byte)1 : c;
            }
        }
    }

    private static readonly Vector256<byte>[]? LowNibbleLuts = CreateNibbleLuts(low: true);
    private static readonly Vector256<byte>[]? HighNibbleLuts = CreateNibbleLuts(low: false);

    private static Vector256<byte>[]? CreateNibbleLuts(bool low)
    {
        if (!Avx2.IsSupported) return null;
        var luts = new Vector256<byte>[256];
        Span<byte> table = stackalloc byte[16];
        for (var c = 0; c < 256; c++)
        {
            for (var x = 0; x < 16; x++)
            {
                var input = (byte)(low ? x : x << 4);
                table[x] = GaloisField256.Multiply((byte)c, input);
            }
            var lane = Vector128.Create(table);
            luts[c] = Vector256.Create(lane, lane);
        }
        return luts;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void AddScaledAvx2(
        byte* destination,
        byte* source,
        int length,
        byte coefficient,
        Vector256<byte> low,
        Vector256<byte> high)
    {
        var nibbleMask = Vector256.Create((byte)0x0F);
        var i = 0;
        for (; i <= length - 32; i += 32)
        {
            var value = Avx2.LoadVector256(source + i);
            var lowIndex = Avx2.And(value, nibbleMask);
            var highIndex = Avx2.And(Avx2.ShiftRightLogical(value.AsUInt16(), 4).AsByte(), nibbleMask);
            var product = Avx2.Xor(Avx2.Shuffle(low, lowIndex), Avx2.Shuffle(high, highIndex));
            Avx2.Store(destination + i, Avx2.Xor(Avx2.LoadVector256(destination + i), product));
        }

        if (i < length) AddScaledScalar(destination + i, source + i, length - i, coefficient);
    }

    private static readonly Vector512<byte>[]? GfniMatrices = CreateGfniMatrices();

    // GF(256) multiplication by a constant is GF(2)-linear, so each coefficient
    // has an 8x8 affine matrix. GFNI's row order is reversed relative to the
    // polynomial basis; the constructor below accounts for that. Imm8 is zero.
    private static Vector512<byte>[]? CreateGfniMatrices()
    {
        if (!Gfni.V512.IsSupported || !Avx512F.IsSupported) return null;
        var matrices = new Vector512<byte>[256];
        for (var c = 0; c < 256; c++)
        {
            ulong matrix = 0;
            for (var j = 0; j < 8; j++)
            {
                var row = 0;
                for (var i = 0; i < 8; i++)
                {
                    var product = GaloisField256.Multiply((byte)c, (byte)(1 << i));
                    if (((product >> j) & 1) != 0) row |= 1 << i;
                }
                matrix |= (ulong)(byte)row << (8 * (7 - j));
            }
            matrices[c] = Vector512.Create(matrix).AsByte();
        }
        return matrices;
    }

    // Four repairs share one load of each source block. PaddedLength is a
    // multiple of 64 and all sources expose at least PaddedLength zero-padded
    // bytes, so there is no tail loop.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void AddFourRepairsGfni(
        byte* repairBase,
        nint* sourcePointers,
        int sourceCount,
        int paddedLength,
        int symbolStride,
        byte* coefficientBase,
        int coefficientStride,
        Vector512<byte>[] matrices)
    {
        var c0 = coefficientBase;
        var c1 = coefficientBase + coefficientStride;
        var c2 = coefficientBase + 2 * coefficientStride;
        var c3 = coefficientBase + 3 * coefficientStride;
        for (var offset = 0; offset < paddedLength; offset += 64)
        {
            Vector512<byte> a0 = default, a1 = default, a2 = default, a3 = default;
            for (var j = 0; j < sourceCount; j++)
            {
                var value = Avx512F.LoadVector512((byte*)sourcePointers[j] + offset);
                a0 ^= Gfni.V512.GaloisFieldAffineTransform(value, matrices[c0[j]], 0);
                a1 ^= Gfni.V512.GaloisFieldAffineTransform(value, matrices[c1[j]], 0);
                a2 ^= Gfni.V512.GaloisFieldAffineTransform(value, matrices[c2[j]], 0);
                a3 ^= Gfni.V512.GaloisFieldAffineTransform(value, matrices[c3[j]], 0);
            }
            Avx512F.Store(repairBase + offset, a0);
            Avx512F.Store(repairBase + symbolStride + offset, a1);
            Avx512F.Store(repairBase + 2 * symbolStride + offset, a2);
            Avx512F.Store(repairBase + 3 * symbolStride + offset, a3);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void AddScaledScalar(byte* destination, byte* source, int length, byte coefficient)
    {
        var table = GaloisField256.ProductTable;
        var row = coefficient << 8;
        for (var i = 0; i < length; i++) destination[i] ^= table[row | source[i]];
    }
}