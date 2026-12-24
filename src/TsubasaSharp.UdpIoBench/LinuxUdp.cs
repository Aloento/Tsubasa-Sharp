using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace TsubasaSharp.UdpIoBench;

[StructLayout(LayoutKind.Sequential)]
internal struct SockaddrIn
{
    public ushort Family;
    public ushort Port;
    public uint Addr;
    public ulong Zero;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct IoVec
{
    public void* Base;
    public nuint Length;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct MsgHdr
{
    public void* Name;
    public uint NameLen;
    public IoVec* Iov;
    public nuint IovLen;
    public void* Control;
    public nuint ControlLen;
    public int Flags;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Mmsghdr
{
    public MsgHdr Header;
    public uint MsgLen;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Timespec
{
    public long TvSec;
    public long TvNsec;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Timeval
{
    public long TvSec;
    public long TvUsec;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Rusage
{
    public Timeval Utime;
    public Timeval Stime;
    public long Maxrss;
    public long Ixrss;
    public long Idrss;
    public long Isrss;
    public long Minflt;
    public long Majflt;
    public long Nswap;
    public long Inblock;
    public long Oublock;
    public long Msgsnd;
    public long Msgrcv;
    public long Nsignals;
    public long Nvcsw;
    public long Nivcsw;
}

internal static unsafe class Libc
{
    public const int AF_INET = 2;
    public const int SOCK_DGRAM = 2;
    public const int SOL_SOCKET = 1;
    public const int SO_SNDBUF = 7;
    public const int SO_RCVBUF = 8;
    public const int EINTR = 4;
    public const int EAGAIN = 11;
    public const int RUSAGE_SELF = 0;
    public const int MSG_WAITFORONE = 0x10000;

    [DllImport("libc", SetLastError = true)]
    public static extern int socket(int domain, int type, int protocol);

    [DllImport("libc", SetLastError = true)]
    public static extern int bind(int sockfd, SockaddrIn* addr, uint addrlen);

    [DllImport("libc", SetLastError = true)]
    public static extern int getsockname(int sockfd, SockaddrIn* addr, uint* addrlen);

    [DllImport("libc", SetLastError = true)]
    public static extern int setsockopt(int sockfd, int level, int optname, void* optval, uint optlen);

    [DllImport("libc", SetLastError = true)]
    public static extern int getsockopt(int sockfd, int level, int optname, void* optval, uint* optlen);

    [DllImport("libc", SetLastError = true)]
    public static extern nint sendto(int sockfd, void* buf, nuint len, int flags, SockaddrIn* destAddr, uint addrlen);

    [DllImport("libc", SetLastError = true)]
    public static extern nint recvfrom(int sockfd, void* buf, nuint len, int flags, SockaddrIn* srcAddr, uint* addrlen);

    [DllImport("libc", SetLastError = true)]
    public static extern int sendmmsg(int sockfd, Mmsghdr* msgvec, uint vlen, int flags);

    [DllImport("libc", SetLastError = true)]
    public static extern int recvmmsg(int sockfd, Mmsghdr* msgvec, uint vlen, int flags, void* timeout);

    [DllImport("libc", SetLastError = true)]
    public static extern int close(int sockfd);

    [DllImport("libc", SetLastError = true)]
    public static extern int sched_setaffinity(int pid, nuint cpusetsize, byte* mask);

    [DllImport("libc")]
    public static extern int sched_getcpu();

    [DllImport("libc", SetLastError = true)]
    public static extern int getrusage(int who, Rusage* usage);

    [DllImport("libc")]
    public static extern int getpid();
}

internal readonly record struct LoopCounters(
    long MessagesSent,
    long MessagesReceived,
    long BytesSent,
    long BytesReceived,
    long SendSyscalls,
    long RecvSyscalls,
    long SendPhaseTicks = 0,
    long RecvPhaseTicks = 0);

internal readonly record struct CpuSample(
    double UserMs,
    double SystemMs,
    long VoluntaryContextSwitches,
    long InvoluntaryContextSwitches);

internal static unsafe class CpuUsage
{
    public static CpuSample ReadSelf()
    {
        Rusage usage = default;
        if (Libc.getrusage(Libc.RUSAGE_SELF, &usage) != 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            throw new InvalidOperationException($"getrusage(RUSAGE_SELF) failed: errno={errno} ({Marshal.GetPInvokeErrorMessage(errno)})");
        }
        return new CpuSample(
            usage.Utime.TvSec * 1000.0 + usage.Utime.TvUsec / 1000.0,
            usage.Stime.TvSec * 1000.0 + usage.Stime.TvUsec / 1000.0,
            usage.Nvcsw,
            usage.Nivcsw);
    }
}

internal static class SyscallProbe
{
    public static SyscallProbeReport Run(int iterations, int rounds = 5)
    {
        if (iterations < 1) throw new ArgumentOutOfRangeException(nameof(iterations));
        double[] ns = new double[rounds];
        for (int r = 0; r < rounds; r++)
        {
            long t0 = Stopwatch.GetTimestamp();
            for (int i = 0; i < iterations; i++)
            {
                _ = Libc.getpid();
            }
            long t1 = Stopwatch.GetTimestamp();
            ns[r] = (t1 - t0) * 1e9 / Stopwatch.Frequency / iterations;
        }
        double[] sorted = (double[])ns.Clone();
        Array.Sort(sorted);
        double median = sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2.0;
        return new SyscallProbeReport
        {
            IterationsPerRound = iterations,
            Rounds = rounds,
            NsPerCall = ns,
            MedianNsPerCall = median,
        };
    }
}

internal sealed unsafe class UdpLoopbackPair : IDisposable
{
    private const int AddrLen = 16;
    private static readonly uint LoopbackAddr =
        BinaryPrimitives.ReadUInt32LittleEndian(IPAddress.Loopback.GetAddressBytes());

    private int _sendFd = -1;
    private int _recvFd = -1;

    private byte* _payload;
    private byte* _recvBuffer;
    private IoVec* _sendIov;
    private IoVec* _recvIov;
    private Mmsghdr* _sendVec;
    private Mmsghdr* _recvVec;
    private SockaddrIn* _recvNames;
    private SockaddrIn* _dest;

    public int PayloadBytes { get; }
    public int BatchSize { get; }
    public int RequestedBufferBytes { get; }
    public bool PhaseTiming { get; }
    public string FlowWait { get; }
    public int FlowCheckMessages { get; private set; }
    public int StreamWindowMessages { get; private set; }
    public int SendSocketSndBufEffective { get; private set; }
    public int ReceiveSocketRcvBufEffective { get; private set; }
    public int SenderPort { get; private set; }
    public int ReceiverPort { get; private set; }

    public UdpLoopbackPair(
        int payloadBytes,
        int batchSize,
        int requestedBufferBytes,
        bool phaseTiming = false,
        int requestedStreamWindow = 0,
        int flowCheckMessages = 64,
        string flowWait = "block")
    {
        if (payloadBytes < 16 || payloadBytes > 65507)
            throw new ArgumentOutOfRangeException(nameof(payloadBytes), "payload must be in 16..65507 bytes");
        if (batchSize < 1 || batchSize > 1024)
            throw new ArgumentOutOfRangeException(nameof(batchSize), "batch size must be in 1..1024 (UIO_MAXIOV)");
        if (requestedBufferBytes < 4096 || requestedBufferBytes > (1 << 30))
            throw new ArgumentOutOfRangeException(nameof(requestedBufferBytes), "buffer must be in 4096..1073741824 bytes");
        if (requestedStreamWindow < 0 || requestedStreamWindow > 1000000)
            throw new ArgumentOutOfRangeException(nameof(requestedStreamWindow), "stream window must be 0 (auto) or 1..1000000");
        if (flowCheckMessages < 1 || flowCheckMessages > 1000000)
            throw new ArgumentOutOfRangeException(nameof(flowCheckMessages), "flow check interval must be in 1..1000000");
        string waitMode = flowWait.ToLowerInvariant();
        if (waitMode != "block" && waitMode != "spin")
            throw new ArgumentException("flow wait must be 'block' or 'spin'", nameof(flowWait));

        PayloadBytes = payloadBytes;
        BatchSize = batchSize;
        RequestedBufferBytes = requestedBufferBytes;
        PhaseTiming = phaseTiming;
        FlowWait = waitMode;

        try
        {
            ValidateLayout();
            _recvFd = CreateSocket("socket(receiver)");
            _sendFd = CreateSocket("socket(sender)");
            ConfigureSockets();
            if (requestedStreamWindow > 0)
            {
                if (requestedStreamWindow < batchSize)
                    throw new ArgumentException($"stream window {requestedStreamWindow} is smaller than batch size {batchSize}");
                StreamWindowMessages = requestedStreamWindow;
            }
            else
            {
                StreamWindowMessages = Math.Max(batchSize, Math.Min(8192, (ReceiveSocketRcvBufEffective / (payloadBytes + 1024)) / 2));
            }
            FlowCheckMessages = Math.Min(flowCheckMessages, StreamWindowMessages);
            BindSockets();
            AllocateAndInitialize();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static void ValidateLayout()
    {
        if (sizeof(SockaddrIn) != 16 || sizeof(IoVec) != 16 || sizeof(MsgHdr) != 56 || sizeof(Mmsghdr) != 64)
        {
            throw new PlatformNotSupportedException(
                $"Unexpected Linux x64 ABI sizes: sockaddr_in={sizeof(SockaddrIn)}, iovec={sizeof(IoVec)}, msghdr={sizeof(MsgHdr)}, mmsghdr={sizeof(Mmsghdr)}");
        }
    }

    private static int CreateSocket(string operation)
    {
        int fd = Libc.socket(Libc.AF_INET, Libc.SOCK_DGRAM, 0);
        if (fd < 0) ThrowErrno(operation);
        return fd;
    }

    private static void ThrowErrno(string operation)
    {
        int errno = Marshal.GetLastPInvokeError();
        throw new InvalidOperationException($"{operation} failed: errno={errno} ({Marshal.GetPInvokeErrorMessage(errno)})");
    }

    private static string ErrnoText(string operation, int errno) =>
        $"{operation} failed: errno={errno} ({Marshal.GetPInvokeErrorMessage(errno)})";

    private static SockaddrIn MakeLoopbackSockaddr(int port)
    {
        return new SockaddrIn
        {
            Family = Libc.AF_INET,
            Port = (ushort)((port >> 8) | ((port & 0xFF) << 8)),
            Addr = LoopbackAddr,
            Zero = 0,
        };
    }

    private void ConfigureSockets()
    {
        SetBufferOption(_recvFd, Libc.SO_RCVBUF, RequestedBufferBytes, "setsockopt(SO_RCVBUF)");
        SetBufferOption(_sendFd, Libc.SO_SNDBUF, RequestedBufferBytes, "setsockopt(SO_SNDBUF)");
        ReceiveSocketRcvBufEffective = GetBufferOption(_recvFd, Libc.SO_RCVBUF, "getsockopt(SO_RCVBUF)");
        SendSocketSndBufEffective = GetBufferOption(_sendFd, Libc.SO_SNDBUF, "getsockopt(SO_SNDBUF)");
    }

    private static void SetBufferOption(int fd, int option, int value, string operation)
    {
        int v = value;
        if (Libc.setsockopt(fd, Libc.SOL_SOCKET, option, &v, sizeof(int)) != 0) ThrowErrno(operation);
    }

    private static int GetBufferOption(int fd, int option, string operation)
    {
        int v = 0;
        uint len = sizeof(int);
        if (Libc.getsockopt(fd, Libc.SOL_SOCKET, option, &v, &len) != 0) ThrowErrno(operation);
        return v;
    }

    private void BindSockets()
    {
        SockaddrIn bindAddr = MakeLoopbackSockaddr(0);
        if (Libc.bind(_recvFd, &bindAddr, AddrLen) != 0) ThrowErrno("bind(receiver)");
        bindAddr = MakeLoopbackSockaddr(0);
        if (Libc.bind(_sendFd, &bindAddr, AddrLen) != 0) ThrowErrno("bind(sender)");
        ReceiverPort = GetBoundPort(_recvFd, "getsockname(receiver)");
        SenderPort = GetBoundPort(_sendFd, "getsockname(sender)");
    }

    private static int GetBoundPort(int fd, string operation)
    {
        SockaddrIn addr = default;
        uint len = AddrLen;
        if (Libc.getsockname(fd, &addr, &len) != 0) ThrowErrno(operation);
        return (addr.Port >> 8) | ((addr.Port & 0xFF) << 8);
    }

    private void AllocateAndInitialize()
    {
        int b = BatchSize;
        int p = PayloadBytes;
        long recvBytes = (long)b * p;

        _payload = (byte*)NativeMemory.AllocZeroed((nuint)p);
        _recvBuffer = (byte*)NativeMemory.AllocZeroed((nuint)recvBytes);
        _sendIov = (IoVec*)NativeMemory.AllocZeroed((nuint)sizeof(IoVec));
        _recvIov = (IoVec*)NativeMemory.AllocZeroed((nuint)((long)b * sizeof(IoVec)));
        _sendVec = (Mmsghdr*)NativeMemory.AllocZeroed((nuint)((long)b * sizeof(Mmsghdr)));
        _recvVec = (Mmsghdr*)NativeMemory.AllocZeroed((nuint)((long)b * sizeof(Mmsghdr)));
        _recvNames = (SockaddrIn*)NativeMemory.AllocZeroed((nuint)((long)b * sizeof(SockaddrIn)));
        _dest = (SockaddrIn*)NativeMemory.AllocZeroed((nuint)sizeof(SockaddrIn));

        *_dest = MakeLoopbackSockaddr(ReceiverPort);
        FillPattern(_payload, p, 0);

        _sendIov->Base = _payload;
        _sendIov->Length = (nuint)p;

        for (int i = 0; i < b; i++)
        {
            _sendVec[i].Header.Name = _dest;
            _sendVec[i].Header.NameLen = AddrLen;
            _sendVec[i].Header.Iov = _sendIov;
            _sendVec[i].Header.IovLen = 1;
            _sendVec[i].Header.Control = null;
            _sendVec[i].Header.ControlLen = 0;
            _sendVec[i].Header.Flags = 0;
            _sendVec[i].MsgLen = 0;

            _recvIov[i].Base = _recvBuffer + ((long)i * p);
            _recvIov[i].Length = (nuint)p;
            ResetRecvHeader(i);
        }
    }

    private void ResetRecvHeader(int index)
    {
        _recvNames[index] = default;
        _recvVec[index].Header.Name = &_recvNames[index];
        _recvVec[index].Header.NameLen = AddrLen;
        _recvVec[index].Header.Iov = &_recvIov[index];
        _recvVec[index].Header.IovLen = 1;
        _recvVec[index].Header.Control = null;
        _recvVec[index].Header.ControlLen = 0;
        _recvVec[index].Header.Flags = 0;
        _recvVec[index].MsgLen = 0;
    }

    private static void FillPattern(byte* buffer, int length, long sequence)
    {
        BinaryPrimitives.WriteInt64LittleEndian(new Span<byte>(buffer, 8), sequence);
        for (int i = 8; i < length; i++)
        {
            buffer[i] = (byte)((sequence * 37) + (i * 13) + 7);
        }
    }

    private static bool BytesEqual(byte* left, byte* right, int length)
    {
        return new ReadOnlySpan<byte>(left, length).SequenceEqual(new ReadOnlySpan<byte>(right, length));
    }

    public SelfTestReport RunSelfTest()
    {
        if (BatchSize == 1)
        {
            const int rounds = 4;
            for (int r = 0; r < rounds; r++)
            {
                FillPattern(_payload, PayloadBytes, r + 1);
                SendSingle(_payload);
                ReceiveSingle(_recvBuffer);
                if (!BytesEqual(_payload, _recvBuffer, PayloadBytes))
                {
                    throw new InvalidDataException($"self-test payload mismatch (per-packet round {r + 1})");
                }
            }
            FillPattern(_payload, PayloadBytes, 0);
            return new SelfTestReport
            {
                Passed = true,
                Rounds = rounds,
                MessagesChecked = rounds,
                Detail = "per-packet sendto/recvfrom payload round-trip verification",
            };
        }

        const int batchRounds = 3;
        long testBytes = (long)BatchSize * PayloadBytes;
        byte* testSend = (byte*)NativeMemory.AllocZeroed((nuint)testBytes);
        IoVec* testIov = (IoVec*)NativeMemory.AllocZeroed((nuint)((long)BatchSize * sizeof(IoVec)));
        try
        {
            for (int r = 0; r < batchRounds; r++)
            {
                for (int j = 0; j < BatchSize; j++)
                {
                    byte* slot = testSend + ((long)j * PayloadBytes);
                    FillPattern(slot, PayloadBytes, ((long)r * BatchSize) + j + 1);
                    testIov[j].Base = slot;
                    testIov[j].Length = (nuint)PayloadBytes;
                    _sendVec[j].Header.Name = _dest;
                    _sendVec[j].Header.NameLen = AddrLen;
                    _sendVec[j].Header.Iov = &testIov[j];
                    _sendVec[j].Header.IovLen = 1;
                    _sendVec[j].Header.Control = null;
                    _sendVec[j].Header.ControlLen = 0;
                    _sendVec[j].Header.Flags = 0;
                    _sendVec[j].MsgLen = 0;
                    ResetRecvHeader(j);
                }

                int sent = 0;
                while (sent < BatchSize)
                {
                    int n = Libc.sendmmsg(_sendFd, _sendVec + sent, (uint)(BatchSize - sent), 0);
                    if (n < 0)
                    {
                        int errno = Marshal.GetLastPInvokeError();
                        if (errno == Libc.EINTR) continue;
                        throw new InvalidOperationException(ErrnoText("sendmmsg(self-test)", errno));
                    }
                    if (n == 0) throw new IOException("sendmmsg(self-test) returned 0");
                    sent += n;
                }

                int received = 0;
                while (received < BatchSize)
                {
                    if (received > 0)
                    {
                        for (int j = received; j < BatchSize; j++) ResetRecvHeader(j);
                    }
                    int n = Libc.recvmmsg(_recvFd, _recvVec + received, (uint)(BatchSize - received), 0, null);
                    if (n < 0)
                    {
                        int errno = Marshal.GetLastPInvokeError();
                        if (errno == Libc.EINTR) continue;
                        throw new InvalidOperationException(ErrnoText("recvmmsg(self-test)", errno));
                    }
                    if (n == 0) throw new IOException("recvmmsg(self-test) returned 0");
                    for (int k = 0; k < n; k++)
                    {
                        int j = received + k;
                        if (_recvVec[j].MsgLen != (uint)PayloadBytes)
                        {
                            throw new InvalidDataException($"self-test message length mismatch at batch slot {j}: {_recvVec[j].MsgLen} != {PayloadBytes}");
                        }
                        if (!BytesEqual(testSend + ((long)j * PayloadBytes), _recvBuffer + ((long)j * PayloadBytes), PayloadBytes))
                        {
                            throw new InvalidDataException($"self-test payload mismatch at batch slot {j}");
                        }
                    }
                    received += n;
                }
            }

            return new SelfTestReport
            {
                Passed = true,
                Rounds = batchRounds,
                MessagesChecked = (long)batchRounds * BatchSize,
                Detail = "batched sendmmsg/recvmmsg payload, iovec and slot-order verification",
            };
        }
        finally
        {
            for (int j = 0; j < BatchSize; j++)
            {
                _sendVec[j].Header.Name = _dest;
                _sendVec[j].Header.NameLen = AddrLen;
                _sendVec[j].Header.Iov = _sendIov;
                _sendVec[j].Header.IovLen = 1;
                _sendVec[j].Header.Control = null;
                _sendVec[j].Header.ControlLen = 0;
                _sendVec[j].Header.Flags = 0;
                _sendVec[j].MsgLen = 0;
                ResetRecvHeader(j);
            }
            NativeMemory.Free(testIov);
            NativeMemory.Free(testSend);
        }
    }

    private void SendSingle(byte* buffer)
    {
        while (true)
        {
            nint n = Libc.sendto(_sendFd, buffer, (nuint)PayloadBytes, 0, _dest, AddrLen);
            if (n >= 0)
            {
                if (n != PayloadBytes) throw new IOException($"sendto(self-test) returned {n}, expected {PayloadBytes}");
                return;
            }
            int errno = Marshal.GetLastPInvokeError();
            if (errno == Libc.EINTR) continue;
            throw new InvalidOperationException(ErrnoText("sendto(self-test)", errno));
        }
    }

    private void ReceiveSingle(byte* buffer)
    {
        while (true)
        {
            uint addrLen = AddrLen;
            nint n = Libc.recvfrom(_recvFd, buffer, (nuint)PayloadBytes, 0, &_recvNames[0], &addrLen);
            if (n >= 0)
            {
                if (n != PayloadBytes) throw new IOException($"recvfrom(self-test) returned {n}, expected {PayloadBytes}");
                return;
            }
            int errno = Marshal.GetLastPInvokeError();
            if (errno == Libc.EINTR) continue;
            throw new InvalidOperationException(ErrnoText("recvfrom(self-test)", errno));
        }
    }

    public LoopCounters RunIterations(long iterations)
    {
        if (iterations <= 0) throw new ArgumentOutOfRangeException(nameof(iterations));
        return BatchSize == 1 ? RunMessages(iterations) : RunBatches(iterations);
    }

    private LoopCounters RunMessages(long messages)
    {
        long sendCalls = 0;
        long recvCalls = 0;
        long sendTicks = 0;
        long recvTicks = 0;
        int payloadBytes = PayloadBytes;
        for (long i = 0; i < messages; i++)
        {
            long before = PhaseTiming ? Stopwatch.GetTimestamp() : 0;
            while (true)
            {
                nint n = Libc.sendto(_sendFd, _payload, (nuint)payloadBytes, 0, _dest, AddrLen);
                sendCalls++;
                if (n >= 0)
                {
                    if (n != payloadBytes) throw new IOException($"sendto returned {n}, expected {payloadBytes}");
                    break;
                }
                int errno = Marshal.GetLastPInvokeError();
                if (errno != Libc.EINTR) throw new InvalidOperationException(ErrnoText("sendto", errno));
            }
            long middle = PhaseTiming ? Stopwatch.GetTimestamp() : 0;

            while (true)
            {
                uint addrLen = AddrLen;
                nint n = Libc.recvfrom(_recvFd, _recvBuffer, (nuint)payloadBytes, 0, &_recvNames[0], &addrLen);
                recvCalls++;
                if (n >= 0)
                {
                    if (n != payloadBytes) throw new IOException($"recvfrom returned {n}, expected {payloadBytes}");
                    break;
                }
                int errno = Marshal.GetLastPInvokeError();
                if (errno != Libc.EINTR) throw new InvalidOperationException(ErrnoText("recvfrom", errno));
            }
            if (PhaseTiming)
            {
                long after = Stopwatch.GetTimestamp();
                sendTicks += middle - before;
                recvTicks += after - middle;
            }
        }

        long bytes = messages * payloadBytes;
        return new LoopCounters(messages, messages, bytes, bytes, sendCalls, recvCalls, sendTicks, recvTicks);
    }

    private LoopCounters RunBatches(long batches)
    {
        long sendCalls = 0;
        long recvCalls = 0;
        long sendTicks = 0;
        long recvTicks = 0;
        int batchSize = BatchSize;
        for (long i = 0; i < batches; i++)
        {
            long before = PhaseTiming ? Stopwatch.GetTimestamp() : 0;
            int sent = 0;
            while (sent < batchSize)
            {
                int n = Libc.sendmmsg(_sendFd, _sendVec + sent, (uint)(batchSize - sent), 0);
                sendCalls++;
                if (n >= 0)
                {
                    if (n == 0) throw new IOException("sendmmsg returned 0");
                    sent += n;
                    continue;
                }
                int errno = Marshal.GetLastPInvokeError();
                if (errno != Libc.EINTR) throw new InvalidOperationException(ErrnoText("sendmmsg", errno));
            }
            long middle = PhaseTiming ? Stopwatch.GetTimestamp() : 0;

            int received = 0;
            while (received < batchSize)
            {
                if (received > 0)
                {
                    for (int j = received; j < batchSize; j++) ResetRecvHeader(j);
                }
                int n = Libc.recvmmsg(_recvFd, _recvVec + received, (uint)(batchSize - received), 0, null);
                recvCalls++;
                if (n >= 0)
                {
                    if (n == 0) throw new IOException("recvmmsg returned 0");
                    received += n;
                    continue;
                }
                int errno = Marshal.GetLastPInvokeError();
                if (errno != Libc.EINTR) throw new InvalidOperationException(ErrnoText("recvmmsg", errno));
            }
            if (PhaseTiming)
            {
                long after = Stopwatch.GetTimestamp();
                sendTicks += middle - before;
                recvTicks += after - middle;
            }
        }

        long messages = batches * batchSize;
        long bytes = messages * PayloadBytes;
        return new LoopCounters(messages, messages, bytes, bytes, sendCalls, recvCalls, sendTicks, recvTicks);
    }

    private sealed class StreamFlow
    {
        public readonly object Gate = new object();
        public long Received;
        public bool Aborted;

        public void Abort()
        {
            lock (Gate)
            {
                Aborted = true;
                Monitor.PulseAll(Gate);
            }
        }
    }

    // Stream mode: sender (calling thread) and receiver (pinned worker thread) operate on the same
    // socket pair concurrently. Each call sends exactly `messages` datagrams and returns after the
    // receiver has received exactly that many. Counts include EINTR retries and short returns.
    // A shared receive-progress counter caps in-flight datagrams (StreamWindowMessages) so a fast
    // sender cannot overflow the UDP receive queue and silently drop datagrams.
    public LoopCounters RunStream(long messages, int receiverCpu, out int observedReceiverCpu)
    {
        if (messages <= 0) throw new ArgumentOutOfRangeException(nameof(messages));
        if (receiverCpu < 0 || receiverCpu >= 1024) throw new ArgumentOutOfRangeException(nameof(receiverCpu));

        int start = 0;
        int ready = 0;
        Exception? receiverError = null;
        long received = 0;
        long recvCalls = 0;
        int observed = -1;
        var flow = new StreamFlow();

        var receiver = new Thread(() =>
        {
            try
            {
                CpuAffinity.PinCurrentThread(receiverCpu);
                observed = Libc.sched_getcpu();
            }
            catch (Exception ex)
            {
                receiverError = ex;
                flow.Abort();
                Volatile.Write(ref ready, 1);
                return;
            }

            Volatile.Write(ref ready, 1);
            while (Volatile.Read(ref start) == 0) Thread.SpinWait(32);
            try
            {
                (received, recvCalls) = ReceiveStream(messages, flow);
            }
            catch (Exception ex)
            {
                receiverError = ex;
                flow.Abort();
            }
        });
        receiver.IsBackground = true;
        receiver.Start();

        while (Volatile.Read(ref ready) == 0) Thread.SpinWait(32);
        try
        {
            if (receiverError != null) ExceptionDispatchInfo.Capture(receiverError).Throw();
            Volatile.Write(ref start, 1);
            (long sent, long sendCalls) = SendStream(messages, flow);
            receiver.Join();
            if (receiverError != null) ExceptionDispatchInfo.Capture(receiverError).Throw();
            if (sent != messages || received != messages)
                throw new InvalidDataException($"stream count mismatch: sent={sent} received={received} expected={messages}");
            long bytes = messages * PayloadBytes;
            observedReceiverCpu = observed;
            return new LoopCounters(sent, received, bytes, bytes, sendCalls, recvCalls);
        }
        catch
        {
            // If the sender failed, give the receiver a bounded chance to observe the error; the
            // worker is a background thread and must never keep the process alive.
            _ = receiver.Join(1000);
            throw;
        }
    }

    private void WaitForStreamWindow(StreamFlow flow, long sentTotal)
    {
        if (FlowWait == "spin")
        {
            var spinner = new SpinWait();
            while (sentTotal - Volatile.Read(ref flow.Received) > StreamWindowMessages &&
                   !Volatile.Read(ref flow.Aborted))
            {
                spinner.SpinOnce();
            }
            return;
        }

        lock (flow.Gate)
        {
            while (sentTotal - flow.Received > StreamWindowMessages && !flow.Aborted)
                Monitor.Wait(flow.Gate);
        }
    }

    private static void PublishReceived(StreamFlow flow, long receivedTotal)
    {
        lock (flow.Gate)
        {
            Volatile.Write(ref flow.Received, receivedTotal);
            Monitor.PulseAll(flow.Gate);
        }
    }

    private (long Messages, long Calls) SendStream(long messages, StreamFlow flow)
    {
        long calls = 0;
        long sentTotal = 0;
        long lastFlowCheck = 0;
        int payloadBytes = PayloadBytes;
        if (BatchSize == 1)
        {
            for (long i = 0; i < messages; i++)
            {
                while (true)
                {
                    nint n = Libc.sendto(_sendFd, _payload, (nuint)payloadBytes, 0, _dest, AddrLen);
                    calls++;
                    if (n >= 0)
                    {
                        if (n != payloadBytes) throw new IOException($"sendto returned {n}, expected {payloadBytes}");
                        break;
                    }
                    int errno = Marshal.GetLastPInvokeError();
                    if (errno != Libc.EINTR) throw new InvalidOperationException(ErrnoText("sendto", errno));
                }
                sentTotal++;
                if (sentTotal - lastFlowCheck >= FlowCheckMessages)
                {
                    WaitForStreamWindow(flow, sentTotal);
                    lastFlowCheck = sentTotal;
                }
            }
            return (messages, calls);
        }

        long remaining = messages;
        while (remaining > 0)
        {
            int want = (int)Math.Min(BatchSize, remaining);
            int sent = 0;
            while (sent < want)
            {
                int n = Libc.sendmmsg(_sendFd, _sendVec + sent, (uint)(want - sent), 0);
                calls++;
                if (n >= 0)
                {
                    if (n == 0) throw new IOException("sendmmsg returned 0");
                    sent += n;
                    sentTotal += n;
                    if (sentTotal - lastFlowCheck >= FlowCheckMessages)
                    {
                        WaitForStreamWindow(flow, sentTotal);
                        lastFlowCheck = sentTotal;
                    }
                    continue;
                }
                int errno = Marshal.GetLastPInvokeError();
                if (errno != Libc.EINTR) throw new InvalidOperationException(ErrnoText("sendmmsg", errno));
            }
            remaining -= want;
        }
        return (messages, calls);
    }

    private (long Messages, long Calls) ReceiveStream(long messages, StreamFlow flow)
    {
        long calls = 0;
        long receivedTotal = 0;
        long lastPublished = 0;
        int payloadBytes = PayloadBytes;
        if (BatchSize == 1)
        {
            for (long i = 0; i < messages; i++)
            {
                while (true)
                {
                    uint addrLen = AddrLen;
                    nint n = Libc.recvfrom(_recvFd, _recvBuffer, (nuint)payloadBytes, 0, &_recvNames[0], &addrLen);
                    calls++;
                    if (n >= 0)
                    {
                        if (n != payloadBytes) throw new IOException($"recvfrom returned {n}, expected {payloadBytes}");
                        break;
                    }
                    int errno = Marshal.GetLastPInvokeError();
                    if (errno != Libc.EINTR) throw new InvalidOperationException(ErrnoText("recvfrom", errno));
                }
                receivedTotal++;
                if (receivedTotal - lastPublished >= FlowCheckMessages)
                {
                    PublishReceived(flow, receivedTotal);
                    lastPublished = receivedTotal;
                }
            }
            PublishReceived(flow, receivedTotal);
            return (messages, calls);
        }

        long remaining = messages;
        while (remaining > 0)
        {
            int want = (int)Math.Min(BatchSize, remaining);
            Timespec timeout = new() { TvSec = 5, TvNsec = 0 };
            // MSG_WAITFORONE makes recvmmsg drain whatever is queued after the first datagram arrives,
            // instead of sleeping again for each missing slot up to vlen. This avoids a wakeup per message
            // when the receiver is faster than the sender (measured on E1 as thousands of voluntary switches).
            int n = Libc.recvmmsg(_recvFd, _recvVec, (uint)want, Libc.MSG_WAITFORONE, &timeout);
            calls++;
            if (n < 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                if (errno == Libc.EINTR) continue;
                if (errno == Libc.EAGAIN)
                    throw new TimeoutException($"stream recvmmsg timed out after 5s at {receivedTotal}/{messages} messages");
                throw new InvalidOperationException(ErrnoText("recvmmsg", errno));
            }
            if (n == 0) throw new IOException("recvmmsg returned 0");
            for (int k = 0; k < n; k++)
            {
                if (_recvVec[k].MsgLen != (uint)payloadBytes)
                    throw new InvalidDataException($"stream recvmmsg length mismatch at slot {k}: {_recvVec[k].MsgLen} != {payloadBytes}");
            }
            if (n < want)
            {
                for (int k = 0; k < want; k++) ResetRecvHeader(k);
            }
            remaining -= n;
            receivedTotal += n;
            if (receivedTotal - lastPublished >= FlowCheckMessages)
            {
                PublishReceived(flow, receivedTotal);
                lastPublished = receivedTotal;
            }
        }
        PublishReceived(flow, receivedTotal);
        return (messages, calls);
    }

    public void Dispose()
    {
        if (_recvFd >= 0)
        {
            _ = Libc.close(_recvFd);
            _recvFd = -1;
        }
        if (_sendFd >= 0)
        {
            _ = Libc.close(_sendFd);
            _sendFd = -1;
        }
        FreeIfAllocated(_payload); _payload = null;
        FreeIfAllocated(_recvBuffer); _recvBuffer = null;
        FreeIfAllocated(_sendIov); _sendIov = null;
        FreeIfAllocated(_recvIov); _recvIov = null;
        FreeIfAllocated(_sendVec); _sendVec = null;
        FreeIfAllocated(_recvVec); _recvVec = null;
        FreeIfAllocated(_recvNames); _recvNames = null;
        FreeIfAllocated(_dest); _dest = null;
    }

    private static void FreeIfAllocated(void* pointer)
    {
        if (pointer != null) NativeMemory.Free(pointer);
    }
}
