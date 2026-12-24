using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text.Json;
using TsubasaSharp.Crypto;
using TsubasaSharp.Crypto.Fec;

namespace TsubasaSharp.Benchmarks;

/// <summary>
/// M0 synthetic hot loop: for each generation, seal K packets of 1200-byte
/// plaintext with AES-256-GCM (16-byte AAD), then feed the K sealed frames
/// (ciphertext||tag, 1216 bytes) to the FEC encoder as sources and produce R
/// repair symbols. The Go oracle in benchmarks/oracle/m0hot executes the same
/// sequence with upstream internal/vaes and internal/fec. All options and
/// buffer sizes are fixed before timing; the hot loop allocates nothing on the
/// C# side.
/// </summary>
internal static class Program
{
    private const int TagBytes = 16;
    private const int Batch = 16;

    private static int Main(string[] args)
    {
        try
        {
            var options = Options.Parse(args);
            return options.Mode switch
            {
                "hotloop" => RunHotLoop(options),
                "components" => RunComponents(options),
                "alloc" => RunAllocation(options),
                "soak" => RunSoak(options),
                _ => throw new ArgumentException($"unknown mode '{options.Mode}' (expected hotloop, alloc or soak)"),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 2;
        }
    }

    private static int RunHotLoop(Options options)
    {
        using var workload = new CryptoFecWorkload(options.Sources, options.Repairs, options.PayloadBytes);
        // Warm up the JIT, tiering and caches before the first measured sample.
        var warmupIterations = MeasureFor(workload, options.WarmupMs);
        // Compare digests at generation 0 so the warmup iteration count does not change the FEC seed.
        string digest;
        using (var fresh = new CryptoFecWorkload(options.Sources, options.Repairs, options.PayloadBytes))
            digest = fresh.ComputeDigest();
        var samples = new List<Sample>(options.Samples);
        for (var s = 0; s < options.Samples; s++)
        {
            var start = Stopwatch.GetTimestamp();
            var iterations = MeasureFor(workload, options.MeasureMs);
            var elapsed = Stopwatch.GetElapsedTime(start);
            var logicalBytes = iterations * (long)options.Sources * options.PayloadBytes;
            var sealedBytes = iterations * (long)options.Sources * workload.SealedBytes;
            samples.Add(new Sample(s, elapsed.TotalSeconds, iterations,
                logicalBytes / elapsed.TotalSeconds / 1e9, sealedBytes / elapsed.TotalSeconds / 1e9,
                elapsed.TotalMilliseconds * 1_000_000.0 / iterations));
        }
        WriteJson(options.JsonPath, w =>
        {
            w.WriteStartObject();
            w.WriteString("kind", "csharp-benchtool");
            w.WriteString("mode", "hotloop");
            WriteEnvironment(w, options);
            w.WriteStartObject("workload");
            w.WriteNumber("sources", options.Sources);
            w.WriteNumber("repairs", options.Repairs);
            w.WriteNumber("payloadBytes", options.PayloadBytes);
            w.WriteNumber("sealedBytes", workload.SealedBytes);
            w.WriteNumber("aadBytes", workload.AadBytes);
            w.WriteNumber("nonceBytes", 12);
            w.WriteNumber("symbolBytes", workload.SymbolBytes);
            w.WriteNumber("warmupMs", options.WarmupMs);
            w.WriteNumber("measureMs", options.MeasureMs);
            w.WriteNumber("warmupIterations", warmupIterations);
            w.WriteBoolean("encryptEverySource", true);
            w.WriteEndObject();
            w.WriteStartArray("samples");
            foreach (var sample in samples) sample.Write(w);
            w.WriteEndArray();
            w.WriteString("digest", digest);
            w.WriteNumber("medianLogicalGBps", Median(samples.Select(x => x.LogicalGBps)));
            w.WriteNumber("minLogicalGBps", samples.Min(x => x.LogicalGBps));
            w.WriteNumber("maxLogicalGBps", samples.Max(x => x.LogicalGBps));
            w.WriteNumber("medianSealedGBps", Median(samples.Select(x => x.SealedGBps)));
            w.WriteNumber("medianNsPerIteration", Median(samples.Select(x => x.NsPerIteration)));
            w.WriteEndObject();
        });
        return 0;
    }

    private static int RunComponents(Options options)
    {
        using var workload = new CryptoFecWorkload(options.Sources, options.Repairs, options.PayloadBytes);
        var names = new[] { "aead-only", "fec-only", "combined" };
        var components = new List<ComponentSample>(names.Length);
        for (var c = 0; c < names.Length; c++)
        {
            MeasureComponent(workload, options.WarmupMs, c);
            var logical = new double[options.Samples];
            var ns = new double[options.Samples];
            var iterations = 0L;
            for (var s = 0; s < options.Samples; s++)
            {
                var start = Stopwatch.GetTimestamp();
                iterations = MeasureComponent(workload, options.MeasureMs, c);
                var elapsed = Stopwatch.GetElapsedTime(start);
                logical[s] = iterations * (long)options.Sources * options.PayloadBytes / elapsed.TotalSeconds / 1e9;
                ns[s] = elapsed.TotalMilliseconds * 1_000_000.0 / iterations;
            }
            components.Add(new ComponentSample(names[c], iterations, Median(logical), ns.Min(), ns.Max()));
        }
        WriteJson(options.JsonPath, w =>
        {
            w.WriteStartObject();
            w.WriteString("kind", "csharp-benchtool");
            w.WriteString("mode", "components");
            WriteEnvironment(w, options);
            w.WriteStartArray("components");
            foreach (var component in components) component.Write(w);
            w.WriteEndArray();
            w.WriteEndObject();
        });
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MeasureComponent(CryptoFecWorkload workload, int milliseconds, int component)
    {
        var start = Stopwatch.GetTimestamp();
        var endTicks = milliseconds * (Stopwatch.Frequency / 1000L);
        long iterations = 0;
        while (Stopwatch.GetTimestamp() - start < endTicks)
        {
            for (var i = 0; i < Batch; i++)
            {
                switch (component)
                {
                    case 0: workload.IterateAeadOnly(); break;
                    case 1: workload.IterateFecOnly(); break;
                    default: workload.Iterate(); break;
                }
            }
            iterations += Batch;
        }
        return iterations;
    }

    private static int RunAllocation(Options options)
    {
        using var workload = new CryptoFecWorkload(options.Sources, options.Repairs, options.PayloadBytes);
        for (var i = 0; i < 2000; i++) workload.Iterate();
        var trials = new List<long>(options.Samples);
        var iterationsPerTrial = Math.Max(options.AllocationIterations, 100);
        for (var t = 0; t < options.Samples; t++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < iterationsPerTrial; i++) workload.Iterate();
            var after = GC.GetAllocatedBytesForCurrentThread();
            trials.Add(after - before);
        }
        var digest = workload.ComputeDigest();
        WriteJson(options.JsonPath, w =>
        {
            w.WriteStartObject();
            w.WriteString("kind", "csharp-benchtool");
            w.WriteString("mode", "alloc");
            WriteEnvironment(w, options);
            w.WriteNumber("iterationsPerTrial", iterationsPerTrial);
            w.WriteNumber("trials", options.Samples);
            w.WriteNumber("logicalBytesPerIteration", options.Sources * options.PayloadBytes);
            w.WriteStartArray("allocatedBytesPerTrial");
            foreach (var bytes in trials) w.WriteNumberValue(bytes);
            w.WriteEndArray();
            w.WriteNumber("allocatedBytesPerIteration", trials.Max() / (double)iterationsPerTrial);
            w.WriteBoolean("steadyStateZeroAllocation", trials.All(x => x == 0));
            w.WriteString("digest", digest);
            w.WriteEndObject();
        });
        return trials.All(x => x == 0) ? 0 : 3;
    }

    private static int RunSoak(Options options)
    {
        using var workload = new CryptoFecWorkload(options.Sources, options.Repairs, options.PayloadBytes);
        var process = Process.GetCurrentProcess();
        for (var i = 0; i < 2000; i++) workload.Iterate();
        var gc0 = GC.CollectionCount(0);
        var gc1 = GC.CollectionCount(1);
        var gc2 = GC.CollectionCount(2);
        var start = Stopwatch.GetTimestamp();
        var startMemory = GC.GetTotalMemory(false);
        var snapshots = new List<MemorySnapshot>();
        long iterations = 0;
        double nextSnapshotAt = 0;
        var checkedAt = 0L;
        while (true)
        {
            checkedAt = Stopwatch.GetTimestamp();
            var elapsed = Stopwatch.GetElapsedTime(start, checkedAt).TotalSeconds;
            if (elapsed >= options.SoakSeconds) break;
            if (elapsed >= nextSnapshotAt)
            {
                process.Refresh();
                snapshots.Add(new MemorySnapshot(elapsed, process.WorkingSet64, process.PrivateMemorySize64,
                    GC.GetTotalMemory(false), GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)));
                Console.Error.WriteLine($"[soak] t={elapsed:F1}s iterations={iterations} ws={process.WorkingSet64 / (1024.0 * 1024.0):F1}MiB private={process.PrivateMemorySize64 / (1024.0 * 1024.0):F1}MiB gc0={GC.CollectionCount(0) - gc0}");
                nextSnapshotAt += options.SoakIntervalSeconds;
            }
            for (var i = 0; i < Batch; i++) workload.Iterate();
            iterations += Batch;
        }
        var totalSeconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        process.Refresh();
        snapshots.Add(new MemorySnapshot(totalSeconds, process.WorkingSet64, process.PrivateMemorySize64,
            GC.GetTotalMemory(false), GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)));
        var digest = workload.ComputeDigest();
        WriteJson(options.JsonPath, w =>
        {
            w.WriteStartObject();
            w.WriteString("kind", "csharp-benchtool");
            w.WriteString("mode", "soak");
            WriteEnvironment(w, options);
            w.WriteNumber("configuredSeconds", options.SoakSeconds);
            w.WriteNumber("elapsedSeconds", totalSeconds);
            w.WriteNumber("iterations", iterations);
            w.WriteNumber("logicalBytesProcessed", iterations * (long)options.Sources * options.PayloadBytes);
            w.WriteNumber("workingSetStartBytes", snapshots[0].WorkingSetBytes);
            w.WriteNumber("workingSetEndBytes", snapshots[^1].WorkingSetBytes);
            w.WriteNumber("workingSetMinBytes", snapshots.Min(x => x.WorkingSetBytes));
            w.WriteNumber("workingSetMaxBytes", snapshots.Max(x => x.WorkingSetBytes));
            w.WriteNumber("peakWorkingSetBytes", process.PeakWorkingSet64);
            w.WriteNumber("privateStartBytes", snapshots[0].PrivateBytes);
            w.WriteNumber("privateEndBytes", snapshots[^1].PrivateBytes);
            w.WriteNumber("privateMinBytes", snapshots.Min(x => x.PrivateBytes));
            w.WriteNumber("privateMaxBytes", snapshots.Max(x => x.PrivateBytes));
            w.WriteNumber("managedHeapStartBytes", startMemory);
            w.WriteNumber("managedHeapEndBytes", snapshots[^1].ManagedHeapBytes);
            w.WriteNumber("gcGen0Collections", GC.CollectionCount(0) - gc0);
            w.WriteNumber("gcGen1Collections", GC.CollectionCount(1) - gc1);
            w.WriteNumber("gcGen2Collections", GC.CollectionCount(2) - gc2);
            w.WriteString("digest", digest);
            w.WriteStartArray("snapshots");
            foreach (var snapshot in snapshots) snapshot.Write(w);
            w.WriteEndArray();
            w.WriteEndObject();
        });
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MeasureFor(CryptoFecWorkload workload, int milliseconds)
    {
        var start = Stopwatch.GetTimestamp();
        var endTicks = milliseconds * (Stopwatch.Frequency / 1000L);
        long iterations = 0;
        while (Stopwatch.GetTimestamp() - start < endTicks)
        {
            for (var i = 0; i < Batch; i++) workload.Iterate();
            iterations += Batch;
        }
        return iterations;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(x => x).ToArray();
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    private static void WriteJson(string? path, Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            write(writer);
        }
        var bytes = stream.ToArray();
        if (string.IsNullOrEmpty(path))
        {
            Console.Out.Write(System.Text.Encoding.UTF8.GetString(bytes));
            Console.Out.WriteLine();
        }
        else
        {
            var full = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
            Console.WriteLine($"wrote {full}");
        }
    }

