namespace TsubasaSharp.Config;

/// <summary>
/// Tsubasa-Sharp 自有版本化 setup 配置（schema 1）。这是安装/生成阶段使用的配置文档，
/// 不是运行时状态，也不是可被当前 CLI 直接加载的格式。
/// </summary>
public sealed record SetupConfig
{
    public const string SchemaName = "tsubasa-sharp.setup";
    public const int CurrentSchemaVersion = 1;
    public const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    public string? Schema { get; init; }
    public int? SchemaVersion { get; init; }
    public SetupProfile? Profile { get; init; }
    public SetupMetadata? Metadata { get; init; }
    public SetupPolicy? Setup { get; init; }
    public ProfilePreferences? Preferences { get; init; }
    public ServerSetup? Server { get; init; }
    public ClientSetup? Client { get; init; }
    public TransportSetup? Transport { get; init; }
}

public sealed record SetupMetadata
{
    public string? Generator { get; init; }
    public string? GeneratorVersion { get; init; }
    public string? GeneratedAtUtc { get; init; }
}

public sealed record SetupPolicy
{
    public int? MinimumPasswordBytes { get; init; }
    public string? ServerConfigFileMode { get; init; }
}

public sealed record ProfilePreferences
{
    public CapturePreference? Capture { get; init; }
    public DnsPreferences? Dns { get; init; }
    public LoggingPreferences? Logging { get; init; }
}

public sealed record DnsPreferences
{
    public bool? FakeIp { get; init; }
    public bool? Ipv6 { get; init; }
    public bool? HijackPort53 { get; init; }
    public bool? ProxyFallbackToDirect { get; init; }
}

public sealed record LoggingPreferences
{
    public LogLevel? Level { get; init; }
    public bool? Telemetry { get; init; }
    public bool? RecordPayloads { get; init; }
    public bool? RecordFullTargets { get; init; }
}

public sealed record ServerSetup
{
    public EndpointConfig? Listen { get; init; }
    public EndpointConfig? Upstream { get; init; }
    public TransportMode? Transport { get; init; }
    public CredentialReference? PasswordRef { get; init; }
}

public sealed record ClientSetup
{
    public EndpointConfig? Listen { get; init; }
    public EndpointConfig? Server { get; init; }
    public CarrierMode? Carrier { get; init; }
    public CredentialReference? PasswordRef { get; init; }
}

public sealed record CredentialReference
{
    public CredentialProvider? Provider { get; init; }
    public string? Name { get; init; }
}

public sealed record EndpointConfig
{
    public string? Host { get; init; }
    public int? Port { get; init; }
}

public sealed record TransportSetup
{
    public ObfuscationSetup? Obfuscation { get; init; }
    public FecSetup? Fec { get; init; }
    public StreamsSetup? Streams { get; init; }
    public ReorderSetup? Reorder { get; init; }
    public bool? SizeDiscovery { get; init; }
    public bool? Multipath { get; init; }
}

public sealed record ReorderSetup
{
    public bool? Enabled { get; init; }
    public int? Depth { get; init; }
    public int? HoldMilliseconds { get; init; }
    public int? LateAcceptMilliseconds { get; init; }
}

public sealed record ObfuscationSetup
{
    public ObfuscationMode? Mode { get; init; }
    public EndpointConfig? LookSite { get; init; }
    public string? LookName { get; init; }
    public ObfsPrefixStyle? ObfsPrefix { get; init; }
}

public sealed record FecSetup
{
    public int? SourcesPerGeneration { get; init; }
    public int? RepairsPerGeneration { get; init; }
    public bool? Harq { get; init; }
}

public sealed record StreamsSetup
{
    public bool? Enabled { get; init; }
    public long? ConnectionWindowBytes { get; init; }
}
