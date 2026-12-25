using TsubasaSharp.Config;
using Xunit;

namespace TsubasaSharp.Config.Tests;

internal static class TestHelpers
{
    public static SetupConfig ValidDefault() => SetupConfigExamples.CreateDefaultQuicDefaults();

    public static IReadOnlyList<ConfigDiagnostic> Validate(SetupConfig config) =>
        ConfigValidator.Validate(config).Diagnostics;

    public static void AssertValid(SetupConfig config)
    {
        ConfigValidationResult result = ConfigValidator.Validate(config);
        Assert.True(
            result.IsValid,
            "Expected valid config, got: " + string.Join(
                "; ",
                result.Diagnostics.Select(static d => $"{d.Code} {d.Path}: {d.Message}")));
    }

    public static ConfigDiagnostic AssertHas(
        SetupConfig config,
        string code,
        string? path = null)
    {
        IReadOnlyList<ConfigDiagnostic> diagnostics = Validate(config);
        ConfigDiagnostic[] matches = diagnostics
            .Where(d => d.Code == code && (path is null || d.Path == path))
            .ToArray();
        Assert.True(
            matches.Length > 0,
            $"Expected diagnostic {code} at {path ?? "*"}, got: " +
            string.Join("; ", diagnostics.Select(static d => $"{d.Code} {d.Path}")));
        return matches[0];
    }

    public static void AssertInvalid(SetupConfig config, string code, string? path = null) =>
        AssertHas(config, code, path);

    public static SetupConfig WithObfuscation(SetupConfig config, ObfuscationSetup obfuscation) =>
        config with { Transport = config.Transport! with { Obfuscation = obfuscation } };

    public static SetupConfig WithFec(SetupConfig config, FecSetup fec) =>
        config with { Transport = config.Transport! with { Fec = fec } };

    public static SetupConfig WithStreams(SetupConfig config, StreamsSetup streams) =>
        config with { Transport = config.Transport! with { Streams = streams } };

    public static SetupConfig WithReorder(SetupConfig config, ReorderSetup reorder) =>
        config with { Transport = config.Transport! with { Reorder = reorder } };

    public static SetupConfig WithServer(SetupConfig config, ServerSetup server) =>
        config with { Server = server };

    public static SetupConfig WithClient(SetupConfig config, ClientSetup client) =>
        config with { Client = client };

    public static SetupConfig WithEndpoint(SetupConfig config, string which, EndpointConfig? endpoint)
    {
        SetupConfig updated = which switch
        {
            "server.listen" => config with { Server = config.Server! with { Listen = endpoint } },
            "server.upstream" => config with { Server = config.Server! with { Upstream = endpoint } },
            "client.listen" => config with { Client = config.Client! with { Listen = endpoint } },
            "client.server" => config with { Client = config.Client! with { Server = endpoint } },
            "lookSite" => config with
            {
                Transport = config.Transport! with
                {
                    Obfuscation = config.Transport.Obfuscation! with { LookSite = endpoint },
                },
            },
            _ => throw new ArgumentOutOfRangeException(nameof(which)),
        };
        return updated;
    }
}