    private static void WriteEnvironment(Utf8JsonWriter w, Options options)
    {
        w.WriteString("runtimeKind", options.RuntimeKind);
        w.WriteString("commit", options.Commit);
        w.WriteString("framework", RuntimeInformation.FrameworkDescription);
        w.WriteString("runtimeVersion", Environment.Version.ToString());
        w.WriteString("os", RuntimeInformation.OSDescription);
        w.WriteString("osArchitecture", RuntimeInformation.OSArchitecture.ToString());
        w.WriteString("processArchitecture", RuntimeInformation.ProcessArchitecture.ToString());
        w.WriteString("rid", RuntimeInformation.RuntimeIdentifier);
        w.WriteBoolean("dynamicCodeSupported", RuntimeFeature.IsDynamicCodeSupported);
        w.WriteNumber("processorCount", Environment.ProcessorCount);
        w.WriteString("processAffinity", GetProcessAffinity());
        w.WriteString("gcMode", System.Runtime.GCSettings.IsServerGC ? "server" : "workstation");
        w.WriteBoolean("concurrentGc", GCSettings.LatencyMode != GCLatencyMode.Batch);
        w.WriteBoolean("tieredCompilation", AppContext.TryGetSwitch("System.Runtime.TieredCompilation", out var tiered) ? tiered : true);
        w.WriteStartObject("cpuFeatures");
        w.WriteBoolean("aes", Aes.IsSupported);
        w.WriteBoolean("pclmulqdq", Pclmulqdq.IsSupported);
        w.WriteBoolean("avx2", Avx2.IsSupported);
        w.WriteBoolean("avx512f", Avx512F.IsSupported);
        w.WriteBoolean("avx512bw", Avx512BW.IsSupported);
        w.WriteBoolean("avx512vl", Avx512F.VL.IsSupported);
        w.WriteBoolean("gfni", Gfni.IsSupported);
        w.WriteBoolean("gfni512", Gfni.V512.IsSupported);
        w.WriteEndObject();
        w.WriteString("fecPath", FecStripeEncoder.ActivePath);
        w.WriteString("aead", Aes256GcmKey.ActiveBackend);
        w.WriteString("aeadStatus", Aes256GcmKey.NativeBackendStatus);
    }

