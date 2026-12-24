using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace TsubasaSharp.Crypto.Fec;

/// <summary>
/// A source payload emitted by <see cref="FecStripeDecoder"/>.
/// <see cref="Reconstructed"/> distinguishes an arriving source from one rebuilt
/// from repairs.
/// </summary>
public sealed record FecRecoveredSymbol(
    uint Generation,
    int SourceIndex,
    byte[] Payload,
    bool Reconstructed);

/// <summary>
/// Decoder for Tsubasa's baseline outer FEC stripe scheme. Sources carry raw
/// payloads; repairs are versions of the largest source symbol padded with a
/// two-byte big-endian payload length. Repair coefficients are generated from the
/// caller-supplied seed, so this decoder is independent of how an encoder picked
/// that seed. The seeded/mixed coefficient upgrade is not implemented here.
/// </summary>
/// <remarks>
/// <para>
/// Up to 1024 sources and coded symbols of at most 65535 bytes are accepted,
/// matching the baseline wire bounds. Repair equations are retained for a generation
/// until at most <c>k + 8</c> distinct seeds have arrived.
/// </para>
/// <para>
/// The decoder keeps at most the configured number of generations, in first-seen
/// order; opening another retires the oldest slot. Solved generations remain in the
/// table until that FIFO eviction, but never emit again. Recently retired generation
/// ids are remembered in a bounded tombstone range set so late symbols cannot
/// reopen them; contiguous ids share an entry, so a sequential generation history
/// remains protected without memory growing with its length. There is no
/// retired-symbol replay, HARQ/shortfall reporting, loss statistics, time-based
/// expiry, or persistence in this API.
/// </para>
/// </remarks>
public sealed class FecStripeDecoder
{
    private const int MaxSourceCount = 1024;
    private const int MaxSymbolLength = 65535;
    private const int RepairAllowance = 8;
    private const int DeliveredWordBits = 64;
    private const int DeliveredWordCount = MaxSourceCount / DeliveredWordBits;
    private static readonly FecRecoveredSymbol[] NoSymbols = [];
    private static readonly byte[] Products = GaloisField256.ProductTable;

    private readonly int _maxGenerations;
    private readonly long _maxRetiredRanges;
    private readonly Dictionary<uint, GenerationState> _generations = new();
    private readonly Queue<uint> _openOrder = new();
    private readonly List<RetiredRange> _retired = new();

