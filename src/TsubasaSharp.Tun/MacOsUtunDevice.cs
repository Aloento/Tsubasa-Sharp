using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using TsubasaSharp.Client.Net;

namespace TsubasaSharp.Tun;

/// <summary>Pure utun naming and four-byte packet framing rules shared with tests.</summary>
internal static class MacOsUtunProtocol
{
    internal const int HeaderLength = 4;
    internal const int MaxPacketLength = 65575;
    internal const int MaxFrameLength = HeaderLength + MaxPacketLength;
    internal const int AfInet = 2;
    internal const int AfInet6 = 30;
    internal const int MaxUnit = 65534;

    internal static bool TryParseCanonicalName(string? name, out int unit)
    {
        unit = -1;
        if (name is null || !name.StartsWith("utun", StringComparison.Ordinal) || name.Length == 4 || name.Length > 14)
            return false;
        ReadOnlySpan<char> digits = name.AsSpan(4);
        foreach (char c in digits)
        {
            if (c is < '0' or > '9')
                return false;
        }
        if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
            || parsed is < 0 or > MaxUnit
            || !string.Equals(name, "utun" + parsed.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
            return false;
        unit = parsed;
        return true;
    }

    internal static uint ParseControlUnit(string? interfaceName, out int? requestedUnit)
    {
        requestedUnit = null;
        if (TryParseCanonicalName(interfaceName, out int unit))
        {
            requestedUnit = unit;
            return checked((uint)(unit + 1));
        }
        if (interfaceName is null or "utun" or "auto")
            return 0;
        throw new ArgumentException("macOS interface name must be null, \"utun\", \"auto\" or an explicit utun0..utun65534 unit.", nameof(interfaceName));
    }

    internal static int EncodePacket(ReadOnlySpan<byte> packet, Span<byte> frame)
    {
        if (packet.IsEmpty)
            throw new ArgumentException("A TUN packet must contain one complete IP packet; zero-length writes are not supported.", nameof(packet));
        if (packet.Length > MaxPacketLength)
            throw new ArgumentException($"Packet length {packet.Length} exceeds the maximum IP packet size of {MaxPacketLength} bytes.", nameof(packet));
        uint family = (packet[0] >> 4) switch
        {
            4 => AfInet,
            6 => AfInet6,
            _ => throw new ArgumentException("Only IPv4 and IPv6 packets can be written to utun.", nameof(packet)),
        };
        int frameLength = HeaderLength + packet.Length;
        if (frame.Length < frameLength)
            throw new ArgumentException("The utun frame buffer is too small.", nameof(frame));
        BinaryPrimitives.WriteUInt32BigEndian(frame, family);
        packet.CopyTo(frame[HeaderLength..]);
        return frameLength;
    }

    internal static bool TryDecodePacket(ReadOnlySpan<byte> frame, out ReadOnlySpan<byte> packet)
    {
        packet = default;
        if (frame.Length <= HeaderLength)
            return false;
        uint family = BinaryPrimitives.ReadUInt32BigEndian(frame);
        int version = frame[HeaderLength] >> 4;
        if ((family == AfInet && version == 4) || (family == AfInet6 && version == 6))
        {
            packet = frame[HeaderLength..];
            return true;
        }
        return false;
    }
}

/// <summary>Darwin libc entry points for the utun control socket and packet descriptor.</summary>
internal static unsafe class MacOsUtunNative
{
    internal const int PfSystem = 32;
    internal const int SockDgram = 2;
    internal const int SysprotoControl = 2;
    internal const int AfSystem = 32;
    internal const int AfSysControl = 2;
    internal const int UtunOptIfname = 2;
    internal const ulong Ctliocginfo = 0xC0644E03;
    internal const string UtunControlName = "com.apple.net.utun_control";

    internal const int FSetFd = 2;
    internal const int FSetFl = 4;
    internal const int FdCloexec = 1;
    internal const int ONonblock = 4;

    internal const int Eintr = 4;
    internal const int Eagain = 35;
    internal const int Enobufs = 55;
    internal const int Eperm = 1;
    internal const int Eacces = 13;
    internal const int Ebusy = 16;
    internal const int Eaddrinuse = 48;

    [DllImport("libc", EntryPoint = "socket", SetLastError = true)]
    private static extern int Socket(int domain, int type, int protocol);

