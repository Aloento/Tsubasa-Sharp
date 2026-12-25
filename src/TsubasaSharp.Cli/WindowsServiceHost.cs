using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TsubasaSharp.Cli;

/// <summary>
/// Native Windows service entrypoint for <c>serve --windows-service</c>. The Service Control Manager
/// starts this executable, receives START_PENDING during initialization, RUNNING after the relay has
/// bound its listener and published running state, and STOPPED after stop/shutdown cancels the shared
/// serve loop. The host uses only advapi32 P/Invoke so the NativeAOT CLI needs no service framework.
/// </summary>
internal static class WindowsServiceHost
{
    public const string ServiceName = "TsubasaSharpServer";
    public const string DisplayName = "Tsubasa-Sharp Server";
    public const string LogFileName = "serve.log";

    private const uint ServiceWin32OwnProcess = 0x00000010;
    private const uint ServiceStopped = 0x00000001;
    private const uint ServiceStartPending = 0x00000002;
    private const uint ServiceStopPending = 0x00000003;
    private const uint ServiceRunning = 0x00000004;
    private const uint ServiceAcceptStop = 0x00000001;
    private const uint ServiceAcceptShutdown = 0x00000004;
    private const uint ServiceControlStop = 0x00000001;
    private const uint ServiceControlInterrogate = 0x00000004;
    private const uint ServiceControlShutdown = 0x00000005;
    private const uint ErrorCallNotImplemented = 120;
    private const uint ErrorServiceSpecificError = 1066;
    private const uint ErrorFailedServiceControllerConnect = 1063;
    private const int ServiceStartWaitHintMs = 30000;
    private const int ServiceStopWaitHintMs = 15000;

    private static readonly object LifecycleGate = new();
    private static PendingService? _pending;
    private static ServiceControlContext? _active;
    private static int _serviceExitCode = 1;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ServiceMainCallback(int argc, IntPtr argv);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint ServiceControlHandlerExCallback(uint control, uint eventType, IntPtr eventData, IntPtr context);

    // Keep the delegates and their native thunks alive for the process lifetime; SCM invokes them
    // on native threads until the service table is torn down.
    private static readonly ServiceMainCallback ServiceMainProc = ServiceMain;
    private static readonly ServiceControlHandlerExCallback ControlHandlerProc = ControlHandler;
    private static readonly IntPtr ServiceMainPointer = Marshal.GetFunctionPointerForDelegate(ServiceMainProc);
    private static readonly IntPtr ControlHandlerPointer = Marshal.GetFunctionPointerForDelegate(ControlHandlerProc);

    public static async Task<int> RunAsync(ServeOptions options, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            throw new CliOperationException("E_WINDOWS_SERVICE_UNSUPPORTED",
                "serve --windows-service is supported only on Windows.");

        var pending = new PendingService(options, cancellationToken);
        lock (LifecycleGate)
        {
            if (_pending is not null)
                throw new CliOperationException("E_WINDOWS_SERVICE_FAILED",
                    "the Windows service dispatcher was already started in this process.");
            _pending = pending;
            _active = null;
            Volatile.Write(ref _serviceExitCode, 1);
        }

        try
        {
            // StartServiceCtrlDispatcher blocks until the service stops and all dispatcher callbacks return.
            bool started = StartServiceDispatcher(out int error);
            if (!started)
            {
                if (error == ErrorFailedServiceControllerConnect)
                    throw new CliOperationException("E_WINDOWS_SERVICE_NOT_SCM",
                        "serve --windows-service must be started by the Windows Service Control Manager, not directly from a console. " +
                        "Install the service with the Windows server installer, start it with 'sc.exe start TsubasaSharpServer', " +
                        "or omit --windows-service to run serve in the foreground.");
                throw new CliOperationException("E_WINDOWS_SERVICE_FAILED",
                    $"the Windows service dispatcher could not start: {new Win32Exception(error).Message}");
            }
            return Volatile.Read(ref _serviceExitCode);
        }
        finally
        {
            lock (LifecycleGate)
            {
                _pending = null;
                _active = null;
            }
        }
    }

