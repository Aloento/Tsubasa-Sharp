using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Crypto;
using TsubasaSharp.FakeTcp;
using TsubasaSharp.SystemProxy;
using TsubasaSharp.TunnelHost;

namespace TsubasaSharp.Cli;

internal sealed record DoctorOptions(bool Json, bool Check, string? ProfilePath, string? Listen, string Transport, bool Recovery, string? DataDirectory);
internal sealed record DoctorCheck(string Id, string Status, string Code, string Detail, IReadOnlyList<KeyValuePair<string, string>> Data);
internal sealed record DoctorNotRun(string Id, string Status, string Code, string Detail);

internal static class DoctorCommand
{
    private static readonly IReadOnlyList<KeyValuePair<string, string>> NoData = Array.Empty<KeyValuePair<string, string>>();

    private const string Argon2EmptyVectorHex = "907a115508b7acec14018bb840ec9cde066b1182a99971c0a05e1c9f3f6e713b";
    private const string X25519AlicePrivateHex = "77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a";
    private const string X25519BobPublicHex = "de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f";
    private const string X25519SharedHex = "4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742";

    public static int Run(ReadOnlySpan<string> args, TextWriter stdout)
    {
        DoctorOptions options = Parse(args.ToArray());
        var checks = new List<DoctorCheck>
        {
            CheckRuntime(),
            CheckExecutable(),
            CheckProfile(options.ProfilePath),
            CheckListen(options),
            CheckCrypto(),
        };
        if (options.Recovery) checks.Add(CheckRecovery(options.DataDirectory));
        IReadOnlyList<DoctorNotRun> notRun = CreateNotRun();
        DateTimeOffset checkedAt = DateTimeOffset.UtcNow;

        int pass = 0, fail = 0, skipped = 0, runtimeOnly = 0, unavailable = 0;
        foreach (DoctorCheck check in checks)
        {
            if (check.Status == "pass") pass++;
            else if (check.Status == "fail") fail++;
            else skipped++;
        }
        foreach (DoctorNotRun item in notRun)
        {
            if (item.Status == "runtime-only") runtimeOnly++;
            else unavailable++;
        }

        if (options.Json)
        {
            stdout.WriteLine(CliJson.Write(writer => WriteJson(writer, options, checkedAt, checks, notRun, pass, fail, skipped, runtimeOnly, unavailable)));
        }
        else
        {
            WriteText(stdout, options, checkedAt, checks, notRun, pass, fail, skipped, runtimeOnly, unavailable);
        }
        return fail == 0 ? 0 : 1;
    }

    private static DoctorOptions Parse(string[] args)
    {
        bool json = false;
        bool check = false;
        string? profile = null;
        string? listen = null;
        string transport = "udp";
        bool recovery = false;
        string? dataDirectory = null;

        for (int i = 0; i < args.Length; i++)
        {
            string raw = args[i];
            int equals = raw.IndexOf('=');
            string name = equals >= 0 ? raw[..equals] : raw;
            string? inline = equals >= 0 ? raw[(equals + 1)..] : null;
            string TakeValue()
            {
                if (inline is not null) return inline;
                if (i + 1 >= args.Length) throw new CommandLineException($"option {name} requires a value");
                return args[++i];
            }

            switch (name)
            {
                case "--json":
                    if (inline is not null) throw new CommandLineException("--json takes no value");
                    json = true;
                    break;
                case "--check":
                    if (inline is not null) throw new CommandLineException("--check takes no value");
                    check = true;
                    break;
                case "--profile":
                    profile = TakeValue();
                    if (profile.Length == 0) throw new CommandLineException("--profile requires a non-empty path");
                    break;
                case "--listen":
                    listen = TakeValue();
                    ParseListenSyntax(listen, out _, out _);
                    break;
                case "--transport":
                    string value = TakeValue().ToLowerInvariant();
                    if (value != "udp" && value != "tcp")
                        throw new CommandLineException("--transport: expected udp or tcp");
                    transport = value;
                    break;
                case "--recovery":
                    if (inline is not null) throw new CommandLineException("--recovery takes no value");
                    recovery = true;
                    break;
                case "--data-dir":
                    dataDirectory = TakeValue();
                    if (string.IsNullOrWhiteSpace(dataDirectory)) throw new CommandLineException("--data-dir requires a non-empty path");
                    recovery = true;
                    break;
                default:
                    throw new CommandLineException(name.StartsWith('-')
                        ? $"unknown option '{name}' for doctor"
                        : "unexpected argument for doctor");
            }
        }

        return new DoctorOptions(json, check, profile, listen, transport, recovery, dataDirectory);
    }