    [DllImport("libc", EntryPoint = "connect", SetLastError = true)]
    private static extern int Connect(int fd, byte* address, int addressLength);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int IoctlArm64(int fd, ulong request, long d2, long d3, long d4, long d5, long d6, long d7, byte* argument);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int IoctlX64(int fd, ulong request, byte* argument);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int FcntlArm64(int fd, int command, long d2, long d3, long d4, long d5, long d6, long d7, int argument);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int FcntlX64(int fd, int command, int argument);

    [DllImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    private static extern int GetSockOpt(int fd, int level, int option, byte* value, int* valueLength);

    [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
    internal static extern int Poll(PollFd* fds, uint count, int timeoutMilliseconds);

    [DllImport("libc", EntryPoint = "pipe", SetLastError = true)]
    internal static extern int Pipe(int* fds);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    internal static extern nint Read(int fd, byte* buffer, nuint count);

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    internal static extern nint Write(int fd, byte* buffer, nuint count);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    internal static extern int Close(int fd);

    internal static int OpenControl(uint controlUnit, int? requestedUnit, out string interfaceName)
    {
        interfaceName = string.Empty;
        int fd = Socket(PfSystem, SockDgram, SysprotoControl);
        if (fd < 0)
            throw Error("socket(PF_SYSTEM, SOCK_DGRAM, SYSPROTO_CONTROL)", Marshal.GetLastPInvokeError(), "Creating a utun interface requires root or the system networking entitlement.");

        try
        {
            SetCloseOnExecAndNonblocking(fd);

            byte* info = stackalloc byte[100];
            new Span<byte>(info, 100).Clear();
            byte[] controlName = Encoding.ASCII.GetBytes(UtunControlName);
            controlName.CopyTo(new Span<byte>(info + 4, controlName.Length));
            int rc = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? IoctlArm64(fd, Ctliocginfo, 0, 0, 0, 0, 0, 0, info)
                : IoctlX64(fd, Ctliocginfo, info);
            if (rc < 0)
                throw Error("ioctl(CTLIOCGINFO)", Marshal.GetLastPInvokeError());
            uint controlId = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(info, 4));

            byte* address = stackalloc byte[32];
            new Span<byte>(address, 32).Clear();
            address[0] = 32;
            address[1] = AfSystem;
            address[2] = (byte)AfSysControl;
            address[3] = 0;
            BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(address + 4, 4), controlId);
            BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(address + 8, 4), controlUnit);
            if (Connect(fd, address, 32) < 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                string detail = requestedUnit.HasValue ? $"utun{requestedUnit.Value}" : "automatic unit selection";
                throw Error($"connect(utun control, {detail})", errno, "The requested utun unit may already be in use; omit the explicit unit to let the kernel choose one. Creating a utun interface requires root or the system networking entitlement.");
            }

            byte* nameBuffer = stackalloc byte[32];
            new Span<byte>(nameBuffer, 32).Clear();
            int nameLength = 32;
            if (GetSockOpt(fd, SysprotoControl, UtunOptIfname, nameBuffer, &nameLength) < 0)
                throw Error("getsockopt(UTUN_OPT_IFNAME)", Marshal.GetLastPInvokeError());
            if (nameLength <= 1 || nameLength > 32 || nameBuffer[nameLength - 1] != 0)
                throw new TunDeviceException("getsockopt(UTUN_OPT_IFNAME) returned an invalid interface name length or missing terminator.");
            string reported = Encoding.ASCII.GetString(nameBuffer, nameLength - 1);
            if (!MacOsUtunProtocol.TryParseCanonicalName(reported, out int actualUnit))
                throw new TunDeviceException($"The utun control socket returned an invalid interface name '{reported}'.");
            if (requestedUnit.HasValue && actualUnit != requestedUnit.Value)
                throw new TunDeviceException($"Requested utun{requestedUnit.Value}, but the kernel attached utun{actualUnit}.");
            interfaceName = reported;
            int result = fd;
            fd = -1;
            return result;
        }
        finally
        {
            if (fd >= 0)
                _ = Close(fd);
        }
    }

