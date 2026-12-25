using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace TsubasaSharp.UdpIoBench;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static int Main(string[] args)
    {
        ProgramOptions options;
        try
        {
            options = ProgramOptions.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            Console.Error.WriteLine();
            PrintUsage(Console.Error);
            return 2;
        }

        if (options.ShowHelp)
        {
            PrintUsage(Console.Out);
            return 0;
        }

        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            Console.Error.WriteLine("This benchmark relies on Linux x64 libc P/Invoke (sendmmsg/recvmmsg and Linux struct layouts); run the linux-x64 build on a Linux x64 host.");
            return 2;
        }

        try
        {
            return Run(options);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("fatal: " + ex);
            return 1;
        }
    }

    private static int Run(ProgramOptions options)
    {
        var startedAt = DateTimeOffset.UtcNow;
        HostReport host = HostInfo.Collect();
        if (options.Cpu is int requestedCpu)
        {
            host.RequestedCpu = requestedCpu;
            CpuAffinity.PinCurrentThread(requestedCpu);
        }
        HostInfo.CaptureAfterPin(host);
        if (options.Mode == "stream")
        {
            int senderCpu = options.Cpu ?? throw new InvalidOperationException("stream mode requires --cpu <sender-cpu>");
            List<int> allowed = HostInfo.ParseCpuList(host.CpuAllowedAtStart);
            int receiverCpu = options.ReceiverCpu ?? allowed.FirstOrDefault(cpu => cpu != senderCpu, -1);
            if (receiverCpu < 0)
                throw new InvalidOperationException("stream mode requires two allowed CPUs; use --mode roundtrip on a single-CPU host");
            if (receiverCpu == senderCpu)
                throw new ArgumentException("--receiver-cpu must differ from --cpu");
            if (allowed.Count > 0 && !allowed.Contains(receiverCpu))
                throw new ArgumentException($"--receiver-cpu {receiverCpu} is not in Cpus_allowed_list '{host.CpuAllowedAtStart}'");
            host.ReceiverCpuRequested = receiverCpu;
        }

        var runtime = new RuntimeReport
        {
            FrameworkDescription = RuntimeInformation.FrameworkDescription,
            EnvironmentVersion = Environment.Version.ToString(),
            RuntimeIdentifier = RuntimeInformation.RuntimeIdentifier,
            OsArchitecture = RuntimeInformation.OSArchitecture.ToString(),
            ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
            Is64BitProcess = Environment.Is64BitProcess,
        };

        var report = new BenchmarkReport
        {
            GeneratedAtUtc = "",
            StartedAtUtc = startedAt.ToString("o", CultureInfo.InvariantCulture),
            Label = options.Label,
            Commit = options.Commit,
            CommitDirty = options.CommitDirty,
            CommandLine = Environment.GetCommandLineArgs(),
            Host = host,
            Runtime = runtime,
            Parameters = new ParametersReport
            {
                Mode = options.Mode,
                Payloads = options.Payloads,
                BatchSizes = options.BatchSizes,
                Samples = options.Samples,
                WarmupTargetMs = options.WarmupMs,
                SampleTargetMs = options.SampleMs,
                BufferBytesRequested = options.BufferBytes,
                StreamWindowMessages = options.Mode == "stream" ? options.StreamWindow : null,
                StreamFlowCheckMessages = options.Mode == "stream" ? options.FlowCheckMessages : null,
                StreamFlowWait = options.FlowWait,
                PhaseTiming = options.PhaseTiming,
                SyscallProbeIterations = options.SyscallProbeIterations,
            },
            Methodology = BuildMethodology(options),
        };

        Console.WriteLine("TsubasaSharp.UdpIoBench - Linux x64 UDP loopback syscall-batching benchmark");
        Console.WriteLine($"host: {host.CpuModel}; {host.OsPrettyName}; kernel {host.KernelRelease}; vCPUs={host.ProcessorCount}; onlineCpus={host.OnlineCpus}");
        Console.WriteLine($"cpus allowed: {host.CpuAllowedAtStart} -> {host.CpuAllowedAfterPin}; senderCpu={(host.RequestedCpu?.ToString(CultureInfo.InvariantCulture) ?? "none")}; receiverCpu={(host.ReceiverCpuRequested?.ToString(CultureInfo.InvariantCulture) ?? "none")}; running on cpu={host.CpuObservedStart}; mode={options.Mode}");
        Console.WriteLine($"runtime: {runtime.FrameworkDescription}; RID={runtime.RuntimeIdentifier}");
        Console.WriteLine($"commit: {report.Commit}{(report.CommitDirty ? " (dirty)" : string.Empty)}; label: {report.Label}");

        if (options.SyscallProbeIterations > 0)
        {
            report.SyscallProbe = SyscallProbe.Run(options.SyscallProbeIterations);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"syscall probe: {report.SyscallProbe.Name} iterationsPerRound={report.SyscallProbe.IterationsPerRound} rounds={report.SyscallProbe.Rounds} medianNsPerCall={report.SyscallProbe.MedianNsPerCall:F1}"));
        }

        BenchmarkRunner.Run(report, options);

        HostInfo.CaptureEnd(host);
        DateTimeOffset finishedAt = DateTimeOffset.UtcNow;
        report.GeneratedAtUtc = finishedAt.ToString("o", CultureInfo.InvariantCulture);
        report.DurationSeconds = (finishedAt - startedAt).TotalSeconds;

        string json = JsonSerializer.Serialize(report, JsonOptions);
        string fullPath = Path.GetFullPath(options.JsonPath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        File.WriteAllText(fullPath, json + "\n", new UTF8Encoding(false));
        Console.WriteLine($"JSON report written to {fullPath}");
        return 0;
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine("TsubasaSharp.UdpIoBench - Linux x64 loopback UDP syscall-batching benchmark");
        writer.WriteLine();
        writer.WriteLine("Usage: TsubasaSharp.UdpIoBench [options]");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  --json <path>           Output JSON report path (default udp-io-result.json)");
        writer.WriteLine("  --commit <text>         Commit recorded in the report (default unknown)");
        writer.WriteLine("  --commit-dirty          Record commitDirty=true");
        writer.WriteLine("  --label <text>          Free-form run label (default empty)");
        writer.WriteLine("  --payloads <csv>        UDP payload bytes, sorted (default 64,1200)");
        writer.WriteLine("  --batch-sizes <csv>     sendmmsg/recvmmsg batch sizes, sorted (default 32,64)");
        writer.WriteLine("  --stream-window <n>     Stream mode: in-flight datagram cap; 0 = auto from effective SO_RCVBUF (default 0)");
        writer.WriteLine("  --flow-check <n>        Stream mode: publish/check receive progress every n messages (default 64)");
        writer.WriteLine("  --flow-wait <mode>      Stream mode sender wait: block (Monitor.Wait) or spin (SpinWait) (default block)");
        writer.WriteLine("  --phase-timing          Roundtrip mode: record wall time in send vs receive sections per sample");
        writer.WriteLine("  --syscall-probe-iterations <n>  getpid P/Invoke probe iterations per round, 0 = off (default 100000)");
        writer.WriteLine("  --samples <n>           Samples per workload, >= 3 (default 5)");
        writer.WriteLine("  --warmup-ms <ms>        Warmup target per workload (default 300)");
        writer.WriteLine("  --sample-ms <ms>        Adaptive sample duration target (default 600)");
        writer.WriteLine("  --buffer-bytes <bytes>  Requested SO_RCVBUF/SO_SNDBUF (default 1048576)");
        writer.WriteLine("  --cpu <n>               Pin the current thread with sched_setaffinity (default unpinned)");
        writer.WriteLine("  --mode <mode>           roundtrip (default) or stream (two threads pinned to distinct CPUs)");
        writer.WriteLine("  --receiver-cpu <n>      Stream mode: receiver CPU (default: first allowed CPU != --cpu)");
        writer.WriteLine("  -h, --help              Show this help");
        writer.WriteLine();
        writer.WriteLine("Roundtrip method: single-thread 127.0.0.1 IPv4 UDP loopback; each iteration sends B datagrams");
        writer.WriteLine("then receives the same B datagrams with the same syscall family.");
        writer.WriteLine("Stream method: two threads pinned to distinct CPUs (requires --cpu for the sender; receiver");
        writer.WriteLine("defaults to another allowed CPU); send and receive overlap; same syscall families per mode.");
        writer.WriteLine("Each message is one datagram sent once and received once; pps = received messages / elapsed seconds.");
    }

    private static MethodologyReport BuildMethodology(ProgramOptions options)
    {
        var methodology = new MethodologyReport();
        if (options.Mode == "stream")
        {
            string window = options.StreamWindow > 0
                ? options.StreamWindow.ToString(CultureInfo.InvariantCulture)
                : "auto = max(batchSize, min(8192, (effective SO_RCVBUF / (payload + 1024)) / 2))";
            methodology.Topology = "two threads pinned to distinct allowed CPUs: sender thread (main) calls sendto/sendmmsg, receiver thread calls recvfrom/recvmmsg; send and receive overlap; each sample sends and receives the same fixed message count; outstanding datagrams are capped at StreamWindowMessages (per workload) via a shared receive-progress counter checked every StreamFlowCheckMessages messages and published with Monitor.PulseAll; sender flow wait mode is '" + options.FlowWait + "' (block = Monitor.Wait, spin = SpinWait); requested stream window: " + window + "; stream recvmmsg uses MSG_WAITFORONE (drain what is queued after the first datagram) plus a 5s timeout and fails on timeout instead of hanging";
            methodology.PerPacketPath = "sender thread: sendto(1 datagram) per message; receiver thread: recvfrom(1 datagram) per message";
            methodology.BatchPath = "sender thread: sendmmsg(batchSize datagrams) per syscall; receiver thread: recvmmsg(batchSize datagrams) per syscall";
        }
        else
        {
            methodology.BatchPath += "; phase timing " + (options.PhaseTiming ? "enabled (wall ticks around send and receive sections, adds Stopwatch.GetTimestamp calls per iteration)" : "disabled");
        }
        return methodology;
    }
}