    private static string GetProcessAffinity()
    {
        if (!OperatingSystem.IsWindows()) return "unknown";
        try
        {
            using var process = Process.GetCurrentProcess();
            return "0x" + ((ulong)process.ProcessorAffinity.ToInt64()).ToString("X");
        }
        catch (Exception ex)
        {
            return "error:" + ex.GetType().Name;
        }
    }

    private readonly record struct Sample(int Index, double Seconds, long Iterations, double LogicalGBps, double SealedGBps, double NsPerIteration)
    {
        public void Write(Utf8JsonWriter w)
        {
            w.WriteStartObject();
            w.WriteNumber("index", Index);
            w.WriteNumber("seconds", Seconds);
            w.WriteNumber("iterations", Iterations);
            w.WriteNumber("logicalGBps", LogicalGBps);
            w.WriteNumber("sealedGBps", SealedGBps);
            w.WriteNumber("nsPerIteration", NsPerIteration);
            w.WriteEndObject();
        }
    }

    private readonly record struct ComponentSample(string Name, long Iterations, double MedianLogicalGBps, double MinNsPerIteration, double MaxNsPerIteration)
    {
        public void Write(Utf8JsonWriter w)
        {
            w.WriteStartObject();
            w.WriteString("name", Name);
            w.WriteNumber("iterations", Iterations);
            w.WriteNumber("medianLogicalGBps", MedianLogicalGBps);
            w.WriteNumber("minNsPerIteration", MinNsPerIteration);
            w.WriteNumber("maxNsPerIteration", MaxNsPerIteration);
            w.WriteEndObject();
        }
    }

