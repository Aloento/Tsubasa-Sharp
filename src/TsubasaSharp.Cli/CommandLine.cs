using System.Globalization;
using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Obfs;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Cli;

internal sealed class CommandLineException : Exception
{
    public CommandLineException(string message) : base(message) { }
}

internal sealed record RunOptions(string Command, IPEndPoint Listen, IPEndPoint? Target, string Password, int FecRepairs = 0, int FecGeneration = 16, bool Harq = false, ObfsPrefixStyle? Obfs = null, ReorderConfig? Reorder = null, bool AdaptiveFec = false);

internal static class CommandLine
{
    public static bool IsHelp(string arg) => arg is "-h" or "--help" or "help" or "/?";

    public static bool HasHelpFlag(ReadOnlySpan<string> args)
    {
        foreach (string arg in args)
            if (IsHelp(arg)) return true;
        return false;
    }

    public static void WriteGeneral(TextWriter writer)
    {
        writer.WriteLine("tsubasa-sharp - Tsubasa v2 plain-UDP tunnel (M1 baseline, capabilities=0)");
        writer.WriteLine("Usage:");
        writer.WriteLine("  tsubasa-sharp client --listen HOST:PORT --server HOST:PORT --password PW [--fec[=N] | --fec-repairs N] [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]]");
        writer.WriteLine("  tsubasa-sharp server --listen HOST:PORT --upstream HOST:PORT --password PW [--fec[=N] | --fec-repairs N] [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]]");
        writer.WriteLine("  tsubasa-sharp relay --listen HOST:PORT --password PW");
        writer.WriteLine("  tsubasa-sharp socks5 --listen HOST:PORT --server HOST:PORT --password PW");
        writer.WriteLine("");
        writer.WriteLine("Relay/socks5 are the M3 first-slice local proxy experiment: relay terminates a");
        writer.WriteLine("v2 UDP session with capabilities=0x8 and accepts the provisional TSMS/1 stream");
        writer.WriteLine("multiplexer carried in STREAM (0x0f) frames; socks5 exposes a local no-auth");
        writer.WriteLine("CONNECT proxy and relays through that session. Target host names are resolved by");
        writer.WriteLine("the relay, never by the socks5 client. This is not upstream streams wire compatibility.");
        writer.WriteLine("");
        writer.WriteLine("The client binds a local UDP app socket and forwards each app peer datagram");
        writer.WriteLine("through the tunnel to the Tsubasa server; the server forwards decrypted");
        writer.WriteLine("datagrams to --upstream UDP and tunnels replies back.");
        writer.WriteLine("");
        writer.WriteLine("Options:");
        writer.WriteLine("  --listen HOST:PORT     Local UDP address to bind (both commands).");
        writer.WriteLine("  --server HOST:PORT     Server UDP address (client only).");
        writer.WriteLine("  --upstream HOST:PORT   Target UDP address for decrypted datagrams (server only).");
        writer.WriteLine("  --password PW          Password; if omitted, TSUBASA_PASSWORD is used.");
        writer.WriteLine("  --basic                Disable the adaptive loss-probe default; use fixed plain DATA/FRAG (no FEC).");
        writer.WriteLine("  --fec[=N]              Explicit fixed outer FEC with N repairs per generation (default N=1).");
        writer.WriteLine("  --fec-repairs N        Repairs per generation, 0..256; 0 disables FEC and adaptive probing.");
        writer.WriteLine("  --fec-gen N            FEC sources per generation, 1..256 (default 16).");
        writer.WriteLine("  --harq                 With FEC, answer NACKs with fresh repairs and request missing symbols (default off).");
        writer.WriteLine("  --reorder[=DEPTH|Nms]  Enable receive reorder on the inner DATA/FRAG sequence (default off). DEPTH sets the ring depth; an Nms value sets the hold timer.");
        writer.WriteLine("  --reorder-depth N      Enable reorder and set ring depth, 1..1048576 (rounded up to a power of two, minimum 8; default 256).");
        writer.WriteLine("  --reorder-hold MS      Enable reorder and set the hold timer in milliseconds, 1..60000 (default 40; a trailing 'ms' is accepted).");
        writer.WriteLine("  --reorder-late MS      Enable reorder and set the late-accept window in milliseconds, 0..600000 (default 1000; 0 drops late data).");
        writer.WriteLine("  --obfs                 Enable upstream-compatible PSK outer obfuscation on every wire datagram (all commands).");
        writer.WriteLine("  --obfs-prefix STYLE    With --obfs: none/random (default, random 5-byte prefix) or tls (17 03 03 + length).");
        writer.WriteLine("  -h, --help             Show help; also works after client/server.");
        writer.WriteLine("");
        writer.WriteLine("Readiness and errors go to stderr. Stop with Ctrl+C.");
        writer.WriteLine("By default capabilities are 0 and client/server use adaptive loss protection:");
        writer.WriteLine("small encrypted PROBEREQ/PROBE probes run periodically; if fewer than 80% of a");
        writer.WriteLine("round's replies return, that sender enables outer FEC (gen=16, repairs=8) + HARQ.");
        writer.WriteLine("Lossless paths stay on basic DATA/FRAG. --basic disables probing for a fixed basic");
        writer.WriteLine("tunnel. --fec keeps capabilities at 0 and wraps DATA/FRAG in upstream-compatible outer");
        writer.WriteLine("FECDATA/FECREPAIR frames, flushing a partial generation every 20 ms. --harq adds");
        writer.WriteLine("a NACK-driven repair loop and retains recent sealed generations for it; it");
        writer.WriteLine("requires FEC and keeps capabilities at 0. Without --harq the baseline FEC");
        writer.WriteLine("frames are unchanged. --reorder opts into receive-side reordering of the inner");
        writer.WriteLine("DATA/FRAG sequence after fragment reassembly and outer FEC recovery, with a");
        writer.WriteLine("hold timer and bounded late-accept window. Without it the baseline immediate-");
        writer.WriteLine("delivery path is unchanged. PROBEREQ/PROBE are used only for adaptive loss detection; this slice has no PQ or carries.");
    }

