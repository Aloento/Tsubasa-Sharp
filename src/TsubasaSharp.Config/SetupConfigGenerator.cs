using System.Globalization;

namespace TsubasaSharp.Config;

/// <summary>
/// china 默认配置生成请求。没有隐式输入：端口、主机、上游与本地监听须由调用者给出；
/// 时间戳仅在显式提供 GeneratedAtUtc 时写入。所有字段在生成后都经过 ConfigValidator。
/// </summary>
public sealed record ChinaDefaultsRequest
{
    /// <summary>客户端拨号的服务端主机（IP 或 DNS）。无固定默认，必须填写。</summary>
    public string? ServerHost { get; init; }

    /// <summary>服务端监听地址，PLAN 未指定具体地址；默认 0.0.0.0，可改为双栈/具体网卡。</summary>
    public string ServerListenHost { get; init; } = "0.0.0.0";

    /// <summary>China profile 默认端口 443。</summary>
    public int ServerPort { get; init; } = 443;

    /// <summary>服务端出站上游端点（具体转发协议由后续集成决定）。无默认，必须填写。</summary>
    public EndpointConfig? Upstream { get; init; }

    /// <summary>客户端本地监听端点。无 PLAN 默认，必须填写。</summary>
    public EndpointConfig? ClientListen { get; init; }

    /// <summary>look=quic 的合格站点（探测由 setup/doctor 负责，本库不探测）。</summary>
    public EndpointConfig? LookSite { get; init; }

    public ObfuscationMode ObfuscationMode { get; init; } = ObfuscationMode.Quic;

    /// <summary>mode=obfs 时必须显式给出；quic 模式必须省略。</summary>
    public ObfsPrefixStyle? ObfsPrefix { get; init; }

    /// <summary>凭据引用，默认 environment/TSUBASA_PASSWORD；这里只生成引用，不生成或读取口令。</summary>
    public CredentialReference? PasswordRef { get; init; }

    /// <summary>可选；提供时转换成 UTC 秒精度规范时间，省略则输出不含时间戳的确定性配置。</summary>
    public DateTimeOffset? GeneratedAtUtc { get; init; }

    public TransportMode ServerTransport { get; init; } = TransportMode.Auto;

    public CarrierMode ClientCarrier { get; init; } = CarrierMode.Auto;
}

public static class SetupConfigGenerator
{
    public const string GeneratorName = "TsubasaSharp.Config";
    public const string GeneratorVersion = "1.0.0";
    public const int DefaultServerPort = 443;
    public const int DefaultFecSourcesPerGeneration = 16;
    public const int DefaultFecRepairsPerGeneration = 1;
    public const bool DefaultHarq = false;
    public const long DefaultConnectionWindowBytes = 32L * 1024 * 1024; // 32 MiB
    public const int DefaultReorderDepth = 256;
    public const int DefaultReorderHoldMilliseconds = 40;
    public const int DefaultReorderLateAcceptMilliseconds = 1000;
    public const string DefaultPasswordEnvironmentName = "TSUBASA_PASSWORD";

    /// <summary>
    /// 生成 china 默认 setup 配置并立即校验。缺少 look-site（quic）或 obfsPrefix（obfs）时拒绝生成；
    /// 不会退回裸 look 或默认直连。
    /// </summary>
    public static SetupConfig CreateChinaDefaults(ChinaDefaultsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.ObfuscationMode == ObfuscationMode.Quic && request.LookSite is null)
        {
            throw new ConfigGenerationException(
                "E_LOOK_SITE_REQUIRED",
                "$.transport.obfuscation.lookSite",
                "look=quic 必须提供有效 look-site；不会生成裸 look 或静默降级。需要 obfs 回退时请显式设置 ObfuscationMode=Obfs 并提供 ObfsPrefix。");
        }

        if (request.ObfuscationMode == ObfuscationMode.Quic && request.ObfsPrefix is not null)
        {
            throw new ConfigGenerationException(
                "E_OBFS_PREFIX_UNEXPECTED",
                "$.transport.obfuscation.obfsPrefix",
                "look=quic 与显式 obfs 前缀互斥；quic 模式必须省略 ObfsPrefix。");
        }

        if (request.ObfuscationMode == ObfuscationMode.Obfs && request.LookSite is not null)
        {
            throw new ConfigGenerationException(
                "E_LOOK_SITE_UNEXPECTED",
                "$.transport.obfuscation.lookSite",
                "显式 obfs 模式不得同时提供 LookSite；需要 obfs 回退时请清空 LookSite 并指定 ObfsPrefix。");
        }

        if (request.ObfuscationMode == ObfuscationMode.Obfs && request.ObfsPrefix is null)
        {
            throw new ConfigGenerationException(
                "E_OBFS_PREFIX_REQUIRED",
                "$.transport.obfuscation.obfsPrefix",
                "显式 obfs 回退必须指定 ObfsPrefix（None、Random 或 Tls）。");
        }