    private static void SetCloseOnExecAndNonblocking(int fd)
    {
        bool arm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        int rc = arm64 ? FcntlArm64(fd, FSetFd, 0, 0, 0, 0, 0, 0, FdCloexec) : FcntlX64(fd, FSetFd, FdCloexec);
        if (rc < 0)
            throw Error("fcntl(F_SETFD, FD_CLOEXEC)", Marshal.GetLastPInvokeError());
        rc = arm64 ? FcntlArm64(fd, FSetFl, 0, 0, 0, 0, 0, 0, ONonblock) : FcntlX64(fd, FSetFl, ONonblock);
        if (rc < 0)
            throw Error("fcntl(F_SETFL, O_NONBLOCK)", Marshal.GetLastPInvokeError());
    }

    internal static TunDeviceException Error(string operation, int errno, string? hint = null)
    {
        string message;
        try
        {
            message = new System.ComponentModel.Win32Exception(errno).Message;
        }
        catch
        {
            message = "unknown error";
        }
        string context = hint ?? errno switch
        {
            Eperm or Eacces => " Creating a utun interface requires root or the system networking entitlement.",
            Ebusy or Eaddrinuse => " The utun unit is already in use or unavailable; omit the explicit unit to let the kernel choose one.",
            _ => string.Empty,
        };
        return new TunDeviceException($"{operation} failed: errno={errno} ({message}).{context}", errno);
    }
}

