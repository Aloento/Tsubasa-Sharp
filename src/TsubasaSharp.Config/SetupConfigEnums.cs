using System.Text.Json.Serialization;

namespace TsubasaSharp.Config;

[JsonConverter(typeof(StrictStringEnumConverter<SetupProfile>))]
public enum SetupProfile
{
    [JsonStringEnumMemberName("default")]
    Default = 0,
}

[JsonConverter(typeof(StrictStringEnumConverter<ObfuscationMode>))]
public enum ObfuscationMode
{
    [JsonStringEnumMemberName("quic")]
    Quic = 0,
    [JsonStringEnumMemberName("obfs")]
    Obfs = 1,
}

[JsonConverter(typeof(StrictStringEnumConverter<ObfsPrefixStyle>))]
public enum ObfsPrefixStyle
{
    [JsonStringEnumMemberName("none")]
    None = 0,
    [JsonStringEnumMemberName("random")]
    Random = 1,
    [JsonStringEnumMemberName("tls")]
    Tls = 2,
}

[JsonConverter(typeof(StrictStringEnumConverter<TransportMode>))]
public enum TransportMode
{
    [JsonStringEnumMemberName("udp")]
    Udp = 0,
    [JsonStringEnumMemberName("fake-tcp")]
    FakeTcp = 1,
    [JsonStringEnumMemberName("auto")]
    Auto = 2,
}

[JsonConverter(typeof(StrictStringEnumConverter<CarrierMode>))]
public enum CarrierMode
{
    [JsonStringEnumMemberName("udp")]
    Udp = 0,
    [JsonStringEnumMemberName("fake-tcp")]
    FakeTcp = 1,
    [JsonStringEnumMemberName("auto")]
    Auto = 2,
}

[JsonConverter(typeof(StrictStringEnumConverter<CapturePreference>))]
public enum CapturePreference
{
    [JsonStringEnumMemberName("tun")]
    Tun = 0,
    [JsonStringEnumMemberName("system-proxy")]
    SystemProxy = 1,
}

[JsonConverter(typeof(StrictStringEnumConverter<LogLevel>))]
public enum LogLevel
{
    [JsonStringEnumMemberName("debug")]
    Debug = 0,
    [JsonStringEnumMemberName("info")]
    Info = 1,
    [JsonStringEnumMemberName("warn")]
    Warn = 2,
    [JsonStringEnumMemberName("error")]
    Error = 3,
}

[JsonConverter(typeof(StrictStringEnumConverter<CredentialProvider>))]
public enum CredentialProvider
{
    [JsonStringEnumMemberName("environment")]
    Environment = 0,
    [JsonStringEnumMemberName("secure-store")]
    SecureStore = 1,
}
