using System.Security.Cryptography;
using TsubasaSharp.Crypto;
using TsubasaSharp.Obfs;

namespace TsubasaSharp.Cli;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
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
                    return await ClientRuntime.RunAsync(options.Listen, options.Target!, psk, cts.Token, options.FecRepairs, options.FecGeneration, options.Harq, obfs, options.Reorder, options.AdaptiveFec);
                if (options.Command == "server")
                    return await ServerRuntime.RunAsync(options.Listen, options.Target!, psk, cts.Token, options.FecRepairs, options.FecGeneration, options.Harq, obfs, options.Reorder, options.AdaptiveFec);
                if (options.Command == "socks5")
                    return await StreamRelayRuntime.RunSocks5Async(options.Listen, options.Target!, psk, cts.Token, obfs, options.Control);
                return await StreamRelayRuntime.RunRelayAsync(options.Listen, psk, cts.Token, obfs);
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
}