    /// <summary>Creates a decoder with a bounded FIFO table of generations.</summary>
    /// <param name="maxGenerations">Maximum number of currently tracked generations; must be positive.</param>
    public FecStripeDecoder(int maxGenerations = 32)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxGenerations, 1);
        _maxGenerations = maxGenerations;
        _maxRetiredRanges = Math.Max(16L, Math.Min((long)maxGenerations * 4, 65536));
    }

    /// <summary>Number of generations currently held in the bounded table, including solved ones.</summary>
    public int OpenGenerations => _generations.Count;

    /// <summary>
    /// The first generation still held in the table, exposed for diagnostics. It is
    /// <c>-1</c> when the table is empty; otherwise this is the unchecked 32-bit
    /// cast of the generation id.
    /// </summary>
    public int OldestGeneration => _openOrder.Count == 0 ? -1 : unchecked((int)_openOrder.Peek());

    /// <summary>
    /// Records one received source and returns the newly delivered symbols: the
    /// source itself (unless already delivered) followed by any missing sources
    /// reconstructed by this arrival, in ascending source-index order.
    /// </summary>
    public IReadOnlyList<FecRecoveredSymbol> AddSource(uint generation, int sourceIndex, ReadOnlySpan<byte> payload)
    {
        if (sourceIndex < 0 || sourceIndex >= MaxSourceCount)
            return NoSymbols;
        if (!TryGetGeneration(generation, out var state))
            return NoSymbols;
        if (state.Solved)
            return NoSymbols;
        if (state.Known && sourceIndex >= state.SourceCount)
            return NoSymbols;

        List<FecRecoveredSymbol>? emitted = null;
        if (!state.IsDelivered(sourceIndex))
        {
            // Keep an internal copy separate from the caller-visible emission.
            state.Sources[sourceIndex] = payload.ToArray();
            state.HaveCount++;
            state.MarkDelivered(sourceIndex);
            emitted = [new FecRecoveredSymbol(generation, sourceIndex, payload.ToArray(), false)];
        }

        var reconstructed = TrySolve(state);
        if (reconstructed is null)
            return emitted ?? (IReadOnlyList<FecRecoveredSymbol>)NoSymbols;
        if (emitted is null)
            return reconstructed;
        emitted.AddRange(reconstructed);
        return emitted;
    }

    /// <summary>
    /// Records one received repair equation and returns only newly reconstructed
    /// sources, in ascending source-index order. Dimensions must agree with any
    /// repair already accepted for the generation, seeds are deduplicated, and at
    /// most <c>sourceCount + 8</c> equations are retained. <paramref name="repairIndex"/>
    /// is metadata only: coefficients and deduplication use <paramref name="seed"/>.
    /// </summary>
    public IReadOnlyList<FecRecoveredSymbol> AddRepair(
        uint generation,
        int sourceCount,
        int repairIndex,
        uint seed,
        ReadOnlySpan<byte> coded)
    {
        _ = repairIndex;
        if (sourceCount < 1 || sourceCount > MaxSourceCount)
            return NoSymbols;
        var symbolLength = coded.Length;
        if (symbolLength < 1 || symbolLength > MaxSymbolLength)
            return NoSymbols;
        if (!TryGetGeneration(generation, out var state))
            return NoSymbols;
        if (state.Solved)
            return NoSymbols;

        if (state.Known)
        {
            if (sourceCount != state.SourceCount || symbolLength != state.SymbolLength)
                return NoSymbols;
            if (state.Seeds!.Contains(seed))
                return NoSymbols;
            if (state.Repairs!.Count >= sourceCount + RepairAllowance)
                return NoSymbols;
        }
        else
        {
            state.Known = true;
            state.SourceCount = sourceCount;
            state.SymbolLength = symbolLength;
            state.Repairs = new List<RepairEquation>(sourceCount + RepairAllowance);
            state.Seeds = new HashSet<uint>(sourceCount + RepairAllowance);

            // Sources tagged above the now-known k were already handed upward as
            // direct arrivals, but cannot contribute to this generation's equations.
            for (var index = sourceCount; index < MaxSourceCount; index++)
            {
                if (state.Sources[index] is null)
                    continue;
                state.Sources[index] = null;
                state.HaveCount--;
            }
        }

        state.Seeds.Add(seed);
        state.Repairs.Add(new RepairEquation(seed, coded.ToArray()));
        var reconstructed = TrySolve(state);
        return reconstructed ?? (IReadOnlyList<FecRecoveredSymbol>)NoSymbols;
    }

    /// <summary>Forgets every tracked and recently retired generation.</summary>
    public void Clear()
    {
        _generations.Clear();
        _openOrder.Clear();
        _retired.Clear();
    }

    private bool TryGetGeneration(uint generation, [NotNullWhen(true)] out GenerationState? state)
    {
        if (_generations.TryGetValue(generation, out var existing))
        {
            state = existing;
            return true;
        }
        if (IsRetired(generation))
        {
            state = null;
            return false;
        }

        if (_generations.Count >= _maxGenerations)
            RetireOldest();

        state = new GenerationState(generation);
        _generations.Add(generation, state);
        _openOrder.Enqueue(generation);
        return true;
    }

    private void RetireOldest()
    {
        if (_openOrder.Count == 0)
            return;

        var retired = _openOrder.Dequeue();
        _generations.Remove(retired);
        RememberRetired(retired);
    }

    private bool IsRetired(uint generation)
    {
        var low = 0;
        var high = _retired.Count - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) >> 1);
            var range = _retired[middle];
            if (generation < range.Start)
                high = middle - 1;
            else if (generation > range.End)
                low = middle + 1;
            else
                return true;
        }
        return false;
    }

    private void RememberRetired(uint generation)
    {
        var index = 0;
        while (index < _retired.Count && _retired[index].Start < generation)
            index++;
        if (index > 0 && _retired[index - 1].End >= generation)
            return;

        var joinsPrevious = index > 0 && generation > 0 && _retired[index - 1].End == generation - 1;
        var joinsNext = index < _retired.Count && generation < uint.MaxValue && _retired[index].Start == generation + 1;
        if (joinsPrevious && joinsNext)
        {
            _retired[index - 1] = _retired[index - 1] with { End = _retired[index].End };
            _retired.RemoveAt(index);
        }
        else if (joinsPrevious)
        {
            _retired[index - 1] = _retired[index - 1] with { End = generation };
        }
        else if (joinsNext)
        {
            _retired[index] = _retired[index] with { Start = generation };
        }
        else
        {
            _retired.Insert(index, new RetiredRange(generation, generation));
            while (_retired.Count > _maxRetiredRanges)
                _retired.RemoveAt(0);
        }
    }

    private static List<FecRecoveredSymbol>? TrySolve(GenerationState state)
    {
        if (!state.Known || state.Solved)
            return null;
        if (state.HaveCount >= state.SourceCount)
        {
            state.Release();
            return null;
        }

        var repairs = state.Repairs;
        if (repairs is null || state.HaveCount + repairs.Count < state.SourceCount)
            return null;

        var missing = new int[state.SourceCount - state.HaveCount];
        var missingCount = 0;
        for (var index = 0; index < state.SourceCount; index++)
        {
            if (state.Sources[index] is null)
                missing[missingCount++] = index;
        }
        if (missingCount != missing.Length)
            return null;

        var recovered = Rebuild(state, missing, repairs);
        if (recovered is null)
            return null;

        state.Release();
        return recovered;
    }

    private static List<FecRecoveredSymbol>? Rebuild(
        GenerationState state,
        int[] missing,
        List<RepairEquation> repairs)
    {
        var missingCount = missing.Length;
        var sourceCount = state.SourceCount;
        var symbolLength = state.SymbolLength;
        if (symbolLength < 2 || missingCount == 0 || repairs.Count < missingCount)
            return null;

        // Select an independent set of equations using only the unknown columns.
        var basis = new byte[missingCount * missingCount];
        var leads = new int[missingCount];
        var selected = new RepairEquation[missingCount];
        var coefficients = new byte[sourceCount];
        var reduced = new byte[missingCount];
        var rank = 0;

        foreach (var repair in repairs)
        {
            FecStripeEncoder.FillCoefficients(coefficients, repair.Seed);
            for (var column = 0; column < missingCount; column++)
                reduced[column] = coefficients[missing[column]];

            for (var row = 0; row < rank; row++)
            {
                var factor = reduced[leads[row]];
                if (factor != 0)
                    MultiplyAdd(reduced, 0, basis, row * missingCount, missingCount, factor);
            }

            var pivot = -1;
            for (var column = 0; column < missingCount; column++)
            {
                if (reduced[column] == 0)
                    continue;
                pivot = column;
                break;
            }
            if (pivot < 0)
                continue;

            var inverse = GaloisField256.Inverse(reduced[pivot]);
            if (inverse != 1)
                MultiplyInPlace(reduced, 0, missingCount, inverse);
            Buffer.BlockCopy(reduced, 0, basis, rank * missingCount, missingCount);
            leads[rank] = pivot;
            selected[rank] = repair;
            rank++;
            if (rank == missingCount)
                break;
        }

        if (rank < missingCount)
            return null; // More equations are needed; do not mark this generation solved.

        var known = new int[sourceCount - missingCount];
        var knownCount = 0;
        for (var index = 0; index < sourceCount; index++)
        {
            if (state.Sources[index] is not null)
                known[knownCount++] = index;
        }

        // Build the missing-column matrix and remove known symbols from each right side.
        var matrix = new byte[missingCount * missingCount];
        var right = new byte[missingCount * symbolLength];
        for (var row = 0; row < missingCount; row++)
        {
            var repair = selected[row];
            var rightOffset = row * symbolLength;
            Buffer.BlockCopy(repair.Coded, 0, right, rightOffset, symbolLength);
            FecStripeEncoder.FillCoefficients(coefficients, repair.Seed);
            for (var column = 0; column < missingCount; column++)
                matrix[row * missingCount + column] = coefficients[missing[column]];

            for (var knownIndex = 0; knownIndex < knownCount; knownIndex++)
            {
                var sourceIndex = known[knownIndex];
                var factor = coefficients[sourceIndex];
                if (factor == 0)
                    continue;

                var payload = state.Sources[sourceIndex]!;
                var productBase = factor << 8;
                right[rightOffset] ^= Products[productBase | (byte)(payload.Length >> 8)];
                right[rightOffset + 1] ^= Products[productBase | (byte)payload.Length];
                var payloadLength = Math.Min(payload.Length, symbolLength - 2);
                if (payloadLength > 0)
                    MultiplyAdd(right, rightOffset + 2, payload, 0, payloadLength, factor);
            }
        }

        // Gauss-Jordan elimination over GF(256), carrying every coded byte along.
        for (var column = 0; column < missingCount; column++)
        {
            var pivotRow = column;
            while (pivotRow < missingCount && matrix[pivotRow * missingCount + column] == 0)
                pivotRow++;
            if (pivotRow == missingCount)
                return null;

            if (pivotRow != column)
            {
                var rowA = column * missingCount;
                var rowB = pivotRow * missingCount;
                for (var i = 0; i < missingCount; i++)
                {
                    (matrix[rowA + i], matrix[rowB + i]) = (matrix[rowB + i], matrix[rowA + i]);
                }
                var rightA = column * symbolLength;
                var rightB = pivotRow * symbolLength;
                for (var i = 0; i < symbolLength; i++)
                {
                    (right[rightA + i], right[rightB + i]) = (right[rightB + i], right[rightA + i]);
                }
            }

            var pivotOffset = column * missingCount;
            var inverse = GaloisField256.Inverse(matrix[pivotOffset + column]);
            if (inverse != 1)
            {
                MultiplyInPlace(matrix, pivotOffset + column, missingCount - column, inverse);
                MultiplyInPlace(right, column * symbolLength, symbolLength, inverse);
            }

            for (var row = 0; row < missingCount; row++)
            {
                if (row == column)
                    continue;
                var factor = matrix[row * missingCount + column];
                if (factor == 0)
                    continue;

                matrix[row * missingCount + column] = 0;
                if (column + 1 < missingCount)
                {
                    MultiplyAdd(
                        matrix,
                        row * missingCount + column + 1,
                        matrix,
                        pivotOffset + column + 1,
                        missingCount - column - 1,
                        factor);
                }
                MultiplyAdd(right, row * symbolLength, right, column * symbolLength, symbolLength, factor);
            }
        }

        var payloadLengths = new int[missingCount];
        for (var row = 0; row < missingCount; row++)
        {
            var offset = row * symbolLength;
            var payloadLength = (right[offset] << 8) | right[offset + 1];
            if (payloadLength > symbolLength - 2)
                return null;
            payloadLengths[row] = payloadLength;
        }

        var recovered = new List<FecRecoveredSymbol>(missingCount);
        for (var row = 0; row < missingCount; row++)
        {
            var payload = new byte[payloadLengths[row]];
            if (payload.Length != 0)
                Buffer.BlockCopy(right, row * symbolLength + 2, payload, 0, payload.Length);
            recovered.Add(new FecRecoveredSymbol(state.Generation, missing[row], payload, true));
        }
        return recovered;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void MultiplyAdd(
        byte[] target,
        int targetOffset,
        byte[] source,
        int sourceOffset,
        int length,
        byte factor)
    {
        var table = Products;
        var productBase = factor << 8;
        for (var i = 0; i < length; i++)
            target[targetOffset + i] ^= table[productBase | source[sourceOffset + i]];
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void MultiplyInPlace(byte[] target, int offset, int length, byte factor)
    {
        var table = Products;
        var productBase = factor << 8;
        for (var i = 0; i < length; i++)
            target[offset + i] = table[productBase | target[offset + i]];
    }

    private sealed class GenerationState
    {
        public GenerationState(uint generation) => Generation = generation;

        public uint Generation { get; }
        public bool Known;
        public int SourceCount;
        public int SymbolLength;
        public bool Solved;
        public int HaveCount;
        public readonly byte[]?[] Sources = new byte[]?[MaxSourceCount];
        public readonly ulong[] Delivered = new ulong[DeliveredWordCount];
        public List<RepairEquation>? Repairs;
        public HashSet<uint>? Seeds;

        public bool IsDelivered(int index) =>
            (Delivered[index >> 6] & (1UL << (index & 63))) != 0;

        public void MarkDelivered(int index) =>
            Delivered[index >> 6] |= 1UL << (index & 63);

        public void Release()
        {
            Solved = true;
            HaveCount = 0;
            Array.Clear(Sources, 0, Sources.Length);
            Array.Clear(Delivered, 0, Delivered.Length);
            Repairs = null;
            Seeds = null;
        }
    }

    private readonly record struct RepairEquation(uint Seed, byte[] Coded);

    private readonly record struct RetiredRange(uint Start, uint End);
}