    private static bool StartServiceDispatcher(out int error)
    {
        // Both table entries and the service name are passed as native memory so the P/Invoke
        // signature stays blittable and NativeAOT needs no runtime marshalling support.
        IntPtr namePointer = Marshal.StringToHGlobalUni(ServiceName);
        IntPtr tablePointer = Marshal.AllocHGlobal(IntPtr.Size * 4);
        try
        {
            Marshal.WriteIntPtr(tablePointer, 0, namePointer);
            Marshal.WriteIntPtr(tablePointer, IntPtr.Size, ServiceMainPointer);
            Marshal.WriteIntPtr(tablePointer, IntPtr.Size * 2, IntPtr.Zero);
            Marshal.WriteIntPtr(tablePointer, IntPtr.Size * 3, IntPtr.Zero);
            bool started = StartServiceCtrlDispatcherW(tablePointer);
            error = started ? 0 : Marshal.GetLastWin32Error();
            return started;
        }
        finally
        {
            Marshal.FreeHGlobal(tablePointer);
            Marshal.FreeHGlobal(namePointer);
        }
    }

    private static void ServiceMain(int argc, IntPtr argv)
    {
        PendingService? pending;
        lock (LifecycleGate) pending = _pending;
        if (pending is null) return;

        var context = new ServiceControlContext(pending.ExternalToken);
        lock (LifecycleGate) _active = context;

        IntPtr namePointer = Marshal.StringToHGlobalUni(ServiceName);
        IntPtr handle;
        int registerError;
        try
        {
            handle = RegisterServiceCtrlHandlerExW(namePointer, ControlHandlerPointer, IntPtr.Zero);
            registerError = handle == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        }
        finally
        {
            Marshal.FreeHGlobal(namePointer);
        }
        if (handle == IntPtr.Zero)
        {
            CliLog.Error("windows-service", $"register handler failed: {new Win32Exception(registerError).Message}");
            lock (LifecycleGate)
            {
                if (ReferenceEquals(_active, context)) _active = null;
            }
            context.Dispose();
            Volatile.Write(ref _serviceExitCode, 1);
            return;
        }

        context.Attach(handle);
        context.ReportStartPending();
        string stateDirectory = Path.GetDirectoryName(pending.Options.StateFile) ?? AppContext.BaseDirectory;
        CliLog.EnableFileSink(Path.Combine(stateDirectory, LogFileName));
        CliLog.Info("windows-service",
            $"starting name={ServiceName} config={pending.Options.ConfigPath} state={pending.Options.StateFile}");

        int exitCode = 1;
        try
        {
            exitCode = ServeCommand.RunRelayAsync(pending.Options, context.Token, context.ReportRunning)
                .GetAwaiter().GetResult();
        }
        catch (CliOperationException ex)
        {
            CliLog.Error("windows-service", $"{ex.Code}: {ex.Message}");
            exitCode = 1;
            TryWriteStopped(pending.Options.StateFile);
        }
        catch (Exception ex)
        {
            CliLog.Error("windows-service", $"fatal: {ex.GetType().Name}: {ex.Message}");
            exitCode = 1;
            TryWriteStopped(pending.Options.StateFile);
        }
        finally
        {
            context.ReportStopped(exitCode);
            CliLog.Info("windows-service", $"stopped exitCode={exitCode}");
            lock (LifecycleGate)
            {
                if (ReferenceEquals(_active, context)) _active = null;
            }
            context.Dispose();
            Volatile.Write(ref _serviceExitCode, exitCode);
        }
    }

    private static void TryWriteStopped(string stateFile)
    {
        try
        {
            ServiceStateFile.WriteStopped(stateFile);
        }
        catch (CliOperationException ex)
        {
            CliLog.Error("windows-service", $"could not publish stopped state: {ex.Message}");
        }
    }

    private static uint ControlHandler(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        ServiceControlContext? active;
        lock (LifecycleGate) active = _active;
        if (active is null) return ErrorCallNotImplemented;

        switch (control)
        {
            case ServiceControlStop:
                CliLog.Info("windows-service", "stop control received");
                active.RequestStop();
                return 0;
            case ServiceControlShutdown:
                CliLog.Info("windows-service", "shutdown control received");
                active.RequestStop();
                return 0;
            case ServiceControlInterrogate:
                return 0;
            default:
                return ErrorCallNotImplemented;
        }
    }

