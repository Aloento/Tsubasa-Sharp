namespace TsubasaSharp.UdpIoBench;

public sealed class BenchmarkReport
{
    public string Schema { get; set; } = "tsubasa-udp-io-bench/2";
    public string GeneratedAtUtc { get; set; } = "";
    public string StartedAtUtc { get; set; } = "";
    public double DurationSeconds { get; set; }
    public string Label { get; set; } = "";
    public string Commit { get; set; } = "unknown";
    public bool CommitDirty { get; set; }
    public string[] CommandLine { get; set; } = [];
    public HostReport Host { get; set; } = new();
    public RuntimeReport Runtime { get; set; } = new();
    public ParametersReport Parameters { get; set; } = new();
    public MethodologyReport Methodology { get; set; } = new();
    public SyscallProbeReport? SyscallProbe { get; set; }
    public List<WorkloadReport> Workloads { get; set; } = [];
    public List<ComparisonReport> Comparisons { get; set; } = [];
}

public sealed class HostReport
{
    public string MachineName { get; set; } = "";
    public string OsDescription { get; set; } = "";
    public string OsPrettyName { get; set; } = "";
    public string OsVersionId { get; set; } = "";
    public string KernelRelease { get; set; } = "";
    public string Architecture { get; set; } = "";
    public string CpuModel { get; set; } = "";
    public int ProcessorCount { get; set; }
    public string OnlineCpus { get; set; } = "";
    public string CgroupCpuset { get; set; } = "";
    public string CgroupCpuMax { get; set; } = "";
    public string ThreadSiblings { get; set; } = "";
    public int PhysicalCoresUsed { get; set; }
    public long MemoryTotalBytes { get; set; }
    public long MemoryAvailableBytesAtStart { get; set; }
    public long MemoryAvailableBytesAtEnd { get; set; }
    public string LoadAverageStart { get; set; } = "";
    public string LoadAverageEnd { get; set; } = "";
    public string CpuAllowedAtStart { get; set; } = "";
    public string CpuAllowedAfterPin { get; set; } = "";
    public string CpuAllowedAtEnd { get; set; } = "";
    public int CpuObservedStart { get; set; }
    public int CpuObservedEnd { get; set; }
    public int? RequestedCpu { get; set; }
    public int? ReceiverCpuRequested { get; set; }
    public int? ReceiverCpuObserved { get; set; }
}

public sealed class RuntimeReport
{
    public string FrameworkDescription { get; set; } = "";
    public string EnvironmentVersion { get; set; } = "";
    public string RuntimeIdentifier { get; set; } = "";
    public string OsArchitecture { get; set; } = "";
    public string ProcessArchitecture { get; set; } = "";
    public bool Is64BitProcess { get; set; }
}

public sealed class ParametersReport
{
    public string Mode { get; set; } = "roundtrip";
    public int[] Payloads { get; set; } = [];
    public int[] BatchSizes { get; set; } = [];
    public int Samples { get; set; }
    public int WarmupTargetMs { get; set; }
    public int SampleTargetMs { get; set; }
    public int BufferBytesRequested { get; set; }
    public int? StreamWindowMessages { get; set; }
    public int? StreamFlowCheckMessages { get; set; }
    public string StreamFlowWait { get; set; } = "block";
    public bool PhaseTiming { get; set; }
    public int SyscallProbeIterations { get; set; }
}

public sealed class MethodologyReport
{
    public string Transport { get; set; } = "127.0.0.1 IPv4 UDP loopback";
    public string Topology { get; set; } = "single thread; each iteration sends a batch then receives the same batch; send and receive do not overlap";
    public string PpsDefinition { get; set; } = "messagesReceived / elapsedSeconds; one message = one UDP datagram sent once and received once";
    public string SyscallCountDefinition { get; set; } = "libc P/Invoke call counts (sendto+recvfrom or sendmmsg+recvmmsg), including EINTR retries and short-return continuations";
    public string BytesDefinition { get; set; } = "UDP payload bytes sent/received, excluding UDP and IP headers";
    public string SampleSchedule { get; set; } = "warmup excluded; workloads interleaved within each sample round, order reversed on alternating rounds";
    public string PerPacketPath { get; set; } = "sendto(1 datagram) then recvfrom(1 datagram) per message";
    public string BatchPath { get; set; } = "sendmmsg(batchSize datagrams) then recvmmsg(batchSize datagrams) per iteration";
    public string CpuTimeDefinition { get; set; } = "per-sample getrusage(RUSAGE_SELF) delta covering all benchmark threads; CPU ms/message = (user + system) / messagesReceived";
    public string PhaseTimingDefinition { get; set; } = "optional (roundtrip mode only): wall time spent inside send-side and receive-side calls, partitioned around each syscall batch with Stopwatch.GetTimestamp; phase ms exclude time reading the clock and differ from elapsed ms by that overhead";
}

