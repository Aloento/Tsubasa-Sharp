using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Carrier;
using TsubasaSharp.Look;
using TsubasaSharp.Obfs;
using TsubasaSharp.Protocol;
using TsubasaSharp.Socks5;

namespace TsubasaSharp.Cli;

internal sealed class CommandLineException : Exception
{
    public CommandLineException(string message) : base(message) { }
}

internal sealed record RunOptions(string Command, IPEndPoint Listen, IPEndPoint? Target, string Password, int FecRepairs = 0, int FecGeneration = 16, bool Harq = false, ObfsPrefixStyle? Obfs = null, ReorderConfig? Reorder = null, bool AdaptiveFec = false, bool Control = false, string? ProfileWarning = null, CarrierSelectionMode Carrier = CarrierSelectionMode.Auto, bool SystemProxy = false, string? SystemProxyDataDirectory = null, int Paths = 1, int? Carry = null, PostQuantumPolicy PostQuantum = PostQuantumPolicy.Opportunistic, bool UpstreamStreams = false, string? Look = null, string? LookName = null, IPEndPoint? LookSite = null, LookFirstFlightShape? LookShape = null, ProxyProtocolMode Protocol = ProxyProtocolMode.Mixed, string? ProxyUsername = null, string? ProxyPassphrase = null, bool Cap312 = false);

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
        writer.WriteLine("tsubasa-sharp - Tsubasa v2 UDP tunnel and proxy tools");
        writer.WriteLine("Usage:");
        writer.WriteLine("  tsubasa-sharp client --listen HOST:PORT --server HOST:PORT --password PW [--fec[=N] | --fec-repairs N] [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]] [--pq off|auto|require]");
        writer.WriteLine("  tsubasa-sharp server --listen HOST:PORT --upstream HOST:PORT --password PW [--fec[=N] | --fec-repairs N] [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]] [--pq off|auto|require]");
        writer.WriteLine("  tsubasa-sharp relay --listen HOST:PORT --password PW [--carrier udp|fake-tcp|auto] [--pq off|auto|require] [--look quic --look-site HOST:PORT [--look-shape PATH]]");
        writer.WriteLine("  tsubasa-sharp socks5 --listen HOST:PORT --server HOST:PORT --password PW [--carrier udp|fake-tcp|auto] [--look quic --look-name NAME] [--control] [--system-proxy [--system-proxy-data-dir DIR]] [--pq off|auto|require]");
        writer.WriteLine("  tsubasa-sharp socks5 --profile PATH [--listen HOST:PORT] [--server HOST:PORT] [--carrier udp|fake-tcp|auto] [--look quic --look-name NAME] [--control] [--system-proxy [--system-proxy-data-dir DIR]] [--pq off|auto|require]");
        writer.WriteLine("  tsubasa-sharp http --listen HOST:PORT --server HOST:PORT --password PW [--protocol http|mixed|socks5] [--carrier udp|fake-tcp|auto] [--look quic --look-name NAME] [--control] [--system-proxy [--system-proxy-data-dir DIR]] [--pq off|auto|require]");
        writer.WriteLine("  tsubasa-sharp http --profile PATH [--listen HOST:PORT] [--server HOST:PORT] [--protocol http|mixed|socks5] [--carrier udp|fake-tcp|auto] [--control] [--system-proxy [--system-proxy-data-dir DIR]] [--pq off|auto|require]");
        writer.WriteLine("  tsubasa-sharp tun --profile PATH [--password PW] [--relay-ip IP] [--l3 auto|require] [--ipv6 [auto|off|require]]");
        writer.WriteLine("      [--interface NAME] [--mtu N] [--journal PATH] [--wintun-dll PATH] [--create-adapter] [--l3-address IP] [--l3-ipv6-address IP]");
        writer.WriteLine("      [--pq off|auto|require] [--linux-dns-backend resolvectl|resolvconf] [--control] [--stop-on-stdin-eof] [--run-seconds N]");
        writer.WriteLine("  tsubasa-sharp version [--json]");
        writer.WriteLine("  tsubasa-sharp --version [--json]                 (same as version --json)");
        writer.WriteLine("  tsubasa-sharp doctor [--json] [--check] [--profile PATH] [--listen HOST:PORT] [--transport udp|tcp] [--recovery [--data-dir PATH]]");
        writer.WriteLine("  tsubasa-sharp status [--json] [--state-file PATH]");
        writer.WriteLine("  tsubasa-sharp profile <list|show|use|delete|import|export|create> [options]");
        writer.WriteLine("  tsubasa-sharp setup server --port PORT [--host HOST] [--listen HOST:PORT] [--name NAME]");
        writer.WriteLine("      [--preset recommended|upstream-compatible|basic] [--look-site HOST:PORT] [--pq off|auto|require]");
        writer.WriteLine("      [--config PATH] [--uri-file PATH] [--qr-png PATH] [--transport udp|fake-tcp|auto] [--force] [--json]");
        writer.WriteLine("  tsubasa-sharp serve --config PATH [--state-file PATH]");
        writer.WriteLine("  tsubasa-sharp share inspect (--uri TEXT | --file PATH) [--json]");
        writer.WriteLine("  tsubasa-sharp share export  (--uri TEXT | --file PATH) [--json]");
        writer.WriteLine("  tsubasa-sharp share qr      (--uri TEXT | --file PATH) [--png PATH] [--terminal] [--json] [--force]   (SECRET OUTPUT)");
        writer.WriteLine("  tsubasa-sharp upgrade --manifest PATH --artifact-dir DIR [--version SEMVER] [--root DIR] [--public-key FILE] [--key-id ID] [--json]");
        writer.WriteLine("  tsubasa-sharp rollback [--root DIR] [--public-key FILE] [--key-id ID] [--json]");
        writer.WriteLine("  tsubasa-sharp rollout (status | recover | bootstrap --version SEMVER --release-dir DIR) [options] [--json]");
        writer.WriteLine("  tsubasa-sharp update check [--feed URL] [--channel CHANNEL] [--asset-kind cli|desktop|installer|apk] [--json]");
        writer.WriteLine("  tsubasa-sharp update download [--feed URL] [--channel CHANNEL] [--asset-kind KIND] [--updates-dir DIR] [--json]");
        writer.WriteLine("  tsubasa-sharp system-proxy <status|enable|disable|recover> [--endpoint HOST:PORT] [--data-dir DIR] [--json]");
        writer.WriteLine("");
        writer.WriteLine("Version prints build/runtime metadata (--version --json is the JSON form);");
        writer.WriteLine("doctor runs offline preflight checks and lists runtime-only/unavailable checks in notRun;");
        writer.WriteLine("  --recovery adds a read-only filesystem check for pending TUN journal / system-proxy restore-ledger files (optional --data-dir); it never restores OS routing, DNS or proxy state;");
        writer.WriteLine("status reports stopped/running/unknown from a service state file with explicit evidence sources.");
        writer.WriteLine("doctor exit codes: 0 all executed checks pass, 1 any executed check fails, 2 usage error;");
        writer.WriteLine("status returns 0 for any reported state (including unknown) and 2 for usage. See command --help for schemas.");
        writer.WriteLine("setup server generates a strict v1 server config; defaults are --preset recommended (carrier auto, obfsPrefix=tls, postQuantum=require, FEC generation=16 repairs=0, harq=false, reorder=false),");
        writer.WriteLine("--listen *:PORT (dual-stack IPv4/IPv6), and the first usable non-loopback IPv4 host, else IPv6 host (fallback 127.0.0.1);");
        writer.WriteLine("--preset upstream-compatible (alias basic) is the explicit baseline opt-out: obfsPrefix=off, no QUIC look, postQuantum=auto. --look-site HOST:PORT uses QUIC look over UDP with obfsPrefix=off and requires recommended;");
        writer.WriteLine("setup server resolves but does not probe the look-site. FEC/HARQ/reorder do not apply in relay stream mode; direct-tunnel adaptive FEC defaults are unchanged.");
        writer.WriteLine("text mode prints the secret share URI and terminal QR; --uri-file/--qr-png write secret files; JSON is always secret-free (shareUri=null, containsSecret=false);");
        writer.WriteLine("setup server performs no service install/start and no look-site probe;");
        writer.WriteLine("serve runs the real relay from that config (UDP and/or fake-TCP, see transport) and maintains a service state file consumed by status;");
        writer.WriteLine("share inspect/export validates a share URI or file and prints only a secret-free description; share qr emits secret QR/PNG intentionally (never in JSON).");
        writer.WriteLine("profile manages saved client profiles in the shared GUI catalog; passwords remain environment-variable references. profile create uses the same recommended/upstream-compatible presets; run 'tsubasa-sharp profile --help' for commands, JSON schemas, and exit codes.");
        writer.WriteLine("setup/serve/share exit codes: 0 success, 1 operational/validation failure, 2 usage error. See each --help.");
        writer.WriteLine("upgrade/rollback/rollout verify signed release manifests, retain a previous release, health-check and auto-rollback; run 'tsubasa-sharp upgrade --help' for systemd unit and stable-link requirements.");
        writer.WriteLine("update check/download verify the ECDSA P-256 signed update feed (tsubasa.update-feed v1), never trust unverified fields, and only stage a hash-verified asset without installing or executing it.");
        writer.WriteLine("update feed URL comes from --feed or TSUBASA_UPDATE_FEED (none is built in or contacted at startup); run 'tsubasa-sharp update --help' for channels, JSON schemas and exit codes.");
        writer.WriteLine("system-proxy applies or restores this machine's manual system proxy through the same platform backend and restore ledger as the desktop app;");
        writer.WriteLine("system-proxy enable requires --endpoint HOST:PORT and keeps the ledger until disable or recover; socks5 --system-proxy applies its bound listener (mixed mode) and http --system-proxy applies its bound HTTP-capable listener once ready, and both restore the original settings on exit.");
        writer.WriteLine("");
        writer.WriteLine("Relay/socks5 provide local proxy servers: relay terminates a v2 UDP or fake-TCP session and negotiates");
        writer.WriteLine("either upstream Tsubasa streams (CapStream 0x8) or the TSMS/1 multiplexer (private CapTsm), plus");
        writer.WriteLine("the post-quantum key exchange CapPq 0x1 by default and the optional authenticated UDP datagram extension");
        writer.WriteLine("(a private high-bit capability). In upstream mode, streams use the upstream Tsubasa stream protocol; in TSMS/1 mode they");
        writer.WriteLine("are carried in STREAM (0x0f) frames. socks5 binds one mixed no-auth port by default for");
        writer.WriteLine("SOCKS5 CONNECT and HTTP proxy clients; http binds an HTTP-only no-auth port by default (CONNECT, absolute-form HTTP/1.x, keep-alive, chunked bodies and Upgrade/101 passthrough).");
        writer.WriteLine("--protocol mixed|http|socks5 selects the accepted protocol on either command, relaying through that session.");
        writer.WriteLine("Target host names are resolved by the relay, never by the local proxy client. socks5, http and tun read carrier, upstreamStreams and lookName from a profile;");
        writer.WriteLine("upstreamStreams selects CapStream (upstream Tsubasa stream layer) instead of TSMS/1.");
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
        writer.WriteLine("  --profile PATH         (socks5 and http) Load a version-1 client profile; supplies server, obfs prefix, password environment variable, carrier, upstreamStreams and lookName.");
        writer.WriteLine("                         socks5, http and tun honor upstreamStreams (upstream Tsubasa stream layer instead of TSMS/1) and lookName (QUIC look server name).");
        writer.WriteLine("  --protocol MODE        socks5 and http: mixed (default for socks5), http (default for http) or socks5. Selects the protocol accepted on --listen.");
        writer.WriteLine("  --control              (socks5 and http) Emit newline-delimited JSON ready/stats/health/stopped events on stdout; logs stay on stderr.");
        writer.WriteLine("  --system-proxy         (socks5 mixed and http) Apply this machine's manual system proxy to the bound listener once the listener and relay session are up; restore the original settings when the session exits.");
        writer.WriteLine("  --system-proxy-data-dir DIR  With --system-proxy: directory holding the restore ledger (default: the shared app-data directory).");
        writer.WriteLine("  --basic                Disable continuous adaptive FEC/HARQ and send plain DATA/FRAG frames.");
        writer.WriteLine("  --fec[=N]              Explicit fixed outer FEC with N repairs per generation (default N=1).");
        writer.WriteLine("  --fec-repairs N        Fixed repairs per generation, 0..256; 0 disables FEC and adaptive protection.");
        writer.WriteLine("  --fec-gen N            FEC sources per generation, 1..256 (default 16).");
        writer.WriteLine("  --harq                 With fixed FEC, request missing symbols and answer NACKs; adaptive mode enables HARQ itself.");
        writer.WriteLine("  --reorder[=DEPTH|Nms]  Enable receive reorder on the inner DATA/FRAG sequence (default off). DEPTH sets the ring depth; an Nms value sets the hold timer.");
        writer.WriteLine("  --reorder-depth N      Enable reorder and set ring depth, 1..1048576 (rounded up to a power of two, minimum 8; default 256).");
        writer.WriteLine("  --reorder-hold MS      Enable reorder and set the hold timer in milliseconds, 1..60000 (default 40; a trailing 'ms' is accepted).");
        writer.WriteLine("  --reorder-late MS      Enable reorder and set the late-accept window in milliseconds, 0..600000 (default 1000; 0 drops late data).");
        writer.WriteLine("  --paths N              (client) Open N local paths (1..16, default 1) and send reports/keepalives, using one UDP socket per path.");
        writer.WriteLine("  --carry N              (client) Declare the maximum number of paths that may carry traffic at once (0..16, 0 = unlimited).");
        writer.WriteLine("  --obfs                 Enable upstream-compatible PSK outer obfuscation on every wire datagram (all commands).");
        writer.WriteLine("  --obfs-prefix STYLE    With --obfs: none/random (default, random 5-byte prefix) or tls (17 03 03 + length).");
        writer.WriteLine("  --carrier MODE         relay and socks5 only: udp, fake-tcp or auto (default). auto starts on UDP and tries fake-TCP when");
        writer.WriteLine("                         the relay is silent and fake-TCP probing succeeds (Linux raw sockets/RST suppression or Windows x64 WinDivert as Administrator).");
        writer.WriteLine("  --pq MODE              client, server, relay and socks5: off (do not advertise CapPq), auto (default; advertise CapPq and");
        writer.WriteLine("                         upgrade with the ML-KEM-768 0x0e exchange when both peers negotiate it) or require (fail the");
        writer.WriteLine("                         handshake when the peer does not negotiate CapPq). No application data is sent under phase-0 keys.");
        writer.WriteLine("  --cap312               relay and socks5/http only: opt in to upstream Cap312 (0x8000) short headers and wrappers. Off by default.");
        writer.WriteLine("  --look quic            relay and socks5 only: establish the relay session with the QUIC look handshake and send data as");
        writer.WriteLine("                         QUIC 1-RTT short-header packets over UDP. Replaces --obfs and cannot be combined with it.");
        writer.WriteLine("  --look-name NAME       socks5 (or a client profile): site name used as the SNI of the look ClientHello.");
        writer.WriteLine("  --look-site HOST:PORT  relay: real HTTP/3 site that datagrams without a look handshake of this relay are carried to.");
        writer.WriteLine("  --look-shape PATH      relay with --look quic: schemaVersion 1 calibration JSON whose first valid sample sets the server first-flight datagram sizes, packet classes and padding (default: two 1250-byte datagrams).");
        writer.WriteLine("  -h, --help             Show help; also works after client/server.");
        writer.WriteLine("");
        writer.WriteLine("Readiness and errors go to stderr. Stop with Ctrl+C.");
        writer.WriteLine("By default the handshake advertises CapPq (capabilities=0x1) and both peers complete the ML-KEM-768 exchange before");
        writer.WriteLine("application data is sent. --pq off advertises no capability (0x0); --pq require rejects peers without CapPq.");
        writer.WriteLine("Client/server also enable continuous adaptive outer FEC and HARQ by default. Each");
        writer.WriteLine("direction measures inbound loss on finalized FEC generations, and FieldFEC declarations");
        writer.WriteLine("ask the peer for Wilson-bound repairs sized for the residual-loss target (1e-3).");
        writer.WriteLine("A clean path rests and larger busy generations can widen; new loss stirs an immediate ask.");
        writer.WriteLine("HARQ requests missing symbols after a peer declaration confirms support. Capabilities");
        writer.WriteLine("stay at CapPq. --basic disables adaptive protection; fixed --fec/--fec-repairs overrides");
        writer.WriteLine("adaptation and flushes each generation on the timer. Fixed --harq adds a NACK-driven");
        writer.WriteLine("repair loop and retains recent sealed generations; it requires FEC. --reorder opts into");
        writer.WriteLine("receive-side reordering with a hold timer and bounded late-accept window.");
    }

    public static void WriteClient(TextWriter writer)
    {
        writer.WriteLine("Usage: tsubasa-sharp client --listen HOST:PORT --server HOST:PORT [--password PW] [--fec[=N] | --fec-repairs N] [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]] [--pq off|auto|require]");
        writer.WriteLine("");
        writer.WriteLine("Binds --listen for local UDP app datagrams. Each app peer gets one UDP tunnel");
        writer.WriteLine("session to --server, established with fresh handshake inits on retry");
        writer.WriteLine("(250 ms doubling to 5 s). Replies are sent back to the originating app address.");
        writer.WriteLine("With --paths N or --carry N, opens N connected UDP sockets to the server and runs the per-path report, keepalive and address-roaming lifecycle; --carry declares how many paths may carry traffic at once. Without either option the single-socket session is unchanged.");
        writer.WriteLine("With --fec / --fec-repairs N, DATA/FRAG sources are wrapped in outer FECDATA");
        writer.WriteLine("frames and repaired with FECREPAIR frames every --fec-gen sources or 20 ms.");
        writer.WriteLine("With --harq (requires FEC), missing sources trigger authenticated NACKs and recently sealed generations are retained to answer peer NACKs with fresh repairs.");
        writer.WriteLine("With --reorder, decrypted DATA/FRAG inner sequence numbers (never the wire frame counter) are reordered after FRAG reassembly and outer FEC recovery; hold gaps expire after --reorder-hold and late data is accepted for --reorder-late.");
        writer.WriteLine("If --password is omitted, the TSUBASA_PASSWORD environment variable is used.");
        writer.WriteLine("With --obfs, every wire datagram is AES-256-CTR wrapped with a 17-byte outer header.");
        writer.WriteLine("With --pq auto (default) or require, CapPq is advertised and the ML-KEM-768 exchange runs before application data;");
        writer.WriteLine("--pq off advertises no CapPq. --pq require aborts the session if the server does not negotiate CapPq.");
    }

    public static void WriteServer(TextWriter writer)
    {
        writer.WriteLine("Usage: tsubasa-sharp server --listen HOST:PORT --upstream HOST:PORT [--password PW] [--fec[=N] | --fec-repairs N] [--fec-gen N] [--harq] [--reorder[=DEPTH|Nms]] [--pq off|auto|require]");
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
        writer.WriteLine("Usage: tsubasa-sharp relay --listen HOST:PORT [--password PW] [--carrier udp|fake-tcp|auto] [--pq off|auto|require] [--look quic --look-site HOST:PORT [--look-shape PATH]]");
        writer.WriteLine("");
        writer.WriteLine("Binds --listen for v2 relay sessions (password PSK; negotiates either CapStream 0x8 for the upstream");
        writer.WriteLine("Tsubasa stream layer or private CapTsm for TSMS/1, CapPq 0x1 post-quantum exchange by default, plus");
        writer.WriteLine("the optional authenticated UDP datagram extension using a private high bit). Upstream streams use the upstream Tsubasa");
        writer.WriteLine("stream protocol; TSMS/1 streams are decoded from STREAM frames. Each accepted stream is opened as a");
        writer.WriteLine("TCP connection to its target, and relay datagrams are forwarded to their destination.");
        writer.WriteLine("Domain names are resolved on this relay. No outer FEC or reorder. With --pq off CapPq is not advertised.");
        writer.WriteLine("With --obfs, the relay speaks only to obfuscated clients.");
        writer.WriteLine("With --look quic --look-site HOST:PORT the relay accepts sessions only through the QUIC look");
        writer.WriteLine("handshake and shapes data packets as QUIC 1-RTT short headers on UDP. Datagrams that are not a look");
        writer.WriteLine("handshake of this relay are carried to the look site (one UDP flow per sender, bounded by the site's");
        writer.WriteLine("reply budget until the sender is validated). --look quic cannot be combined with --obfs or fake-TCP.");
        writer.WriteLine("Look always negotiates CapPq (hybrid), so --pq off is refused with --look; auto and require work.");
        writer.WriteLine("With --look-shape PATH the first valid sample of a schemaVersion 1 calibration JSON sets the server first-flight");
        writer.WriteLine("datagram sizes, packet classes and padding; the default is two 1250-byte datagrams (Initial with ACK + ServerHello,");
        writer.WriteLine("then Handshake). The sample's per-datagram afterMs values are validated but are not applied as send delays.");
        writer.WriteLine("");
        writer.WriteLine("Carrier selection:");
        writer.WriteLine("  udp       Listen on UDP only.");
        writer.WriteLine("  fake-tcp  Listen on raw-TCP fake-TCP only. Linux x64/arm64 needs root or CAP_NET_RAW/CAP_NET_ADMIN with iptables/nftables;");
        writer.WriteLine("            Windows x64 needs an Administrator process with WinDivert.dll and WinDivert64.sys beside the executable.");
        writer.WriteLine("  auto      Default. Listen on UDP and, when runtime probing succeeds, on fake-TCP on the same port (Linux x64/arm64 or Windows x64).");
        writer.WriteLine("            Where fake-TCP is unavailable, including Windows arm64, auto serves UDP only and reports why.");
    }

    public static void WriteSocks5(TextWriter writer)
    {
        writer.WriteLine("Usage: tsubasa-sharp socks5 --listen HOST:PORT --server HOST:PORT [--password PW] [--protocol mixed|http|socks5] [--carrier udp|fake-tcp|auto] [--obfs [--obfs-prefix STYLE]] [--look quic --look-name NAME] [--control] [--system-proxy [--system-proxy-data-dir DIR]] [--pq off|auto|require]");
        writer.WriteLine("       tsubasa-sharp socks5 --profile PATH [--listen HOST:PORT] [--server HOST:PORT] [--password PW] [--protocol mixed|http|socks5] [--carrier udp|fake-tcp|auto] [--obfs [--obfs-prefix STYLE]] [--look quic --look-name NAME] [--control] [--system-proxy [--system-proxy-data-dir DIR]] [--pq off|auto|require]");
        writer.WriteLine("");
        writer.WriteLine("Binds --listen TCP as one mixed no-auth SOCKS5 + HTTP proxy port by default: the first byte 0x05");
        writer.WriteLine("selects SOCKS5 CONNECT; HTTP proxy clients can send absolute-form http:// requests or");
        writer.WriteLine("CONNECT host:port tunnels. Streams use the TSMS/1 multiplexer (private CapTsm) over a v2");
        writer.WriteLine("UDP or fake-TCP session by default; a profile with upstreamStreams=true selects the upstream");
        writer.WriteLine("Tsubasa stream layer (CapStream 0x8) instead. CapPq 0x1 is advertised by default; target host names are resolved");
        writer.WriteLine("only by the relay. SOCKS5 supports IPv4, IPv6 and domain CONNECT targets and RFC 1928");
        writer.WriteLine("UDP ASSOCIATE (FRAG=0, IPv4/IPv6/domain destinations when the relay offers UDP relay); BIND is refused.");
        writer.WriteLine("HTTP/1.1 requests rewrite the request line to origin-form,");
        writer.WriteLine("set Host from the request-target authority, strip hop-by-hop proxy headers, and");
        writer.WriteLine("relay framed request/response bodies, sequential keep-alive requests, informational responses and Upgrade/101 switches.");
        writer.WriteLine("Only HTTP is supported on the proxy port, not HTTPS interception: CONNECT stays opaque and clients negotiate TLS end-to-end.");
        writer.WriteLine("With --protocol http the listener accepts only HTTP; with --protocol socks5 it accepts only SOCKS5.");
        writer.WriteLine("With --obfs, the link to the relay is wrapped in the PSK obfuscation layer.");
        writer.WriteLine("With --look quic and --look-name NAME the session is established with the QUIC look handshake and data");
        writer.WriteLine("is sent as QUIC 1-RTT short-header shaped packets over UDP only (auto stays on UDP). Look replaces");
        writer.WriteLine("obfuscation and cannot be combined with --obfs. A profile with lookName enables look implicitly.");
        writer.WriteLine("Look always negotiates CapPq (hybrid), so --pq off is refused with --look; auto and require work.");
        writer.WriteLine("");
        writer.WriteLine("Options:");
        writer.WriteLine("  --profile PATH         Strictly load an existing version-1 client profile (Client.Core ProfileStore).");
        writer.WriteLine("                         Supplies --server host/port, the obfs prefix style and the name of the password");
        writer.WriteLine("                         environment variable. Also applies carrier, upstreamStreams and lookName. --listen then");
        writer.WriteLine("                         defaults to 127.0.0.1:1080. --listen accepts port 0");
        writer.WriteLine("                         for an OS-assigned port (the actual endpoint is reported by --control ready).");
        writer.WriteLine("  --password PW          Use this password instead of the profile environment variable or TSUBASA_PASSWORD.");
        writer.WriteLine("  --protocol MODE        mixed (default): SOCKS5 and HTTP share the port. http: HTTP only. socks5: SOCKS5 only.");
        writer.WriteLine("                         system proxy automation requires an HTTP-capable mode (mixed or http).");
        writer.WriteLine("  --proxy-username NAME  Require this RFC 1929 username for SOCKS5 clients; pair with --proxy-passphrase.");
        writer.WriteLine("                         HTTP proxy requests remain unauthenticated. Requires mixed or socks5 protocol.");
        writer.WriteLine("  --proxy-passphrase VALUE  SOCKS5 passphrase paired with --proxy-username (each 1 to 255 UTF-8 bytes).");
        writer.WriteLine("  --control              Write newline-delimited UTF-8 JSON events to stdout (one flushed object per line).");
        writer.WriteLine("                         Human-readable logs and the profile warning stay on stderr.");
        writer.WriteLine("  --obfs                 Enable PSK obfuscation; a profile with obfsPrefix tls/random enables it implicitly.");
        writer.WriteLine("  --obfs-prefix STYLE    none/random (default) or tls; overrides the profile's obfsPrefix style.");
        writer.WriteLine("  --carrier MODE         udp, fake-tcp or auto; overrides the profile's carrier (default auto). auto starts on UDP and, when");
        writer.WriteLine("                         the relay is silent and fake-TCP probing succeeds (Linux raw sockets/RST suppression or Windows x64 WinDivert as Administrator), tries fake-TCP before retrying UDP.");
        writer.WriteLine("                         An explicit fake-tcp fails clearly when the platform/process cannot use raw fake-TCP.");
        writer.WriteLine("  --system-proxy         Apply this machine's manual system proxy to the bound listener after the listener is bound and");
        writer.WriteLine("                         before --control reports ready (wildcard binds are applied as loopback). The shared restore");
        writer.WriteLine("                         ledger is written before the operating-system settings change. The original settings are");
        writer.WriteLine("                         restored when the session exits, including Ctrl+C, relay failure and listener cleanup.");
        writer.WriteLine("  --system-proxy-data-dir DIR  Directory holding the restore ledger when --system-proxy is used (default: the shared");
        writer.WriteLine("                         app-data directory used by the desktop app and the system-proxy command).");
        writer.WriteLine("");
        writer.WriteLine("With --system-proxy, a leftover restore ledger is recovered before the session applies its own endpoint; control ready is emitted after the system proxy is applied;");
        writer.WriteLine("restoring the original settings happens before the listener and relay session are disposed. Without");
        writer.WriteLine("--system-proxy, no operating-system proxy setting is read or changed.");
        writer.WriteLine("  --pq MODE              off, auto (default) or require: control CapPq advertisement and the ML-KEM-768 exchange.");
        writer.WriteLine("");
        writer.WriteLine("Precedence: explicit CLI flags override values derived from --profile. --server overrides the");
        writer.WriteLine("profile endpoint, --listen overrides the default bind address, --password PW overrides the profile's");
        writer.WriteLine("password environment variable, --obfs enables obfuscation (a profile tls/random style is used when");
        writer.WriteLine("--obfs-prefix is omitted), and --obfs-prefix overrides the style. Without --profile, obfuscation");
        writer.WriteLine("still requires --obfs and the password falls back to TSUBASA_PASSWORD as before.");
        writer.WriteLine("");
        writer.WriteLine("Profile notes: the password is read only from the environment variable named by the profile");
        writer.WriteLine("(when --password is absent); a missing or empty variable is an error naming that variable.");
        writer.WriteLine("The profile's carrier field selects udp, fake-tcp or auto for the link to the relay; --carrier overrides it.");
        writer.WriteLine("The profile is still validated in full, but its FEC, HARQ and reorder fields do not apply in socks5 stream mode;");
        writer.WriteLine("one warning on stderr names the ignored fields (fecGeneration, fecRepairs, harq, reorder).");
        writer.WriteLine("");
        writer.WriteLine("--control event contract (v=1):");
        writer.WriteLine("  after the mixed SOCKS5 + HTTP proxy listener is bound (and, with --system-proxy, after the system proxy is applied):");
        writer.WriteLine("    {\"v\":1,\"event\":\"ready\",\"command\":\"socks5\",\"listen\":\"HOST:PORT\",\"server\":\"HOST:PORT\"}");
        writer.WriteLine("    listen is the actual bound endpoint; server is the resolved relay endpoint.");
        writer.WriteLine("  immediately after ready and then every 500 ms:");
        writer.WriteLine("    {\"v\":1,\"event\":\"stats\",\"timestampMs\":1740000000000,\"activeConnections\":0,\"totalConnections\":0,\"bytesUp\":0,\"bytesDown\":0}");
        writer.WriteLine("  after each relay liveness probe (periodically while the session is running):");
        writer.WriteLine("    {\"v\":1,\"event\":\"health\",\"peerReachable\":true}");
        writer.WriteLine("  peerReachable is true when the authenticated relay answered a reserved probe stream (a rejection counts).");
        writer.WriteLine("  Activity counters keep arriving when the relay is unreachable; only health reports peer liveness.");
        writer.WriteLine("  best effort at shutdown after the final stats: {\"v\":1,\"event\":\"stopped\"}");
        writer.WriteLine("  timestampMs is Unix epoch milliseconds. These are the only events emitted.");
        writer.WriteLine("  activeConnections = accepted SOCKS5/HTTP proxy connections still open; totalConnections = accepted since start.");
        writer.WriteLine("  bytesUp = payload bytes read from local SOCKS5/HTTP proxy clients and accepted for the tunnel (SOCKS5: after the");
        writer.WriteLine("            handshake; HTTP: rewritten request-head bytes and forwarded client bytes; CONNECT: tunnel bytes after 200).");
        writer.WriteLine("  bytesDown = payload bytes successfully written back to local SOCKS5/HTTP proxy clients (for CONNECT, tunnel bytes).");
        writer.WriteLine("  All counters are taken from one coherent snapshot at each stats event.");
        writer.WriteLine("Without --control stdout is unused and all diagnostics go to stderr.");
        writer.WriteLine("");
        writer.WriteLine("Default --listen (without --profile): 127.0.0.1:1080. Non-loopback binds are unauthenticated and print a warning;");
        writer.WriteLine("use firewall rules or a loopback bind on untrusted networks. HTTP idle keep-alive/read timeout defaults to 120 s.");
    }

    public static void WriteHttp(TextWriter writer)
    {
        writer.WriteLine("Usage: tsubasa-sharp http --listen HOST:PORT --server HOST:PORT [--password PW] [--protocol http|mixed|socks5] [--carrier udp|fake-tcp|auto] [--obfs [--obfs-prefix STYLE]] [--look quic --look-name NAME] [--control] [--system-proxy [--system-proxy-data-dir DIR]] [--pq off|auto|require]");
        writer.WriteLine("       tsubasa-sharp http --profile PATH [--listen HOST:PORT] [--server HOST:PORT] [--protocol http|mixed|socks5] [--carrier udp|fake-tcp|auto] [--control] [--system-proxy [--system-proxy-data-dir DIR]] [--pq off|auto|require]");
        writer.WriteLine("");
        writer.WriteLine("Binds a local ordinary HTTP proxy port (protocol http by default; profile default --listen 127.0.0.1:8080) and carries");
        writer.WriteLine("CONNECT tunnels and plain HTTP/1.x absolute-form requests through an authenticated relay stream.");
        writer.WriteLine("HTTP requests support arbitrary token methods, OPTIONS *, Content-Length and chunked framing,");
        writer.WriteLine("sequential keep-alive on one client connection, 1xx informational responses, HEAD/204/304,");
        writer.WriteLine("Expect: 100-continue, and Upgrade/101 passthrough for WebSocket-style protocols. The proxy");
        writer.WriteLine("does not terminate TLS; CONNECT remains an opaque byte tunnel. Hop-by-hop proxy headers are");
        writer.WriteLine("stripped and strict framing checks reject ambiguous requests. HTTP idling, body stalls and");
        writer.WriteLine("upstream response stalls are bounded by a 120 s idle timeout; the initial handshake is bounded separately.");
        writer.WriteLine("--protocol mixed also accepts SOCKS5 on the same port (first byte 0x05) and --protocol socks5");
        writer.WriteLine("accepts only SOCKS5. --system-proxy applies the bound HTTP/HTTPS system-proxy roles after the");
        writer.WriteLine("listener and relay session are ready; a basic SOCKS5-only mode cannot serve system HTTP/HTTPS roles.");
        writer.WriteLine("On a backend that programs HTTP and SOCKS roles from the same endpoint, use --protocol mixed or socks5");
        writer.WriteLine("with --system-proxy; HTTP-only system proxy automation is rejected there. Optional SOCKS5-only local");
        writer.WriteLine("authentication uses --proxy-username and --proxy-passphrase; HTTP proxy requests remain unauthenticated");
        writer.WriteLine("in mixed mode. Use --protocol socks5 for SOCKS5-only.");
        writer.WriteLine("--control emits JSON ready events with command \"http\"; the remaining profile, carrier, obfs, look,");
        writer.WriteLine("post-quantum, upstreamStreams, control and system-proxy options follow the socks5 command. Run");
        writer.WriteLine("'tsubasa-sharp socks5 --help' for detailed profile precedence, --control event fields and restore-ledger notes.");
        writer.WriteLine("Non-loopback binds are unauthenticated and print a warning; bind loopback or firewall the port on untrusted networks.");
    }

    public static RunOptions Parse(string[] args) => Parse(args, name => Environment.GetEnvironmentVariable(name));

    internal static RunOptions Parse(string[] args, Func<string, string?> environment)
    {
        string command = args[0];
        bool isClient = command == "client";
        bool isTunnel = isClient || command == "server";
        bool isLocalProxy = command is "socks5" or "http";
        bool needsTarget = isClient || command == "server" || isLocalProxy;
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
        string? profilePath = null;
        bool control = false;
        CarrierSelectionMode? carrier = null;
        ProxyProtocolMode? protocol = null;
        bool systemProxy = false;
        bool cap312 = false;
        string? systemProxyDataDirectory = null;
        int paths = 1;
        int? carry = null;
        PostQuantumPolicy? postQuantum = null;
        string? look = null;
        string? lookName = null;
        IPEndPoint? lookSite = null;
        string? lookShapePath = null;
        LookFirstFlightShape? lookShape = null;
        string? proxyUsername = null;
        string? proxyPassphrase = null;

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
                case "--protocol" when isLocalProxy:
                    protocol = TakeValue().ToLowerInvariant() switch
                    {
                        "mixed" => ProxyProtocolMode.Mixed,
                        "http" => ProxyProtocolMode.HttpOnly,
                        "socks5" => ProxyProtocolMode.Socks5Only,
                        string value => throw new CommandLineException($"--protocol: expected mixed, http or socks5, got '{value}'"),
                    };
                    break;
                case "--protocol":
                    throw new CommandLineException("--protocol is only supported by socks5 and http");
                case "--proxy-username" when isLocalProxy:
                    proxyUsername = TakeValue();
                    break;
                case "--proxy-passphrase" when isLocalProxy:
                    proxyPassphrase = TakeValue();
                    break;
                case "--proxy-username" or "--proxy-passphrase":
                    throw new CommandLineException(name + " is only supported by socks5 and http");
                case "--server" when isClient || isLocalProxy:
                    target = TakeValue();
                    break;
                case "--upstream" when command == "server":
                    target = TakeValue();
                    break;
                case "--password":
                    password = TakeValue();
                    break;
                case "--profile" when isLocalProxy:
                    profilePath = TakeValue();
                    break;
                case "--carrier" when command == "relay" || isLocalProxy:
                    carrier = ParseCarrier(TakeValue(), "--carrier");
                    break;
                case "--carrier":
                    throw new CommandLineException("--carrier is only supported by relay and socks5 (and by a client profile); the direct client/server UDP tunnel is UDP-only");
                case "--pq" when isTunnel || command == "relay" || isLocalProxy:
                    postQuantum = ParsePostQuantum(TakeValue());
                    break;
                case "--pq":
                    throw new CommandLineException("--pq is only supported by client, server, relay and socks5");
                case "--look" when command == "relay" || isLocalProxy:
                {
                    string value = TakeValue().ToLowerInvariant();
                    if (value != "quic") throw new CommandLineException($"--look: expected quic, got '{value}'");
                    look = "quic";
                    break;
                }
                case "--look":
                    throw new CommandLineException("--look is only supported by relay and socks5; the direct client/server UDP tunnel does not use the QUIC look handshake");
                case "--look-name" when isLocalProxy:
                    lookName = TakeValue();
                    break;
                case "--look-name":
                    throw new CommandLineException("--look-name is only supported by socks5 (and by a client profile)");
                case "--look-site" when command == "relay":
                    lookSite = ParseEndpoint(TakeValue(), "--look-site");
                    break;
                case "--look-site":
                    throw new CommandLineException("--look-site is only supported by the relay command");
                case "--look-shape" when command == "relay":
                    lookShapePath = TakeValue();
                    break;
                case "--look-shape":
                    throw new CommandLineException("--look-shape is only supported by the relay command");
                case "--control" when isLocalProxy:
                    if (inline != null) throw new CommandLineException("--control takes no value");
                    control = true;
                    break;
                case "--cap312" when command == "relay" || isLocalProxy:
                    if (inline != null) throw new CommandLineException("--cap312 takes no value");
                    cap312 = true;
                    break;
                case "--cap312":
                    throw new CommandLineException("--cap312 is only supported by relay, socks5 and http");
                case "--system-proxy" when isLocalProxy:
                    if (inline != null) throw new CommandLineException("--system-proxy takes no value");
                    systemProxy = true;
                    break;
                case "--system-proxy-data-dir" when isLocalProxy:
                    systemProxyDataDirectory = TakeValue();
                    break;
                case "--system-proxy" or "--system-proxy-data-dir":
                    throw new CommandLineException(name + " is only supported by socks5");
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
                case "--paths" when isTunnel:
                    if (!isClient) throw new CommandLineException("--paths is only supported by the client");
                    paths = ParseInteger(TakeValue(), "--paths", 1, ProtocolConstants.MaxPaths);
                    break;
                case "--carry" when isTunnel:
                    if (!isClient) throw new CommandLineException("--carry is only supported by the client");
                    carry = ParseInteger(TakeValue(), "--carry", 0, ProtocolConstants.MaxPaths);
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

        ClientProfile? profile = null;
        if (profilePath != null)
        {
            if (profilePath.Length == 0) throw new CommandLineException("--profile requires a non-empty path");
            try
            {
                profile = new ProfileStore(profilePath).Load();
            }
            catch (ProfileStoreException ex)
            {
                throw new CommandLineException($"--profile '{profilePath}': {ex.Message}");
            }
            catch (ArgumentException ex)
            {
                throw new CommandLineException($"--profile: {ex.Message}");
            }
        }

        if (listen == null && profile != null) listen = command == "http" ? "127.0.0.1:8080" : "127.0.0.1:1080";
        if (string.IsNullOrEmpty(listen)) throw new CommandLineException("missing required option --listen HOST:PORT");
        if (needsTarget && string.IsNullOrEmpty(target) && profile != null)
        {
            target = profile.ServerHost.Contains(':', StringComparison.Ordinal)
                ? $"[{profile.ServerHost}]:{profile.ServerPort}"
                : $"{profile.ServerHost}:{profile.ServerPort}";
        }
        if (needsTarget && string.IsNullOrEmpty(target))
            throw new CommandLineException(isClient ? "missing required option --server HOST:PORT" : command == "server" ? "missing required option --upstream HOST:PORT" : "missing required option --server HOST:PORT");
        if (password == null)
        {
            password = profile != null ? environment(profile.PasswordEnvironmentVariable) : environment("TSUBASA_PASSWORD");
        }
        if (string.IsNullOrEmpty(password))
        {
            throw new CommandLineException(profile != null
                ? $"missing password: environment variable {profile.PasswordEnvironmentVariable} named by profile '{profile.Name}' is not set or empty (or pass --password PW)"
                : "missing password: pass --password PW or set TSUBASA_PASSWORD");
        }

        if (profile != null)
        {
            if (profile.LookName is { } profileLookName)
            {
                look ??= "quic";
                lookName ??= profileLookName;
            }
            ObfsPrefixStyle? profileObfs = profile.ObfsPrefix switch
            {
                ObfsPrefix.Tls => ObfsPrefixStyle.TlsRecord,
                ObfsPrefix.Random => ObfsPrefixStyle.Random,
                _ => null,
            };
            if (profileObfs != null)
            {
                obfsEnabled = true;
                if (!prefixSpecified) obfsPrefix = profileObfs.Value;
            }
        }

        if (systemProxyDataDirectory != null)
        {
            if (!systemProxy)
                throw new CommandLineException("--system-proxy-data-dir requires --system-proxy");
            if (string.IsNullOrWhiteSpace(systemProxyDataDirectory))
                throw new CommandLineException("--system-proxy-data-dir requires a non-empty directory path");
            try
            {
                systemProxyDataDirectory = Path.GetFullPath(systemProxyDataDirectory);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new CommandLineException("--system-proxy-data-dir: " + ex.Message);
            }
        }
        ProxyProtocolMode effectiveProtocol = protocol ?? (command == "http" ? ProxyProtocolMode.HttpOnly : ProxyProtocolMode.Mixed);
        if ((proxyUsername is null) != (proxyPassphrase is null))
            throw new CommandLineException("--proxy-username and --proxy-passphrase must be provided together");
        if (proxyUsername is not null)
        {
            if (effectiveProtocol == ProxyProtocolMode.HttpOnly)
                throw new CommandLineException("--proxy-username and --proxy-passphrase require a SOCKS5-capable --protocol (socks5 or mixed)");
            if (Encoding.UTF8.GetByteCount(proxyUsername) is 0 or > 255 || Encoding.UTF8.GetByteCount(proxyPassphrase!) is 0 or > 255)
                throw new CommandLineException("--proxy-username and --proxy-passphrase each require 1 to 255 UTF-8 bytes");
        }
        if (harq && fecRepairs <= 0)
            throw new CommandLineException("--harq requires outer FEC: pass --fec or --fec-repairs N with N greater than 0");
        if (prefixSpecified && !obfsEnabled)
            throw new CommandLineException("--obfs-prefix requires --obfs");
        ReorderConfig? reorder = reorderEnabled
            ? new ReorderConfig(reorderDepth, TimeSpan.FromMilliseconds(reorderHoldMs), TimeSpan.FromMilliseconds(reorderLateMs))
            : null;
        CarrierSelectionMode effectiveCarrier = carrier ?? profile?.Carrier ?? CarrierSelectionMode.Auto;

        if (look is null && (lookName is not null || lookSite is not null || lookShapePath is not null))
            throw new CommandLineException("--look-name, --look-site and --look-shape require --look quic");
        if (lookName is not null && !ClientProfile.IsValidLookName(lookName))
            throw new CommandLineException("--look-name: expected a DNS host name of ASCII letters, digits, hyphens and dots (not an IP address), got a value that is not one");
        if (look is not null)
        {
            if (obfsEnabled)
                throw new CommandLineException("--look quic cannot be combined with --obfs, --obfs-prefix or a profile obfsPrefix; QUIC look replaces outer obfuscation");
            if (postQuantum == PostQuantumPolicy.Disabled)
                throw new CommandLineException("--pq off cannot be combined with --look quic: the QUIC look handshake is inherently hybrid post-quantum; use --pq auto or require");
            if (isLocalProxy && lookName is null)
                throw new CommandLineException($"{command} --look quic requires --look-name NAME (the site name the relay fronts)");
            if (command == "relay" && lookSite is null)
                throw new CommandLineException("relay --look quic requires --look-site HOST:PORT (the real HTTP/3 site non-look senders are carried to)");
            if (lookShapePath is not null)
            {
                if (lookShapePath.Length == 0) throw new CommandLineException("--look-shape requires a non-empty path");
                string shapeJson;
                try { shapeJson = File.ReadAllText(lookShapePath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new CommandLineException($"--look-shape '{lookShapePath}': {ex.Message}");
                }
                try { lookShape = LookShapeCatalog.LoadJson(shapeJson).Samples[0]; }
                catch (Exception ex) when (ex is LookFormatException or LookCalibrationException)
                {
                    throw new CommandLineException($"--look-shape '{lookShapePath}': {ex.Message}");
                }
            }
            if (effectiveCarrier == CarrierSelectionMode.FakeTcp)
                throw new CommandLineException("--look quic is only available on the UDP carrier; use --carrier udp or auto (auto stays on UDP when look is enabled)");
            effectiveCarrier = CarrierSelectionMode.Udp;
        }

        string? profileWarning = profile == null
            ? null
            : $"profile '{profile.Name}' sets fecGeneration={profile.FecGeneration}, fecRepairs={profile.FecRepairs}, harq={(profile.Harq ? "true" : "false")}, reorder={(profile.Reorder ? "true" : "false")}; FEC, HARQ and reorder do not apply in {command} stream mode and are ignored";

        return new RunOptions(
            command,
            ParseEndpoint(listen, "--listen", allowPortZero: isLocalProxy),
            needsTarget ? ParseEndpoint(target!, command == "server" ? "--upstream" : "--server") : null,
            password,
            fecRepairs,
            fecGeneration,
            harq,
            obfsEnabled ? obfsPrefix : null,
            reorder,
            isTunnel && !basic && !fecSpecified,
            control,
            profileWarning,
            effectiveCarrier,
            systemProxy,
            systemProxyDataDirectory,
            paths,
            carry,
            postQuantum ?? PostQuantumPolicy.Opportunistic,
            profile?.UpstreamStreams ?? false,
            look,
            lookName,
            lookSite,
            lookShape,
            effectiveProtocol,
            proxyUsername,
            proxyPassphrase,
            cap312);
    }

    private static PostQuantumPolicy ParsePostQuantum(string text) => text.ToLowerInvariant() switch
    {
        "off" => PostQuantumPolicy.Disabled,
        "auto" => PostQuantumPolicy.Opportunistic,
        "require" => PostQuantumPolicy.Required,
        _ => throw new CommandLineException($"--pq: expected off, auto or require, got '{text}'"),
    };

    private static CarrierSelectionMode ParseCarrier(string text, string option) => text.ToLowerInvariant() switch
    {
        "udp" => CarrierSelectionMode.Udp,
        "fake-tcp" => CarrierSelectionMode.FakeTcp,
        "auto" => CarrierSelectionMode.Auto,
        _ => throw new CommandLineException($"{option}: expected udp, fake-tcp or auto, got '{text}'"),
    };

    public static IPEndPoint ParseEndpoint(string value, string optionName, bool allowPortZero = false)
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
        if (!ushort.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out ushort port) || (port == 0 && !allowPortZero))
            throw new CommandLineException(allowPortZero ? $"{optionName}: port must be 0..65535" : $"{optionName}: port must be 1..65535");
        if (host == "*") return new IPEndPoint(IPAddress.IPv6Any, port);
        if (IPAddress.TryParse(host, out var address)) return new IPEndPoint(address, port);
        try
        {
            IPAddress[] addresses = System.Net.Dns.GetHostAddresses(host);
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