/// <summary>
/// macOS utun adapter. Opens com.apple.net.utun_control as a PF_SYSTEM control socket, reads and
/// writes one IPv4 or IPv6 packet per call with the kernel's four-byte address-family header, and
/// exposes the kernel-assigned utunN name. Opening requires root or the system networking entitlement;
/// addresses, MTU, routes and DNS are owned by the tunnel host platform adapter. A dedicated
/// background thread waits with poll on the packet descriptor and a wake pipe, then queues received
/// packets in the shared bounded inbox.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class MacOsUtunDevice : ITunDevice, IDisposable
{
    private const int InboxCapacity = 64;

    private readonly object _ioGate = new();
    private readonly object _disposeGate = new();
    private readonly PacketInbox _packets = new(InboxCapacity);
    private readonly CancellationTokenSource _pumpCts = new();
    private readonly CancellationToken _pumpToken;
    private readonly Thread _pumpThread;
    private readonly TimeSpan _writeTimeout;

    private int _fd;
    private int _wakeReadFd;
    private int _wakeWriteFd;
    private int _disposed;
    private int _stopRequested;
    private bool _disposeCompleted;

    /// <summary>The utun interface name reported by the kernel after a successful control-socket connect.</summary>
    public string InterfaceName { get; }

    string? ITunDevice.InterfaceName => InterfaceName;

    private MacOsUtunDevice(int fd, int wakeReadFd, int wakeWriteFd, string interfaceName, TimeSpan writeTimeout)
    {
        _fd = fd;
        _wakeReadFd = wakeReadFd;
        _wakeWriteFd = wakeWriteFd;
        _writeTimeout = writeTimeout;
        InterfaceName = interfaceName;
        _pumpToken = _pumpCts.Token;
        _pumpThread = new Thread(ReceiveLoop)
        {
            IsBackground = true,
            Name = $"TsubasaSharp.Tun utun receiver ({interfaceName})",
        };
        _pumpThread.Start();
    }

    /// <summary>Opens an automatic or explicitly named utun unit using the default write timeout.</summary>
    public static MacOsUtunDevice Open(string? interfaceName = null)
        => OpenCore(interfaceName, TunDeviceOptions.DefaultWriteBackpressureTimeout);

    /// <summary>Opens a macOS utun device using the shared options (only InterfaceName and WriteBackpressureTimeout apply).</summary>
    public static MacOsUtunDevice Open(TunDeviceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("MacOsUtunDevice requires macOS. On Linux use LinuxTunDevice; on Windows use WindowsWintunDevice.");
        options.Validate();
        return OpenCore(options.InterfaceName, options.WriteBackpressureTimeout);
    }

    private static unsafe MacOsUtunDevice OpenCore(string? interfaceName, TimeSpan writeTimeout)
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("MacOsUtunDevice requires macOS utun support. On Linux use LinuxTunDevice; on Windows use WindowsWintunDevice.");
        if (writeTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(writeTimeout), writeTimeout, "Write backpressure timeout must be zero or positive.");
        Architecture architecture = RuntimeInformation.ProcessArchitecture;
        if (architecture is not (Architecture.Arm64 or Architecture.X64))
            throw new PlatformNotSupportedException($"MacOsUtunDevice supports macOS arm64 and x64 only; the current process architecture is {architecture}.");

        uint controlUnit = MacOsUtunProtocol.ParseControlUnit(interfaceName, out int? requestedUnit);
        int fd = MacOsUtunNative.OpenControl(controlUnit, requestedUnit, out string reportedName);
        int wakeReadFd = -1;
        int wakeWriteFd = -1;
        try
        {
            int* pipeFds = stackalloc int[2];
            if (MacOsUtunNative.Pipe(pipeFds) < 0)
                throw MacOsUtunNative.Error("pipe()", Marshal.GetLastPInvokeError());
            wakeReadFd = pipeFds[0];
            wakeWriteFd = pipeFds[1];
            var device = new MacOsUtunDevice(fd, wakeReadFd, wakeWriteFd, reportedName, writeTimeout);
            fd = -1;
            wakeReadFd = -1;
            wakeWriteFd = -1;
            return device;
        }
        finally
        {
            if (fd >= 0)
                _ = MacOsUtunNative.Close(fd);
            if (wakeReadFd >= 0)
                _ = MacOsUtunNative.Close(wakeReadFd);
            if (wakeWriteFd >= 0)
                _ = MacOsUtunNative.Close(wakeWriteFd);
        }
    }

    private unsafe void ReceiveLoop()
    {
        int fd = _fd;
        int wakeFd = _wakeReadFd;
        byte[] scratch = ArrayPool<byte>.Shared.Rent(MacOsUtunProtocol.MaxFrameLength);
        try
        {
            PollFd* fds = stackalloc PollFd[2];
            while (true)
            {
                if (Volatile.Read(ref _stopRequested) != 0)
                    return;
                fds[0] = new PollFd { Fd = fd, Events = LinuxNative.PollIn };
                fds[1] = new PollFd { Fd = wakeFd, Events = LinuxNative.PollIn };
                int rc = MacOsUtunNative.Poll(fds, 2, -1);
                if (rc < 0)
                {
                    int errno = Marshal.GetLastPInvokeError();
                    if (errno == MacOsUtunNative.Eintr)
                        continue;
                    throw MacOsUtunNative.Error($"poll(utun fd={fd})", errno);
                }
                if (fds[1].Revents != 0)
                    return;
                short revents = fds[0].Revents;
                if ((revents & LinuxNative.PollIn) == 0)
                {
                    if ((revents & (LinuxNative.PollErr | LinuxNative.PollHup | LinuxNative.PollNval)) != 0)
                    {
                        throw new TunDeviceException(
                            $"poll(utun fd={fd}) reported revents=0x{revents:X} without POLLIN; the utun interface may have been removed.");
                    }
                    throw new TunDeviceException($"poll(utun fd={fd}) returned an unexpected empty event (revents=0).");
                }

                nint count;
                fixed (byte* buffer = scratch)
                {
                    count = MacOsUtunNative.Read(fd, buffer, (nuint)MacOsUtunProtocol.MaxFrameLength);
                }
                if (count > 0)
                {
                    int frameLength = checked((int)count);
                    if (!MacOsUtunProtocol.TryDecodePacket(scratch.AsSpan(0, frameLength), out ReadOnlySpan<byte> payload))
                        continue;
                    byte[] packet = ArrayPool<byte>.Shared.Rent(payload.Length);
                    payload.CopyTo(packet);
                    bool posted = _packets.PostAsync(packet, payload.Length, _pumpToken).AsTask().GetAwaiter().GetResult();
                    if (!posted)
                        return;
                    continue;
                }
                if (count == 0)
                    return;
                int readErrno = Marshal.GetLastPInvokeError();
                if (readErrno == MacOsUtunNative.Eintr || readErrno == MacOsUtunNative.Eagain)
                    continue;
                throw MacOsUtunNative.Error($"read(utun fd={fd}, {MacOsUtunProtocol.MaxFrameLength} byte buffer)", readErrno);
            }
        }
        catch (OperationCanceledException)
        {
            // Dispose cancels _pumpCts to unblock a pending PostAsync while the inbox is full.
        }
        catch (Exception ex)
        {
            _packets.Complete(ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
            _packets.Complete();
        }
    }

    /// <inheritdoc />
    public ValueTask<int> ReadPacketAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposed) != 0)
            return ValueTask.FromResult(0);
        return _packets.ReadAsync(buffer, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (packet.IsEmpty)
            throw new ArgumentException("A TUN packet must contain one complete IP packet; zero-length writes are not supported.", nameof(packet));
        if (packet.Length > MacOsUtunProtocol.MaxPacketLength)
            throw new ArgumentException($"Packet length {packet.Length} exceeds the maximum IP packet size of {MacOsUtunProtocol.MaxPacketLength} bytes.", nameof(packet));

        long started = Stopwatch.GetTimestamp();
        bool sent = await BackpressureRetry.TryAsync(
            () => TryWriteOnce(packet),
            _writeTimeout,
            () => Stopwatch.GetElapsedTime(started),
            static (delay, token) => new ValueTask(Task.Delay(delay, token)),
            cancellationToken).ConfigureAwait(false);
        if (!sent)
        {
            throw new TunDeviceException(
                $"write(utun fd) could not queue a {packet.Length}-byte packet within {_writeTimeout.TotalMilliseconds:0} ms because the utun queue stayed full (errno={MacOsUtunNative.Eagain}, EAGAIN).",
                MacOsUtunNative.Eagain);
        }
    }

    private unsafe bool TryWriteOnce(ReadOnlyMemory<byte> packet)
    {
        lock (_ioGate)
        {
            ThrowIfDisposed();
            int fd = _fd;
            if (fd < 0)
                throw new ObjectDisposedException(nameof(MacOsUtunDevice));

            byte[] frame = ArrayPool<byte>.Shared.Rent(MacOsUtunProtocol.MaxFrameLength);
            try
            {
                int total = MacOsUtunProtocol.EncodePacket(packet.Span, frame);
                int offset = 0;
                fixed (byte* pointer = frame)
                {
                    while (offset < total)
                    {
                        nint written = MacOsUtunNative.Write(fd, pointer + offset, (nuint)(total - offset));
                        if (written < 0)
                        {
                            int errno = Marshal.GetLastPInvokeError();
                            if (errno == MacOsUtunNative.Eintr)
                                continue;
                            if (errno is MacOsUtunNative.Eagain or MacOsUtunNative.Enobufs)
                                return false;
                            throw MacOsUtunNative.Error($"write(utun fd={fd}, {total} bytes)", errno);
                        }
                        if (written == 0)
                            throw new TunDeviceException($"write(utun fd={fd}) returned zero while writing an IP packet.");
                        offset += checked((int)written);
                        if (offset < total)
                            throw new TunDeviceException(
                                $"write(utun fd={fd}) wrote only {offset} of {total} bytes of an IP packet; utun packet boundaries cannot be preserved.");
                    }
                }
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(frame);
            }
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    /// <summary>Stops the receive pump, releases pending reads with 0 and closes the utun descriptor and wake pipe.</summary>
    public void Dispose() => DisposeCore();

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        DisposeCore();
        return ValueTask.CompletedTask;
    }

    private unsafe void DisposeCore()
    {
        lock (_disposeGate)
        {
            if (_disposeCompleted)
                return;
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Volatile.Write(ref _stopRequested, 1);
                _pumpCts.Cancel();
                int wakeFd = _wakeWriteFd;
                if (wakeFd >= 0)
                {
                    byte one = 1;
                    _ = MacOsUtunNative.Write(wakeFd, &one, 1);
                }
                _pumpThread.Join();
                _packets.Abort();
                lock (_ioGate)
                {
                    if (_fd >= 0)
                    {
                        _ = MacOsUtunNative.Close(_fd);
                        _fd = -1;
                    }
                    if (_wakeReadFd >= 0)
                    {
                        _ = MacOsUtunNative.Close(_wakeReadFd);
                        _wakeReadFd = -1;
                    }
                    if (_wakeWriteFd >= 0)
                    {
                        _ = MacOsUtunNative.Close(_wakeWriteFd);
                        _wakeWriteFd = -1;
                    }
                }
                _pumpCts.Dispose();
            }
            _disposeCompleted = true;
        }
    }
}