    private static void ParseListenSyntax(string value, out string host, out int port)
    {
        string portText;
        if (value.StartsWith('[', StringComparison.Ordinal))
        {
            int close = value.IndexOf(']', StringComparison.Ordinal);
            if (close <= 1 || close + 1 >= value.Length || value[close + 1] != ':')
                throw new CommandLineException("--listen: expected HOST:PORT");
            host = value[1..close];
            portText = value[(close + 2)..];
        }
        else
        {
            int colon = value.LastIndexOf(':');
            if (colon <= 0 || colon == value.Length - 1)
                throw new CommandLineException("--listen: expected HOST:PORT");
            host = value[..colon];
            portText = value[(colon + 1)..];
            if (host.Contains(':', StringComparison.Ordinal))
                throw new CommandLineException("--listen: bracket IPv6 hosts, e.g. [::1]:443");
        }

        if (host.Length == 0) throw new CommandLineException("--listen: expected HOST:PORT");
        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
            throw new CommandLineException("--listen: port must be 1..65535");
    }

    private static DoctorCheck CheckRuntime()
    {
        string runtimeForm = CliProductInfo.RuntimeForm;
        string runtimeVersion = CliProductInfo.RuntimeVersion;
        string runtimeIdentifier = CliProductInfo.RuntimeIdentifier;
        string os = CliProductInfo.OperatingSystemName;
        string architecture = CliProductInfo.ArchitectureName;
        var data = Data(
            ("runtimeForm", runtimeForm),
            ("runtimeVersion", runtimeVersion),
            ("runtimeIdentifier", runtimeIdentifier),
            ("os", os),
            ("architecture", architecture));

        if (Environment.Version.Major < 11)
            return Fail("runtime", "E_DOCTOR_RUNTIME_VERSION", "This CLI requires the .NET 11 runtime or newer.", data);
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return Fail("runtime", "E_DOCTOR_PLATFORM_UNSUPPORTED", "This platform is not supported by the CLI runtime (Windows, Linux or macOS).", data);
        if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
            return Fail("runtime", "E_DOCTOR_PLATFORM_ARCHITECTURE", "This CLI requires a 64-bit x64 or arm64 process.", data);

        return Pass("runtime", $"Supported runtime and platform: {runtimeForm} {runtimeVersion} on {os}/{architecture} ({runtimeIdentifier}).", data);
    }

    private static DoctorCheck CheckExecutable()
    {
        string? path = Environment.ProcessPath;
        if (string.IsNullOrEmpty(path))
            return Fail("executable", "E_DOCTOR_EXECUTABLE_MISSING", "The running executable path is unavailable.");
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length == 0) return Fail("executable", "E_DOCTOR_EXECUTABLE_UNREADABLE", "The executable file is empty.", Data(("path", path)));
            return Pass("executable", "The running executable is present and readable.", Data(("path", path)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Fail("executable", "E_DOCTOR_EXECUTABLE_UNREADABLE", $"The running executable could not be read ({ex.GetType().Name}).", Data(("path", path)));
        }
    }