public sealed class WorkloadReport
{
    public int PayloadBytes { get; set; }
    public string Mode { get; set; } = "";
    public int BatchSize { get; set; }
    public int? StreamWindowMessages { get; set; }
    public int? StreamFlowCheckMessages { get; set; }
    public string SendSyscall { get; set; } = "";
    public string RecvSyscall { get; set; } = "";
    public SocketConfigReport Socket { get; set; } = new();
    public SelfTestReport SelfTest { get; set; } = new();
    public WarmupReport Warmup { get; set; } = new();
    public long MessagesPerSample { get; set; }
    public long IterationsPerSample { get; set; }
    public List<SampleReport> Samples { get; set; } = [];
    public double MedianPps { get; set; }
    public double MinPps { get; set; }
    public double MaxPps { get; set; }
    public double MeanPps { get; set; }
    public double StdDevPps { get; set; }
    public long MedianMessagesSent { get; set; }
    public long MedianMessagesReceived { get; set; }
    public long MedianBytesSent { get; set; }
    public long MedianBytesReceived { get; set; }
    public long MedianSendSyscalls { get; set; }
    public long MedianRecvSyscalls { get; set; }
    public long MedianTotalSyscalls { get; set; }
    public double MedianSyscallsPerMessage { get; set; }
    public double MedianUserCpuMs { get; set; }
    public double MedianSystemCpuMs { get; set; }
    public double MedianCpuMsPerMessage { get; set; }
    public double MedianVoluntaryContextSwitches { get; set; }
    public double MedianInvoluntaryContextSwitches { get; set; }
    public double? MedianSendPhaseMs { get; set; }
    public double? MedianRecvPhaseMs { get; set; }
    public long TotalSampleMessages { get; set; }
    public long TotalSampleBytesSent { get; set; }
    public long TotalSampleBytesReceived { get; set; }
    public long TotalSampleSyscalls { get; set; }
}

public sealed class SocketConfigReport
{
    public int RequestedBufferBytes { get; set; }
    public int SendSocketSndBufEffectiveBytes { get; set; }
    public int ReceiveSocketRcvBufEffectiveBytes { get; set; }
    public int SenderPort { get; set; }
    public int ReceiverPort { get; set; }
}

public sealed class SelfTestReport
{
    public bool Passed { get; set; }
    public int Rounds { get; set; }
    public long MessagesChecked { get; set; }
    public string Detail { get; set; } = "";
}

public sealed class WarmupReport
{
    public int TargetMs { get; set; }
    public double ElapsedMs { get; set; }
    public long MessagesSent { get; set; }
    public long MessagesReceived { get; set; }
    public long BytesSent { get; set; }
    public long BytesReceived { get; set; }
    public long SendSyscalls { get; set; }
    public long RecvSyscalls { get; set; }
    public double Pps { get; set; }
}

public sealed class SampleReport
{
    public int Index { get; set; }
    public double ElapsedMs { get; set; }
    public double Pps { get; set; }
    public long MessagesSent { get; set; }
    public long MessagesReceived { get; set; }
    public long BytesSent { get; set; }
    public long BytesReceived { get; set; }
    public long SendSyscalls { get; set; }
    public long RecvSyscalls { get; set; }
    public long TotalSyscalls { get; set; }
    public double UserCpuMs { get; set; }
    public double SystemCpuMs { get; set; }
    public double CpuMsPerMessage { get; set; }
    public long VoluntaryContextSwitches { get; set; }
    public long InvoluntaryContextSwitches { get; set; }
    public double? SendPhaseMs { get; set; }
    public double? RecvPhaseMs { get; set; }
}

public sealed class ComparisonReport
{
    public int PayloadBytes { get; set; }
    public int BatchSize { get; set; }
    public double PerPacketMedianPps { get; set; }
    public double BatchMedianPps { get; set; }
    public double Speedup { get; set; }
    public double PerPacketSyscallsPerMessage { get; set; }
    public double BatchSyscallsPerMessage { get; set; }
    public double PerPacketMedianCpuMsPerMessage { get; set; }
    public double BatchMedianCpuMsPerMessage { get; set; }
    public double[] PairedSpeedups { get; set; } = [];
    public double MedianPairedSpeedup { get; set; }
    public double MinPairedSpeedup { get; set; }
    public double MaxPairedSpeedup { get; set; }
}

public sealed class SyscallProbeReport
{
    public string Name { get; set; } = "getpid";
    public string Method { get; set; } = "libc getpid via P/Invoke, tight loop in the pinned main thread";
    public int IterationsPerRound { get; set; }
    public int Rounds { get; set; }
    public double[] NsPerCall { get; set; } = [];
    public double MedianNsPerCall { get; set; }
}