    public static void WriteClient(TextWriter writer)
    {
        writer.WriteLine("Usage: tsubasa-sharp client --listen HOST:PORT --server HOST:PORT [--password PW] [--fec[=N] | --fec-repairs N] [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]]");
        writer.WriteLine("");
        writer.WriteLine("Binds --listen for local UDP app datagrams. Each app peer gets one UDP tunnel");
        writer.WriteLine("session to --server, established with fresh handshake inits on retry");
        writer.WriteLine("(250 ms doubling to 5 s). Replies are sent back to the originating app address.");
        writer.WriteLine("With --fec / --fec-repairs N, DATA/FRAG sources are wrapped in outer FECDATA");
        writer.WriteLine("frames and repaired with FECREPAIR frames every --fec-gen sources or 20 ms.");
        writer.WriteLine("With --harq (requires FEC), missing sources trigger authenticated NACKs and recently sealed generations are retained to answer peer NACKs with fresh repairs.");
        writer.WriteLine("With --reorder, decrypted DATA/FRAG inner sequence numbers (never the wire frame counter) are reordered after FRAG reassembly and outer FEC recovery; hold gaps expire after --reorder-hold and late data is accepted for --reorder-late.");
        writer.WriteLine("If --password is omitted, the TSUBASA_PASSWORD environment variable is used.");
        writer.WriteLine("With --obfs, every wire datagram is AES-256-CTR wrapped with a 17-byte outer header.");
    }

    public static void WriteServer(TextWriter writer)
    {
        writer.WriteLine("Usage: tsubasa-sharp server --listen HOST:PORT --upstream HOST:PORT [--password PW] [--fec[=N] | --fec-repairs N] [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]]");
        writer.WriteLine("");
        writer.WriteLine("Listens for v2 plain-UDP handshakes and encrypted data sessions on --listen.");
        writer.WriteLine("Each session gets a UDP socket connected to --upstream; decrypted DATA/FRAG");
        writer.WriteLine("datagrams go to that socket and replies are sealed back to the client.");
        writer.WriteLine("With --fec / --fec-repairs N, DATA/FRAG sources are wrapped in outer FECDATA");
        writer.WriteLine("frames and repaired with FECREPAIR frames every --fec-gen sources or 20 ms.");
        writer.WriteLine("With --harq (requires FEC), missing sources trigger authenticated NACKs and recently sealed generations are retained to answer peer NACKs with fresh repairs.");
        writer.WriteLine("With --reorder, decrypted DATA/FRAG inner sequence numbers (never the wire frame counter) are reordered after FRAG reassembly and outer FEC recovery; hold gaps expire after --reorder-hold and late data is accepted for --reorder-late.");
        writer.WriteLine("If --password is omitted, the TSUBASA_PASSWORD environment variable is used.");
        writer.WriteLine("With --obfs, every wire datagram is AES-256-CTR wrapped with a 17-byte outer header.");
    }

