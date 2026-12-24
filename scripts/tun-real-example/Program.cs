using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using VpnHood.Net.TcpStack;
using VpnHood.Net.TcpStack.Abstractions;

namespace TunRealExample;

internal static class Program
{
    [DllImport("libc.so.6", EntryPoint = "geteuid")]
    private static extern uint GetEuidNative();

    private static async Task<int> Main(string[] args)
    {
        var log = new Log();
        if (args.Contains("--help") || args.Contains("-h")) {
            PrintUsage(log);
            return 0;
        }

        Options options;
        try {
            options = Options.Parse(args);
        }
        catch (Exception ex) {
            log.Line($"ARG-ERROR: {ex.Message}");
            PrintUsage(log);
            return 2;
        }

        log.Line("TunRealExample: real Linux TUN -> VpnHood.Net.TcpStack 9.1.908 -> ITcpListener/Stream echo");
        log.Line($"os={RuntimeInformation.OSDescription}; arch={RuntimeInformation.ProcessArchitecture}; " +
                 $"runtime={RuntimeInformation.FrameworkDescription}; euid={GetEuidNative()}");
        log.Line($"config tun={options.TunName} local={options.LocalAddress}/{options.PrefixLength} " +
                 $"peer={options.PeerAddress}:{options.Port} client={options.ClientScript ?? "<external>"} " +
                 $"payload={options.PayloadBytes} timeout={options.TimeoutSeconds}s");

        using var cts = new CancellationTokenSource();
        LinuxTun? tun = null;
        LocalTcpStack? stack = null;
        ITcpListener? listener = null;
        TunBridge? bridge = null;
        Task? readTask = null;
        Task? acceptTask = null;
        var state = new EchoState();
        int? clientExit = null;
        var clientTimedOut = false;
        var interfaceRemoved = false;
        var setupFailed = false;
        var clock = Stopwatch.StartNew();

        try {
            tun = LinuxTun.Open(options.TunName);
            log.Line($"TUN OPENED name={tun.Name} fd={tun.Fd} flags=IFF_TUN|IFF_NO_PI " +
                     "(raw IP packets; no PI header; no vnet header; no offload flags requested)");
            ConfigureTun(options, log);
            DumpTun(options.TunName, "AFTER-CONFIG", log);

            var stackOptions = new LocalTcpStackOptions {
                MaxConnections = 16,
                AcceptQueueCapacity = 16,
                IdleTimeout = TimeSpan.FromSeconds(30),
                IdleCheckInterval = TimeSpan.FromSeconds(1)
            };
            stack = new LocalTcpStack(stackOptions);
            bridge = new TunBridge(tun, stack, log);
            ITcpStack stackInterface = stack;
            listener = stackInterface.Listen(new IPEndPoint(options.PeerAddress, options.Port));
            log.Line($"LISTENING {options.PeerAddress}:{options.Port} via VpnHood ITcpListener " +
                     $"(LocalTcpStack assembly={typeof(LocalTcpStack).Assembly.GetName().Version}, " +
                     $"location={typeof(LocalTcpStack).Assembly.Location})");

            readTask = Task.Factory.StartNew(() => bridge.ReadLoop(cts.Token), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            acceptTask = Task.Run(() => AcceptLoopAsync(listener, bridge, log, state, cts.Token));

            if (options.ClientScript is not null) {
                (clientExit, clientTimedOut) = await RunClientAsync(options, log, cts.Token);
                if (clientExit == 0 && !clientTimedOut) {
                    var completed = await WaitFirstCompletedAsync(state, TimeSpan.FromSeconds(5));
                    log.Line(completed
                        ? "HARNESS: echo connection completed (server observed EOF and disposed the child)"
                        : "HARNESS: timed out waiting for the echo server to observe connection completion");
                    await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken.None);
                }
            }
            else {
                log.Line($"EXTERNAL CLIENT MODE: accepting connections for {options.TimeoutSeconds}s");
                await Task.Delay(TimeSpan.FromSeconds(options.TimeoutSeconds), cts.Token);
            }
        }
        catch (Exception ex) {
            setupFailed = true;
            log.Line($"FATAL: {ex.GetType().FullName}: {ex.Message}");
        }
        finally {
            log.Line("SHUTDOWN: start");
            cts.Cancel();

            try { listener?.Dispose(); }
            catch (Exception ex) { log.Line($"SHUTDOWN listener dispose error: {ex.GetType().Name}: {ex.Message}"); }

            if (acceptTask is not null) {
                try { await acceptTask.WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (TimeoutException) { log.Line("SHUTDOWN: accept loop did not stop within 2s"); }
                catch (Exception ex) { log.Line($"SHUTDOWN accept loop: {ex.GetType().Name}: {ex.Message}"); }
            }

            Task[] echoTasks;
            lock (state.TasksGate) echoTasks = state.Tasks.ToArray();
            if (echoTasks.Length > 0) {
                try { await Task.WhenAll(echoTasks).WaitAsync(TimeSpan.FromSeconds(3)); }
                catch (TimeoutException) { log.Line("SHUTDOWN: echo task(s) did not finish within 3s"); }
                catch (Exception ex) { log.Line($"SHUTDOWN echo task(s): {ex.GetType().Name}: {ex.Message}"); }
            }

            try { stack?.Dispose(); }
            catch (Exception ex) { log.Line($"SHUTDOWN stack dispose error: {ex.GetType().Name}: {ex.Message}"); }

            if (readTask is not null) {
                try { await readTask.WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (TimeoutException) { log.Line("SHUTDOWN: TUN read loop did not stop within 2s"); }
                catch (Exception ex) { log.Line($"SHUTDOWN read loop: {ex.GetType().Name}: {ex.Message}"); }
            }

            if (tun is not null) {
                try {
                    var show = RunIp(log, "link", "show", "dev", tun.Name);
                    if (show.ExitCode == 0) {
                        log.Line($"CLEANUP: interface {tun.Name} still exists; deleting it " +
                                 "(the kernel also removes its address and connected route)");
                        var del = RunIp(log, "link", "del", tun.Name);
                        if (del.ExitCode != 0)
                            log.Line($"CLEANUP: ip link del {tun.Name} failed rc={del.ExitCode}");
                    }
                    else {
                        log.Line($"CLEANUP: interface {tun.Name} already absent");
                    }

                    var showAfter = RunIp(log, "-d", "link", "show", "dev", tun.Name);
                    interfaceRemoved = showAfter.ExitCode != 0;
                    log.Line(interfaceRemoved
                        ? $"CLEANUP: verified interface {tun.Name} absent (ip link show exit={showAfter.ExitCode})"
                        : $"CLEANUP: interface {tun.Name} STILL PRESENT");
                    var route = RunIp(log, "route", "show", "dev", tun.Name);
                    log.Line($"CLEANUP: route lookup for dev {tun.Name} exit={route.ExitCode} stdout={Quote(route.StdOut)}");
                }
                catch (Exception ex) {
                    log.Line($"CLEANUP interface error: {ex.GetType().Name}: {ex.Message}");
                }

                var closedFd = tun.Fd;
                tun.Dispose();
                log.Line($"TUN CLOSED name={options.TunName} fd={closedFd} via close(2)");
            }

            if (readTask is not null) {
                try { await readTask.WaitAsync(TimeSpan.FromSeconds(1)); }
                catch { /* the read loop already stopped or the process is exiting */ }
            }
            log.Line("SHUTDOWN: end");
        }

        var reasons = new List<string>();
        if (setupFailed) reasons.Add("setup-or-run-exception");
        if (bridge is null) {
            reasons.Add("no-tun-bridge");
        }
        else {
            if (bridge.TunReadPackets == 0) reasons.Add("no-tun-read-packets");
            if (bridge.TunWritePackets == 0) reasons.Add("no-tun-write-packets");
            if (bridge.InTcp == 0) reasons.Add("no-inbound-tcp");
            if (bridge.OutTcp == 0) reasons.Add("no-outbound-tcp");
            if (bridge.InBadChecksums != 0) reasons.Add("inbound-checksum-invalid");
            if (bridge.OutBadChecksums != 0) reasons.Add("outbound-checksum-invalid");
            if (bridge.ReadErrors != 0) reasons.Add("tun-read-errors");
            if (bridge.WriteErrors != 0) reasons.Add("tun-write-errors");
            if (bridge.ReadLoopFailure is not null) reasons.Add("read-loop-failure");
        }
        if (Volatile.Read(ref state.Accepted) == 0) reasons.Add("no-accepted-connection");
        if (Volatile.Read(ref state.Completed) == 0) reasons.Add("no-completed-connection");
        if (Volatile.Read(ref state.Accepted) != Volatile.Read(ref state.Completed)) reasons.Add("uncompleted-connection");
        if (Volatile.Read(ref state.Errors) != 0) reasons.Add("echo-errors");
        var bytesRead = Interlocked.Read(ref state.BytesRead);
        var bytesEchoed = Interlocked.Read(ref state.BytesEchoed);
        if (bytesRead == 0) reasons.Add("no-stream-bytes");
        if (bytesRead != bytesEchoed) reasons.Add("echo-byte-count-mismatch");
        if (options.ClientScript is not null) {
            if (clientTimedOut) reasons.Add("client-timeout");
            if (clientExit != 0) reasons.Add("client-failed");
        }
        if (!interfaceRemoved) reasons.Add("tun-interface-not-removed");

        var pass = reasons.Count == 0;
        var stats = bridge is null
            ? "tunReadPackets=0 tunWritePackets=0"
            : $"tunReadPackets={bridge.TunReadPackets} tunReadBytes={bridge.TunReadBytes} " +
              $"tunWritePackets={bridge.TunWritePackets} tunWriteBytes={bridge.TunWriteBytes} " +
              $"inTcp={bridge.InTcp} inNonTcp={bridge.InNonTcp} outTcp={bridge.OutTcp} outCallbacks={bridge.OutCallbacks} " +
              $"inBadChecksums={bridge.InBadChecksums} outBadChecksums={bridge.OutBadChecksums} " +
              $"readErrors={bridge.ReadErrors} writeErrors={bridge.WriteErrors}";
        log.Line($"STATS elapsed={clock.Elapsed.TotalSeconds:0.000}s {stats} " +
                 $"accepted={Volatile.Read(ref state.Accepted)} completed={Volatile.Read(ref state.Completed)} " +
                 $"echoErrors={Volatile.Read(ref state.Errors)} streamBytesRead={bytesRead} streamBytesEchoed={bytesEchoed} " +
                 $"clientExit={(clientExit is null ? "n/a" : clientExit.Value.ToString(CultureInfo.InvariantCulture))} " +
                 $"clientTimedOut={clientTimedOut} interfaceRemoved={interfaceRemoved}");
        log.Line(pass
            ? "RESULT: PASS (real TUN read/write + TCP handshake + Stream echo observed; interface removed)"
            : $"RESULT: FAIL reasons={string.Join(",", reasons)}");
        return pass ? 0 : 1;
    }

    private sealed class EchoState
    {
        public readonly object TasksGate = new();
        public readonly List<Task> Tasks = [];
        public readonly TaskCompletionSource FirstCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Accepted;
        public int Completed;
        public int Errors;
        public long BytesRead;
        public long BytesEchoed;
    }

    private static async Task AcceptLoopAsync(ITcpListener listener, TunBridge bridge, Log log, EchoState state,
        CancellationToken ct)
    {
        _ = bridge;
        try {
            await foreach (var client in listener.AcceptAllAsync(ct)) {
                var id = Interlocked.Increment(ref state.Accepted);
                log.Line($"ACCEPT #{id} local={client.LocalEndPoint} remote={client.RemoteEndPoint}");
                var task = Task.Run(() => EchoClientAsync(client, id, log, state, ct), CancellationToken.None);
                lock (state.TasksGate) state.Tasks.Add(task);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (Exception ex) {
            log.Line($"ACCEPT-LOOP FAILED: {ex.GetType().Name}: {ex.Message}");
        }
        log.Line("ACCEPT-LOOP stopped");
    }

    private static async Task EchoClientAsync(ITcpClient client, int id, Log log, EchoState state, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        long totalRead = 0;
        long totalEchoed = 0;
        var normalEof = false;
        try {
            while (true) {
                int n;
                try {
                    n = await client.Stream.ReadAsync(buffer.AsMemory(), ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                    log.Line($"STREAM #{id} READ CANCELED (shutdown)");
                    break;
                }
                if (n == 0) {
                    normalEof = !ct.IsCancellationRequested;
                    log.Line($"STREAM #{id} EOF total_read={totalRead}");
                    break;
                }
                Interlocked.Add(ref state.BytesRead, n);
                totalRead += n;
                log.Line($"STREAM #{id} READ n={n} total={totalRead} first=0x{buffer[0]:X2} last=0x{buffer[n - 1]:X2}");

                try {
                    await client.Stream.WriteAsync(buffer.AsMemory(0, n), ct);
                }
                catch (Exception ex) when (ct.IsCancellationRequested && (ex is OperationCanceledException || ex is IOException)) {
                    log.Line($"STREAM #{id} ECHO CANCELED (shutdown): {ex.GetType().Name}");
                    break;
                }
                Interlocked.Add(ref state.BytesEchoed, n);
                totalEchoed += n;
                log.Line($"STREAM #{id} ECHOED n={n} total={totalEchoed}");
            }
        }
        catch (Exception ex) {
            Interlocked.Increment(ref state.Errors);
            log.Line($"STREAM #{id} ERROR: {ex.GetType().FullName}: {ex.Message}");
        }
        finally {
            try {
                await client.DisposeAsync();
                log.Line($"STREAM #{id} CLIENT DISPOSED total_read={totalRead} total_echoed={totalEchoed} eof={normalEof}");
            }
            catch (Exception ex) {
                Interlocked.Increment(ref state.Errors);
                log.Line($"STREAM #{id} DISPOSE ERROR: {ex.GetType().FullName}: {ex.Message}");
            }
            Interlocked.Increment(ref state.Completed);
            state.FirstCompleted.TrySetResult();
        }
    }

    private static async Task<bool> WaitFirstCompletedAsync(EchoState state, TimeSpan timeout)
    {
        try {
            await state.FirstCompleted.Task.WaitAsync(timeout);
            return true;
        }
        catch (TimeoutException) {
            return false;
        }
    }

    private static async Task<(int ExitCode, bool TimedOut)> RunClientAsync(Options options, Log log,
        CancellationToken shutdownToken)
    {
        var script = options.ClientScript ?? throw new InvalidOperationException("no client script configured");
        var psi = new ProcessStartInfo {
            FileName = "python3",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(script) ?? "."
        };
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add(options.PeerAddress.ToString());
        psi.ArgumentList.Add(options.Port.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add(options.PayloadBytes.ToString(CultureInfo.InvariantCulture));
        log.Line($"CLIENT START: python3 -u {script} {options.PeerAddress} {options.Port} {options.PayloadBytes}");

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("failed to start python3");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        var timedOut = false;
        try {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested) {
            timedOut = !shutdownToken.IsCancellationRequested;
            log.Line($"CLIENT TIMEOUT: killing python3 after {options.TimeoutSeconds}s");
            try { process.Kill(entireProcessTree: true); }
            catch (Exception ex) { log.Line($"CLIENT KILL error: {ex.Message}"); }
            try { await process.WaitForExitAsync(CancellationToken.None); }
            catch { /* already gone */ }
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        foreach (var raw in stdout.Split('\n')) {
            var line = raw.TrimEnd('\r');
            if (line.Length > 0) log.Line("CLIENT| " + line);
        }
        foreach (var raw in stderr.Split('\n')) {
            var line = raw.TrimEnd('\r');
            if (line.Length > 0) log.Line("CLIENT-ERR| " + line);
        }
        var exitCode = timedOut ? -1 : process.ExitCode;
        log.Line($"CLIENT EXITED code={exitCode} timedOut={timedOut}");
        return (exitCode, timedOut);
    }

    private static bool IsRoot() => GetEuidNative() == 0;

    private static (int ExitCode, string StdOut, string StdErr) RunIp(Log log, params string[] args)
    {
        var useSudo = !IsRoot();
        var psi = new ProcessStartInfo {
            FileName = useSudo ? "sudo" : "ip",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (useSudo) {
            psi.ArgumentList.Add("-n");
            psi.ArgumentList.Add("ip");
        }
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"failed to start {(useSudo ? "sudo" : "ip")}");
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderrTask = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        var stdout = stdoutTask.GetAwaiter().GetResult().Trim();
        var stderr = stderrTask.GetAwaiter().GetResult().Trim();
        var shown = $"{(useSudo ? "sudo -n ip" : "ip")} {string.Join(" ", args)}";
        var line = $"IP $ {shown} => exit={p.ExitCode}";
        if (stdout.Length > 0) line += $" stdout={Quote(stdout)}";
        if (stderr.Length > 0) line += $" stderr={Quote(stderr)}";
        log.Line(line);
        return (p.ExitCode, stdout, stderr);
    }

    private static string Quote(string text) => "[" + text.Replace("\n", "\n  | ", StringComparison.Ordinal) + "]";

    private static void RequireIp(Log log, params string[] args)
    {
        var result = RunIp(log, args);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"ip {string.Join(" ", args)} failed (exit={result.ExitCode}): {result.StdErr}");
    }

    private static void ConfigureTun(Options options, Log log)
    {
        RequireIp(log, "addr", "add", $"{options.LocalAddress}/{options.PrefixLength}", "dev", options.TunName);
        RequireIp(log, "link", "set", "dev", options.TunName, "mtu", "1500");
        RequireIp(log, "link", "set", "dev", options.TunName, "up");
    }

    private static void DumpTun(string name, string label, Log log)
    {
        log.Line($"--- {label}: ip -d link show dev {name} ---");
        _ = RunIp(log, "-d", "link", "show", "dev", name);
        log.Line($"--- {label}: ip -4 addr show dev {name} ---");
        _ = RunIp(log, "-4", "addr", "show", "dev", name);
        log.Line($"--- {label}: ip route show dev {name} ---");
        _ = RunIp(log, "route", "show", "dev", name);
    }

    private static void PrintUsage(Log log)
    {
        log.Line("usage: TunRealExample [--tun NAME] [--local IP] [--peer IP] [--port PORT] [--client SCRIPT]");
        log.Line("                        [--payload BYTES] [--timeout SECONDS]");
        log.Line("  defaults: --tun tsubasa-m0tun --local 10.253.0.1 --peer 10.253.0.2 --port 29123");
        log.Line("            --payload 65536 --timeout 45; --client is optional (without it the server accepts external clients)");
        log.Line("  the isolated test subnet is fixed to a /30 and the local/peer addresses must be two distinct IPv4 addresses in it");
    }

    private sealed record Options(
        string TunName,
        IPAddress LocalAddress,
        IPAddress PeerAddress,
        int PrefixLength,
        int Port,
        string? ClientScript,
        int PayloadBytes,
        int TimeoutSeconds)
    {
        public static Options Parse(string[] args)
        {
            var tun = "tsubasa-m0tun";
            var local = "10.253.0.1";
            var peer = "10.253.0.2";
            var prefix = 30;
            var port = 29123;
            string? client = null;
            var payload = 65536;
            var timeout = 45;

            for (var i = 0; i < args.Length; i++) {
                var key = args[i];
                string Value() {
                    if (++i >= args.Length) throw new ArgumentException($"missing value after {key}");
                    return args[i];
                }
                switch (key) {
                    case "--tun": tun = Value(); break;
                    case "--local": local = Value(); break;
                    case "--peer": peer = Value(); break;
                    case "--port": port = ParseInt(key, Value()); break;
                    case "--prefix": prefix = ParseInt(key, Value()); break;
                    case "--client": client = Value(); break;
                    case "--payload": payload = ParseInt(key, Value()); break;
                    case "--timeout": timeout = ParseInt(key, Value()); break;
                    default: throw new ArgumentException($"unknown argument: {key}");
                }
            }

            if (!IPAddress.TryParse(local, out var localAddress) || localAddress.AddressFamily != AddressFamily.InterNetwork)
                throw new ArgumentException($"--local is not an IPv4 address: {local}");
            if (!IPAddress.TryParse(peer, out var peerAddress) || peerAddress.AddressFamily != AddressFamily.InterNetwork)
                throw new ArgumentException($"--peer is not an IPv4 address: {peer}");
            if (localAddress.Equals(peerAddress))
                throw new ArgumentException("--local and --peer must differ");
            if (prefix != 30)
                throw new ArgumentException("this example only supports an isolated /30 test subnet (10.253.0.0/30)");
            var localBytes = localAddress.GetAddressBytes();
            var peerBytes = peerAddress.GetAddressBytes();
            for (var i = 0; i < 3; i++)
                if (localBytes[i] != peerBytes[i])
                    throw new ArgumentException("--local and --peer must be in the same /30 subnet");
            if ((localBytes[3] & 0xFC) != (peerBytes[3] & 0xFC))
                throw new ArgumentException("--local and --peer must be in the same /30 subnet");
            if (localBytes[3] % 4 is 0 or 3 || peerBytes[3] % 4 is 0 or 3)
                throw new ArgumentException("--local and --peer must be the two host addresses of the /30 subnet");
            if (port is < 1 or > 65535) throw new ArgumentException("--port must be 1..65535");
            if (payload is < 1 or > 4_000_000) throw new ArgumentException("--payload must be 1..4000000");
            if (timeout is < 1 or > 300) throw new ArgumentException("--timeout must be 1..300 seconds");
            if (client is not null) {
                if (!File.Exists(client)) throw new ArgumentException($"client script does not exist: {client}");
                client = Path.GetFullPath(client);
            }

            return new Options(tun, localAddress, peerAddress, prefix, port, client, payload, timeout);
        }

        private static int ParseInt(string key, string value) =>
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : throw new ArgumentException($"{key} needs an integer, got '{value}'");
    }
}