    private readonly record struct MemorySnapshot(double Seconds, long WorkingSetBytes, long PrivateBytes, long ManagedHeapBytes, int Gen0, int Gen1, int Gen2)
    {
        public void Write(Utf8JsonWriter w)
        {
            w.WriteStartObject();
            w.WriteNumber("seconds", Seconds);
            w.WriteNumber("workingSetBytes", WorkingSetBytes);
            w.WriteNumber("privateBytes", PrivateBytes);
            w.WriteNumber("managedHeapBytes", ManagedHeapBytes);
            w.WriteNumber("gen0", Gen0);
            w.WriteNumber("gen1", Gen1);
            w.WriteNumber("gen2", Gen2);
            w.WriteEndObject();
        }
    }

    private sealed class Options
    {
        public string Mode { get; private set; } = "hotloop";
        public int Sources { get; private set; } = 16;
        public int Repairs { get; private set; } = 4;
        public int PayloadBytes { get; private set; } = 1200;
        public int WarmupMs { get; private set; } = 1500;
        public int MeasureMs { get; private set; } = 3000;
        public int Samples { get; private set; } = 5;
        public int SoakSeconds { get; private set; } = 3;
        public int SoakIntervalSeconds { get; private set; } = 5;
        public int AllocationIterations { get; private set; } = 2000;
        public string? JsonPath { get; private set; }
        public string Commit { get; private set; } = Environment.GetEnvironmentVariable("TSUBASA_COMMIT") ?? "unknown";
        public string RuntimeKind { get; private set; } = Environment.GetEnvironmentVariable("TSUBASA_RUNTIME_KIND") ?? (RuntimeFeature.IsDynamicCodeSupported ? "coreclr" : "nativeaot");

