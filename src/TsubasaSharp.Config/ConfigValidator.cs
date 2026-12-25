using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Config;

/// <summary>
/// 配置语义校验。诊断路径使用 camelCase JSON 路径，错误码是稳定的 ASCII 字符串。
/// 本类不探测 look-site、不验证口令强度、不接触任何秘密值。
/// </summary>
public static class ConfigValidator
{
    public const int MinimumPasswordBytes = 32;
    public const int MaxFecGeneration = 256;
    public const int MaxFecRepairs = 256;
    public const long MinConnectionWindowBytes = 256L * 1024;
    public const long MaxConnectionWindowBytes = 1L << 40; // 1 TiB
    public const int MinReorderDepth = 1;
    public const int MaxReorderDepth = 1_048_576;
    public const int MinReorderHoldMilliseconds = 1;
    public const int MaxReorderHoldMilliseconds = 60_000;
    public const int MaxReorderLateAcceptMilliseconds = 600_000;

    public static ConfigValidationResult Validate(SetupConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var diagnostics = new List<ConfigDiagnostic>();

        ValidateRoot(diagnostics, config);
        ValidateMetadata(diagnostics, config.Metadata);
        ValidatePolicy(diagnostics, config.Setup);
        ValidatePreferences(diagnostics, config.Preferences);
        ValidateServer(diagnostics, config.Server);
        ValidateClient(diagnostics, config.Client);
        ValidateServerClientCompatibility(diagnostics, config.Server, config.Client);
        ValidateTransport(diagnostics, config.Transport);

        return new ConfigValidationResult(diagnostics);
    }

    public static bool IsCanonicalTimestamp(string? value) =>
        value is not null &&
        DateTimeOffset.TryParseExact(
            value,
            SetupConfig.TimestampFormat,
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out _);

