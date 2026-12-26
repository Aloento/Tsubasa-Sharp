using System.Security.Cryptography;
using System.Text;
using TsubasaSharp.Crypto;
using TsubasaSharp.Obfs;

namespace TsubasaSharp.Cli;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        ConfigureConsoleText();
        try
        {
            if (args.Length == 0)
            {
                CommandLine.WriteGeneral(Console.Error);
                return 2;
            }
            if (CommandLine.IsHelp(args[0]))
            {
                CommandLine.WriteGeneral(Console.Out);
                return 0;
            }
            if (args[0] is "version" or "--version")
            {
                if (CommandLine.HasHelpFlag(args.AsSpan(1)))
                {
                    CliVersionCommand.WriteHelp(Console.Out);
                    return 0;
                }
                try
                {
                    return CliVersionCommand.Run(args.AsSpan(1), Console.Out);
                }
                catch (CommandLineException ex)
                {
                    return WriteOperationalUsageError("version", ex);
                }
            }
            if (args[0] == "doctor")
            {
                if (CommandLine.HasHelpFlag(args.AsSpan(1)))
                {
                    DoctorCommand.WriteHelp(Console.Out);
                    return 0;
                }
                try
                {
                    return DoctorCommand.Run(args.AsSpan(1), Console.Out);
                }
                catch (CommandLineException ex)
                {
                    return WriteOperationalUsageError("doctor", ex);
                }
            }
            if (args[0] == "status")
            {
                if (CommandLine.HasHelpFlag(args.AsSpan(1)))
                {
                    StatusCommand.WriteHelp(Console.Out);
                    return 0;
                }
                try
                {
                    return StatusCommand.Run(args.AsSpan(1), Console.Out);
                }
                catch (CommandLineException ex)
                {
                    return WriteOperationalUsageError("status", ex);
                }
            }
            if (args[0] == "profile")
            {
                if (CommandLine.HasHelpFlag(args.AsSpan(1)))
                {
                    ProfileCommand.WriteHelp(Console.Out);
                    return 0;
                }
                using var profileCts = new CancellationTokenSource();
                ConsoleCancelEventHandler profileHandler = (_, e) =>
                {
                    e.Cancel = true;
                    profileCts.Cancel();
                };
                Console.CancelKeyPress += profileHandler;
                try
                {
                    return await ProfileCommand.RunAsync(args[1..], Console.Out, Console.Error, profileCts.Token);
                }
                catch (CommandLineException ex)
                {
                    return WriteOperationalUsageError("profile", ex);
                }
                finally
                {
                    Console.CancelKeyPress -= profileHandler;
                }
            }
            if (args[0] == "setup")
            {
                if (CommandLine.HasHelpFlag(args.AsSpan(1)))
                {
                    SetupCommand.WriteHelp(Console.Out);
                    return 0;
                }
                try
                {
                    return SetupCommand.Run(args.AsSpan(1), Console.Out);
                }
                catch (CommandLineException ex)
                {
                    return WriteOperationalUsageError("setup", ex);
                }
                catch (CliOperationException ex)
                {
                    return WriteSetupFailure(args.AsSpan(1), ex);
                }
            }
            if (args[0] == "serve")
            {
                if (CommandLine.HasHelpFlag(args.AsSpan(1)))
                {
                    ServeCommand.WriteHelp(Console.Out);
                    return 0;
                }
                using var serveCts = new CancellationTokenSource();
                ConsoleCancelEventHandler serveHandler = (_, e) =>
                {
                    e.Cancel = true;
                    serveCts.Cancel();
                };
                Console.CancelKeyPress += serveHandler;
                try
                {
                    return await ServeCommand.RunAsync(args[1..], serveCts.Token);
                }
                catch (CommandLineException ex)
                {
                    return WriteOperationalUsageError("serve", ex);
                }
                catch (CliOperationException ex)
                {
                    return WriteOperationFailure(ex);
                }
                finally
                {
                    Console.CancelKeyPress -= serveHandler;
                }
            }
            if (args[0] == "tun")
            {
                if (CommandLine.HasHelpFlag(args.AsSpan(1)))
                {
                    TunCommand.WriteHelp(Console.Out);
                    return 0;
                }
                using var tunCts = new CancellationTokenSource();
                ConsoleCancelEventHandler tunHandler = (_, e) =>
                {
                    e.Cancel = true;
                    tunCts.Cancel();
                };
                Console.CancelKeyPress += tunHandler;
                try
                {
                    return await TunCommand.RunAsync(args[1..], Console.Out, Console.Error, tunCts.Token);
                }
                catch (CommandLineException ex)
                {
                    return WriteOperationalUsageError("tun", ex);
                }
                catch (CliOperationException ex)
                {
                    return WriteOperationFailure(ex);
                }
                finally
                {
                    Console.CancelKeyPress -= tunHandler;
                }
            }
            if (args[0] == "share")
            {
                if (CommandLine.HasHelpFlag(args.AsSpan(1)))
                {
                    ShareCommand.WriteHelp(Console.Out);
                    return 0;
                }
                try
                {
                    if (args.Length > 1 && args[1] == "qr")
                        return ShareQrCommand.Run(args.AsSpan(2), Console.Out, Console.Error);
                    return ShareCommand.Run(args.AsSpan(1), Console.Out, Console.Error);
                }
                catch (CommandLineException ex)
                {
                    return WriteOperationalUsageError("share", ex);
                }
            }
            if (args[0] is "upgrade" or "rollback" or "rollout")
            {
                if (CommandLine.HasHelpFlag(args.AsSpan(1)))
                {
                    RolloutCommand.WriteHelp(Console.Out);
                    return 0;
                }
                string[] rolloutArgs = args[0] == "rollout" ? args[1..] : args;
                using var rolloutCts = new CancellationTokenSource();
                ConsoleCancelEventHandler rolloutHandler = (_, e) =>
                {
                    e.Cancel = true;
                    rolloutCts.Cancel();
                };
                Console.CancelKeyPress += rolloutHandler;
                try
                {
                    return await RolloutCommand.RunAsync(rolloutArgs, Console.Out, Console.Error, cancellationToken: rolloutCts.Token);
                }
                finally
                {
                    Console.CancelKeyPress -= rolloutHandler;
                }
            }
            if (args[0] == "update")
            {
                using var updateCts = new CancellationTokenSource();
                ConsoleCancelEventHandler updateHandler = (_, e) =>
                {
                    e.Cancel = true;
                    updateCts.Cancel();
                };
                Console.CancelKeyPress += updateHandler;
                try
                {
                    return await UpdateCommand.RunAsync(args[1..], Console.Out, Console.Error, updateCts.Token);
                }
                finally
                {
                    Console.CancelKeyPress -= updateHandler;
                }
            }
            if (args[0] == "system-proxy")
            {
                if (CommandLine.HasHelpFlag(args.AsSpan(1)))
                {
                    SystemProxyCommand.WriteHelp(Console.Out);
                    return 0;
                }
                using var systemProxyCts = new CancellationTokenSource();
                ConsoleCancelEventHandler systemProxyHandler = (_, e) =>
                {
                    e.Cancel = true;
                    systemProxyCts.Cancel();
                };
                Console.CancelKeyPress += systemProxyHandler;
                try
                {
                    return await SystemProxyCommand.RunAsync(args[1..], Console.Out, Console.Error, systemProxyCts.Token);
                }
                finally
                {
                    Console.CancelKeyPress -= systemProxyHandler;
                }
            }
            if (args[0] == "client")
            {
                if (CommandLine.HasHelpFlag(args.AsSpan(1)))
                {
                    CommandLine.WriteClient(Console.Out);
                    return 0;
                }
            }
            else if (args[0] == "server")
            {
                if (CommandLine.HasHelpFlag(args.AsSpan(1)))
                {
                    CommandLine.WriteServer(Console.Out);
                    return 0;
                }
            }
            else if (args[0] == "relay")
            {
                if (CommandLine.HasHelpFlag(args.AsSpan(1)))
                {
                    CommandLine.WriteRelay(Console.Out);
                    return 0;
                }
            }
            else if (args[0] == "socks5")
            {
                if (CommandLine.HasHelpFlag(args.AsSpan(1)))
                {
                    CommandLine.WriteSocks5(Console.Out);
                    return 0;
                }
            }
            else if (args[0] == "http")
            {
                if (CommandLine.HasHelpFlag(args.AsSpan(1)))
                {
                    CommandLine.WriteHttp(Console.Out);
                    return 0;
                }
            }
            else
            {
                Console.Error.WriteLine($"tsubasa-sharp: unknown command '{args[0]}'");
                CommandLine.WriteGeneral(Console.Error);
                return 2;
            }

            RunOptions options;
            try
            {
                options = CommandLine.Parse(args);
            }
            catch (CommandLineException ex)
            {
                Console.Error.WriteLine($"tsubasa-sharp: {ex.Message}");
                CommandLine.WriteGeneral(Console.Error);
                return 2;
            }

            if (options.ProfileWarning is { } profileWarning)
                Console.Error.WriteLine($"tsubasa-sharp: warning: {profileWarning}");

            using var cts = new CancellationTokenSource();
            ConsoleCancelEventHandler handler = (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };
            Console.CancelKeyPress += handler;
            CliLog.Info(options.Command, "deriving password key (Argon2id)...");
            byte[] psk = PasswordKeyDerivation.DerivePsk(options.Password);
            try
            {
                using ObfsCodec? obfs = options.Obfs is { } obfsStyle ? new ObfsCodec(psk, obfsStyle) : null;
                if (options.Command == "client")
                    return await ClientRuntime.RunAsync(options.Listen, options.Target!, psk, cts.Token, options.FecRepairs, options.FecGeneration, options.Harq, obfs, options.Reorder, options.AdaptiveFec, options.PostQuantum, options.Paths, options.Carry);
                if (options.Command == "server")
                    return await ServerRuntime.RunAsync(options.Listen, options.Target!, psk, cts.Token, options.FecRepairs, options.FecGeneration, options.Harq, obfs, options.Reorder, options.AdaptiveFec, options.PostQuantum);
                if (options.Command is "socks5" or "http")
                    return await StreamRelayRuntime.RunSocks5Async(options.Listen, options.Target!, psk, cts.Token, obfs: obfs, control: options.Control, carrier: options.Carrier, systemProxy: options.SystemProxy, systemProxyDataDirectory: options.SystemProxyDataDirectory, useUpstreamStreams: options.UpstreamStreams, postQuantum: options.PostQuantum, lookName: options.LookName, protocol: options.Protocol, commandName: options.Command, proxyUsername: options.ProxyUsername, proxyPassphrase: options.ProxyPassphrase, cap312: options.Cap312);
                return await StreamRelayRuntime.RunRelayAsync(options.Listen, psk, cts.Token, obfs, options.Carrier, options.PostQuantum, options.LookSite, options.LookShape, cap312: options.Cap312);
            }
            catch (CliOperationException ex)
            {
                return WriteOperationFailure(ex);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(psk);
                Console.CancelKeyPress -= handler;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"tsubasa-sharp: fatal: {ex.Message}");
            if (Environment.GetEnvironmentVariable("TSUBASA_DEBUG") == "1") Console.Error.WriteLine(ex);
            return 1;
        }
    }

    // QR output uses Unicode half-block glyphs. Windows services and redirected
    // stdout can start with a legacy code page, so select UTF-8 before writing.
    private static void ConfigureConsoleText()
    {
        try
        {
            Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }
        catch (IOException)
        {
            // No usable standard output handle (for example a detached service).
        }
    }

    private static int WriteOperationalUsageError(string command, CommandLineException ex)
    {
        Console.Error.WriteLine($"tsubasa-sharp: {ex.Message}");
        Console.Error.WriteLine($"Try 'tsubasa-sharp {command} --help'.");
        return 2;
    }

    private static int WriteOperationFailure(CliOperationException ex)
    {
        Console.Error.WriteLine($"tsubasa-sharp: {ex.Code}: {ex.Message}");
        return 1;
    }

    private static int WriteSetupFailure(ReadOnlySpan<string> args, CliOperationException ex)
    {
        bool json = false;
        foreach (string arg in args)
            if (arg == "--json") json = true;
        if (!json) return WriteOperationFailure(ex);

        Console.Out.WriteLine(CliJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("schema", SetupCommand.ErrorSchema);
            writer.WriteNumber("v", SetupCommand.SchemaVersion);
            writer.WriteBoolean("ok", false);
            writer.WriteBoolean("started", false);
            writer.WriteString("code", ex.Code);
            writer.WriteString("message", ex.Message);
            writer.WriteEndObject();
        }));
        return 1;
    }
}
