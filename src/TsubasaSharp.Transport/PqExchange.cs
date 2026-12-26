using TsubasaSharp.Crypto;

namespace TsubasaSharp.Transport;

/// <summary>Builds the symbols of one ML-KEM object (encapsulation key or ciphertext) as KEM frames.</summary>
internal sealed class PqSender
{
    private readonly List<byte[]> _frames = new();
    private int _next;
    public int SourceCount { get; }

    public PqSender(ReadOnlySpan<byte> blob, byte sourceKind, byte repairKind)
    {
        SourceCount = (blob.Length + PqExchange.SymbolSize - 1) / PqExchange.SymbolSize;
        if (SourceCount == 0 || SourceCount > 255) throw new ArgumentException("PQ object length out of range", nameof(blob));
        const int payload = PqExchange.SymbolSize;
        const int e = payload + 2;
        var symbols = new byte[SourceCount][];
        for (int i = 0; i < SourceCount; i++)
        {
            var sym = new byte[e];
            sym[1] = (byte)payload;
            int available = Math.Min(payload, blob.Length - i * payload);
            if (available > 0) blob.Slice(i * payload, available).CopyTo(sym.AsSpan(2));
            symbols[i] = sym;
            _frames.Add(FrameCodec.BuildPaddedKem(sourceKind, (byte)SourceCount, (byte)i, 0, sym.AsSpan(2), PqExchange.Pad()));
        }
        int repairs = SourceCount + PqExchange.ExtraRepairs;
        var coefficients = new byte[SourceCount];
        for (int r = 0; r < repairs; r++)
        {
            uint seed = Gf256.RepairSeed(0, r);
            Gf256.FillCoefficients(coefficients, seed);
            var coded = new byte[e];
            for (int i = 0; i < SourceCount; i++) Gf256.XorScaled(coded, symbols[i], coefficients[i]);
            _frames.Add(FrameCodec.BuildPaddedKem(repairKind, (byte)SourceCount, 0, seed, coded, PqExchange.Pad()));
        }
    }

    public List<byte[]> Take(int count)
    {
        var result = new List<byte[]>(Math.Max(0, count));
        for (int i = 0; i < count; i++)
        {
            result.Add(_frames[_next % _frames.Count]);
            _next++;
        }
        return result;
    }
}

/// <summary>Rebuilds one ML-KEM object from source and repair symbols, ignoring the rest until complete.</summary>
internal sealed class PqReceiver
{
    private readonly int _n;
    private readonly int _size;
    private readonly byte _sourceKind;
    private readonly byte _repairKind;
    private readonly Dictionary<int, byte[]> _got = new();
    private readonly HashSet<uint> _seen = new();
    private readonly GfBlockDecoder _decoder;
    private bool _solved;

    public PqReceiver(int size, byte sourceKind, byte repairKind)
    {
        _size = size;
        _n = (size + PqExchange.SymbolSize - 1) / PqExchange.SymbolSize;
        _sourceKind = sourceKind;
        _repairKind = repairKind;
        _decoder = new GfBlockDecoder(_n, PqExchange.SymbolSize + 2);
    }

    public int SourceCount => _n;

    public int HeldCount => _got.Count == _n ? _n : Math.Min(_got.Count + _seen.Count, _n - 1);

    public byte[]? Add(byte kind, byte n, byte idx, uint seed, ReadOnlySpan<byte> data)
    {
        if (n != _n || _got.Count == _n) return _got.Count == _n ? Blob() : null;
        if (kind == _sourceKind)
        {
            if (data.Length != PqExchange.SymbolSize || idx >= _n || _got.ContainsKey(idx)) return null;
            var symbol = new byte[PqExchange.SymbolSize + 2];
            symbol[1] = (byte)PqExchange.SymbolSize;
            data.CopyTo(symbol.AsSpan(2));
            _decoder.AddSource(idx, symbol);
            _got[idx] = data.ToArray();
        }
        else if (kind == _repairKind)
        {
            if (data.Length != PqExchange.SymbolSize + 2) return null;
            if (!_seen.Add(seed)) return null;
            if (_seen.Count > _n + PqExchange.ExtraRepairs)
            {
                _seen.Remove(seed);
                return null;
            }
            _decoder.AddRepair(seed, data);
        }
        else
        {
            return null;
        }
        if (_got.Count < _n && _decoder.Rows >= _n && !_solved && _decoder.TrySolve(out byte[][]? sources) && sources != null)
        {
            _solved = true;
            for (int i = 0; i < _n; i++)
            {
                if (_got.ContainsKey(i)) continue;
                byte[] symbol = sources[i];
                if (symbol.Length == PqExchange.SymbolSize + 2 && ((symbol[0] << 8) | symbol[1]) == PqExchange.SymbolSize)
                    _got[i] = symbol.AsSpan(2).ToArray();
            }
        }
        return _got.Count == _n ? Blob() : null;
    }

    private byte[]? Blob()
    {
        var blob = new byte[_size];
        for (int i = 0; i < _n; i++)
        {
            if (!_got.TryGetValue(i, out byte[]? part)) return null;
            int offset = i * PqExchange.SymbolSize;
            int count = Math.Min(PqExchange.SymbolSize, _size - offset);
            part.AsSpan(0, count).CopyTo(blob.AsSpan(offset));
        }
        return blob;
    }
}

