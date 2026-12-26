using System.Diagnostics;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;

namespace TsubasaSharp.Share;

/// <summary>
/// In-memory content of a v1 share URI. It carries the connection password in <see cref="Password"/>,
/// so treat instances as secrets: <see cref="ToString"/> is redacted, and instances must never be logged
/// or serialized wholesale. Use <see cref="ShareExport"/> for secret-free diagnostics and
/// <see cref="ToClientProfile"/> to obtain a password-reference-only <see cref="ClientProfile"/>.
/// </summary>
[DebuggerDisplay("{DebugSummary,nq}")]
public sealed class ShareProfile : IEquatable<ShareProfile>
{
    /// <summary>Minimum server port (inclusive).</summary>
    public const int MinServerPort = 1;

    /// <summary>Maximum server port (inclusive).</summary>
    public const int MaxServerPort = 65535;

    /// <summary>Minimum FEC sources per generation (inclusive).</summary>
    public const int MinFecGeneration = 1;

    /// <summary>Maximum FEC sources per generation (inclusive).</summary>
    public const int MaxFecGeneration = 256;

    /// <summary>Minimum FEC repairs per generation (inclusive).</summary>
    public const int MinFecRepairs = 0;

    /// <summary>Maximum FEC repairs per generation (inclusive).</summary>
    public const int MaxFecRepairs = 256;

    /// <summary>Maximum profile name length in UTF-16 code units, matching <see cref="ClientProfile"/>.</summary>
    public const int MaxNameLength = 64;

    /// <summary>Maximum password environment variable name length, matching <see cref="ClientProfile"/>.</summary>
    public const int MaxEnvironmentVariableLength = 128;

    /// <summary>Minimum password size in UTF-8 bytes.</summary>
    public const int MinPasswordBytes = 32;

    /// <summary>Maximum password size in UTF-8 bytes.</summary>
    public const int MaxPasswordBytes = 1024;

    /// <summary>The default password environment variable, matching existing client profiles and process defaults.</summary>
    public const string DefaultPasswordEnvironmentVariable = "TSUBASA_PASSWORD";

    /// <summary>Display name; non-empty, trimmed, at most <see cref="MaxNameLength"/> UTF-16 code units.</summary>
    public required string Name { get; init; }

    /// <summary>Server host in canonical form: lowercase DNS/IDNA ASCII, dotted-quad IPv4, or bare IPv6 literal.</summary>
    public required string ServerHost { get; init; }

    /// <summary>Server port in 1..65535.</summary>
    public required int ServerPort { get; init; }

    /// <summary>FEC sources per generation in 1..256.</summary>
    public required int FecGeneration { get; init; }

    /// <summary>FEC repairs per generation in 0..256; must be positive when <see cref="Harq"/> is enabled.</summary>
    public required int FecRepairs { get; init; }

    /// <summary>Whether HARQ is enabled.</summary>
    public required bool Harq { get; init; }

    /// <summary>Whether reordering is enabled.</summary>
    public required bool Reorder { get; init; }

    /// <summary>Obfuscation prefix mode.</summary>
    public required ObfsPrefix ObfsPrefix { get; init; }

    /// <summary>Carrier policy (auto, udp, or fake-tcp). Absent JSON and URI values mean <see cref="CarrierSelectionMode.Auto"/>.</summary>
    public CarrierSelectionMode Carrier { get; init; } = CarrierSelectionMode.Auto;

    /// <summary>Use the upstream Tsubasa reliable stream layer instead of the TSMS/1 multiplexer. Optional and false by default.</summary>
    public bool UpstreamStreams { get; init; }

    /// <summary>Optional QUIC look server name (SNI). Absent means the ordinary relay handshake.</summary>
    public string? LookName { get; init; }

    /// <summary>Name of the environment variable that holds the password for a mapped client profile.</summary>
    public string PasswordEnvironmentVariable { get; init; } = DefaultPasswordEnvironmentVariable;

    /// <summary>
    /// Connection password: 32..1024 UTF-8 bytes with no control or format characters. This value is secret;
    /// it is never included in <see cref="ToString"/> or in secret-free exports.
    /// </summary>
    public required string Password { get; init; }

    private string DebugSummary =>
        $"ShareProfile {{ Name = {Name}, ServerHost = {ServerHost}, ServerPort = {ServerPort}, Password = <redacted> }}";

    /// <summary>Validates all fields and throws <see cref="ShareUriException"/> with a stable error code.</summary>
    public void Validate() => ValidateCore(out _);

    /// <summary>Validates and returns a copy whose <see cref="ServerHost"/> is canonical; the password is unchanged.</summary>
    internal ShareProfile NormalizeAndValidate()
    {
        ValidateCore(out string normalizedHost);
        if (string.Equals(normalizedHost, ServerHost, StringComparison.Ordinal))
        {
            return this;
        }

        return new ShareProfile
        {
            Name = Name,
            ServerHost = normalizedHost,
            ServerPort = ServerPort,
            FecGeneration = FecGeneration,
            FecRepairs = FecRepairs,
            Harq = Harq,
            Reorder = Reorder,
            ObfsPrefix = ObfsPrefix,
            Carrier = Carrier,
            UpstreamStreams = UpstreamStreams,
            LookName = LookName,
            PasswordEnvironmentVariable = PasswordEnvironmentVariable,
            Password = Password,
        };
    }