    public static void WriteRelay(TextWriter writer)
    {
        writer.WriteLine("Usage: tsubasa-sharp relay --listen HOST:PORT [--password PW]");
        writer.WriteLine("");
        writer.WriteLine("Binds --listen UDP. Terminates v2 sessions (password PSK, capabilities=0x8 stream only),");
        writer.WriteLine("decodes provisional TSMS/1 STREAM frames, and opens each accepted stream as a TCP connection");
        writer.WriteLine("to its target. Domain names are resolved on this relay. No outer FEC, reorder, or PQ.");
        writer.WriteLine("With --obfs, the relay speaks only to obfuscated clients.");
    }

    public static void WriteSocks5(TextWriter writer)
    {
        writer.WriteLine("Usage: tsubasa-sharp socks5 --listen HOST:PORT --server HOST:PORT [--password PW]");
        writer.WriteLine("");
        writer.WriteLine("Binds --listen TCP as a no-auth SOCKS5 CONNECT proxy. Streams are multiplexed with");
        writer.WriteLine("provisional TSMS/1 over a v2 UDP session (capabilities=0x8) to a relay command.");
        writer.WriteLine("Supports IPv4, IPv6 and domain CONNECT targets; BIND and UDP ASSOCIATE are refused.");
        writer.WriteLine("With --obfs, the UDP link to the relay is wrapped in the PSK obfuscation layer.");
    }

    public static RunOptions Parse(string[] args)
    {
        string command = args[0];
        bool isClient = command == "client";
        bool isTunnel = isClient || command == "server";
        bool needsTarget = isClient || command == "server" || command == "socks5";
        string? listen = null;
        string? target = null;
        string? password = null;
        int fecRepairs = 0;
        int fecGeneration = 16;
        bool harq = false;
        bool basic = false;
        bool fecSpecified = false;
        bool reorderEnabled = false;
        int reorderDepth = ReorderConfig.Default.Depth;
        int reorderHoldMs = (int)ReorderConfig.Default.Hold.TotalMilliseconds;
        int reorderLateMs = (int)ReorderConfig.Default.AcceptLate.TotalMilliseconds;
        bool obfsEnabled = false;
        bool prefixSpecified = false;
        ObfsPrefixStyle obfsPrefix = ObfsPrefixStyle.Random;

        static int ParseInteger(string text, string option, int min, int max)
        {
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value < min || value > max)
                throw new CommandLineException($"{option}: expected an integer in {min}..{max}, got '{text}'");
            return value;
        }

        static int ParseMilliseconds(string text, string option, int min, int max)
        {
            string digits = text.EndsWith("ms", StringComparison.OrdinalIgnoreCase) ? text[..^2] : text;
            return ParseInteger(digits, option, min, max);
        }

        for (int i = 1; i < args.Length; i++)
        {
            string raw = args[i];
            int equals = raw.IndexOf('=');
            string name = equals >= 0 ? raw[..equals] : raw;
            string? inline = equals >= 0 ? raw[(equals + 1)..] : null;
            string TakeValue()
            {
                if (inline != null) return inline;
                if (i + 1 >= args.Length) throw new CommandLineException($"option {name} requires a value");
                return args[++i];
            }

            switch (name)
            {
                case "--listen":
                    listen = TakeValue();
                    break;
                case "--server" when isClient || command == "socks5":
                    target = TakeValue();
                    break;
                case "--upstream" when command == "server":
                    target = TakeValue();
                    break;
                case "--password":
                    password = TakeValue();
                    break;
                case "--basic" when isTunnel:
                    if (inline != null) throw new CommandLineException("--basic takes no value");
                    basic = true;
                    break;
                case "--fec" when isTunnel:
                    fecSpecified = true;
                    fecRepairs = inline == null ? 1 : ParseInteger(inline, "--fec", 1, 256);
                    break;
                case "--fec-repairs" when isTunnel:
                    fecSpecified = true;
                    fecRepairs = ParseInteger(TakeValue(), "--fec-repairs", 0, 256);
                    break;
                case "--fec-gen" when isTunnel:
                    fecSpecified = true;
                    fecGeneration = ParseInteger(TakeValue(), "--fec-gen", 1, 256);
                    break;
                case "--harq" when isTunnel:
                    if (inline != null) throw new CommandLineException("--harq takes no value");
                    fecSpecified = true;
                    harq = true;
                    break;
                case "--reorder" when isTunnel:
                    reorderEnabled = true;
                    if (inline != null)
                    {
                        if (inline.EndsWith("ms", StringComparison.OrdinalIgnoreCase))
                            reorderHoldMs = ParseMilliseconds(inline, "--reorder", 1, 60000);
                        else
                            reorderDepth = ParseInteger(inline, "--reorder", 1, ReorderBuffer.MaximumCapacity);
                    }
                    break;
                case "--reorder-depth" when isTunnel:
                    reorderEnabled = true;
                    reorderDepth = ParseInteger(TakeValue(), "--reorder-depth", 1, ReorderBuffer.MaximumCapacity);
                    break;
                case "--reorder-hold" when isTunnel:
                    reorderEnabled = true;
                    reorderHoldMs = ParseMilliseconds(TakeValue(), "--reorder-hold", 1, 60000);
                    break;
                case "--reorder-late" when isTunnel:
                    reorderEnabled = true;
                    reorderLateMs = ParseMilliseconds(TakeValue(), "--reorder-late", 0, 600000);
                    break;
                case "--obfs":
                    if (inline != null) throw new CommandLineException("--obfs takes no value; use --obfs-prefix tls|random to select the prefix style");
                    obfsEnabled = true;
                    break;
                case "--obfs-prefix":
                    prefixSpecified = true;
                    obfsPrefix = TakeValue().ToLowerInvariant() switch
                    {
                        "none" or "random" => ObfsPrefixStyle.Random,
                        "tls" => ObfsPrefixStyle.TlsRecord,
                        string style => throw new CommandLineException($"--obfs-prefix: expected none, random or tls, got '{style}'"),
                    };
                    break;
                default:
                    throw new CommandLineException(name.StartsWith('-')
                        ? $"unknown option '{name}' for {command}"
                        : $"unexpected argument '{raw}'");
            }
        }

