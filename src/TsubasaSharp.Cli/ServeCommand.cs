using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Crypto;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Look;
using TsubasaSharp.Obfs;
using TsubasaSharp.Protocol;
using TsubasaSharp.Tun.Runtime;

namespace TsubasaSharp.Cli;

internal sealed record ServeOptions(string ConfigPath, string StateFile, bool WindowsService = false);

/// <summary>
/// Runs the real relay (UDP and/or fake-TCP according to the config transport) from a strict server config.
/// The running state file is written only after
/// the relay has bound its listener, is refreshed every five seconds, and is replaced by stopped on
/// cancellation/fault. Foreground execution is the default; on Windows, --windows-service instead hands
/// the same relay loop to the Service Control Manager via <see cref="WindowsServiceHost"/>.
/// </summary>
internal static class ServeCommand
{
    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        ServeOptions options = Parse(args);
        if (options.WindowsService)
        {
            if (!OperatingSystem.IsWindows())
                throw new CliOperationException("E_WINDOWS_SERVICE_UNSUPPORTED",
                    "serve --windows-service is supported only on Windows.");
            return await WindowsServiceHost.RunAsync(options, cancellationToken).ConfigureAwait(false);
        }
        return await RunRelayAsync(options, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<int> RunRelayAsync(ServeOptions options, CancellationToken cancellationToken, Action? onRunning = null)
    {
        ServerConfigFile config = ServerConfigFile.Load(options.ConfigPath);

        L3VpnGatewayOptions? gatewayOptions = config.Vpn?.ToGatewayOptions();
        // Ordinary proxy streams have their own reliable-stream recovery. Protection settings
        // in the shared profile apply to the Layer 3 datagram rail when the gateway is enabled.
        if (gatewayOptions is null && (config.Profile.FecGeneration != 16 || config.Profile.FecRepairs != 0 ||
            config.Profile.Harq || config.Profile.Reorder))
        {
            throw new CliOperationException("E_SERVE_PROFILE_UNSUPPORTED",
                "server config without a vpn gateway uses plain v2 stream sessions and does not apply FEC, HARQ or reorder. " +
                "Enable the vpn gateway or use fecGeneration=16, fecRepairs=0, harq=false and reorder=false.");
        }
        await using L3VpnUserspaceForwarder? l3Forwarder = gatewayOptions is null || config.Vpn is null
            ? null
            : new L3VpnUserspaceForwarder(new L3VpnUserspaceForwarderOptions
            {
                AllowedNetworks = gatewayOptions.AllowedNetworks,
                MaxPacketBytes = config.Vpn.MaxPacketBytes,
                ClientNetworks = gatewayOptions.ClientNetworks,
                LocalAddresses = gatewayOptions.LocalAddresses,
                DnsUpstream = (config.Vpn.DnsUpstream ?? ServerVpnConfigFile.DefaultDnsUpstream)
                    .Select(static value => IPAddress.Parse(value)).ToArray(),
            });
        await using L3VpnGateway? l3Gateway = gatewayOptions is null
            ? null
            : new L3VpnGateway(gatewayOptions, l3Forwarder);
        // The public gateway uses the shared relay rail: control messages stay on the reserved
        // TSMS/1 stream and every whole raw-IP packet is carried as a protected datagram.
        // Zero fixed repairs select continuous adaptive FEC/HARQ; explicit repairs are fixed.
        var l3RailOptions = l3Gateway is null ? null : new TunnelDatagramRailOptions
        {
            FecGeneration = config.Profile.FecGeneration,
            FecRepairs = config.Profile.FecRepairs,
            Harq = config.Profile.Harq,
            Reorder = config.Profile.Reorder ? ReorderConfig.Default : null,
            ContinuousAdaptive = config.Profile.FecRepairs == 0 && !config.Profile.Harq,
        };
        l3RailOptions?.Validate();
        RelayL3DatagramSessionHandler? l3DatagramHandler = l3Gateway is null
            ? null
            : (control, packets, ct) => l3Gateway.RunSessionAsync(control, packets, ct);

        byte[] psk = PasswordKeyDerivation.DerivePsk(config.Profile.Password);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            using ObfsCodec? obfs = config.Profile.ObfsPrefix switch
            {
                ObfsPrefix.Tls => new ObfsCodec(psk, ObfsPrefixStyle.TlsRecord),
                ObfsPrefix.Random => new ObfsCodec(psk, ObfsPrefixStyle.Random),
                _ => null,
            };

            LookFirstFlightShape? lookShape = null;
            if (config.LookShapePath is not null)
            {
                string shapeJson;
                try
                {
                    shapeJson = File.ReadAllText(config.LookShapePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    throw new CliOperationException("E_SERVER_CONFIG_INVALID", $"lookShapePath could not be read: {ex.Message}");
                }
                try
                {
                    lookShape = LookShapeCatalog.LoadJson(shapeJson).Samples[0];
                }
                catch (Exception ex) when (ex is LookFormatException or LookCalibrationException)
                {
                    throw new CliOperationException("E_SERVER_CONFIG_INVALID", "lookShapePath is not a valid schemaVersion 1 QUIC look calibration: " + ex.Message);
                }
            }

            Task<int> relay;
            try
            {
                relay = StreamRelayRuntime.RunRelayAsync(config.ListenEndpoint, psk, linked.Token, obfs, config.Transport, config.PostQuantum, config.LookSite, lookShape, l3Gateway, l3DatagramHandler: l3DatagramHandler, l3DatagramRailOptions: l3RailOptions);
            }
            catch (Exception ex)
            {
                throw ListenFailure(config, ex);
            }

            if (relay.IsFaulted)
            {
                try { await relay.ConfigureAwait(false); }
                catch (Exception ex) { throw ListenFailure(config, ex); }
            }

            // Cancellation may arrive before the first state write, or the listener may have stopped
            // synchronously. In either case never publish "running" after the relay has finished.
            if (relay.IsCompleted || linked.IsCancellationRequested)
            {
                int earlyExit;
                try { earlyExit = await relay.ConfigureAwait(false); }
                catch (Exception ex) { throw ListenFailure(config, ex); }
                linked.Cancel();
                ServiceStateFile.WriteStopped(options.StateFile, config.ListenText);
                return earlyExit;
            }

            try
            {
                ServiceStateFile.WriteRunning(options.StateFile, config.ListenText);
            }
            catch (CliOperationException ex)
            {
                linked.Cancel();
                await DrainAsync(relay).ConfigureAwait(false);
                throw new CliOperationException(ex.Code,
                    $"relay listener was stopped because the service state could not be written: {ex.Message}");
            }

            CliLog.Info("serve", $"running listen={config.ListenText} state={options.StateFile}");
            onRunning?.Invoke();

            Exception? heartbeatFailure = null;
            Task heartbeat = RunHeartbeatAsync(options.StateFile, config.ListenText, linked.Token,
                ex => { heartbeatFailure = ex; linked.Cancel(); });

            int relayExit = 0;
            Exception? relayFailure = null;
            try
            {
                relayExit = await relay.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                relayFailure = ex;
            }

            linked.Cancel();
            await heartbeat.ConfigureAwait(false);

            CliOperationException? stoppedWriteFailure = null;
            try
            {
                ServiceStateFile.WriteStopped(options.StateFile, config.ListenText);
            }
            catch (CliOperationException ex)
            {
                stoppedWriteFailure = ex;
            }

            if (heartbeatFailure is not null)
            {
                string suffix = stoppedWriteFailure is null ? string.Empty : " The stopped state also could not be written.";
                throw new CliOperationException("E_STATE_WRITE_FAILED",
                    "relay stopped because the service state heartbeat failed." + suffix);
            }
            if (relayFailure is not null)
            {
                string suffix = stoppedWriteFailure is null ? string.Empty : " The stopped state also could not be written.";
                throw new CliOperationException("E_SERVE_RUNTIME_FAILED",
                    $"relay stopped with an error ({relayFailure.GetType().Name})." + suffix);
            }
            if (stoppedWriteFailure is not null) throw stoppedWriteFailure;
            return relayExit;
        }
        finally
        {
            linked.Cancel();
            CryptographicOperations.ZeroMemory(psk);
        }
    }

    public static ServeOptions Parse(string[] args)
    {
        string? configPath = null;
        string? stateFile = null;
        bool windowsService = false;
        for (int i = 0; i < args.Length; i++)
        {
            string raw = args[i];
            int equals = raw.IndexOf('=');
            string option = equals >= 0 ? raw[..equals] : raw;
            string? inline = equals >= 0 ? raw[(equals + 1)..] : null;
            string TakeValue()
            {
                if (inline is not null) return inline;
                if (i + 1 >= args.Length) throw new CommandLineException($"option {option} requires a value");
                return args[++i];
            }

            switch (option)
            {
                case "--config":
                    if (configPath is not null) throw new CommandLineException("--config may be specified only once");
                    configPath = FullPath(TakeValue(), "--config");
                    break;
                case "--state-file":
                    if (stateFile is not null) throw new CommandLineException("--state-file may be specified only once");
                    stateFile = FullPath(TakeValue(), "--state-file");
                    break;
                case "--windows-service":
                    if (inline is not null) throw new CommandLineException("--windows-service takes no value");
                    if (windowsService) throw new CommandLineException("--windows-service may be specified only once");
                    windowsService = true;
                    break;
                default:
                    throw new CommandLineException(option.StartsWith('-', StringComparison.Ordinal)
                        ? "unknown option for serve"
                        : "unexpected argument for serve");
            }
        }

        if (configPath is null) throw new CommandLineException("missing required option --config PATH");
        return new ServeOptions(configPath, stateFile ?? Path.GetFullPath(StatusCommand.DefaultStateFilePath()), windowsService);
    }

    public static void WriteHelp(TextWriter writer)
    {
        writer.WriteLine("Usage: tsubasa-sharp serve --config PATH [--state-file PATH] [--windows-service]");
        writer.WriteLine("");
        writer.WriteLine("Loads a strict v1 server configuration (schema tsubasa-sharp.server.config), derives the PSK with Argon2id,");
        writer.WriteLine("configures optional OBFS, and runs the relay until Ctrl+C on the console. The console command needs no GUI or");
        writer.WriteLine("administrator privileges. --windows-service runs the same relay under the Windows Service Control Manager instead");
        writer.WriteLine("of a console; it must be launched by the SCM and is installed by the Windows server installer.");
        writer.WriteLine("");
        writer.WriteLine("Deterministic config mode is 'relay'. The fields are schema, version, mode, transport (optional; absent means auto),");
        writer.WriteLine("listen{host,port}, advertise{host,port}, name, password, fecGeneration, fecRepairs, harq, reorder,");
        writer.WriteLine("obfsPrefix (off|tls|random), and optional vpn, postQuantum (off|auto|require; absent means auto), lookSite (HOST:PORT),") ;
        writer.WriteLine("and lookShapePath (schemaVersion 1 look calibration JSON file). Unknown, duplicate, missing, or out-of-range fields are rejected without echoing config contents.");
        writer.WriteLine("postQuantum controls the relay's post-quantum key-exchange requirement, as with relay --pq.");
        writer.WriteLine("lookSite enables the QUIC look handshake on the UDP listener: non-look datagrams are carried to that real HTTP/3 site.");
        writer.WriteLine("It requires obfsPrefix 'off' and transport udp or auto (auto stays UDP when look is enabled); lookShapePath requires lookSite.");
        writer.WriteLine("transport udp listens on UDP only. transport fake-tcp listens on raw-TCP fake-TCP only. Linux x64/arm64 needs raw sockets plus");
        writer.WriteLine("RST-suppression privileges (root or CAP_NET_RAW/CAP_NET_ADMIN with iptables/nftables). Windows x64 needs an Administrator process with");
        writer.WriteLine("WinDivert.dll and WinDivert64.sys beside the executable. Other platforms, including Windows arm64, fail clearly (E_TRANSPORT_UNSUPPORTED).");
        writer.WriteLine("transport auto (default) listens on UDP and also on fake-TCP on the same port when runtime probing succeeds; otherwise it");
        writer.WriteLine("stays on UDP and logs why fake-TCP is unavailable. Both carriers share the same authenticated sessions, TSMS/1 streams and");
        writer.WriteLine("authenticated UDP datagram extension, optional OBFS, and service state file.");
        writer.WriteLine("Relay mode serves TSMS/1 streams and the authenticated UDP datagram extension; it does not apply outer FEC, HARQ or reorder,");
        writer.WriteLine("so fecGeneration=16/fecRepairs=0/harq=false/reorder=false is required and other values are rejected (E_SERVE_PROFILE_UNSUPPORTED).");
        writer.WriteLine("The service reports START_PENDING during initialization and RUNNING only after running state is published, accepts");
        writer.WriteLine("stop and shutdown, cancels the relay, writes stopped state, and reports STOPPED with a service-specific exit code");
        writer.WriteLine("on failure. It writes a diagnostic log named serve.log next to the state file.");
        writer.WriteLine("");
        writer.WriteLine("Service state uses schema tsubasa-sharp.service-state v1 and the same fields read by 'tsubasa-sharp status'.");
        writer.WriteLine("Running state is written only after the listener is bound, refreshed every 5 seconds, and replaced by stopped on Ctrl+C");
        writer.WriteLine("or service stop. Running state includes pid, processStartTimeUtc and listen, with health=unknown. A state-file write");
        writer.WriteLine("failure stops the relay and is reported as an error; it never reports running after a failed write. Default state path:");
        writer.WriteLine("platform default for status. This command does not install/start a system service, probe lookSite, or manage TUN.");
        writer.WriteLine("No password or share URI is logged. Exit codes: 0 normal shutdown, 1 config/listen/state/runtime failure, 2 usage error.");
    }

    private static async Task RunHeartbeatAsync(string stateFile, string listen, CancellationToken cancellationToken, Action<Exception> onFailure)
    {
        try
        {
            using var timer = new PeriodicTimer(ServiceStateFile.HeartbeatInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                ServiceStateFile.WriteRunning(stateFile, listen);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            onFailure(ex);
        }
    }

    private static async Task DrainAsync(Task relay)
    {
        try { await relay.ConfigureAwait(false); }
        catch (Exception) { }
    }

    private static CliOperationException ListenFailure(ServerConfigFile config, Exception exception) =>
        exception is CliOperationException operation ? operation :
        new("E_SERVE_LISTEN_FAILED", $"could not bind relay listener {config.ListenText} ({config.Transport}): {exception.GetType().Name}: {exception.Message}");

    private static string FullPath(string value, string option)
    {
        if (value.Length == 0) throw new CommandLineException($"{option} requires a non-empty path");
        try
        {
            return Path.GetFullPath(value);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new CommandLineException($"{option}: path is not valid");
        }
    }
}
