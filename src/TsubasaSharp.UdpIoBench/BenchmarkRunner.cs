using System.Diagnostics;
using System.Globalization;

namespace TsubasaSharp.UdpIoBench;

internal sealed class WorkloadState
{
    public WorkloadState(int payloadBytes, int batchSize, UdpLoopbackPair transport)
    {
        PayloadBytes = payloadBytes;
        BatchSize = batchSize;
        Transport = transport;
    }

    public int PayloadBytes { get; }
    public int BatchSize { get; }
    public UdpLoopbackPair Transport { get; }
    public SelfTestReport? SelfTest { get; set; }
    public WarmupReport? Warmup { get; set; }
    public long MessagesPerSample { get; set; }
    public List<SampleReport> Samples { get; } = [];
}

internal static class BenchmarkRunner
{
    public static void Run(BenchmarkReport report, ProgramOptions options)
    {
        var states = new List<WorkloadState>();
        bool streaming = options.Mode == "stream";
        int receiverCpu = streaming
            ? report.Host.ReceiverCpuRequested ?? throw new InvalidOperationException("receiver CPU not selected")
            : -1;
        try
        {
            foreach (int payload in options.Payloads)
            {
                foreach (int batch in BatchSizesWithPerPacket(options.BatchSizes))
                {
                    states.Add(new WorkloadState(payload, batch, new UdpLoopbackPair(
                        payload,
                        batch,
                        options.BufferBytes,
                        options.PhaseTiming,
                        streaming ? options.StreamWindow : 0,
                        options.FlowCheckMessages,
                        options.FlowWait)));
                }
            }

            Console.WriteLine($"method: {report.Methodology.Topology}; transport: {report.Methodology.Transport}");

            foreach (WorkloadState workload in states)
            {
                SelfTestReport selfTest = workload.Transport.RunSelfTest();
                if (!selfTest.Passed) throw new InvalidOperationException("self-test failed");
                workload.SelfTest = selfTest;
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"[self-test] payload={workload.PayloadBytes} mode={ModeLabel(workload.BatchSize)} batch={workload.BatchSize} messages={selfTest.MessagesChecked} rounds={selfTest.Rounds} passed=true"));
            }