internal sealed class PqReceipt
{
    public List<byte[]> InitialFrames { get; } = new();
    public List<byte[]> Phase1Frames { get; } = new();
    public bool Upgrade { get; set; }
    public byte[]? SharedSecret { get; set; }
    public byte[]? Transcript { get; set; }
    public bool Failed { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// The latest post-quantum exchange of link/pq.go: the initiator sends an ML-KEM-768
/// encapsulation key cut into 14 symbols, the responder answers with the 13-symbol
/// ciphertext, both use 8+ repairs and count KEMHave frames. All KEM frames are
/// sealed under phase 0 (in short sessions with four zero bytes appended).
/// </summary>
internal sealed class PqExchange
{
    public const int SymbolSize = 89;
    public const int ExtraRepairs = 8;
    public const int FrameMin = 100;
    public const int FrameMax = 252;
    public const byte KeySource = 1;
    public const byte KeyRepair = 2;
    public const byte CipherSource = 3;
    public const byte CipherRepair = 4;
    public const byte Have = 5;

    private readonly bool _initiator;
    private MlKem768KeyPair? _dk;
    private byte[]? _key;
    private PqSender? _out;
    private PqReceiver? _in;
    private bool _done;
    private byte _tries;
    private readonly HashSet<byte> _answered = new();

    public PqExchange(bool initiator) => _initiator = initiator;

    public bool IsInitiator => _initiator;
    public bool Done => _done;
    public bool Begun => _out != null;

    public static int Pad() => Random.Shared.Next(FrameMin, FrameMax + 1);

    private int Flight() => 2 * _out!.SourceCount + Random.Shared.Next(0, ExtraRepairs / 2 + 1);

    public List<byte[]>? Initiate()
    {
        if (!_initiator || _out != null) return null;
        MlKem768KeyPair dk = MlKem768.GenerateKeyPair();
        _dk = dk;
        _key = dk.EncapsulationKey;
        _out = new PqSender(_key, KeySource, KeyRepair);
        _in = new PqReceiver(1088, CipherSource, CipherRepair);
        return _out.Take(Flight());
    }

    /// <summary>One initiator count tick. Returns KEM frames to seal under phase 0, or null when there is nothing to send.</summary>
    public List<byte[]>? Tick()
    {
        if (!_initiator || _done || _out == null || _in == null) return null;
        int held = _in.HeldCount;
        var frames = new List<byte[]>();
        if (held == 0) frames.AddRange(_out.Take((_out.SourceCount + 1) / 2));
        _tries++;
        frames.Add(FrameCodec.BuildPaddedKem(Have, (byte)held, _tries, 0, ReadOnlySpan<byte>.Empty, Pad()));
        return frames;
    }

    public PqReceipt Handle(byte kind, byte n, byte idx, uint seed, byte[] data)
    {
        var receipt = new PqReceipt();
        if (!_initiator)
        {
            if (!_done && (kind == KeySource || kind == KeyRepair))
            {
                _in ??= new PqReceiver(1184, KeySource, KeyRepair);
                byte[]? key = _in.Add(kind, n, idx, seed, data);
                if (key == null) return receipt;
                try
                {
                    MlKemEncapsulationResult enc = MlKem768.Encapsulate(key);
                    _out = new PqSender(enc.Ciphertext, CipherSource, CipherRepair);
                    _in = null;
                    _answered.Clear();
                    _done = true;
                    receipt.Upgrade = true;
                    receipt.SharedSecret = enc.SharedSecret;
                    receipt.Transcript = Concat(key, enc.Ciphertext);
                    receipt.InitialFrames.AddRange(_out.Take(Flight()));
                }
                catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or ArgumentException)
                {
                    receipt.Failed = true;
                    receipt.Error = ex.Message;
                }
                return receipt;
            }
            if (_done && _out != null && kind == Have)
            {
                if (!_answered.Add(idx)) return receipt;
                int missing = _out.SourceCount - n;
                if (missing <= 0) return receipt;
                receipt.InitialFrames.AddRange(_out.Take(missing + 2));
                return receipt;
            }
            return receipt;
        }
        if (_done || _in == null || _out == null) return receipt;
        if (kind != CipherSource && kind != CipherRepair) return receipt;
        byte[]? blob = _in.Add(kind, n, idx, seed, data);
        if (blob == null) return receipt;
        try
        {
            byte[] shared = _dk!.Decapsulate(blob);
            receipt.Upgrade = true;
            receipt.SharedSecret = shared;
            receipt.Transcript = Concat(_key!, blob);
            _dk = null;
            _key = null;
            _out = null;
            _in = null;
            _done = true;
            receipt.Phase1Frames.Add(FrameCodec.BuildNone());
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            receipt.Failed = true;
            receipt.Error = ex.Message;
        }
        return receipt;
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var result = new byte[a.Length + b.Length];
        a.CopyTo(result, 0);
        b.CopyTo(result, a.Length);
        return result;
    }
}