        public static Options Parse(string[] args)
        {
            var o = new Options();
            for (var i = 0; i < args.Length; i++)
            {
                var name = args[i];
                if (name is "--help" or "-h")
                {
                    Console.WriteLine("usage: TsubasaSharp.Benchmarks [--mode hotloop|alloc|soak] [--sources 16] [--repairs 4] [--payload 1200] [--warmup-ms 1500] [--measure-ms 3000] [--samples 5] [--soak-seconds 600] [--json path] [--commit hash] [--runtime-kind coreclr|nativeaot]");
                    Environment.Exit(0);
                }
                if (i + 1 >= args.Length) throw new ArgumentException($"missing value for {name}");
                var value = args[++i];
                switch (name)
                {
                    case "--mode": o.Mode = value; break;
                    case "--sources": o.Sources = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                    case "--repairs": o.Repairs = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                    case "--payload": o.PayloadBytes = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                    case "--warmup-ms": o.WarmupMs = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                    case "--measure-ms": o.MeasureMs = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                    case "--samples": o.Samples = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                    case "--soak-seconds": o.SoakSeconds = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                    case "--soak-interval-seconds": o.SoakIntervalSeconds = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                    case "--allocation-iterations": o.AllocationIterations = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                    case "--json": o.JsonPath = value; break;
                    case "--commit": o.Commit = value; break;
                    case "--runtime-kind": o.RuntimeKind = value; break;
                    default: throw new ArgumentException($"unknown option {name}");
                }
            }
            if (o.Sources < 1 || o.Repairs < 0 || o.PayloadBytes < 0 || o.PayloadBytes + TagBytes > 65533) throw new ArgumentException("invalid sources/repairs/payload");
            if (o.MeasureMs < 1 || o.WarmupMs < 0 || o.Samples < 1 || o.SoakSeconds < 1 || o.SoakIntervalSeconds < 1) throw new ArgumentException("invalid timing option");
            return o;
        }
    }
}

internal sealed class CryptoFecWorkload : IDisposable
{
    private readonly byte[][] _plaintexts;
    private readonly byte[][] _sealedFrames;
    private readonly byte[][] _fecOnlyFrames;
    private readonly byte[] _key;
    private readonly byte[] _nonce;
    private readonly byte[] _aad;
    private readonly Aes256GcmKey _gcm;
    private readonly FecStripeEncoder _fec;
    private readonly AesGcmBatchItem[] _batchItems;
    private readonly GCHandle[] _pins;
    private ulong _sink;

    public int Sources { get; }
    public int Repairs { get; }
    public int PayloadBytes { get; }
    public int SealedBytes => PayloadBytes + 16;
    public int AadBytes => 16;
    public int SymbolBytes => SealedBytes + 2;
    public int SymbolBufferBytes => FecStripeEncoder.GetPaddedSymbolLength(SealedBytes);

