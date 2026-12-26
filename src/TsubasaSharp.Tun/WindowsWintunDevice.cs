using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using TsubasaSharp.Client.Net;

namespace TsubasaSharp.Tun;

/// <summary>
/// Windows TUN adapter backed by the official Wintun DLL. Windows CLI and desktop builds publish
/// wintun.dll next to the executable; callers can override its location with WintunDllPath. One
/// Wintun session is started per device. A dedicated background thread waits on the Wintun read
/// event, copies each received packet into a bounded pooled inbox and releases the Wintun ring slot
/// immediately; writes allocate a send packet, copy the complete IP packet and always call
/// WintunSendPacket, which releases the slot. Disposing the device ends the session and closes the
/// adapter; Wintun removes an adapter opened in Create mode when it was created with WintunCreateAdapter.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsWintunDevice : ITunDevice, IDisposable
{
    private const int InboxCapacity = 64;
    private const uint ErrorHandleEof = 38;
    private const uint ErrorBufferOverflow = 111;
    private const uint ErrorNoMoreItems = 259;

    private enum ReceiveOutcome
    {
        Packet,
        Skipped,
        Empty,
        Terminated,
    }

    private readonly object _nativeGate = new();
    private readonly object _disposeGate = new();
    private readonly PacketInbox _packets = new(InboxCapacity);
    private readonly CancellationTokenSource _pumpCts = new();
    private readonly CancellationToken _pumpToken;
    private readonly ManualResetEvent _stopEvent = new(false);
    private readonly NativeWaitHandle _readWait;
    private readonly WaitHandle[] _waitHandles;
    private readonly Thread _pumpThread;
    private readonly TimeSpan _writeTimeout;
    private readonly int _ringCapacity;

    private WintunNative? _native;
    private nint _adapter;
    private nint _session;
    private int _disposed;
    private int _stopRequested;
    private bool _disposeCompleted;

    /// <summary>Name of the Wintun adapter this device is attached to.</summary>
    public string AdapterName { get; }

    string? ITunDevice.InterfaceName => AdapterName;

    private WindowsWintunDevice(
        WintunNative native,
        nint adapter,
        nint session,
        nint readEvent,
        string adapterName,
        TimeSpan writeTimeout,
        int ringCapacity)
    {
        _native = native;
        _adapter = adapter;
        _session = session;
        AdapterName = adapterName;
        _writeTimeout = writeTimeout;
        _ringCapacity = ringCapacity;
        _pumpToken = _pumpCts.Token;
        _readWait = new NativeWaitHandle(readEvent);
        _waitHandles = new WaitHandle[] { _readWait, _stopEvent };
        _pumpThread = new Thread(ReceiveLoop)
        {
            IsBackground = true,
            Name = $"TsubasaSharp.Tun Wintun receiver ({adapterName})",
        };
        _pumpThread.Start();
    }

    /// <summary>
    /// Loads wintun.dll (next to the application unless WintunDllPath is set), opens or creates the
    /// configured adapter, starts a session and begins receiving. Options.InterfaceName is required
    /// on Windows. No addresses, MTU, routes or DNS are configured here. Wintun is deployed as its
    /// official DLL; no separate driver file is extracted by this class.
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">The current OS is not Windows.</exception>
    /// <exception cref="ArgumentException">Options are invalid (for example no adapter name).</exception>
    /// <exception cref="DllNotFoundException">wintun.dll could not be found or loaded.</exception>
    /// <exception cref="FileNotFoundException">The explicit WintunDllPath does not exist.</exception>
    /// <exception cref="EntryPointNotFoundException">The loaded DLL is not a compatible wintun.dll.</exception>
    /// <exception cref="TunDeviceException">A Wintun adapter or session call failed.</exception>
    public static unsafe WindowsWintunDevice Open(TunDeviceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "WindowsWintunDevice requires Windows. On Linux use LinuxTunDevice; on macOS use MacOsUtunDevice.");
        }

        options.Validate();
        if (options.InterfaceName is null)
        {
            throw new ArgumentException(
                "TunDeviceOptions.InterfaceName must name the Wintun adapter to open or create on Windows.",
                nameof(options));
        }

        TunNameValidation.ValidateWindowsName(options.InterfaceName, nameof(options.InterfaceName));
        TunNameValidation.ValidateWindowsName(options.WintunTunnelType, nameof(options.WintunTunnelType));

        WintunNative native = WintunNative.Load(options.WintunDllPath);
        nint adapter = 0;
        nint session = 0;
        try
        {
            adapter = OpenOrCreateAdapter(native, options, options.InterfaceName);

            session = native.StartSession(adapter, (uint)options.WintunRingCapacity);
            if (session == 0)
            {
                uint error = Kernel32.GetLastError();
                throw WintunNative.Error(
                    $"WintunStartSession(\"{options.InterfaceName}\", capacity=0x{options.WintunRingCapacity:X})",
                    error,
                    " Check that the adapter is still present and that the ring capacity is acceptable.");
            }

            nint readEvent = native.GetReadWaitEvent(session);
            if (readEvent == 0)
            {
                uint error = Kernel32.GetLastError();
                throw WintunNative.Error($"WintunGetReadWaitEvent(\"{options.InterfaceName}\")", error);
            }

            // Ownership of native, adapter, session and the read event (borrowed, never closed) moves
            // to the device, whose Dispose ends the session, closes the adapter and frees the library.
            return new WindowsWintunDevice(
                native,
                adapter,
                session,
                readEvent,
                options.InterfaceName,
                options.WriteBackpressureTimeout,
                options.WintunRingCapacity);
        }
        catch
        {
            if (session != 0)
            {
                native.EndSession(session);
            }

            if (adapter != 0)
            {
                native.CloseAdapter(adapter);
            }

            native.Dispose();
            throw;
        }
    }

    private static unsafe nint OpenOrCreateAdapter(WintunNative native, TunDeviceOptions options, string name)
    {
        nint adapter;
        uint error = 0;
        fixed (char* namePointer = name)
        {
            if (options.WintunMode == WintunAdapterMode.Create)
            {
                Guid requestedGuid = options.WintunRequestedGuid ?? Guid.Empty;
                Guid* guidPointer = options.WintunRequestedGuid.HasValue ? &requestedGuid : null;
                fixed (char* tunnelTypePointer = options.WintunTunnelType)
                {
                    adapter = native.CreateAdapter(namePointer, tunnelTypePointer, guidPointer);
                }

                if (adapter == 0)
                {
                    error = Kernel32.GetLastError();
                    string hint = error switch
                    {
                        5 => " Creating a Wintun adapter requires an elevated process and a matching Wintun driver from the official wintun.dll.",
                        183 or 190 => " An adapter with this name already exists; use WintunAdapterMode.OpenExisting or choose another name.",
                        _ => " Ensure wintun.dll is the official Wintun DLL for the process architecture and matches any already installed Wintun driver.",
                    };
                    throw WintunNative.Error($"WintunCreateAdapter(\"{name}\", tunnelType=\"{options.WintunTunnelType}\")", error, hint);
                }

                return adapter;
            }

            adapter = native.OpenAdapter(namePointer);
            if (adapter == 0)
            {
                error = Kernel32.GetLastError();
                string hint = error switch
                {
                    2 => $" No Wintun adapter named \"{name}\" exists; create one first with WintunAdapterMode.Create or check the name.",
                    5 => " Opening a Wintun adapter requires access to the adapter, typically from the elevated process that owns it.",
                    _ => string.Empty,
                };
                throw WintunNative.Error($"WintunOpenAdapter(\"{name}\")", error, hint);
            }

            return adapter;
        }
    }

    private void ReceiveLoop()
    {
        try
        {
            while (true)
            {
                if (Volatile.Read(ref _stopRequested) != 0)
                {
                    return;
                }

                // WaitAny returns 0 for the Wintun read-wait event and 1 for the stop event. No timeout is
                // used, so the thread sleeps until Wintun has a packet or Dispose signals it.
                int signaled = WaitHandle.WaitAny(_waitHandles);
                if (signaled != 0)
                {
                    return;
                }

                while (true)
                {
                    if (Volatile.Read(ref _stopRequested) != 0)
                    {
                        return;
                    }

                    ReceiveOutcome outcome = TryReceiveOnce(out byte[]? buffer, out int length);
                    if (outcome == ReceiveOutcome.Packet)
                    {
                        bool posted = _packets.PostAsync(buffer!, length, _pumpToken).AsTask().GetAwaiter().GetResult();
                        if (!posted)
                        {
                            return;
                        }

                        continue;
                    }

                    if (outcome == ReceiveOutcome.Skipped)
                    {
                        continue;
                    }

                    if (outcome == ReceiveOutcome.Terminated)
                    {
                        return; // ERROR_HANDLE_EOF: the adapter is terminating; readers observe 0
                    }

                    break; // ERROR_NO_MORE_ITEMS: wait for the read event again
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
            _packets.Complete();
        }
    }

    private unsafe ReceiveOutcome TryReceiveOnce(out byte[]? rentedBuffer, out int length)
    {
        rentedBuffer = null;
        length = 0;
        lock (_nativeGate)
        {
            WintunNative native = _native!;
            nint session = _session;
            if (session == 0)
            {
                return ReceiveOutcome.Terminated;
            }

            uint size = 0;
            byte* packet = native.ReceivePacket(session, &size);
            if (packet == null)
            {
                uint error = Kernel32.GetLastError();
                return error switch
                {
                    ErrorNoMoreItems => ReceiveOutcome.Empty,
                    ErrorHandleEof => ReceiveOutcome.Terminated,
                    _ => throw WintunNative.Error($"WintunReceivePacket(\"{AdapterName}\")", error),
                };
            }

            try
            {
                if (size == 0 || size > (uint)_ringCapacity)
                {
                    // Nonsensical size: still release the ring slot, then keep draining instead of spinning on it.
                    return ReceiveOutcome.Skipped;
                }

                byte[] buffer = ArrayPool<byte>.Shared.Rent((int)size);
                new ReadOnlySpan<byte>(packet, (int)size).CopyTo(buffer);
                rentedBuffer = buffer;
                length = (int)size;
                return ReceiveOutcome.Packet;
            }
            finally
            {
                // Every non-null pointer returned by WintunReceivePacket is released exactly once here,
                // including the skip path and any failure while renting/copying.
                native.ReleaseReceivePacket(session, packet);
            }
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

        if (packet.Length > WintunNative.MaxIpPacketSize)
        {
            throw new ArgumentException(
                $"Packet length {packet.Length} exceeds the Wintun maximum IP packet size of {WintunNative.MaxIpPacketSize} bytes.",
                nameof(packet));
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
                $"WintunAllocateSendPacket(\"{AdapterName}\") could not reserve a send ring slot for a {packet.Length}-byte packet within {_writeTimeout.TotalMilliseconds:0} ms (Windows error {ErrorBufferOverflow}, ERROR_BUFFER_OVERFLOW).",
                (int)ErrorBufferOverflow);
        }
    }

    private unsafe bool TryWriteOnce(ReadOnlyMemory<byte> packet)
    {
        lock (_nativeGate)
        {
            ThrowIfDisposed();
            WintunNative native = _native ?? throw new ObjectDisposedException(nameof(WindowsWintunDevice));
            nint session = _session;
            if (session == 0)
            {
                throw new ObjectDisposedException(nameof(WindowsWintunDevice));
            }

            uint size = (uint)packet.Length;
            byte* allocation = native.AllocateSendPacket(session, size);
            if (allocation == null)
            {
                uint error = Kernel32.GetLastError();
                if (error == ErrorBufferOverflow)
                {
                    return false; // send ring full: caller retries with backoff outside the lock
                }

                throw WintunNative.Error($"WintunAllocateSendPacket(\"{AdapterName}\", {size})", error);
            }

            // The ring slot is ours from this point on. WintunSendPacket sends and releases it, so it
            // runs exactly once in the finally block; there is no cancellation check between the two.
            try
            {
                packet.Span.CopyTo(new Span<byte>(allocation, (int)size));
            }
            finally
            {
                native.SendPacket(session, allocation);
            }

            return true;
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    /// <summary>
    /// Stops the receive pump, releases pending reads with 0, ends the Wintun session, closes the
    /// adapter handle (created adapters are removed by Wintun) and frees the library. Safe to call
    /// repeatedly or concurrently. The read-wait event is owned by the session and is never closed
    /// separately.
    /// </summary>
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
                _stopEvent.Set();
                _pumpCts.Cancel();

                if (!ReferenceEquals(Thread.CurrentThread, _pumpThread))
                {
                    _pumpThread.Join();
                }

                _packets.Abort();

                lock (_nativeGate)
                {
                    WintunNative? native = _native;
                    if (native is not null)
                    {
                        if (_session != 0)
                        {
                            native.EndSession(_session);
                            _session = 0;
                        }

                        if (_adapter != 0)
                        {
                            native.CloseAdapter(_adapter);
                            _adapter = 0;
                        }

                        _native = null;
                        native.Dispose();
                    }
                }

                _readWait.Dispose(); // non-owning wrapper: does not close the session-owned event handle
                _stopEvent.Dispose();
                _pumpCts.Dispose();
            }

            _disposeCompleted = true;
        }
    }

    /// <summary>WaitHandle wrapper around Wintun's session-owned read event; never closes the native handle.</summary>
    private sealed class NativeWaitHandle : WaitHandle
    {
        public NativeWaitHandle(nint nativeHandle)
        {
            SafeWaitHandle = new SafeWaitHandle(nativeHandle, ownsHandle: false);
        }
    }
}