internal sealed class ProgramOptions
{
    public bool ShowHelp { get; private set; }
    public string JsonPath { get; private set; } = "udp-io-result.json";
    public string Commit { get; private set; } = "unknown";
    public bool CommitDirty { get; private set; }
    public string Label { get; private set; } = "";
    public string Mode { get; private set; } = "roundtrip";
    public int[] Payloads { get; private set; } = [64, 1200];
    public int[] BatchSizes { get; private set; } = [32, 64];
    public int Samples { get; private set; } = 5;
    public int WarmupMs { get; private set; } = 300;
    public int SampleMs { get; private set; } = 600;
    public int BufferBytes { get; private set; } = 1048576;
    public int? Cpu { get; private set; }
    public int? ReceiverCpu { get; private set; }
    public int StreamWindow { get; private set; }
    public int FlowCheckMessages { get; private set; } = 64;
    public string FlowWait { get; private set; } = "block";
    public bool PhaseTiming { get; private set; }
    public int SyscallProbeIterations { get; private set; } = 100000;

    public static ProgramOptions Parse(string[] args)
    {
        var options = new ProgramOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "-h":
                case "--help":
                    options.ShowHelp = true;
                    break;
                case "--json":
                    options.JsonPath = RequireValue(args, ref i, arg);
                    break;
                case "--commit":
                    options.Commit = RequireValue(args, ref i, arg);
                    break;
                case "--commit-dirty":
                    options.CommitDirty = true;
                    break;
                case "--label":
                    options.Label = RequireValue(args, ref i, arg);
                    break;
                case "--mode":
                    options.Mode = RequireValue(args, ref i, arg).ToLowerInvariant();
                    break;
                case "--payloads":
                    options.Payloads = ParseIntList(RequireValue(args, ref i, arg), arg, 16, 65507);
                    break;
                case "--batch-sizes":
                    options.BatchSizes = ParseIntList(RequireValue(args, ref i, arg), arg, 2, 1024);
                    break;
                case "--samples":
                    options.Samples = ParseInt(RequireValue(args, ref i, arg), arg, 3, 1000);
                    break;
                case "--warmup-ms":
                    options.WarmupMs = ParseInt(RequireValue(args, ref i, arg), arg, 1, 600000);
                    break;
                case "--sample-ms":
                    options.SampleMs = ParseInt(RequireValue(args, ref i, arg), arg, 1, 600000);
                    break;
                case "--buffer-bytes":
                    options.BufferBytes = ParseInt(RequireValue(args, ref i, arg), arg, 4096, 1 << 30);
                    break;
                case "--cpu":
                    options.Cpu = ParseInt(RequireValue(args, ref i, arg), arg, 0, 1023);
                    break;
                case "--receiver-cpu":
                    options.ReceiverCpu = ParseInt(RequireValue(args, ref i, arg), arg, 0, 1023);
                    break;
                case "--stream-window":
                    options.StreamWindow = ParseInt(RequireValue(args, ref i, arg), arg, 0, 1000000);
                    break;
                case "--flow-check":
                    options.FlowCheckMessages = ParseInt(RequireValue(args, ref i, arg), arg, 1, 1000000);
                    break;
                case "--flow-wait":
                    options.FlowWait = RequireValue(args, ref i, arg).ToLowerInvariant();
                    if (options.FlowWait != "block" && options.FlowWait != "spin")
                        throw new ArgumentException("--flow-wait must be 'block' or 'spin'");
                    break;
                case "--phase-timing":
                    options.PhaseTiming = true;
                    break;
                case "--syscall-probe-iterations":
                    options.SyscallProbeIterations = ParseInt(RequireValue(args, ref i, arg), arg, 0, 10000000);
                    break;
                default:
                    throw new ArgumentException($"unknown option '{arg}' (use --help)");
            }
        }
        if (options.Mode != "roundtrip" && options.Mode != "stream")
            throw new ArgumentException("--mode must be 'roundtrip' or 'stream'");
        if (options.Mode == "stream" && options.Cpu is null)
            throw new ArgumentException("--mode stream requires --cpu <sender-cpu>");
        if (options.ReceiverCpu is not null && options.Mode != "stream")
            throw new ArgumentException("--receiver-cpu requires --mode stream");
        if (options.ReceiverCpu is int receiverCpu && options.Cpu is int senderCpu && receiverCpu == senderCpu)
            throw new ArgumentException("--receiver-cpu must differ from --cpu");
        if (options.Mode == "roundtrip" && (options.StreamWindow != 0 || options.FlowWait != "block" || options.FlowCheckMessages != 64))
            throw new ArgumentException("--stream-window, --flow-wait and --flow-check require --mode stream");
        if (options.Mode == "stream" && options.PhaseTiming)
            throw new ArgumentException("--phase-timing is only supported with --mode roundtrip");
        return options;
    }

    private static string RequireValue(string[] args, ref int index, string arg)
    {
        if (index + 1 >= args.Length) throw new ArgumentException($"missing value for {arg}");
        index++;
        return args[index];
    }

    private static int ParseInt(string text, string name, int min, int max)
    {
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value < min || value > max)
            throw new ArgumentException($"{name} expects an integer in {min}..{max}; got '{text}'");
        return value;
    }

    private static int[] ParseIntList(string text, string name, int min, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException($"{name} requires a non-empty comma-separated list");
        var values = new SortedSet<int>();
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            values.Add(ParseInt(part, name, min, max));
        }
        if (values.Count == 0) throw new ArgumentException($"{name} requires at least one value");
        return values.ToArray();
    }
}