    private static DoctorCheck CheckProfile(string? path)
    {
        if (path is null)
            return Skipped("profile", "No --profile was supplied; profile validation was not requested.");
        try
        {
            ClientProfile profile = new ProfileStore(path).Load();
            FakeTcpCapability capability = FakeTcpCapabilities.Probe();
            string carrier = profile.Carrier switch
            {
                CarrierSelectionMode.Udp => "udp",
                CarrierSelectionMode.FakeTcp => "fake-tcp",
                _ => "auto",
            };
            var data = Data(("path", path), ("carrier", carrier),
                ("fakeTcp", capability.Supported ? "available" : "unavailable"),
                ("fakeTcpDetail", capability.Detail));
            if (profile.Carrier == CarrierSelectionMode.FakeTcp && !capability.Supported)
                return Fail("profile", "E_DOCTOR_PROFILE_TRANSPORT_UNAVAILABLE",
                    "Profile requires the fake-tcp carrier, which is unavailable in this process: " + capability.Detail, data);
            return Pass("profile", "Version-1 client profile is readable and valid.", data);
        }
        catch (ProfileStoreException ex)
        {
            (string code, string detail) = ex.Error switch
            {
                ProfileStoreError.NotFound => ("E_DOCTOR_PROFILE_NOT_FOUND", "Profile file was not found."),
                ProfileStoreError.IoFailure => ("E_DOCTOR_PROFILE_UNREADABLE", "Profile file could not be read."),
                ProfileStoreError.DocumentTooLarge => ("E_DOCTOR_PROFILE_TOO_LARGE", "Profile file exceeds the 16 KiB limit."),
                ProfileStoreError.InvalidJson => ("E_DOCTOR_PROFILE_INVALID_JSON", "Profile file is not valid JSON."),
                ProfileStoreError.InvalidFormat => ("E_DOCTOR_PROFILE_INVALID_FORMAT", "Profile file does not match the version-1 profile envelope."),
                ProfileStoreError.UnsupportedSchema => ("E_DOCTOR_PROFILE_UNSUPPORTED_SCHEMA", "Profile schema is not supported."),
                ProfileStoreError.UnsupportedVersion => ("E_DOCTOR_PROFILE_UNSUPPORTED_VERSION", "Profile version is not supported."),
                ProfileStoreError.InvalidProfile => ("E_DOCTOR_PROFILE_INVALID", "Profile validation failed."),
                _ => ("E_DOCTOR_PROFILE_INVALID", "Profile could not be validated."),
            };
            return Fail("profile", code, detail, Data(("path", path), ("error", ex.Error.ToString())));
        }
        catch (ArgumentException)
        {
            return Fail("profile", "E_DOCTOR_PROFILE_PATH", "Profile path is invalid.", Data(("path", path)));
        }
    }

    private static DoctorCheck CheckListen(DoctorOptions options)
    {
        if (options.Listen is null)
            return Skipped("listen", "No --listen was supplied; listener preflight was not requested.");

        ParseListenSyntax(options.Listen, out string host, out int port);
        IPAddress? address;
        if (host == "*") address = IPAddress.IPv6Any;
        else if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) address = IPAddress.Loopback;
        else if (!IPAddress.TryParse(host, out address)) address = null;

        if (address is null)
        {
            return Fail("listen", "E_DOCTOR_LISTEN_ADDRESS",
                "Listen host must be a numeric IP literal, '*' or 'localhost'; doctor performs no DNS lookup.",
                Data(("transport", options.Transport)));
        }