        if (string.IsNullOrEmpty(listen)) throw new CommandLineException("missing required option --listen HOST:PORT");
        if (needsTarget && string.IsNullOrEmpty(target))
            throw new CommandLineException(isClient ? "missing required option --server HOST:PORT" : command == "server" ? "missing required option --upstream HOST:PORT" : "missing required option --server HOST:PORT");
        if (password == null) password = Environment.GetEnvironmentVariable("TSUBASA_PASSWORD");
        if (string.IsNullOrEmpty(password))
            throw new CommandLineException("missing password: pass --password PW or set TSUBASA_PASSWORD");
        if (harq && fecRepairs <= 0)
            throw new CommandLineException("--harq requires outer FEC: pass --fec or --fec-repairs N with N greater than 0");
        if (prefixSpecified && !obfsEnabled)
            throw new CommandLineException("--obfs-prefix requires --obfs");
        ReorderConfig? reorder = reorderEnabled
            ? new ReorderConfig(reorderDepth, TimeSpan.FromMilliseconds(reorderHoldMs), TimeSpan.FromMilliseconds(reorderLateMs))
            : null;

        return new RunOptions(
            command,
            ParseEndpoint(listen, "--listen"),
            needsTarget ? ParseEndpoint(target!, command == "server" ? "--upstream" : "--server") : null,
            password,
            fecRepairs,
            fecGeneration,
            harq,
            obfsEnabled ? obfsPrefix : null,
            reorder,
            isTunnel && !basic && !fecSpecified);
    }

    public static IPEndPoint ParseEndpoint(string value, string optionName)
    {
        string host;
        string portText;
        if (value.StartsWith('[', StringComparison.Ordinal))
        {
            int close = value.IndexOf(']', StringComparison.Ordinal);
            if (close <= 1 || close + 1 >= value.Length || value[close + 1] != ':')
                throw new CommandLineException($"{optionName}: expected HOST:PORT, got '{value}'");
            host = value[1..close];
            portText = value[(close + 2)..];
        }
        else
        {
            int colon = value.LastIndexOf(':');
            if (colon <= 0 || colon == value.Length - 1)
                throw new CommandLineException($"{optionName}: expected HOST:PORT, got '{value}'");
            host = value[..colon];
            portText = value[(colon + 1)..];
            if (host.Contains(':', StringComparison.Ordinal))
                throw new CommandLineException($"{optionName}: bracket IPv6 hosts, e.g. [::1]:port");
        }
        if (!ushort.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out ushort port) || port == 0)
            throw new CommandLineException($"{optionName}: port must be 1..65535");
        if (host == "*") host = "0.0.0.0";
        if (IPAddress.TryParse(host, out var address)) return new IPEndPoint(address, port);
        try
        {
            IPAddress[] addresses = Dns.GetHostAddresses(host);
            IPAddress? chosen = null;
            foreach (var candidate in addresses)
            {
                if (candidate.AddressFamily == AddressFamily.InterNetwork) { chosen = candidate; break; }
            }
            chosen ??= addresses.Length > 0 ? addresses[0] : null;
            if (chosen == null) throw new CommandLineException($"{optionName}: host '{host}' did not resolve");
            return new IPEndPoint(chosen, port);
        }
        catch (SocketException ex)
        {
            throw new CommandLineException($"{optionName}: cannot resolve host '{host}': {ex.Message}");
        }
    }
}