    private sealed record PendingService(ServeOptions Options, CancellationToken ExternalToken);

    private sealed class ServiceControlContext : IDisposable
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly CancellationTokenRegistration _externalRegistration;
        private IntPtr _statusHandle;
        private uint _currentState = ServiceStartPending;
        private bool _stopRequested;

        public ServiceControlContext(CancellationToken externalToken)
        {
            if (externalToken.CanBeCanceled)
                _externalRegistration = externalToken.Register(static state => ((ServiceControlContext)state!).RequestStop(), this);
        }

        public CancellationToken Token => _stop.Token;

        public void Attach(IntPtr handle)
        {
            lock (_gate) _statusHandle = handle;
        }

        public void ReportStartPending()
        {
            lock (_gate) SetStatusLocked(ServiceStartPending, 0, 0, 0, 1, ServiceStartWaitHintMs);
        }

        public void ReportRunning()
        {
            lock (_gate)
            {
                if (_stopRequested || _currentState != ServiceStartPending) return;
                if (!SetStatusLocked(ServiceRunning, ServiceAcceptStop | ServiceAcceptShutdown, 0, 0, 0, 0))
                    RequestStop();
            }
        }

        public void RequestStop()
        {
            CancellationTokenSource stop = _stop;
            lock (_gate)
            {
                if (_stopRequested) return;
                _stopRequested = true;
                if (_currentState is ServiceStopped or ServiceStopPending) return;
                SetStatusLocked(ServiceStopPending, 0, 0, 0, 1, ServiceStopWaitHintMs);
                ThreadPool.QueueUserWorkItem(static state =>
                {
                    try { ((CancellationTokenSource)state!).Cancel(); }
                    catch (ObjectDisposedException) { }
                }, stop);
            }
        }

        public void ReportStopped(int exitCode)
        {
            lock (_gate)
            {
                if (_currentState == ServiceStopped || _statusHandle == IntPtr.Zero) return;
                uint win32ExitCode = exitCode == 0 ? 0 : ErrorServiceSpecificError;
                uint specificExitCode = exitCode == 0 ? 0 : unchecked((uint)exitCode);
                SetStatusLocked(ServiceStopped, 0, win32ExitCode, specificExitCode, 0, 0);
                _currentState = ServiceStopped;
            }
        }

        private bool SetStatusLocked(uint state, uint acceptedControls, uint win32ExitCode,
            uint specificExitCode, uint checkpoint, uint waitHint)
        {
            if (_statusHandle == IntPtr.Zero) return false;
            var status = new ServiceStatus
            {
                ServiceType = ServiceWin32OwnProcess,
                CurrentState = state,
                ControlsAccepted = acceptedControls,
                Win32ExitCode = win32ExitCode,
                ServiceSpecificExitCode = specificExitCode,
                CheckPoint = checkpoint,
                WaitHint = waitHint,
            };
            if (!SetServiceStatus(_statusHandle, ref status))
            {
                int error = Marshal.GetLastWin32Error();
                CliLog.Error("windows-service", $"SetServiceStatus({state}) failed: {new Win32Exception(error).Message}");
                return false;
            }
            _currentState = state;
            return true;
        }

        public void Dispose()
        {
            _externalRegistration.Dispose();
            _stop.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [DllImport("advapi32.dll", EntryPoint = "StartServiceCtrlDispatcherW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceCtrlDispatcherW(IntPtr serviceStartTable);

    [DllImport("advapi32.dll", EntryPoint = "RegisterServiceCtrlHandlerExW", SetLastError = true)]
    private static extern IntPtr RegisterServiceCtrlHandlerExW(IntPtr serviceName, IntPtr handlerProc, IntPtr context);

    [DllImport("advapi32.dll", EntryPoint = "SetServiceStatus", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetServiceStatus(IntPtr statusHandle, ref ServiceStatus serviceStatus);
}