            foreach (WorkloadState workload in states)
            {
                WarmupReport warmup = Warmup(workload, options.WarmupMs, options.SampleMs, streaming, receiverCpu, report.Host, out long messagesPerSample);
                workload.Warmup = warmup;
                workload.MessagesPerSample = messagesPerSample;
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"[warmup] payload={workload.PayloadBytes} mode={ModeLabel(workload.BatchSize)} batch={workload.BatchSize} messages={warmup.MessagesReceived} elapsedMs={warmup.ElapsedMs:F1} pps={warmup.Pps:F0} -> messagesPerSample={messagesPerSample}"));
            }

            for (int round = 0; round < options.Samples; round++)
            {
                bool reverse = (round & 1) == 1;
                for (int k = 0; k < states.Count; k++)
                {
                    WorkloadState workload = states[reverse ? states.Count - 1 - k : k];
                    if (workload.MessagesPerSample % workload.BatchSize != 0)
                        throw new InvalidOperationException("messagesPerSample is not a multiple of batch size");
                    long iterations = workload.MessagesPerSample / workload.BatchSize;
                    CpuSample cpuBefore = CpuUsage.ReadSelf();
                    long t0 = Stopwatch.GetTimestamp();
                    LoopCounters counters = RunChunk(workload, iterations, streaming, receiverCpu, report.Host);
                    long t1 = Stopwatch.GetTimestamp();
                    CpuSample cpuAfter = CpuUsage.ReadSelf();
                    long dt = t1 - t0;
                    if (dt <= 0) throw new InvalidOperationException("sample elapsed ticks <= 0");
                    long expectedMessages = workload.MessagesPerSample;
                    long expectedBytes = expectedMessages * workload.PayloadBytes;
                    if (counters.MessagesSent != expectedMessages || counters.MessagesReceived != expectedMessages ||
                        counters.BytesSent != expectedBytes || counters.BytesReceived != expectedBytes)
                    {
                        throw new InvalidDataException("sample count mismatch: sent/received counts or bytes differ from expected");
                    }
                    double elapsedMs = dt * 1000.0 / Stopwatch.Frequency;
                    double pps = counters.MessagesReceived * (double)Stopwatch.Frequency / dt;
                    double userCpuMs = cpuAfter.UserMs - cpuBefore.UserMs;
                    double systemCpuMs = cpuAfter.SystemMs - cpuBefore.SystemMs;
                    long voluntarySwitches = cpuAfter.VoluntaryContextSwitches - cpuBefore.VoluntaryContextSwitches;
                    long involuntarySwitches = cpuAfter.InvoluntaryContextSwitches - cpuBefore.InvoluntaryContextSwitches;
                    if (userCpuMs < 0 || systemCpuMs < 0 || voluntarySwitches < 0 || involuntarySwitches < 0)
                        throw new InvalidDataException("getrusage counters went backwards during a sample");
                    double? sendPhaseMs = options.PhaseTiming ? counters.SendPhaseTicks * 1000.0 / Stopwatch.Frequency : null;
                    double? recvPhaseMs = options.PhaseTiming ? counters.RecvPhaseTicks * 1000.0 / Stopwatch.Frequency : null;
                    var sample = new SampleReport
                    {
                        Index = round + 1,
                        ElapsedMs = elapsedMs,
                        Pps = pps,
                        MessagesSent = counters.MessagesSent,
                        MessagesReceived = counters.MessagesReceived,
                        BytesSent = counters.BytesSent,
                        BytesReceived = counters.BytesReceived,
                        SendSyscalls = counters.SendSyscalls,
                        RecvSyscalls = counters.RecvSyscalls,
                        TotalSyscalls = counters.SendSyscalls + counters.RecvSyscalls,
                        UserCpuMs = userCpuMs,
                        SystemCpuMs = systemCpuMs,
                        CpuMsPerMessage = (userCpuMs + systemCpuMs) / expectedMessages,
                        VoluntaryContextSwitches = voluntarySwitches,
                        InvoluntaryContextSwitches = involuntarySwitches,
                        SendPhaseMs = sendPhaseMs,
                        RecvPhaseMs = recvPhaseMs,
                    };
                    workload.Samples.Add(sample);
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"[sample] {round + 1}/{options.Samples} payload={workload.PayloadBytes} mode={ModeLabel(workload.BatchSize)} batch={workload.BatchSize} elapsedMs={elapsedMs:F1} pps={pps:F0} cpuMsPerMessage={sample.CpuMsPerMessage:F5}"));
                }
            }

            foreach (WorkloadState workload in states)
            {
                report.Workloads.Add(BuildWorkloadReport(workload, streaming));
            }
            BuildComparisons(report, options);
            PrintResults(report);
        }
        finally
        {
            foreach (WorkloadState workload in states)
            {
                workload.Transport.Dispose();
            }
        }
    }

    private static IEnumerable<int> BatchSizesWithPerPacket(int[] batchSizes)
    {
        yield return 1;
        foreach (int batch in batchSizes) yield return batch;
    }

    private static string ModeLabel(int batchSize) => batchSize == 1 ? "per-packet" : "batch";

    private static LoopCounters RunChunk(WorkloadState workload, long iterations, bool streaming, int receiverCpu, HostReport host)
    {
        if (!streaming) return workload.Transport.RunIterations(iterations);
        long messages = iterations * workload.BatchSize;
        LoopCounters counters = workload.Transport.RunStream(messages, receiverCpu, out int observedReceiverCpu);
        host.ReceiverCpuObserved = observedReceiverCpu;
        return counters;
    }

    private static WarmupReport Warmup(WorkloadState workload, int warmupMs, int sampleMs, bool streaming, int receiverCpu, HostReport host, out long messagesPerSample)
    {
        UdpLoopbackPair transport = workload.Transport;
        long chunkIterations = streaming
            ? Math.Max(1, 16384 / transport.BatchSize)
            : (transport.BatchSize == 1 ? 1024 : 32);
        long messagesSent = 0;
        long messagesReceived = 0;
        long bytesSent = 0;
        long bytesReceived = 0;
        long sendCalls = 0;
        long recvCalls = 0;
        long start = Stopwatch.GetTimestamp();
        double elapsedMs;
        while (true)
        {
            LoopCounters counters = RunChunk(workload, chunkIterations, streaming, receiverCpu, host);
            if (counters.MessagesSent != counters.MessagesReceived)
                throw new InvalidDataException("warmup sent/received mismatch");
            messagesSent += counters.MessagesSent;
            messagesReceived += counters.MessagesReceived;
            bytesSent += counters.BytesSent;
            bytesReceived += counters.BytesReceived;
            sendCalls += counters.SendSyscalls;
            recvCalls += counters.RecvSyscalls;
            long now = Stopwatch.GetTimestamp();
            elapsedMs = (now - start) * 1000.0 / Stopwatch.Frequency;
            if (elapsedMs >= warmupMs) break;
        }
        if (elapsedMs <= 0) throw new InvalidOperationException("warmup elapsed time is zero");
        double pps = messagesReceived / (elapsedMs / 1000.0);
        double target = pps * (sampleMs / 1000.0);
        if (double.IsNaN(target) || double.IsInfinity(target) || target < 1)
            throw new InvalidOperationException("invalid warmup throughput estimate");
        long count = (long)Math.Round(target);
        long batch = transport.BatchSize;
        if (count < batch) count = batch;
        count -= count % batch;
        messagesPerSample = count;
        return new WarmupReport
        {
            TargetMs = warmupMs,
            ElapsedMs = elapsedMs,
            MessagesSent = messagesSent,
            MessagesReceived = messagesReceived,
            BytesSent = bytesSent,
            BytesReceived = bytesReceived,
            SendSyscalls = sendCalls,
            RecvSyscalls = recvCalls,
            Pps = pps,
        };
    }

    private static WorkloadReport BuildWorkloadReport(WorkloadState workload, bool streaming)
    {
        SelfTestReport selfTest = workload.SelfTest ?? throw new InvalidOperationException("self-test missing");
        WarmupReport warmup = workload.Warmup ?? throw new InvalidOperationException("warmup missing");
        if (workload.Samples.Count == 0) throw new InvalidOperationException("no samples");
        double[] pps = workload.Samples.Select(s => s.Pps).OrderBy(v => v).ToArray();
        UdpLoopbackPair transport = workload.Transport;
        var report = new WorkloadReport
        {
            PayloadBytes = workload.PayloadBytes,
            Mode = ModeLabel(workload.BatchSize),
            BatchSize = workload.BatchSize,
            StreamWindowMessages = streaming ? transport.StreamWindowMessages : null,
            StreamFlowCheckMessages = streaming ? transport.FlowCheckMessages : null,
            SendSyscall = workload.BatchSize == 1 ? "sendto" : "sendmmsg",
            RecvSyscall = workload.BatchSize == 1 ? "recvfrom" : "recvmmsg",
            Socket = new SocketConfigReport
            {
                RequestedBufferBytes = transport.RequestedBufferBytes,
                SendSocketSndBufEffectiveBytes = transport.SendSocketSndBufEffective,
                ReceiveSocketRcvBufEffectiveBytes = transport.ReceiveSocketRcvBufEffective,
                SenderPort = transport.SenderPort,
                ReceiverPort = transport.ReceiverPort,
            },
            SelfTest = selfTest,
            Warmup = warmup,
            MessagesPerSample = workload.MessagesPerSample,
            IterationsPerSample = workload.MessagesPerSample / workload.BatchSize,
            Samples = workload.Samples,
            MedianPps = Stats.MedianSorted(pps),
            MinPps = pps[0],
            MaxPps = pps[^1],
            MeanPps = pps.Average(),
            StdDevPps = Stats.SampleStdDev(pps),
            MedianMessagesSent = Stats.MedianLong(workload.Samples.Select(s => s.MessagesSent)),
            MedianMessagesReceived = Stats.MedianLong(workload.Samples.Select(s => s.MessagesReceived)),
            MedianBytesSent = Stats.MedianLong(workload.Samples.Select(s => s.BytesSent)),
            MedianBytesReceived = Stats.MedianLong(workload.Samples.Select(s => s.BytesReceived)),
            MedianSendSyscalls = Stats.MedianLong(workload.Samples.Select(s => s.SendSyscalls)),
            MedianRecvSyscalls = Stats.MedianLong(workload.Samples.Select(s => s.RecvSyscalls)),
            MedianTotalSyscalls = Stats.MedianLong(workload.Samples.Select(s => s.TotalSyscalls)),
            TotalSampleMessages = workload.Samples.Sum(s => s.MessagesReceived),
            TotalSampleBytesSent = workload.Samples.Sum(s => s.BytesSent),
            TotalSampleBytesReceived = workload.Samples.Sum(s => s.BytesReceived),
            TotalSampleSyscalls = workload.Samples.Sum(s => s.TotalSyscalls),
        };
        report.MedianSyscallsPerMessage = report.MedianTotalSyscalls / (double)report.MedianMessagesReceived;
        report.MedianUserCpuMs = Stats.Median(workload.Samples.Select(s => s.UserCpuMs));
        report.MedianSystemCpuMs = Stats.Median(workload.Samples.Select(s => s.SystemCpuMs));
        report.MedianCpuMsPerMessage = Stats.Median(workload.Samples.Select(s => s.CpuMsPerMessage));
        report.MedianVoluntaryContextSwitches = Stats.Median(workload.Samples.Select(s => (double)s.VoluntaryContextSwitches));
        report.MedianInvoluntaryContextSwitches = Stats.Median(workload.Samples.Select(s => (double)s.InvoluntaryContextSwitches));
        if (workload.Samples.All(s => s.SendPhaseMs is not null && s.RecvPhaseMs is not null))
        {
            report.MedianSendPhaseMs = Stats.Median(workload.Samples.Select(s => s.SendPhaseMs!.Value));
            report.MedianRecvPhaseMs = Stats.Median(workload.Samples.Select(s => s.RecvPhaseMs!.Value));
        }
        return report;
    }

    private static void BuildComparisons(BenchmarkReport report, ProgramOptions options)
    {
        foreach (int payload in options.Payloads)
        {
            WorkloadReport perPacket = report.Workloads.Single(w => w.PayloadBytes == payload && w.BatchSize == 1);
            if (perPacket.MedianPps <= 0) throw new InvalidOperationException("per-packet median pps must be positive");
            foreach (int batchSize in options.BatchSizes)
            {
                WorkloadReport batch = report.Workloads.Single(w => w.PayloadBytes == payload && w.BatchSize == batchSize);
                if (perPacket.Samples.Count != batch.Samples.Count)
                    throw new InvalidDataException("per-packet and batch sample counts differ");
                double[] paired = new double[perPacket.Samples.Count];
                for (int i = 0; i < paired.Length; i++)
                {
                    if (perPacket.Samples[i].Index != i + 1 || batch.Samples[i].Index != i + 1)
                        throw new InvalidDataException("sample index mismatch for paired speedup");
                    if (perPacket.Samples[i].Pps <= 0) throw new InvalidDataException("paired per-packet pps must be positive");
                    paired[i] = batch.Samples[i].Pps / perPacket.Samples[i].Pps;
                }
                report.Comparisons.Add(new ComparisonReport
                {
                    PayloadBytes = payload,
                    BatchSize = batchSize,
                    PerPacketMedianPps = perPacket.MedianPps,
                    BatchMedianPps = batch.MedianPps,
                    Speedup = batch.MedianPps / perPacket.MedianPps,
                    PerPacketSyscallsPerMessage = perPacket.MedianSyscallsPerMessage,
                    BatchSyscallsPerMessage = batch.MedianSyscallsPerMessage,
                    PerPacketMedianCpuMsPerMessage = perPacket.MedianCpuMsPerMessage,
                    BatchMedianCpuMsPerMessage = batch.MedianCpuMsPerMessage,
                    PairedSpeedups = paired,
                    MedianPairedSpeedup = Stats.Median(paired),
                    MinPairedSpeedup = paired.Min(),
                    MaxPairedSpeedup = paired.Max(),
                });
            }
        }
    }

    private static void PrintResults(BenchmarkReport report)
    {
        Console.WriteLine();
        Console.WriteLine("Results (median pps across samples):");
        Console.WriteLine("payload  mode        batch  median pps   min pps      max pps      syscalls/msg   cpu ms/msg");
        foreach (WorkloadReport w in report.Workloads)
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{w.PayloadBytes,7}  {w.Mode,-10}  {w.BatchSize,5}  {w.MedianPps,11:F0}  {w.MinPps,11:F0}  {w.MaxPps,11:F0}  {w.MedianSyscallsPerMessage,12:F4}  {w.MedianCpuMsPerMessage,10:F5}"));
        }
        Console.WriteLine();
        Console.WriteLine("Batch speedups vs per-packet (median pps ratio):");
        foreach (ComparisonReport c in report.Comparisons)
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  payload={c.PayloadBytes}B batch={c.BatchSize}: {c.BatchMedianPps:F0} / {c.PerPacketMedianPps:F0} = {c.Speedup:F2}x (paired median {c.MedianPairedSpeedup:F2}x, range {c.MinPairedSpeedup:F2}..{c.MaxPairedSpeedup:F2}) syscalls/msg {c.PerPacketSyscallsPerMessage:F4} -> {c.BatchSyscallsPerMessage:F4}; cpu ms/msg {c.PerPacketMedianCpuMsPerMessage:F5} -> {c.BatchMedianCpuMsPerMessage:F5}"));
        }
    }
}

internal static class Stats
{
    public static double MedianSorted(double[] sorted)
    {
        if (sorted.Length == 0) throw new ArgumentException("empty values", nameof(sorted));
        int mid = sorted.Length / 2;
        if ((sorted.Length & 1) == 1) return sorted[mid];
        return (sorted[mid - 1] + sorted[mid]) / 2.0;
    }

    public static double SampleStdDev(double[] values)
    {
        if (values.Length < 2) return 0;
        double mean = values.Average();
        double sumSquares = 0;
        foreach (double value in values)
        {
            double diff = value - mean;
            sumSquares += diff * diff;
        }
        return Math.Sqrt(sumSquares / (values.Length - 1));
    }

    public static double Median(IEnumerable<double> values)
    {
        double[] sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 0) throw new ArgumentException("empty values");
        return MedianSorted(sorted);
    }

    public static long MedianLong(IEnumerable<long> values)
    {
        long[] sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 0) throw new ArgumentException("empty values");
        return sorted[sorted.Length / 2];
    }
}