        var endpoint = new IPEndPoint(address, port);
        bool tcp = options.Transport == "tcp";
        string transportName = options.Transport.ToUpperInvariant();
        var data = Data(("endpoint", endpoint.ToString()), ("transport", options.Transport));
        try
        {
            using var socket = new Socket(address.AddressFamily, tcp ? SocketType.Stream : SocketType.Dgram, tcp ? ProtocolType.Tcp : ProtocolType.Udp);
            if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.Equals(IPAddress.IPv6Any))
                socket.DualMode = true;
            if (OperatingSystem.IsWindows()) socket.ExclusiveAddressUse = true;
            socket.Bind(endpoint);
            if (tcp) socket.Listen(1);
            return Pass("listen", $"Listen endpoint {endpoint} is valid and bindable for {transportName} at check time.", data);
        }
        catch (SocketException ex)
        {
            string code = ex.SocketErrorCode switch
            {
                SocketError.AddressAlreadyInUse => "E_DOCTOR_LISTEN_IN_USE",
                SocketError.AccessDenied => "E_DOCTOR_LISTEN_PERMISSION",
                SocketError.AddressNotAvailable => "E_DOCTOR_LISTEN_ADDRESS_UNAVAILABLE",
                _ => "E_DOCTOR_LISTEN_UNAVAILABLE",
            };
            return Fail("listen", code, $"Cannot bind {transportName} {endpoint}: {ex.SocketErrorCode}.", data);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return Fail("listen", "E_DOCTOR_LISTEN_UNAVAILABLE", $"Cannot bind {transportName} {endpoint}: {ex.GetType().Name}.", data);
        }
    }

    private static DoctorCheck CheckCrypto()
    {
        string stage = "setup";
        try
        {
            stage = "Argon2id";
            byte[] derived = PasswordKeyDerivation.DerivePsk(string.Empty);
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(derived, Convert.FromHexString(Argon2EmptyVectorHex)))
                    return CryptoFailure(stage);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(derived);
            }

            stage = "X25519";
            byte[] shared = X25519Agreement.DeriveSharedSecret(
                Convert.FromHexString(X25519AlicePrivateHex),
                Convert.FromHexString(X25519BobPublicHex));
            if (!CryptographicOperations.FixedTimeEquals(shared, Convert.FromHexString(X25519SharedHex)))
                return CryptoFailure(stage);

            stage = "AES-256-GCM";
            byte[] key = new byte[Aes256GcmKey.KeySize];
            for (int i = 0; i < key.Length; i++) key[i] = (byte)i;
            byte[] nonce = new byte[Aes256GcmKey.NonceSize];
            for (int i = 0; i < nonce.Length; i++) nonce[i] = (byte)(0xa0 + i);
            byte[] plaintext = "tsubasa-sharp doctor self-test"u8.ToArray();
            byte[] associatedData = "tsubasa-sharp.doctor.v1"u8.ToArray();
            byte[] ciphertext = new byte[plaintext.Length];
            byte[] tag = new byte[Aes256GcmKey.TagSize];
            byte[] recovered = new byte[plaintext.Length];
            using (var aead = new Aes256GcmKey(key))
            {
                aead.Seal(nonce, plaintext, ciphertext, tag, associatedData);
                aead.Open(nonce, ciphertext, tag, recovered, associatedData);
            }
            if (!CryptographicOperations.FixedTimeEquals(recovered, plaintext)) return CryptoFailure(stage);

            var data = Data(
                ("aeadBackend", Aes256GcmKey.ActiveBackend),
                ("nativeAead", Aes256GcmKey.NativeAvailable ? "available" : "unavailable"),
                ("x25519Backend", X25519Agreement.BuiltInSupported ? "builtin" : "portable"),
                ("argon2id", "RFC 9106 vector passed"));
            return Pass("crypto", "Required primitives passed embedded self-tests: Argon2id KDF, X25519 agreement and AES-256-GCM seal/open.", data);
        }
        catch (Exception ex)
        {
            return Fail("crypto", "E_DOCTOR_CRYPTO_SELFTEST", $"Crypto self-test failed during {stage}: {ex.GetType().Name}.", Data(("stage", stage)));
        }
    }

    private static DoctorCheck CryptoFailure(string stage) =>
        Fail("crypto", "E_DOCTOR_CRYPTO_SELFTEST", $"Crypto self-test vector mismatch during {stage}.", Data(("stage", stage)));

    private static DoctorCheck CheckRecovery(string? dataDirectory)
    {
        string directory;
        string journalFileName;
        try
        {
            string defaultJournal = TunnelJournalStore.GetDefaultPath();
            journalFileName = Path.GetFileName(defaultJournal);
            if (string.IsNullOrEmpty(journalFileName)) throw new InvalidOperationException("The default journal file name is unavailable.");
            directory = dataDirectory is null
                ? Path.GetDirectoryName(defaultJournal) ?? throw new InvalidOperationException("The default journal directory is unavailable.")
                : Path.GetFullPath(dataDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Fail("recovery", "E_DOCTOR_RECOVERY_DATA_DIRECTORY",
                "The recovery data directory could not be resolved. Supply a valid local directory with --data-dir. No files were changed.",
                Data(("dataDirectory", dataDirectory ?? string.Empty)));
        }

        var journalStore = new TunnelJournalStore(Path.Combine(directory, journalFileName));
        var ledgerStore = new SystemProxyLedgerStore(directory);
        string journalState = InspectJournal(journalStore);
        string ledgerState = InspectLedger(ledgerStore);
        var data = Data(
            ("dataDirectory", ledgerStore.DirectoryPath),
            ("tunnelJournal", journalState),
            ("systemProxyLedger", ledgerState));

        if (journalState == "corrupt" || ledgerState == "corrupt")
            return Fail("recovery", "E_DOCTOR_RECOVERY_CORRUPT",
                "A tunnel recovery journal or system-proxy restore ledger is corrupt or has an unsupported format. Preserve the file for manual recovery and do not delete it. This check was read-only and changed nothing.", data);
        if (journalState == "unreadable" || ledgerState == "unreadable")
            return Fail("recovery", "E_DOCTOR_RECOVERY_UNREADABLE",
                "A tunnel recovery journal or system-proxy restore ledger exists but could not be read. Check file permissions and preserve the file. This check was read-only and changed nothing.", data);
        if (journalState == "present" || ledgerState == "present")
            return Fail("recovery", "E_DOCTOR_RECOVERY_PENDING",
                "A tunnel recovery journal or system-proxy restore ledger is present. This can be normal while a capture is active; stop capture and run the check again. If the file remains after a clean stop, recovery may be required: preserve it and follow the recovery guidance. This check was read-only and changed nothing.", data);
        return Pass("recovery",
            "No tunnel recovery journal or system-proxy restore ledger was found. Only local recovery artifact files were inspected; live OS routes, DNS, and proxy settings were not checked.", data);
    }

    private static string GetArtifactPresence(string path)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            return (attributes & FileAttributes.Directory) != 0 ? "unreadable" : "present";
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return "absent";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return "unreadable";
        }
    }

    private static string InspectJournal(TunnelJournalStore store)
    {
        string presence = GetArtifactPresence(store.FilePath);
        if (presence != "present") return presence;
        try
        {
            return store.Read() is null ? "absent" : "present";
        }
        catch (TunnelHostException ex)
        {
            return ex.Code == TunnelHostErrorCode.JournalCorrupt ? "corrupt" : "unreadable";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return "unreadable";
        }
    }

    private static string InspectLedger(SystemProxyLedgerStore store)
    {
        string presence = GetArtifactPresence(store.LedgerPath);
        if (presence != "present") return presence;
        try
        {
            return store.Read() is null ? "absent" : "present";
        }
        catch (SystemProxyException ex)
        {
            return ex.Code == SystemProxyErrorCode.LedgerCorrupt ? "corrupt" : "unreadable";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return "unreadable";
        }
    }

    private static IReadOnlyList<DoctorNotRun> CreateNotRun() => new[]
    {
        new DoctorNotRun("service", "runtime-only", "E_DOCTOR_RUNTIME_ONLY",
            "Service unit, installed state and liveness require a running service; this preflight does not query systemd."),
        new DoctorNotRun("clock-skew", "runtime-only", "E_DOCTOR_RUNTIME_ONLY",
            "Handshake clock skew (+/-120 s) requires a live peer handshake; not checked offline."),
        new DoctorNotRun("look-site", "runtime-only", "E_DOCTOR_RUNTIME_ONLY",
            "Look-site reachability and calibration need network probing and installed configuration; this offline check does not probe the network."),
        new DoctorNotRun("local-handshake", "runtime-only", "E_DOCTOR_RUNTIME_ONLY",
            "A local handshake and data round-trip need a running server, credentials and a selected carrier; not executed here."),
        new DoctorNotRun("listener-health", "runtime-only", "E_DOCTOR_RUNTIME_ONLY",
            "The bind preflight only checks availability at check time; it does not prove a service is listening or serving."),
        new DoctorNotRun("tun", "unavailable", "E_DOCTOR_UNAVAILABLE",
            "TUN and carrier loopback checks are not available in this CLI and require platform adapters and privileges."),
        new DoctorNotRun("route-dns-proxy-residue", "unavailable", "E_DOCTOR_UNAVAILABLE",
            "Live OS route, DNS and system-proxy residue comparison is unavailable in this CLI and requires privileged platform adapters; --recovery only inspects local recovery artifact files."),
        new DoctorNotRun("install-permissions", "unavailable", "E_DOCTOR_UNAVAILABLE",
            "Installed file ownership and permission audit is not implemented; it needs concrete paths selected by setup/install."),
    };

    private static void WriteJson(
        Utf8JsonWriter writer,
        DoctorOptions options,
        DateTimeOffset checkedAt,
        IReadOnlyList<DoctorCheck> checks,
        IReadOnlyList<DoctorNotRun> notRun,
        int pass,
        int fail,
        int skipped,
        int runtimeOnly,
        int unavailable)
    {
        writer.WriteStartObject();
        writer.WriteString("schema", "tsubasa-sharp.doctor");
        writer.WriteNumber("v", 1);
        writer.WriteString("mode", "preflight");
        writer.WriteBoolean("ok", fail == 0);
        writer.WriteBoolean("complete", false);
        writer.WriteBoolean("check", options.Check);
        writer.WriteString("checkedAt", CliJson.UtcTimestamp(checkedAt));
        writer.WriteStartObject("summary");
        writer.WriteNumber("pass", pass);
        writer.WriteNumber("fail", fail);
        writer.WriteNumber("skipped", skipped);
        writer.WriteNumber("runtimeOnly", runtimeOnly);
        writer.WriteNumber("unavailable", unavailable);
        writer.WriteEndObject();
        writer.WriteStartArray("checks");
        foreach (DoctorCheck check in checks)
        {
            writer.WriteStartObject();
            writer.WriteString("id", check.Id);
            writer.WriteString("status", check.Status);
            writer.WriteString("code", check.Code);
            writer.WriteString("detail", check.Detail);
            writer.WriteStartObject("data");
            foreach (KeyValuePair<string, string> pair in check.Data) writer.WriteString(pair.Key, pair.Value);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteStartArray("notRun");
        foreach (DoctorNotRun item in notRun)
        {
            writer.WriteStartObject();
            writer.WriteString("id", item.Id);
            writer.WriteString("status", item.Status);
            writer.WriteString("code", item.Code);
            writer.WriteString("detail", item.Detail);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteText(
        TextWriter writer,
        DoctorOptions options,
        DateTimeOffset checkedAt,
        IReadOnlyList<DoctorCheck> checks,
        IReadOnlyList<DoctorNotRun> notRun,
        int pass,
        int fail,
        int skipped,
        int runtimeOnly,
        int unavailable)
    {
        writer.WriteLine("schema: tsubasa-sharp.doctor");
        writer.WriteLine("v: 1");
        writer.WriteLine("mode: preflight");
        writer.WriteLine($"ok: {(fail == 0 ? "true" : "false")}");
        writer.WriteLine("complete: false");
        writer.WriteLine($"check: {(options.Check ? "true" : "false")}");
        writer.WriteLine($"checkedAt: {CliJson.UtcTimestamp(checkedAt)}");
        writer.WriteLine("checks:");
        foreach (DoctorCheck check in checks)
        {
            writer.WriteLine($"  [{check.Status}] {check.Id} ({check.Code}): {check.Detail}");
            foreach (KeyValuePair<string, string> pair in check.Data)
                writer.WriteLine($"    {pair.Key}: {pair.Value}");
        }
        writer.WriteLine("notRun (not counted as pass):");
        foreach (DoctorNotRun item in notRun)
            writer.WriteLine($"  [{item.Status}] {item.Id} ({item.Code}): {item.Detail}");
        writer.WriteLine("summary:");
        writer.WriteLine($"  pass: {pass}");
        writer.WriteLine($"  fail: {fail}");
        writer.WriteLine($"  skipped: {skipped}");
        writer.WriteLine($"  runtimeOnly: {runtimeOnly}");
        writer.WriteLine($"  unavailable: {unavailable}");
    }

    private static IReadOnlyList<KeyValuePair<string, string>> Data(params (string Key, string Value)[] pairs)
    {
        var list = new List<KeyValuePair<string, string>>(pairs.Length);
        foreach ((string key, string value) in pairs) list.Add(new KeyValuePair<string, string>(key, value));
        return list;
    }

    private static DoctorCheck Pass(string id, string detail, IReadOnlyList<KeyValuePair<string, string>>? data = null) =>
        new(id, "pass", "E_DOCTOR_OK", detail, data ?? NoData);

    private static DoctorCheck Fail(string id, string code, string detail, IReadOnlyList<KeyValuePair<string, string>>? data = null) =>
        new(id, "fail", code, detail, data ?? NoData);

    private static DoctorCheck Skipped(string id, string detail) =>
        new(id, "skipped", "E_DOCTOR_NOT_REQUESTED", detail, NoData);

    public static void WriteHelp(TextWriter writer)
    {
        writer.WriteLine("Usage: tsubasa-sharp doctor [--json] [--check] [--profile PATH] [--listen HOST:PORT] [--transport udp|tcp]");
        writer.WriteLine("                           [--recovery [--data-dir PATH]]");
        writer.WriteLine("");
        writer.WriteLine("Run an offline preflight only. With no options it checks runtime/platform, executable readability,");
        writer.WriteLine("and embedded crypto self-tests (Argon2id KDF, X25519 agreement, AES-256-GCM). Optional checks:");
        writer.WriteLine("  --profile PATH       Load and strictly validate an existing version-1 client profile via ProfileStore.");
        writer.WriteLine("                       The profile's named password environment variable is never read or printed.");
        writer.WriteLine("  --listen HOST:PORT   Validate the listen host (numeric IP, '*' or localhost; no DNS lookup) and try to bind it.");
        writer.WriteLine("  --transport MODE     udp (default) or tcp for the --listen bind preflight. Port must be 1..65535.");
        writer.WriteLine("  --recovery           Add a read-only local filesystem check for a pending TUN recovery journal or");
        writer.WriteLine("                       system-proxy restore ledger. It never restores, deletes or changes files.");
        writer.WriteLine("  --data-dir PATH      Check PATH for those recovery artifacts and imply --recovery. Without it, the");
        writer.WriteLine("                       desktop data directory (honoring TSUBASA_ELEVATION_DATA_DIR) is inspected.");
        writer.WriteLine("  --json               Print one UTF-8 JSON object instead of text. Text and JSON expose the same fields.");
        writer.WriteLine("  --check              Select report-only automation mode (sets check=true); this mode never prompts or repairs.");
        writer.WriteLine("");
        writer.WriteLine("Exit codes (both forms): 0 = every executed check passed; 1 = at least one executed check failed; 2 = usage error.");
        writer.WriteLine("The report always has mode=preflight, complete=false and ok based only on executed checks (pass/fail/skipped).");
        writer.WriteLine("NotRun lists checks that were not executed and never counts them as pass: runtime-only = service, clock-skew,");
        writer.WriteLine("look-site, local-handshake, listener-health; unavailable = tun, route-dns-proxy-residue, install-permissions.");
        writer.WriteLine("A successful bind only proves availability at check time, not listener health; no network, systemd, privileged");
        writer.WriteLine("or TUN checks are performed. Even with --recovery, only artifact files are inspected: live OS routes, DNS,");
        writer.WriteLine("proxy settings and active capture ownership are not verified. Config errors use stable codes and omit raw contents.");
        writer.WriteLine("Recovery check status: pass = neither file exists; fail E_DOCTOR_RECOVERY_PENDING = valid artifact(s) present");
        writer.WriteLine("(normal while capture is active; stop capture and rerun); fail E_DOCTOR_RECOVERY_CORRUPT/UNREADABLE =");
        writer.WriteLine("preserve the files; fail E_DOCTOR_RECOVERY_DATA_DIRECTORY = path could not be resolved. All checks are read-only.");
        writer.WriteLine("");
        writer.WriteLine("JSON shape: {schema:'tsubasa-sharp.doctor', v:1, mode:'preflight', ok, complete:false, check, checkedAt,");
        writer.WriteLine("  summary:{pass,fail,skipped,runtimeOnly,unavailable}, checks:[{id,status:'pass|fail|skipped',code,detail,data}],");
        writer.WriteLine("  notRun:[{id,status:'runtime-only|unavailable',code,detail}]}.");
    }
}