    private static void ValidateRoot(List<ConfigDiagnostic> diagnostics, SetupConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.Schema))
        {
            Add(diagnostics, "E_SCHEMA_REQUIRED", "$.schema", "必填字段 schema 缺失。");
        }
        else if (!string.Equals(config.Schema, SetupConfig.SchemaName, StringComparison.Ordinal))
        {
            Add(diagnostics, "E_SCHEMA_UNSUPPORTED", "$.schema", $"schema 必须为 {SetupConfig.SchemaName}。");
        }

        if (config.SchemaVersion is null)
        {
            Add(diagnostics, "E_SCHEMA_VERSION_REQUIRED", "$.schemaVersion", "必填字段 schemaVersion 缺失。");
        }
        else if (config.SchemaVersion != SetupConfig.CurrentSchemaVersion)
        {
            Add(diagnostics, "E_SCHEMA_VERSION_UNSUPPORTED", "$.schemaVersion", $"仅支持 schemaVersion={SetupConfig.CurrentSchemaVersion}。");
        }

        if (config.Profile is null)
        {
            AddRequired(diagnostics, "$.profile", "profile");
        }
        else if (config.Profile is not SetupProfile.Default)
        {
            Add(diagnostics, "E_PROFILE_UNSUPPORTED", "$.profile", "仅支持 profile=default。");
        }
    }

    private static void ValidateMetadata(List<ConfigDiagnostic> diagnostics, SetupMetadata? metadata)
    {
        if (!RequireObject(diagnostics, metadata, "$.metadata", "metadata"))
        {
            return;
        }

        RequireString(diagnostics, metadata!.Generator, "$.metadata.generator", "generator");
        RequireString(diagnostics, metadata.GeneratorVersion, "$.metadata.generatorVersion", "generatorVersion");
        if (metadata.GeneratedAtUtc is not null && !IsCanonicalTimestamp(metadata.GeneratedAtUtc))
        {
            Add(
                diagnostics,
                "E_METADATA_TIMESTAMP_INVALID",
                "$.metadata.generatedAtUtc",
                $"generatedAtUtc 必须为 UTC、秒精度的规范时间 {SetupConfig.TimestampFormat}（或省略）。");
        }
    }

    private static void ValidatePolicy(List<ConfigDiagnostic> diagnostics, SetupPolicy? policy)
    {
        if (!RequireObject(diagnostics, policy, "$.setup", "setup"))
        {
            return;
        }

        if (policy!.MinimumPasswordBytes is null)
        {
            AddRequired(diagnostics, "$.setup.minimumPasswordBytes", "minimumPasswordBytes");
        }
        else if (policy.MinimumPasswordBytes < MinimumPasswordBytes)
        {
            Add(
                diagnostics,
                "E_PASSWORD_POLICY_WEAK",
                "$.setup.minimumPasswordBytes",
                $"minimumPasswordBytes 不得低于 {MinimumPasswordBytes}。");
        }

        if (string.IsNullOrWhiteSpace(policy.ServerConfigFileMode))
        {
            AddRequired(diagnostics, "$.setup.serverConfigFileMode", "serverConfigFileMode");
        }
        else if (!string.Equals(policy.ServerConfigFileMode, "0600", StringComparison.Ordinal))
        {
            Add(diagnostics, "E_CONFIG_MODE_INVALID", "$.setup.serverConfigFileMode", "服务端配置文件权限必须为 0600。");
        }
    }

    private static void ValidatePreferences(List<ConfigDiagnostic> diagnostics, ProfilePreferences? preferences)
    {
        if (!RequireObject(diagnostics, preferences, "$.preferences", "preferences"))
        {
            return;
        }

        if (preferences!.Capture is null)
        {
            AddRequired(diagnostics, "$.preferences.capture", "capture");
        }
        else if (!Enum.IsDefined(preferences.Capture.Value))
        {
            Add(diagnostics, "E_CAPTURE_UNSUPPORTED", "$.preferences.capture", "capture 仅支持 tun 或 system-proxy。");
        }

        ValidateDnsPreferences(diagnostics, preferences.Dns);
        ValidateLoggingPreferences(diagnostics, preferences.Logging);
    }

    private static void ValidateDnsPreferences(List<ConfigDiagnostic> diagnostics, DnsPreferences? dns)
    {
        if (!RequireObject(diagnostics, dns, "$.preferences.dns", "dns"))
        {
            return;
        }

        RequireBool(diagnostics, dns!.FakeIp, "$.preferences.dns.fakeIp", "fakeIp");
        RequireBool(diagnostics, dns.Ipv6, "$.preferences.dns.ipv6", "ipv6");
        RequireBool(diagnostics, dns.HijackPort53, "$.preferences.dns.hijackPort53", "hijackPort53");
        RequireBool(diagnostics, dns.ProxyFallbackToDirect, "$.preferences.dns.proxyFallbackToDirect", "proxyFallbackToDirect");
        if (dns.ProxyFallbackToDirect == true)
        {
            Add(
                diagnostics,
                "E_DNS_DIRECT_FALLBACK_FORBIDDEN",
                "$.preferences.dns.proxyFallbackToDirect",
                "代理 DNS 不得回退直连；该开关必须为 false。");
        }
    }

    private static void ValidateLoggingPreferences(List<ConfigDiagnostic> diagnostics, LoggingPreferences? logging)
    {
        if (!RequireObject(diagnostics, logging, "$.preferences.logging", "logging"))
        {
            return;
        }

        if (logging!.Level is null)
        {
            AddRequired(diagnostics, "$.preferences.logging.level", "level");
        }
        else if (!Enum.IsDefined(logging.Level.Value))
        {
            Add(diagnostics, "E_LOG_LEVEL_UNSUPPORTED", "$.preferences.logging.level", "level 仅支持 debug、info、warn、error。");
        }

        RequireBool(diagnostics, logging.Telemetry, "$.preferences.logging.telemetry", "telemetry");
        RequireBool(diagnostics, logging.RecordPayloads, "$.preferences.logging.recordPayloads", "recordPayloads");
        RequireBool(diagnostics, logging.RecordFullTargets, "$.preferences.logging.recordFullTargets", "recordFullTargets");

        if (logging.Telemetry == true)
        {
            Add(diagnostics, "E_TELEMETRY_FORBIDDEN", "$.preferences.logging.telemetry", "不得启用遥测；telemetry 必须为 false。");
        }

        if (logging.RecordPayloads == true)
        {
            Add(
                diagnostics,
                "E_LOG_PAYLOAD_FORBIDDEN",
                "$.preferences.logging.recordPayloads",
                "日志/状态/崩溃不得记录明文载荷；recordPayloads 必须为 false。");
        }

        if (logging.RecordFullTargets == true)
        {
            Add(
                diagnostics,
                "E_LOG_FULL_TARGET_FORBIDDEN",
                "$.preferences.logging.recordFullTargets",
                "日志不得记录完整目标；recordFullTargets 必须为 false。");
        }
    }

    private static void ValidateServer(List<ConfigDiagnostic> diagnostics, ServerSetup? server)
    {
        if (!RequireObject(diagnostics, server, "$.server", "server"))
        {
            return;
        }

        ValidateEndpoint(diagnostics, server!.Listen, "$.server.listen", EndpointKind.IpLiteral);
        ValidateEndpoint(diagnostics, server.Upstream, "$.server.upstream", EndpointKind.IpLiteral);

        if (server.Transport is null)
        {
            AddRequired(diagnostics, "$.server.transport", "transport");
        }
        else if (!Enum.IsDefined(server.Transport.Value))
        {
            Add(diagnostics, "E_TRANSPORT_UNSUPPORTED", "$.server.transport", "server.transport 仅支持 udp、fake-tcp 或 auto。");
        }

        ValidateCredentialReference(diagnostics, server.PasswordRef, "$.server.passwordRef");

        if (BothEndpointsHaveValidPorts(server.Listen, server.Upstream) &&
            server.Listen!.Port == server.Upstream!.Port &&
            IsBindOverlap(server.Listen.Host!, server.Upstream.Host!))
        {
            Add(
                diagnostics,
                "E_PORT_CONFLICT",
                "$.server.upstream",
                "server.listen 与 server.upstream 在同端口上地址重叠（包括通配监听与回环目标）。");
        }
    }

    private static void ValidateClient(List<ConfigDiagnostic> diagnostics, ClientSetup? client)
    {
        if (!RequireObject(diagnostics, client, "$.client", "client"))
        {
            return;
        }

        ValidateEndpoint(diagnostics, client!.Listen, "$.client.listen", EndpointKind.IpLiteral);
        ValidateEndpoint(diagnostics, client.Server, "$.client.server", EndpointKind.DialTarget);

        if (client.Carrier is null)
        {
            AddRequired(diagnostics, "$.client.carrier", "carrier");
        }
        else if (!Enum.IsDefined(client.Carrier.Value))
        {
            Add(diagnostics, "E_CARRIER_UNSUPPORTED", "$.client.carrier", "client.carrier 仅支持 udp、fake-tcp 或 auto。");
        }

        ValidateCredentialReference(diagnostics, client.PasswordRef, "$.client.passwordRef");

        if (BothEndpointsHaveValidPorts(client.Listen, client.Server) &&
            client.Listen!.Port == client.Server!.Port &&
            client.Listen.Host is not null &&
            client.Server.Host is not null)
        {
            if (IsClientTargetOverlap(client.Listen.Host, client.Server.Host))
            {
                Add(
                    diagnostics,
                    "E_PORT_CONFLICT",
                    "$.client.server",
                    "client.listen 与 client.server 在同端口上地址重叠（含 localhost/回环目标）。");
            }
        }
    }

    private static void ValidateServerClientCompatibility(
        List<ConfigDiagnostic> diagnostics,
        ServerSetup? server,
        ClientSetup? client)
    {
        if (server?.Transport is not { } serverTransport ||
            client?.Carrier is not { } clientCarrier ||
            !Enum.IsDefined(serverTransport) ||
            !Enum.IsDefined(clientCarrier))
        {
            return;
        }

        bool compatible = clientCarrier switch
        {
            CarrierMode.Udp => serverTransport is TransportMode.Udp or TransportMode.Auto,
            CarrierMode.FakeTcp => serverTransport is TransportMode.FakeTcp or TransportMode.Auto,
            CarrierMode.Auto => serverTransport is TransportMode.Auto,
            _ => false,
        };

        if (!compatible)
        {
            Add(
                diagnostics,
                "E_CARRIER_CONFLICT",
                "$.client.carrier",
                $"client.carrier={FormatClientCarrier(clientCarrier)} 与 server.transport={FormatServerTransport(serverTransport)} 不兼容；auto 需要服务端也启用 auto/对应能力。");
        }
    }

    private static string FormatClientCarrier(CarrierMode carrier) => carrier switch
    {
        CarrierMode.Udp => "udp",
        CarrierMode.FakeTcp => "fake-tcp",
        CarrierMode.Auto => "auto",
        _ => ((int)carrier).ToString(CultureInfo.InvariantCulture),
    };

    private static string FormatServerTransport(TransportMode transport) => transport switch
    {
        TransportMode.Udp => "udp",
        TransportMode.FakeTcp => "fake-tcp",
        TransportMode.Auto => "auto",
        _ => ((int)transport).ToString(CultureInfo.InvariantCulture),
    };

    private static void ValidateTransport(List<ConfigDiagnostic> diagnostics, TransportSetup? transport)
    {
        if (!RequireObject(diagnostics, transport, "$.transport", "transport"))
        {
            return;
        }

        ValidateObfuscation(diagnostics, transport!.Obfuscation);
        ValidateFec(diagnostics, transport.Fec);
        ValidateStreams(diagnostics, transport.Streams);

        ValidateReorder(diagnostics, transport.Reorder);
        RequireBool(diagnostics, transport.SizeDiscovery, "$.transport.sizeDiscovery", "sizeDiscovery");
        RequireBool(diagnostics, transport.Multipath, "$.transport.multipath", "multipath");
        if (transport.Multipath == true)
        {
            Add(diagnostics, "E_MULTIPATH_UNSUPPORTED", "$.transport.multipath", "多路径未实现；multipath 必须为 false。");
        }
    }

    private static void ValidateReorder(List<ConfigDiagnostic> diagnostics, ReorderSetup? reorder)
    {
        const string root = "$.transport.reorder";
        if (!RequireObject(diagnostics, reorder, root, "reorder"))
        {
            return;
        }

        RequireBool(diagnostics, reorder!.Enabled, root + ".enabled", "enabled");

        if (reorder.Depth is null)
        {
            AddRequired(diagnostics, root + ".depth", "depth");
        }
        else if (reorder.Depth is < MinReorderDepth or > MaxReorderDepth)
        {
            Add(
                diagnostics,
                "E_REORDER_DEPTH_RANGE",
                root + ".depth",
                $"depth 必须在 {MinReorderDepth}–{MaxReorderDepth} 范围内。");
        }

        if (reorder.HoldMilliseconds is null)
        {
            AddRequired(diagnostics, root + ".holdMilliseconds", "holdMilliseconds");
        }
        else if (reorder.HoldMilliseconds is < MinReorderHoldMilliseconds or > MaxReorderHoldMilliseconds)
        {
            Add(
                diagnostics,
                "E_REORDER_HOLD_RANGE",
                root + ".holdMilliseconds",
                $"holdMilliseconds 必须在 {MinReorderHoldMilliseconds}–{MaxReorderHoldMilliseconds} 范围内。");
        }

        if (reorder.LateAcceptMilliseconds is null)
        {
            AddRequired(diagnostics, root + ".lateAcceptMilliseconds", "lateAcceptMilliseconds");
        }
        else if (reorder.LateAcceptMilliseconds is < 0 or > MaxReorderLateAcceptMilliseconds)
        {
            Add(
                diagnostics,
                "E_REORDER_LATE_RANGE",
                root + ".lateAcceptMilliseconds",
                $"lateAcceptMilliseconds 必须在 0–{MaxReorderLateAcceptMilliseconds} 范围内。");
        }
    }

    private static void ValidateObfuscation(List<ConfigDiagnostic> diagnostics, ObfuscationSetup? obfuscation)
    {
        const string root = "$.transport.obfuscation";
        if (!RequireObject(diagnostics, obfuscation, root, "obfuscation"))
        {
            return;
        }

        if (obfuscation!.Mode is null)
        {
            AddRequired(diagnostics, root + ".mode", "mode");
            return;
        }

        switch (obfuscation.Mode.Value)
        {
            case ObfuscationMode.Quic:
                ValidateLookSite(diagnostics, obfuscation.LookSite);
                ValidateLookName(diagnostics, obfuscation.LookName, obfuscation.LookSite?.Host);
                if (obfuscation.ObfsPrefix is not null)
                {
                    Add(
                        diagnostics,
                        "E_OBFS_PREFIX_UNEXPECTED",
                        root + ".obfsPrefix",
                        "look=quic 与显式 obfs 前缀互斥；obfsPrefix 必须省略。");
                }

                break;

            case ObfuscationMode.Obfs:
                if (obfuscation.LookSite is not null)
                {
                    Add(diagnostics, "E_LOOK_SITE_UNEXPECTED", root + ".lookSite", "显式 obfs 模式不得同时设置 look-site。");
                }

                if (obfuscation.LookName is not null)
                {
                    Add(diagnostics, "E_LOOK_NAME_UNEXPECTED", root + ".lookName", "显式 obfs 模式不得同时设置 look-name。");
                }

                if (obfuscation.ObfsPrefix is null)
                {
                    Add(
                        diagnostics,
                        "E_OBFS_PREFIX_REQUIRED",
                        root + ".obfsPrefix",
                        "显式 obfs 回退必须指定 obfsPrefix（none、random 或 tls）。");
                }
                else if (!Enum.IsDefined(obfuscation.ObfsPrefix.Value))
                {
                    Add(diagnostics, "E_OBFS_PREFIX_UNSUPPORTED", root + ".obfsPrefix", "obfsPrefix 仅支持 none、random 或 tls。");
                }

                break;

            default:
                Add(diagnostics, "E_OBFUSCATION_MODE_UNSUPPORTED", root + ".mode", "mode 仅支持 quic 或 obfs。");
                break;
        }
    }

    private static void ValidateLookSite(List<ConfigDiagnostic> diagnostics, EndpointConfig? site)
    {
        const string root = "$.transport.obfuscation.lookSite";
        if (site is null)
        {
            Add(
                diagnostics,
                "E_LOOK_SITE_REQUIRED",
                root,
                "look=quic 必须提供有效的 look-site；不会生成裸 look 或静默降级，显式 obfs 回退请设置 mode=obfs 与 obfsPrefix。");
            return;
        }

        if (string.IsNullOrWhiteSpace(site.Host))
        {
            AddRequired(diagnostics, root + ".host", "host");
        }
        else if (TryParseIpLiteral(site.Host, out _) || !IsValidDnsName(site.Host))
        {
            Add(
                diagnostics,
                "E_LOOK_SITE_INVALID",
                root + ".host",
                "look-site.host 必须是有效的 ASCII DNS 名（LDH），不能是 IP 字面量；本库不探测站点是否合格。");
        }

        ValidatePort(diagnostics, site.Port, root + ".port");
    }

    private static void ValidateLookName(List<ConfigDiagnostic> diagnostics, string? lookName, string? siteHost)
    {
        const string hostPath = "$.transport.obfuscation.lookName";
        if (string.IsNullOrWhiteSpace(lookName))
        {
            Add(diagnostics, "E_LOOK_NAME_REQUIRED", hostPath, "look=quic 必须设置 look-name（SNI），且必须等于 look-site.host。");
            return;
        }

        if (!IsValidDnsName(lookName))
        {
            Add(diagnostics, "E_LOOK_NAME_INVALID", hostPath, "look-name 必须是有效的 ASCII DNS 名（LDH），不能是 IP 字面量。");
            return;
        }

        if (siteHost is not null &&
            IsValidDnsName(siteHost) &&
            !string.Equals(lookName, siteHost, StringComparison.OrdinalIgnoreCase))
        {
            Add(
                diagnostics,
                "E_LOOK_SNI_MISMATCH",
                hostPath,
                $"look-name（SNI）必须等于 look-site.host；当前 lookName={lookName}，lookSite.host={siteHost}。");
        }
    }

    private static void ValidateFec(List<ConfigDiagnostic> diagnostics, FecSetup? fec)
    {
        if (!RequireObject(diagnostics, fec, "$.transport.fec", "fec"))
        {
            return;
        }

        if (fec!.SourcesPerGeneration is null)
        {
            AddRequired(diagnostics, "$.transport.fec.sourcesPerGeneration", "sourcesPerGeneration");
        }
        else if (fec.SourcesPerGeneration is < 1 or > MaxFecGeneration)
        {
            Add(
                diagnostics,
                "E_FEC_SOURCES_RANGE",
                "$.transport.fec.sourcesPerGeneration",
                $"sourcesPerGeneration 必须在 1–{MaxFecGeneration} 范围内。");
        }

        if (fec.RepairsPerGeneration is null)
        {
            AddRequired(diagnostics, "$.transport.fec.repairsPerGeneration", "repairsPerGeneration");
        }
        else if (fec.RepairsPerGeneration is < 0 or > MaxFecRepairs)
        {
            Add(
                diagnostics,
                "E_FEC_REPAIRS_RANGE",
                "$.transport.fec.repairsPerGeneration",
                $"repairsPerGeneration 必须在 0–{MaxFecRepairs} 范围内。");
        }

        RequireBool(diagnostics, fec.Harq, "$.transport.fec.harq", "harq");
        if (fec.Harq == true && fec.RepairsPerGeneration == 0)
        {
            Add(
                diagnostics,
                "E_FEC_HARQ_REQUIRES_FEC",
                "$.transport.fec.harq",
                "harq=true 需要 repairsPerGeneration ≥ 1；关闭 FEC 时不得启用 HARQ。");
        }
    }

    private static void ValidateStreams(List<ConfigDiagnostic> diagnostics, StreamsSetup? streams)
    {
        if (!RequireObject(diagnostics, streams, "$.transport.streams", "streams"))
        {
            return;
        }

        RequireBool(diagnostics, streams!.Enabled, "$.transport.streams.enabled", "enabled");
        if (streams.ConnectionWindowBytes is null)
        {
            AddRequired(diagnostics, "$.transport.streams.connectionWindowBytes", "connectionWindowBytes");
        }
        else if (streams.ConnectionWindowBytes is < MinConnectionWindowBytes or > MaxConnectionWindowBytes)
        {
            Add(
                diagnostics,
                "E_STREAMS_WINDOW_RANGE",
                "$.transport.streams.connectionWindowBytes",
                $"connectionWindowBytes 必须在 {MinConnectionWindowBytes}–{MaxConnectionWindowBytes} 字节（256 KiB–1 TiB）范围内。");
        }
    }

    private static void ValidateCredentialReference(
        List<ConfigDiagnostic> diagnostics,
        CredentialReference? credential,
        string path)
    {
        if (!RequireObject(diagnostics, credential, path, "passwordRef"))
        {
            return;
        }

        if (credential!.Provider is null)
        {
            AddRequired(diagnostics, path + ".provider", "provider");
        }
        else if (!Enum.IsDefined(credential.Provider.Value))
        {
            Add(
                diagnostics,
                "E_CREDENTIAL_PROVIDER_UNSUPPORTED",
                path + ".provider",
                "provider 仅支持 environment 或 secure-store。");
        }

        if (string.IsNullOrWhiteSpace(credential.Name))
        {
            AddRequired(diagnostics, path + ".name", "name");
        }
        else if (credential.Name.Length > 256 ||
                 !string.Equals(credential.Name, credential.Name.Trim(), StringComparison.Ordinal) ||
                 credential.Name.Any(char.IsControl) ||
                 (credential.Provider == CredentialProvider.Environment && credential.Name.Contains('=')))
        {
            Add(
                diagnostics,
                "E_CREDENTIAL_NAME_INVALID",
                path + ".name",
                "凭据引用名必须是 1–256 字符、无首尾空白/控制字符的标识；environment 引用名不得包含 '='。这里只存引用，不存口令值。");
        }
    }

    private enum EndpointKind
    {
        IpLiteral,
        DialTarget,
    }

    private static void ValidateEndpoint(
        List<ConfigDiagnostic> diagnostics,
        EndpointConfig? endpoint,
        string path,
        EndpointKind kind)
    {
        if (!RequireObject(diagnostics, endpoint, path, "endpoint"))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(endpoint!.Host))
        {
            AddRequired(diagnostics, path + ".host", "host");
        }
        else if (kind == EndpointKind.IpLiteral)
        {
            if (!TryParseIpLiteral(endpoint.Host, out _))
            {
                Add(
                    diagnostics,
                    "E_HOST_INVALID",
                    path + ".host",
                    "host 必须是 IPv4 或 IPv6 地址字面量（监听与上游端点不在此处解析 DNS）。");
            }
        }
        else if (!TryParseIpLiteral(endpoint.Host, out _) && !IsValidDnsName(endpoint.Host))
        {
            Add(
                diagnostics,
                "E_HOST_INVALID",
                path + ".host",
                "host 必须是合法的 IPv4/IPv6 地址或 ASCII DNS 名（LDH）。");
        }

        ValidatePort(diagnostics, endpoint.Port, path + ".port");
    }

    private static void ValidatePort(List<ConfigDiagnostic> diagnostics, int? port, string path)
    {
        if (port is null)
        {
            AddRequired(diagnostics, path, "port");
        }
        else if (port is < 1 or > 65535)
        {
            Add(diagnostics, "E_PORT_INVALID", path, "端口必须在 1–65535 范围内。");
        }
    }

    private static bool BothEndpointsHaveValidPorts(EndpointConfig? a, EndpointConfig? b) =>
        a?.Port is >= 1 and <= 65535 && b?.Port is >= 1 and <= 65535;

    private static bool IsClientTargetOverlap(string listenHost, string targetHost)
    {
        if (string.Equals(targetHost, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return IsBindOverlap(listenHost, "127.0.0.1") || IsBindOverlap(listenHost, "::1");
        }

        return IsBindOverlap(listenHost, targetHost);
    }

    private static bool IsBindOverlap(string listenHost, string targetHost)
    {
        if (!TryParseIpLiteral(listenHost, out IPAddress? listen) ||
            !TryParseIpLiteral(targetHost, out IPAddress? target) ||
            listen!.AddressFamily != target!.AddressFamily)
        {
            return false;
        }

        if (listen.Equals(IPAddress.Any) || listen.Equals(IPAddress.IPv6Any))
        {
            return target.Equals(IPAddress.Any) ||
                   target.Equals(IPAddress.IPv6Any) ||
                   IPAddress.IsLoopback(target);
        }

        return listen.Equals(target);
    }

    private static bool TryParseIpLiteral(string? host, out IPAddress? address)
    {
        address = null;
        if (string.IsNullOrWhiteSpace(host) ||
            host.Contains('[', StringComparison.Ordinal) ||
            host.Contains(']', StringComparison.Ordinal) ||
            host.Contains('%', StringComparison.Ordinal) ||
            host.Any(char.IsWhiteSpace))
        {
            return false;
        }

        if (!IPAddress.TryParse(host, out IPAddress? parsed))
        {
            return false;
        }

        if (parsed.AddressFamily == AddressFamily.InterNetwork)
        {
            string[] parts = host.Split('.');
            if (parts.Length != 4)
            {
                return false;
            }

            foreach (string part in parts)
            {
                if (part.Length == 0 ||
                    (part.Length > 1 && part[0] == '0') ||
                    !byte.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                {
                    return false;
                }
            }
        }
        else if (parsed.AddressFamily != AddressFamily.InterNetworkV6 || !host.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        address = parsed;
        return true;
    }

    /// <summary>ASCII LDH DNS 名；拒绝 IP 字面量、下划线、空标签、全数字主机名和 Unicode 形式（须先转 punycode）。</summary>
    private static bool IsValidDnsName(string? host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Length > 253)
        {
            return false;
        }

        if (TryParseIpLiteral(host, out _))
        {
            return false;
        }

        bool hasAsciiLetter = false;
        foreach (string label in host.Split('.'))
        {
            if (label.Length is < 1 or > 63)
            {
                return false;
            }

            for (int i = 0; i < label.Length; i++)
            {
                char c = label[i];
                bool letter = c is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
                bool digit = c is >= '0' and <= '9';
                hasAsciiLetter |= letter;
                if (letter || digit || c == '-')
                {
                    if (c == '-' && (i == 0 || i == label.Length - 1))
                    {
                        return false;
                    }

                    continue;
                }

                return false;
            }
        }

        return hasAsciiLetter;
    }

    private static bool RequireObject<T>(
        List<ConfigDiagnostic> diagnostics,
        T? value,
        string path,
        string label)
        where T : class
    {
        if (value is not null)
        {
            return true;
        }

        AddRequired(diagnostics, path, label);
        return false;
    }

    private static void RequireBool(
        List<ConfigDiagnostic> diagnostics,
        bool? value,
        string path,
        string label)
    {
        if (value is null)
        {
            AddRequired(diagnostics, path, label);
        }
    }

    private static void RequireString(
        List<ConfigDiagnostic> diagnostics,
        string? value,
        string path,
        string label)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            AddRequired(diagnostics, path, label);
        }
    }

    private static void AddRequired(List<ConfigDiagnostic> diagnostics, string path, string label) =>
        Add(diagnostics, "E_FIELD_REQUIRED", path, $"必填字段 {label} 缺失。");

    private static void Add(
        List<ConfigDiagnostic> diagnostics,
        string code,
        string path,
        string message) =>
        diagnostics.Add(new ConfigDiagnostic(code, path, message));
}