    public unsafe CryptoFecWorkload(int sources, int repairs, int payloadBytes)
    {
        Sources = sources;
        Repairs = repairs;
        PayloadBytes = payloadBytes;
        _key = new byte[32];
        _nonce = new byte[12];
        _aad = new byte[16];
        for (var i = 0; i < _key.Length; i++) _key[i] = (byte)(i * 7 + 1);
        for (var i = 0; i < _nonce.Length; i++) _nonce[i] = (byte)(0xA0 + i);
        for (var i = 0; i < _aad.Length; i++) _aad[i] = (byte)(i * 13 + 5);
        _gcm = new Aes256GcmKey(_key);
        _fec = new FecStripeEncoder(sources, repairs, SealedBytes);
        _plaintexts = new byte[sources][];
        _sealedFrames = new byte[sources][];
        _fecOnlyFrames = new byte[sources][];
        for (var i = 0; i < sources; i++)
        {
            var pt = new byte[payloadBytes];
            for (var j = 0; j < pt.Length; j++) pt[j] = (byte)((i * 31 + j * 7 + 3) & 0xFF);
            _plaintexts[i] = pt;
            var frame = new byte[SymbolBufferBytes];
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), (ushort)SealedBytes);
            _sealedFrames[i] = frame;
            var preset = new byte[SealedBytes];
            _gcm.Seal(_nonce, pt, preset.AsSpan(0, payloadBytes), preset.AsSpan(payloadBytes, 16), _aad);
            _fecOnlyFrames[i] = preset;
        }
        _batchItems = new AesGcmBatchItem[sources];
        _pins = new GCHandle[2 * sources + 2];
        try
        {
            for (var i = 0; i < sources; i++) _pins[i] = GCHandle.Alloc(_plaintexts[i], GCHandleType.Pinned);
            for (var i = 0; i < sources; i++) _pins[sources + i] = GCHandle.Alloc(_sealedFrames[i], GCHandleType.Pinned);
            _pins[2 * sources] = GCHandle.Alloc(_nonce, GCHandleType.Pinned);
            _pins[2 * sources + 1] = GCHandle.Alloc(_aad, GCHandleType.Pinned);
            byte* noncePtr = (byte*)_pins[2 * sources].AddrOfPinnedObject();
            byte* aadPtr = (byte*)_pins[2 * sources + 1].AddrOfPinnedObject();
            for (var i = 0; i < sources; i++)
            {
                byte* ptPtr = (byte*)_pins[i].AddrOfPinnedObject();
                byte* framePtr = (byte*)_pins[sources + i].AddrOfPinnedObject();
                _batchItems[i] = new AesGcmBatchItem(noncePtr, ptPtr, framePtr + 2, framePtr + 2 + PayloadBytes, aadPtr, PayloadBytes, AadBytes);
            }
        }
        catch
        {
            foreach (var pin in _pins)
                if (pin.IsAllocated) pin.Free();
            throw;
        }
    }

    public unsafe void Iterate()
    {
        _gcm.SealBatch(_batchItems);
        for (var i = 0; i < Sources; i++)
            _fec.AddPrefixedSource((byte*)_pins[Sources + i].AddrOfPinnedObject(), SymbolBytes);
        _fec.Seal(Repairs);
        if (Repairs > 0) _sink ^= _fec.GetRepair(Repairs - 1)[^1];
    }

    public void IterateAeadOnly()
    {
        _gcm.SealBatch(_batchItems);
    }

    public void IterateFecOnly()
    {
        for (var i = 0; i < Sources; i++) _fec.AddSource(_fecOnlyFrames[i]);
        _fec.Seal(Repairs);
        if (Repairs > 0) _sink ^= _fec.GetRepair(Repairs - 1)[^1];
    }

    public string ComputeDigest()
    {
        // After an Iterate() so that the caller gets the digest of a completed generation.
        Iterate();
        ulong hash = 14695981039346656037UL;
        for (var i = 0; i < Sources; i++)
            for (var j = 0; j < SealedBytes; j++)
                hash = unchecked((hash ^ _sealedFrames[i][2 + j]) * 1099511628211UL);
        for (var r = 0; r < Repairs; r++)
        {
            var repair = _fec.GetRepair(r);
            for (var j = 0; j < repair.Length; j++) hash = unchecked((hash ^ repair[j]) * 1099511628211UL);
        }
        return hash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
    }

    public void Dispose()
    {
        _gcm.Dispose();
        foreach (var pin in _pins)
            if (pin.IsAllocated) pin.Free();
    }
}
