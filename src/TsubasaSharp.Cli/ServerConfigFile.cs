using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Protocol;
using TsubasaSharp.Share;
using TsubasaSharp.Tun.Runtime;

namespace TsubasaSharp.Cli;

/// <summary>Strict v1 server configuration shared by setup and serve. Instances contain a password: never log them.</summary>
internal sealed record ServerConfigFile(ShareProfile Profile, IPAddress ListenAddress, int ListenPort, CarrierSelectionMode Transport = CarrierSelectionMode.Auto, ServerVpnConfigFile? Vpn = null, PostQuantumPolicy PostQuantum = PostQuantumPolicy.Opportunistic, IPEndPoint? LookSite = null, string? LookShapePath = null)
{
    public const string Schema = "tsubasa-sharp.server.config";
    public const int Version = 1;
    public const int MaxBytes = 64 * 1024;

    private static readonly string[] RootProperties =
    [
        "schema", "version", "mode", "transport", "listen", "advertise", "name", "password",
        "fecGeneration", "fecRepairs", "harq", "reorder", "obfsPrefix", "vpn",
        "postQuantum", "lookSite", "lookShapePath",
    ];
    private static readonly string[] OptionalRootProperties = ["transport", "vpn", "postQuantum", "lookSite", "lookShapePath"];

    private static readonly string[] EndpointProperties = ["host", "port"];

    public IPEndPoint ListenEndpoint => new(ListenAddress, ListenPort);

    public string ListenText => FormatEndpoint(ListenEndpoint);

    public string AdvertiseText => Profile.FormatServerEndpoint();

    public static ServerConfigFile Create(ShareProfile profile, IPEndPoint listen, CarrierSelectionMode transport = CarrierSelectionMode.Auto, ServerVpnConfigFile? vpn = null, PostQuantumPolicy postQuantum = PostQuantumPolicy.Opportunistic, IPEndPoint? lookSite = null, string? lookShapePath = null)
    {
        ValidateProfile(profile);
        if (listen.Port is < 1 or > 65535)
            throw new CliOperationException("E_SERVER_CONFIG_INVALID", "server config listen port must be 1..65535.");
        if (!Enum.IsDefined(transport))
            throw new CliOperationException("E_SERVER_CONFIG_INVALID", "transport must be udp, fake-tcp or auto.");
        if (!Enum.IsDefined(postQuantum))
            throw Invalid("postQuantum must be off, auto or require.");
        if (lookSite is not null)
        {
            if (lookSite.Port is < 1 or > 65535)
                throw Invalid("lookSite port must be in 1..65535.");
            if (profile.ObfsPrefix != ObfsPrefix.Off)
                throw Invalid("lookSite (QUIC look) cannot be combined with obfsPrefix; QUIC look replaces outer OBFS and requires obfsPrefix 'off'.");
            if (transport == CarrierSelectionMode.FakeTcp)
                throw Invalid("lookSite (QUIC look) is only available on the UDP carrier; transport cannot be fake-tcp (use udp or auto).");
        }
        if (lookShapePath is not null)
        {
            if (lookSite is null)
                throw Invalid("lookShapePath requires lookSite (QUIC look).");
            if (string.IsNullOrWhiteSpace(lookShapePath) || lookShapePath.Contains('\0', StringComparison.Ordinal))
                throw Invalid("lookShapePath must be a non-empty file path.");
        }
        ShareProfile effective = profile.Carrier == transport
            ? profile
            : new ShareProfile
            {
                Name = profile.Name,
                ServerHost = profile.ServerHost,
                ServerPort = profile.ServerPort,
                FecGeneration = profile.FecGeneration,
                FecRepairs = profile.FecRepairs,
                Harq = profile.Harq,
                Reorder = profile.Reorder,
                ObfsPrefix = profile.ObfsPrefix,
                Carrier = transport,
                UpstreamStreams = profile.UpstreamStreams,
                LookName = profile.LookName,
                PasswordEnvironmentVariable = profile.PasswordEnvironmentVariable,
                Password = profile.Password,
            };
        // A server config created without an explicit vpn block gets the default Layer 3 gateway so
        // plain "serve" and setup-generated configs are Layer 3 ready out of the box.
        return new ServerConfigFile(effective, listen.Address, listen.Port, transport, vpn ?? ServerVpnConfigFile.CreateDefault(), postQuantum, lookSite, lookShapePath);
    }

