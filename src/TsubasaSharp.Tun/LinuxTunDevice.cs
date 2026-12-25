using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using TsubasaSharp.Client.Net;

namespace TsubasaSharp.Tun;

/// <summary>
/// Linux TUN adapter backed by /dev/net/tun (IFF_TUN | IFF_NO_PI, one IP packet per read/write).
/// Opening requires root or CAP_NET_ADMIN; interface addresses, MTU and routes are deliberately
/// not configured here. A dedicated background thread polls the fd, drains packets into a bounded
/// pooled inbox, and is woken through an eventfd so Dispose never has to wait for poll to time out.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxTunDevice : ITunDevice, IDisposable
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
    private int _wakeFd;
    private int _disposed;
    private int _stopRequested;
    private bool _disposeCompleted;

    /// <summary>The interface name reported by the kernel after a successful TUNSETIFF.</summary>
    public string InterfaceName { get; }

    private LinuxTunDevice(int fd, int wakeFd, string interfaceName, TimeSpan writeTimeout)
    {
        _fd = fd;
        _wakeFd = wakeFd;
        _writeTimeout = writeTimeout;
        InterfaceName = interfaceName;
        _pumpToken = _pumpCts.Token;
        _pumpThread = new Thread(ReceiveLoop)
        {
            IsBackground = true,
            Name = $"TsubasaSharp.Tun Linux receiver ({interfaceName})",
        };
        _pumpThread.Start();
    }

    /// <summary>
    /// Opens /dev/net/tun and attaches to a TUN interface. A null name lets the kernel assign one;
    /// the actual name is available from <see cref="InterfaceName"/> afterwards.
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">The current OS is not Linux.</exception>
    /// <exception cref="ArgumentException">The interface name is not a valid Linux interface name.</exception>
    /// <exception cref="TunDeviceException">open, ioctl or eventfd failed; see NativeErrorCode and message.</exception>
    public static LinuxTunDevice Open(string? interfaceName = null)
        => OpenCore(interfaceName, TunDeviceOptions.DefaultWriteBackpressureTimeout);

    /// <summary>Opens a Linux TUN device using the shared options (only InterfaceName and WriteBackpressureTimeout apply).</summary>
    public static LinuxTunDevice Open(TunDeviceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        return OpenCore(options.InterfaceName, options.WriteBackpressureTimeout);
    }

    private static LinuxTunDevice OpenCore(string? interfaceName, TimeSpan writeTimeout)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException(
                "LinuxTunDevice requires Linux (/dev/net/tun). On Windows use WindowsWintunDevice; macOS utun is not implemented.");
        }

        if (writeTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(writeTimeout), writeTimeout, "Write backpressure timeout must be zero or positive.");
        }

        TunNameValidation.ValidateLinuxInterfaceName(interfaceName);

        int fd = LinuxNative.Open("/dev/net/tun", LinuxNative.ORdwr | LinuxNative.ONonblock | LinuxNative.OCloexec);
        if (fd < 0)
        {
            throw LinuxNative.Error("open(\"/dev/net/tun\", O_RDWR | O_NONBLOCK | O_CLOEXEC)", Marshal.GetLastPInvokeError());
        }

        int wakeFd = -1;
        try
        {
            string actualName = ConfigureInterface(fd, interfaceName);
            wakeFd = LinuxNative.EventFd(0, LinuxNative.EfdNonblock | LinuxNative.EfdCloexec);
            if (wakeFd < 0)
            {
                throw LinuxNative.Error("eventfd(0, EFD_NONBLOCK | EFD_CLOEXEC)", Marshal.GetLastPInvokeError());
            }

            var device = new LinuxTunDevice(fd, wakeFd, actualName, writeTimeout);
            fd = -1;
            wakeFd = -1;
            return device;
        }
        catch
        {
            if (wakeFd >= 0)
            {
                _ = LinuxNative.Close(wakeFd);
            }

            if (fd >= 0)
            {
                _ = LinuxNative.Close(fd);
            }

            throw;
        }
    }

    private static unsafe string ConfigureInterface(int fd, string? requestedName)
    {
        IfReq ifreq = default;
        IfReq* request = &ifreq;
        if (requestedName is not null)
        {
            for (int i = 0; i < requestedName.Length; i++)
            {
                request->Name[i] = (byte)requestedName[i];
            }

            request->Name[requestedName.Length] = 0;
        }

        request->Flags = (short)(LinuxNative.IffTun | LinuxNative.IffNoPi);
        if (LinuxNative.Ioctl(fd, LinuxNative.TunSetIff, request) == 0)
        {
            string assigned = DecodeName(request);
            return assigned.Length != 0 ? assigned : requestedName ?? string.Empty;
        }

        int error = Marshal.GetLastPInvokeError();
        string nameText = requestedName is null ? string.Empty : $", name='{requestedName}'";
        throw LinuxNative.Error($"ioctl(TUNSETIFF, IFF_TUN|IFF_NO_PI{nameText})", error);
    }

    private static unsafe string DecodeName(IfReq* request)
    {
        int length = 0;
        while (length < 16 && request->Name[length] != 0)
        {
            length++;
        }

        if (length == 0)
        {
            return string.Empty;
        }

        byte* name = request->Name;
        return Encoding.UTF8.GetString(new ReadOnlySpan<byte>(name, length));
    }

    private unsafe void ReceiveLoop()
    {
        int fd = _fd;
        int wakeFd = _wakeFd;
        byte[] scratch = ArrayPool<byte>.Shared.Rent(LinuxNative.MaxPacketLength);
        try
        {
            PollFd* fds = stackalloc PollFd[2];
            while (true)
            {
                if (Volatile.Read(ref _stopRequested) != 0)
                {
                    return;
                }

                fds[0] = new PollFd { Fd = fd, Events = LinuxNative.PollIn };
                fds[1] = new PollFd { Fd = wakeFd, Events = LinuxNative.PollIn };
                int rc = LinuxNative.Poll(fds, 2, -1);
                if (rc < 0)
                {
                    int errno = Marshal.GetLastPInvokeError();
                    if (errno == LinuxNative.Eintr)
                    {
                        continue;
                    }

                    throw LinuxNative.Error($"poll(tun fd={fd})", errno);
                }

                if (fds[1].Revents != 0)
                {
                    return; // eventfd written by Dispose
                }

                short revents = fds[0].Revents;
                if ((revents & LinuxNative.PollIn) == 0)
                {
                    if ((revents & (LinuxNative.PollErr | LinuxNative.PollHup | LinuxNative.PollNval)) != 0)
                    {
                        throw new TunDeviceException(
                            $"poll(tun fd={fd}) reported revents=0x{revents:X} without POLLIN; the TUN interface may have been removed.");
                    }

                    // With an infinite timeout poll cannot return an empty event, and retrying here would spin.
                    throw new TunDeviceException($"poll(tun fd={fd}) returned an unexpected empty event (revents=0).");
                }

                // Drain everything the kernel currently has queued before polling for readiness again.
                while (true)
                {
                    if (Volatile.Read(ref _stopRequested) != 0)
                    {
                        return;
                    }

                    nint count;
                    fixed (byte* buffer = scratch)
                    {
                        count = LinuxNative.Read(fd, buffer, (nuint)LinuxNative.MaxPacketLength);
                    }

                    if (count > 0)
                    {
                        int length = checked((int)count);
                        byte[] packet = ArrayPool<byte>.Shared.Rent(length);
                        scratch.AsSpan(0, length).CopyTo(packet);
                        bool posted = _packets.PostAsync(packet, length, _pumpToken).AsTask().GetAwaiter().GetResult();
                        if (!posted)
                        {
                            return;
                        }

                        continue;
                    }

                    if (count == 0)
                    {
                        return; // EOF: the TUN fd was closed or the interface is gone; behave as a closed device
                    }

                    int errno = Marshal.GetLastPInvokeError();
                    if (errno == LinuxNative.Eintr)
                    {
                        continue;
                    }

                    if (errno == LinuxNative.Eagain)
                    {
                        break; // queue drained
                    }

                    throw LinuxNative.Error($"read(tun fd={fd}, {LinuxNative.MaxPacketLength} byte buffer)", errno);
                }

                if ((revents & (LinuxNative.PollErr | LinuxNative.PollHup | LinuxNative.PollNval)) != 0)
                {
                    throw new TunDeviceException(
                        $"poll(tun fd={fd}) reported revents=0x{revents:X} together with POLLIN; the TUN interface may have been removed.");
                }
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
        {
            return ValueTask.FromResult(0);
        }

        return _packets.ReadAsync(buffer, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (packet.IsEmpty)
        {
            throw new ArgumentException("A TUN packet must contain one complete IP packet; zero-length writes are not supported.", nameof(packet));
        }

        if (packet.Length > LinuxNative.MaxPacketLength)
        {
            throw new ArgumentException(
                $"Packet length {packet.Length} exceeds the maximum IP packet size of {LinuxNative.MaxPacketLength} bytes.", nameof(packet));
        }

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
                $"write(tun fd) could not queue a {packet.Length}-byte packet within {_writeTimeout.TotalMilliseconds:0} ms because the kernel TUN queue stayed full (errno={LinuxNative.Eagain}, EAGAIN).",
                LinuxNative.Eagain);
        }
    }

    private unsafe bool TryWriteOnce(ReadOnlyMemory<byte> packet)
    {
        lock (_ioGate)
        {
            ThrowIfDisposed();
            int fd = _fd;
            if (fd < 0)
            {
                throw new ObjectDisposedException(nameof(LinuxTunDevice));
            }

            ReadOnlySpan<byte> bytes = packet.Span;
            fixed (byte* pointer = bytes)
            {
                while (true)
                {
                    nint written = LinuxNative.Write(fd, pointer, (nuint)bytes.Length);
                    if (written == bytes.Length)
                    {
                        return true;
                    }

                    if (written >= 0)
                    {
                        throw new TunDeviceException(
                            $"write(tun fd={fd}) wrote only {written} of {bytes.Length} bytes of an IP packet; TUN packet boundaries cannot be preserved.");
                    }

                    int errno = Marshal.GetLastPInvokeError();
                    if (errno == LinuxNative.Eintr)
                    {
                        continue;
                    }

                    if (errno == LinuxNative.Eagain)
                    {
                        return false; // queue full: caller retries with backoff outside the lock
                    }

                    throw LinuxNative.Error($"write(tun fd={fd}, {bytes.Length} bytes)", errno);
                }
            }
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    /// <summary>Stops the receive pump, releases pending reads with 0 and closes the file descriptors. Safe to call repeatedly or concurrently.</summary>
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
            {
                return;
            }

            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Volatile.Write(ref _stopRequested, 1);
                _pumpCts.Cancel();

                int wakeFd = _wakeFd;
                if (wakeFd >= 0)
                {
                    ulong one = 1;
                    _ = LinuxNative.Write(wakeFd, (byte*)&one, sizeof(ulong));
                }

                _pumpThread.Join();
                _packets.Abort();

                lock (_ioGate)
                {
                    if (_fd >= 0)
                    {
                        _ = LinuxNative.Close(_fd);
                        _fd = -1;
                    }

                    if (_wakeFd >= 0)
                    {
                        _ = LinuxNative.Close(_wakeFd);
                        _wakeFd = -1;
                    }
                }

                _pumpCts.Dispose();
            }

            _disposeCompleted = true;
        }
    }
}