        CredentialReference passwordRef = request.PasswordRef ?? new CredentialReference
        {
            Provider = CredentialProvider.Environment,
            Name = DefaultPasswordEnvironmentName,
        };

        bool quic = request.ObfuscationMode == ObfuscationMode.Quic;
        var config = new SetupConfig
        {
            Schema = SetupConfig.SchemaName,
            SchemaVersion = SetupConfig.CurrentSchemaVersion,
            Profile = SetupProfile.China,
            Metadata = new SetupMetadata
            {
                Generator = GeneratorName,
                GeneratorVersion = GeneratorVersion,
                GeneratedAtUtc = FormatTimestamp(request.GeneratedAtUtc),
            },
            Setup = new SetupPolicy
            {
                MinimumPasswordBytes = ConfigValidator.MinimumPasswordBytes,
                ServerConfigFileMode = "0600",
            },
            Preferences = new ProfilePreferences
            {
                Capture = CapturePreference.Tun,
                Dns = new DnsPreferences
                {
                    FakeIp = true,
                    Ipv6 = false,
                    HijackPort53 = true,
                    ProxyFallbackToDirect = false,
                },
                Logging = new LoggingPreferences
                {
                    Level = LogLevel.Info,
                    Telemetry = false,
                    RecordPayloads = false,
                    RecordFullTargets = false,
                },
            },
            Server = new ServerSetup
            {
                Listen = new EndpointConfig { Host = request.ServerListenHost, Port = request.ServerPort },
                Upstream = request.Upstream,
                Transport = request.ServerTransport,
                PasswordRef = passwordRef,
            },
            Client = new ClientSetup
            {
                Listen = request.ClientListen,
                Server = new EndpointConfig { Host = request.ServerHost, Port = request.ServerPort },
                Carrier = request.ClientCarrier,
                PasswordRef = passwordRef,
            },
            Transport = new TransportSetup
            {
                Obfuscation = new ObfuscationSetup
                {
                    Mode = request.ObfuscationMode,
                    LookSite = quic ? request.LookSite : null,
                    LookName = quic ? request.LookSite?.Host : null,
                    ObfsPrefix = quic ? null : request.ObfsPrefix,
                },
                Fec = new FecSetup
                {
                    SourcesPerGeneration = DefaultFecSourcesPerGeneration,
                    RepairsPerGeneration = DefaultFecRepairsPerGeneration,
                    Harq = DefaultHarq,
                },
                Streams = new StreamsSetup
                {
                    Enabled = true,
                    ConnectionWindowBytes = DefaultConnectionWindowBytes,
                },
                Reorder = new ReorderSetup
                {
                    Enabled = true,
                    Depth = DefaultReorderDepth,
                    HoldMilliseconds = DefaultReorderHoldMilliseconds,
                    LateAcceptMilliseconds = DefaultReorderLateAcceptMilliseconds,
                },
                SizeDiscovery = true,
                Multipath = false,
            },
        };

        ConfigValidationResult validation = ConfigValidator.Validate(config);
        if (!validation.IsValid)
        {
            throw new ConfigGenerationException(validation.Diagnostics);
        }

        return config;
    }

    private static string? FormatTimestamp(DateTimeOffset? value)
    {
        if (value is null)
        {
            return null;
        }

        return value.Value.ToUniversalTime().ToString(SetupConfig.TimestampFormat, CultureInfo.InvariantCulture);
    }
}

/// <summary>可复制到文档/测试中的占位示例；example.* 仅用于示例，不可当作真实可用节点。</summary>
public static class SetupConfigExamples
{
    public const string ExampleServerHost = "vpn.example";
    public const string ExampleServerListenHost = "0.0.0.0";
    public const string ExampleUpstreamHost = "198.51.100.10"; // RFC 5737 TEST-NET-2 占位地址
    public const int ExampleUpstreamPort = 1080;
    public const string ExampleClientListenHost = "127.0.0.1";
    public const int ExampleClientListenPort = 1080;
    public const string ExampleLookSiteHost = "look-site.example";

    public static ChinaDefaultsRequest CreateChinaQuicRequest() => new()
    {
        ServerHost = ExampleServerHost,
        ServerListenHost = ExampleServerListenHost,
        ServerPort = SetupConfigGenerator.DefaultServerPort,
        Upstream = new EndpointConfig { Host = ExampleUpstreamHost, Port = ExampleUpstreamPort },
        ClientListen = new EndpointConfig { Host = ExampleClientListenHost, Port = ExampleClientListenPort },
        LookSite = new EndpointConfig { Host = ExampleLookSiteHost, Port = SetupConfigGenerator.DefaultServerPort },
        ObfuscationMode = ObfuscationMode.Quic,
        GeneratedAtUtc = null,
    };

    public static SetupConfig CreateChinaQuicDefaults() =>
        SetupConfigGenerator.CreateChinaDefaults(CreateChinaQuicRequest());
}