    public static ServerConfigFile Load(string path)
    {
        byte[] bytes;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaxBytes)
                throw new CliOperationException("E_SERVER_CONFIG_TOO_LARGE", $"server config exceeds the {MaxBytes}-byte limit.");
            bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
        }
        catch (CliOperationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new CliOperationException("E_SERVER_CONFIG_NOT_FOUND", $"server config not found: '{path}'.");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or NotSupportedException)
        {
            throw new CliOperationException("E_SERVER_CONFIG_UNREADABLE", $"server config could not be read: '{path}' ({ex.GetType().Name}).");
        }

        string json;
        try
        {
            json = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new CliOperationException("E_SERVER_CONFIG_INVALID", "server config is not valid UTF-8.");
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 16,
            });
            return Parse(document.RootElement);
        }
        catch (JsonException)
        {
            throw new CliOperationException("E_SERVER_CONFIG_INVALID", "server config is not valid JSON.");
        }
    }

    public string Serialize()
    {
        return CliJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("schema", Schema);
            writer.WriteNumber("version", Version);
            writer.WriteString("mode", "relay");
            writer.WriteString("transport", TransportToText(Transport));
            writer.WritePropertyName("listen");
            writer.WriteStartObject();
            writer.WriteString("host", ListenAddress.ToString());
            writer.WriteNumber("port", ListenPort);
            writer.WriteEndObject();
            writer.WritePropertyName("advertise");
            writer.WriteStartObject();
            writer.WriteString("host", Profile.ServerHost);
            writer.WriteNumber("port", Profile.ServerPort);
            writer.WriteEndObject();
            writer.WriteString("name", Profile.Name);
            writer.WriteString("password", Profile.Password);
            writer.WriteNumber("fecGeneration", Profile.FecGeneration);
            writer.WriteNumber("fecRepairs", Profile.FecRepairs);
            writer.WriteBoolean("harq", Profile.Harq);
            writer.WriteBoolean("reorder", Profile.Reorder);
            writer.WriteString("obfsPrefix", ObfsPrefixToText(Profile.ObfsPrefix));
            if (PostQuantum != PostQuantumPolicy.Opportunistic) writer.WriteString("postQuantum", PostQuantumToText(PostQuantum));
            if (LookSite is not null) writer.WriteString("lookSite", FormatEndpoint(LookSite));
            if (LookShapePath is not null) writer.WriteString("lookShapePath", LookShapePath);
            if (Vpn is not null) WriteVpn(writer, Vpn);
            writer.WriteEndObject();
        });
    }

    public void Save(string path, bool overwrite)
    {
        string json = Serialize();
        CliSecureFile.WriteAtomic(path, json + "\n", overwrite, aclPolicy: CliFileAclPolicy.ServerConfig);
    }

    /// <summary>Offline HOST:PORT parser for local listeners. Uses IP literals, '*' or 'localhost' only (never DNS).</summary>
    public static IPEndPoint ParseListenEndpoint(string value)
    {
        string host;
        string portText;
        if (value.StartsWith('[', StringComparison.Ordinal))
        {
            int close = value.IndexOf(']', StringComparison.Ordinal);
            if (close <= 1 || close + 1 >= value.Length || value[close + 1] != ':')
                throw new CliOperationException("E_SERVER_CONFIG_INVALID", "listen must be HOST:PORT; bracket IPv6 literals.");
            host = value[1..close];
            portText = value[(close + 2)..];
        }
        else
        {
            int colon = value.LastIndexOf(':');
            if (colon <= 0 || colon == value.Length - 1)
                throw new CliOperationException("E_SERVER_CONFIG_INVALID", "listen must be HOST:PORT.");
            host = value[..colon];
            portText = value[(colon + 1)..];
            if (host.Contains(':', StringComparison.Ordinal))
                throw new CliOperationException("E_SERVER_CONFIG_INVALID", "listen: bracket IPv6 hosts, e.g. [::1]:port.");
        }

        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
            throw new CliOperationException("E_SERVER_CONFIG_INVALID", "listen port must be in 1..65535.");

        IPAddress address;
        if (host == "*") address = IPAddress.IPv6Any;
        else if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) address = IPAddress.Loopback;
        else if (IPAddress.TryParse(host, out IPAddress? parsed) && !host.Contains('%', StringComparison.Ordinal)) address = parsed;
        else throw new CliOperationException("E_SERVER_CONFIG_INVALID", "listen host must be an IP literal, '*' or 'localhost'.");

        return new IPEndPoint(address, port);
    }

    public static string FormatEndpoint(IPEndPoint endpoint) => endpoint.AddressFamily == AddressFamily.InterNetworkV6
        ? $"[{endpoint.Address}]:{endpoint.Port}"
        : $"{endpoint.Address}:{endpoint.Port}";

    private static ServerConfigFile Parse(JsonElement root)
    {
        Dictionary<string, JsonElement> values = ReadObject(root, RootProperties, "server config", OptionalRootProperties);
        if (RequireString(values, "schema", "schema") != Schema)
            throw Invalid("server config schema must be '" + Schema + "'.");
        if (RequireInt(values, "version", "version") != Version)
            throw Invalid("server config version must be 1.");
        if (RequireString(values, "mode", "mode") != "relay")
            throw Invalid("server config mode must be 'relay'.");
        CarrierSelectionMode transport = values.TryGetValue("transport", out _)
            ? ParseTransport(RequireString(values, "transport", "transport"))
            : CarrierSelectionMode.Auto;

        Dictionary<string, JsonElement> listenValues = ReadObject(values["listen"], EndpointProperties, "listen");
        string listenHost = RequireString(listenValues, "host", "listen.host");
        int listenPort = RequireInt(listenValues, "port", "listen.port");
        IPAddress listenAddress = ParseListenHostOnly(listenHost);
        if (listenPort is < 1 or > 65535) throw Invalid("listen.port must be in 1..65535.");

        Dictionary<string, JsonElement> advertiseValues = ReadObject(values["advertise"], EndpointProperties, "advertise");
        string advertiseHost = RequireString(advertiseValues, "host", "advertise.host");
        int advertisePort = RequireInt(advertiseValues, "port", "advertise.port");

        string name = RequireString(values, "name", "name");
        string password = RequireString(values, "password", "password");
        int fecGeneration = RequireInt(values, "fecGeneration", "fecGeneration");
        int fecRepairs = RequireInt(values, "fecRepairs", "fecRepairs");
        bool harq = RequireBool(values, "harq", "harq");
        bool reorder = RequireBool(values, "reorder", "reorder");
        ObfsPrefix obfs = ParseObfsPrefix(RequireString(values, "obfsPrefix", "obfsPrefix"));
        // Configs written before the vpn block existed are upgraded to the same default gateway.
        ServerVpnConfigFile vpn = values.TryGetValue("vpn", out JsonElement vpnElement)
            ? ParseVpn(vpnElement)
            : ServerVpnConfigFile.CreateDefault();
        PostQuantumPolicy postQuantum = values.TryGetValue("postQuantum", out _)
            ? ParsePostQuantum(RequireString(values, "postQuantum", "postQuantum"))
            : PostQuantumPolicy.Opportunistic;
        IPEndPoint? lookSite = values.TryGetValue("lookSite", out _)
            ? ParseLookSite(RequireString(values, "lookSite", "lookSite"))
            : null;
        string? lookShapePath = values.TryGetValue("lookShapePath", out _)
            ? RequireString(values, "lookShapePath", "lookShapePath")
            : null;

        var profile = new ShareProfile
        {
            Name = name,
            ServerHost = advertiseHost,
            ServerPort = advertisePort,
            FecGeneration = fecGeneration,
            FecRepairs = fecRepairs,
            Harq = harq,
            Reorder = reorder,
            ObfsPrefix = obfs,
            Password = password,
            Carrier = transport,
        };
        return Create(profile, new IPEndPoint(listenAddress, listenPort), transport, vpn, postQuantum, lookSite, lookShapePath);
    }

    internal static IPEndPoint ParseLookSite(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw Invalid("lookSite must be HOST:PORT.");
        string host;
        string portText;
        if (value.StartsWith('[', StringComparison.Ordinal))
        {
            int close = value.IndexOf(']', StringComparison.Ordinal);
            if (close <= 1 || close + 1 >= value.Length || value[close + 1] != ':')
                throw Invalid("lookSite must be HOST:PORT; bracket IPv6 literals.");
            host = value[1..close];
            portText = value[(close + 2)..];
        }
        else
        {
            int colon = value.LastIndexOf(':');
            if (colon <= 0 || colon == value.Length - 1) throw Invalid("lookSite must be HOST:PORT.");
            host = value[..colon];
            portText = value[(colon + 1)..];
            if (host.Contains(':', StringComparison.Ordinal)) throw Invalid("lookSite: bracket IPv6 hosts, e.g. [::1]:port.");
        }
        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
            throw Invalid("lookSite port must be in 1..65535.");
        if (host == "*" || host.Any(char.IsWhiteSpace) || host.Contains('%', StringComparison.Ordinal))
            throw Invalid("lookSite host must be a DNS name or an IP literal without a scope id.");
        if (IPAddress.TryParse(host, out IPAddress? literal)) return new IPEndPoint(literal, port);
        IPAddress[] addresses;
        try
        {
            addresses = global::System.Net.Dns.GetHostAddresses(host);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            throw Invalid("lookSite host could not be resolved.");
        }
        IPAddress? chosen = null;
        foreach (IPAddress candidate in addresses)
        {
            if (candidate.AddressFamily == AddressFamily.InterNetwork) { chosen = candidate; break; }
        }
        chosen ??= addresses.Length > 0 ? addresses[0] : null;
        if (chosen is null) throw Invalid("lookSite host could not be resolved.");
        return new IPEndPoint(chosen, port);
    }

    public static PostQuantumPolicy ParsePostQuantum(string value) => value switch
    {
        "off" => PostQuantumPolicy.Disabled,
        "auto" => PostQuantumPolicy.Opportunistic,
        "require" => PostQuantumPolicy.Required,
        _ => throw Invalid("postQuantum must be off, auto or require."),
    };

    public static string PostQuantumToText(PostQuantumPolicy value) => value switch
    {
        PostQuantumPolicy.Disabled => "off",
        PostQuantumPolicy.Opportunistic => "auto",
        PostQuantumPolicy.Required => "require",
        _ => throw Invalid("postQuantum must be off, auto or require."),
    };

    private static IPAddress ParseListenHostOnly(string host)
    {
        if (host == "*") return IPAddress.IPv6Any;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return IPAddress.Loopback;
        if (IPAddress.TryParse(host, out IPAddress? parsed) && !host.Contains('%', StringComparison.Ordinal)) return parsed;
        throw Invalid("listen.host must be an IP literal, '*' or 'localhost'.");
    }

    private static void ValidateProfile(ShareProfile profile)
    {
        try
        {
            profile.Validate();
        }
        catch (ShareUriException ex)
        {
            throw Invalid($"server configuration validation failed ({ex.Error}).");
        }
    }

    private static Dictionary<string, JsonElement> ReadObject(JsonElement element, string[] properties, string scope, string[]? optional = null)
    {
        if (element.ValueKind != JsonValueKind.Object) throw Invalid($"{scope} must be a JSON object.");
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!properties.Contains(property.Name, StringComparer.Ordinal))
                throw Invalid($"{scope} contains an unknown property.");
            if (!values.TryAdd(property.Name, property.Value))
                throw Invalid($"{scope} contains a duplicate property.");
        }

        foreach (string expected in properties)
            if (!values.ContainsKey(expected) && (optional is null || !optional.Contains(expected, StringComparer.Ordinal)))
                throw Invalid($"{scope} is missing required property '{expected}'.");
        return values;
    }

    private static string RequireString(Dictionary<string, JsonElement> values, string key, string field)
    {
        JsonElement value = values[key];
        if (value.ValueKind != JsonValueKind.String) throw Invalid($"{field} must be a string.");
        return value.GetString()!;
    }

    private static int RequireInt(Dictionary<string, JsonElement> values, string key, string field)
    {
        JsonElement value = values[key];
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int parsed) ||
            !string.Equals(value.GetRawText(), parsed.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
            throw Invalid($"{field} must be an integer.");
        return parsed;
    }

    private static bool RequireBool(Dictionary<string, JsonElement> values, string key, string field)
    {
        JsonElement value = values[key];
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid($"{field} must be a boolean.");
        return value.GetBoolean();
    }

    private static ObfsPrefix ParseObfsPrefix(string value) => value switch
    {
        "off" => ObfsPrefix.Off,
        "tls" => ObfsPrefix.Tls,
        "random" => ObfsPrefix.Random,
        _ => throw Invalid("obfsPrefix must be off, tls, or random."),
    };

    public static string ObfsPrefixToText(ObfsPrefix value) => value switch
    {
        ObfsPrefix.Off => "off",
        ObfsPrefix.Tls => "tls",
        ObfsPrefix.Random => "random",
        _ => "off",
    };

    public static string TransportToText(CarrierSelectionMode value) => value switch
    {
        CarrierSelectionMode.Udp => "udp",
        CarrierSelectionMode.FakeTcp => "fake-tcp",
        CarrierSelectionMode.Auto => "auto",
        _ => throw Invalid("transport must be udp, fake-tcp or auto."),
    };

    public static CarrierSelectionMode ParseTransport(string value) => value switch
    {
        "udp" => CarrierSelectionMode.Udp,
        "fake-tcp" => CarrierSelectionMode.FakeTcp,
        "auto" => CarrierSelectionMode.Auto,
        _ => throw Invalid("transport must be udp, fake-tcp or auto."),
    };

    private static readonly string[] VpnProperties =
    [
        "forwarder", "clientNetworks", "allowedNetworks", "localAddresses", "mtu",
        "maxPacketBytes", "maxSessions", "enableIcmpEcho", "enableIpv6", "dnsUpstream",
    ];
    private static readonly string[] OptionalVpnProperties = ["enableIpv6", "dnsUpstream"];

    private static ServerVpnConfigFile ParseVpn(JsonElement element)
    {
        Dictionary<string, JsonElement> values = ReadObject(element, VpnProperties, "vpn", OptionalVpnProperties);
        string forwarder = RequireString(values, "forwarder", "vpn.forwarder");
        if (forwarder != ServerVpnConfigFile.UserspaceForwarder)
            throw Invalid("vpn.forwarder must be 'userspace'.");
        string[] clientNetworks = RequireStringArray(values["clientNetworks"], "vpn.clientNetworks", 256);
        string[] allowedNetworks = RequireStringArray(values["allowedNetworks"], "vpn.allowedNetworks", 256);
        string[] localAddresses = RequireStringArray(values["localAddresses"], "vpn.localAddresses", 256);
        bool enableIpv6 = !values.TryGetValue("enableIpv6", out _) || RequireBool(values, "enableIpv6", "vpn.enableIpv6");
        string[]? dnsUpstream = values.TryGetValue("dnsUpstream", out JsonElement dnsElement)
            ? RequireStringArray(dnsElement, "vpn.dnsUpstream", 8)
            : null;
        var vpn = new ServerVpnConfigFile(
            clientNetworks,
            allowedNetworks,
            localAddresses,
            forwarder,
            RequireInt(values, "mtu", "vpn.mtu"),
            RequireInt(values, "maxPacketBytes", "vpn.maxPacketBytes"),
            RequireInt(values, "maxSessions", "vpn.maxSessions"),
            RequireBool(values, "enableIcmpEcho", "vpn.enableIcmpEcho"),
            enableIpv6,
            dnsUpstream);
        try
        {
            vpn.Validate();
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            throw Invalid("vpn configuration is invalid: " + ex.Message);
        }
        return vpn;
    }

    private static void WriteVpn(Utf8JsonWriter writer, ServerVpnConfigFile vpn)
    {
        writer.WritePropertyName("vpn");
        writer.WriteStartObject();
        writer.WriteString("forwarder", vpn.Forwarder);
        WriteStringArray(writer, "clientNetworks", vpn.ClientNetworks);
        WriteStringArray(writer, "allowedNetworks", vpn.AllowedNetworks);
        WriteStringArray(writer, "localAddresses", vpn.LocalAddresses);
        writer.WriteNumber("mtu", vpn.Mtu);
        writer.WriteNumber("maxPacketBytes", vpn.MaxPacketBytes);
        writer.WriteNumber("maxSessions", vpn.MaxSessions);
        writer.WriteBoolean("enableIcmpEcho", vpn.EnableIcmpEcho);
        writer.WriteBoolean("enableIpv6", vpn.EnableIpv6);
        if (vpn.DnsUpstream is not null) WriteStringArray(writer, "dnsUpstream", vpn.DnsUpstream);
        writer.WriteEndObject();
    }

    private static void WriteStringArray(Utf8JsonWriter writer, string name, IReadOnlyList<string> values)
    {
        writer.WritePropertyName(name);
        writer.WriteStartArray();
        foreach (string value in values) writer.WriteStringValue(value);
        writer.WriteEndArray();
    }

    private static string[] RequireStringArray(JsonElement element, string field, int maxCount)
    {
        if (element.ValueKind != JsonValueKind.Array) throw Invalid(field + " must be an array of strings.");
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement item in element.EnumerateArray())
        {
            if (result.Count >= maxCount) throw Invalid($"{field} may contain at most {maxCount} entries.");
            if (item.ValueKind != JsonValueKind.String) throw Invalid(field + " must be an array of strings.");
            string value = item.GetString()!;
            if (string.IsNullOrWhiteSpace(value)) throw Invalid(field + " entries must not be empty.");
            if (!seen.Add(value)) throw Invalid(field + " must not contain duplicate entries.");
            result.Add(value);
        }
        return result.ToArray();
    }

    private static CliOperationException Invalid(string message) => new("E_SERVER_CONFIG_INVALID", message);
}
/// <summary>Strict optional server-side Layer 3 VPN configuration. Only the userspace forwarder is available.</summary>
internal sealed record ServerVpnConfigFile(
    IReadOnlyList<string> ClientNetworks,
    IReadOnlyList<string> AllowedNetworks,
    IReadOnlyList<string> LocalAddresses,
    string Forwarder = ServerVpnConfigFile.UserspaceForwarder,
    int Mtu = L3VpnProtocol.DefaultMtu,
    int MaxPacketBytes = L3VpnProtocol.MaxPacketBytes,
    int MaxSessions = 64,
    bool EnableIcmpEcho = true,
    bool EnableIpv6 = true,
    IReadOnlyList<string>? DnsUpstream = null)
{
    public const string UserspaceForwarder = "userspace";

    public static readonly string[] DefaultClientNetworks = ["10.111.222.0/24", "fd74:7375:6261::/64"];
    public static readonly string[] DefaultAllowedNetworks = ["0.0.0.0/0", "::/0"];
    /// <summary>Tunnel peer addresses used as the in-tunnel DNS sinks: IPv4 .2 and IPv6 ::2 of the default prefixes.</summary>
    public static readonly string[] DefaultLocalAddresses = ["10.111.222.2", "fd74:7375:6261::2"];
    public static readonly string[] DefaultDnsUpstream = ["1.1.1.1", "9.9.9.9"];

    /// <summary>
    /// Default gateway: broad public IPv4/IPv6 allowlists, the default client identities, IPv6 enabled and
    /// the tunnel peer addresses (10.111.222.2 / fd74:7375:6261::2) owned as DNS sinks. Server-local,
    /// loopback, link-local and client-overlay destinations are still refused by the userspace forwarder.
    /// </summary>
    public static ServerVpnConfigFile CreateDefault() => new(
        DefaultClientNetworks,
        DefaultAllowedNetworks,
        DefaultLocalAddresses,
        UserspaceForwarder,
        L3VpnProtocol.DefaultMtu,
        L3VpnProtocol.MaxPacketBytes,
        64,
        EnableIcmpEcho: true,
        EnableIpv6: true,
        DnsUpstream: DefaultDnsUpstream);

    public void Validate()
    {
        ToGatewayOptions().Validate();
        L3VpnDnsSinkOptions dns = new() { UpstreamServers = (DnsUpstream ?? DefaultDnsUpstream).Select(IPAddress.Parse).ToArray() };
        dns.Validate();
    }

    public L3VpnGatewayOptions ToGatewayOptions() => new()
    {
        ClientNetworks = ClientNetworks.Select(L3VpnCidr.Parse).ToArray(),
        AllowedNetworks = AllowedNetworks.Select(L3VpnCidr.Parse).ToArray(),
        LocalAddresses = LocalAddresses.Select(IPAddress.Parse).ToArray(),
        Mtu = Mtu,
        MaxPacketBytes = MaxPacketBytes,
        MaxSessions = MaxSessions,
        EnableIcmpEcho = EnableIcmpEcho,
        EnableIpv6 = EnableIpv6,
    };
}