    /// <summary>
    /// Maps this share payload to a <see cref="ClientProfile"/> that references the password through an
    /// environment variable. This only creates an in-memory object: it does not set any environment variable,
    /// does not copy the password into the profile, and does not persist anything. When no override is
    /// supplied, the URI's env field (or <see cref="DefaultPasswordEnvironmentVariable"/>) and the share name
    /// are used. The returned profile has been validated with <see cref="ClientProfile.Validate"/>.
    /// </summary>
    public ClientProfile ToClientProfile(string? name = null, string? passwordEnvironmentVariable = null)
    {
        ValidateCore(out string normalizedHost);
        var profile = new ClientProfile
        {
            Name = name ?? Name,
            ServerHost = normalizedHost,
            ServerPort = ServerPort,
            PasswordEnvironmentVariable = passwordEnvironmentVariable ?? PasswordEnvironmentVariable,
            FecGeneration = FecGeneration,
            FecRepairs = FecRepairs,
            Harq = Harq,
            Reorder = Reorder,
            ObfsPrefix = ObfsPrefix,
            Carrier = Carrier,
            UpstreamStreams = UpstreamStreams,
            LookName = LookName,
        };
        profile.Validate();
        return profile;
    }

    /// <summary>Formats host and port for diagnostics, bracketing IPv6 literals and normalizing the host when possible.</summary>
    public string FormatServerEndpoint()
    {
        string host = ShareHost.TryNormalize(ServerHost, out string normalized) ? normalized : ServerHost;
        return host.Contains(':') ? $"[{host}]:{ServerPort}" : $"{host}:{ServerPort}";
    }

    /// <summary>Redacted text form; the password is never included.</summary>
    public override string ToString() => DebugSummary;

    /// <summary>Value equality including the password.</summary>
    public bool Equals(ShareProfile? other)
    {
        return other is not null
            && string.Equals(Name, other.Name, StringComparison.Ordinal)
            && string.Equals(ServerHost, other.ServerHost, StringComparison.Ordinal)
            && ServerPort == other.ServerPort
            && FecGeneration == other.FecGeneration
            && FecRepairs == other.FecRepairs
            && Harq == other.Harq
            && Reorder == other.Reorder
            && ObfsPrefix == other.ObfsPrefix
            && Carrier == other.Carrier
            && UpstreamStreams == other.UpstreamStreams
            && string.Equals(LookName, other.LookName, StringComparison.Ordinal)
            && string.Equals(PasswordEnvironmentVariable, other.PasswordEnvironmentVariable, StringComparison.Ordinal)
            && string.Equals(Password, other.Password, StringComparison.Ordinal);
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ShareProfile other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Name, StringComparer.Ordinal);
        hash.Add(ServerHost, StringComparer.Ordinal);
        hash.Add(ServerPort);
        hash.Add(FecGeneration);
        hash.Add(FecRepairs);
        hash.Add(Harq);
        hash.Add(Reorder);
        hash.Add((int)ObfsPrefix);
        hash.Add((int)Carrier);
        hash.Add(UpstreamStreams);
        hash.Add(LookName, StringComparer.Ordinal);
        hash.Add(PasswordEnvironmentVariable, StringComparer.Ordinal);
        hash.Add(Password, StringComparer.Ordinal);
        return hash.ToHashCode();
    }

    private void ValidateCore(out string normalizedHost)
    {
        ShareUriError nameError = ShareRules.ValidateName(Name);
        if (nameError != ShareUriError.None)
        {
            throw new ShareUriException(nameError, "name");
        }

        if (!ShareHost.TryNormalize(ServerHost, out string host))
        {
            throw new ShareUriException(ShareUriError.InvalidHost, "host");
        }

        normalizedHost = host;

        if (ServerPort is < MinServerPort or > MaxServerPort)
        {
            throw new ShareUriException(ShareUriError.InvalidPort, "port");
        }

        if (!ShareRules.IsValidEnvironmentVariable(PasswordEnvironmentVariable))
        {
            throw new ShareUriException(ShareUriError.InvalidEnvironmentVariable, "env");
        }

        if (FecGeneration is < MinFecGeneration or > MaxFecGeneration)
        {
            throw new ShareUriException(ShareUriError.InvalidFecGeneration, "fecGeneration");
        }

        if (FecRepairs is < MinFecRepairs or > MaxFecRepairs)
        {
            throw new ShareUriException(ShareUriError.InvalidFecRepairs, "fecRepairs");
        }

        if (Harq && FecRepairs == 0)
        {
            throw new ShareUriException(ShareUriError.InvalidFecRepairs, "fecRepairs", "harq requires at least one repair.");
        }

        if (!Enum.IsDefined(ObfsPrefix))
        {
            throw new ShareUriException(ShareUriError.InvalidObfsPrefix, "obfsPrefix");
        }

        if (!Enum.IsDefined(Carrier))
        {
            throw new ShareUriException(ShareUriError.InvalidCarrier, "carrier");
        }

        if (LookName is not null)
        {
            if (!ClientProfile.IsValidLookName(LookName))
            {
                throw new ShareUriException(ShareUriError.InvalidLookName, "lookName");
            }

            if (ObfsPrefix != ObfsPrefix.Off)
            {
                throw new ShareUriException(ShareUriError.InvalidLookName, "lookName", "lookName cannot be combined with an obfsPrefix other than off.");
            }

            if (Carrier == CarrierSelectionMode.FakeTcp)
            {
                throw new ShareUriException(ShareUriError.InvalidLookName, "carrier", "lookName requires the UDP carrier and cannot be combined with fake-tcp.");
            }
        }

        ShareUriError passwordError = ShareRules.ValidatePassword(Password);
        if (passwordError != ShareUriError.None)
        {
            throw new ShareUriException(passwordError, "secret");
        }
    }
}
