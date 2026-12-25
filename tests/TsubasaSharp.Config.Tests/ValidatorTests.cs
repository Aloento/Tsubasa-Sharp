using TsubasaSharp.Config;
using Xunit;

namespace TsubasaSharp.Config.Tests;

public sealed class ValidatorTests
{
    private static SetupConfig Valid() => TestHelpers.ValidDefault();

    [Fact]
    public void RootSchemaVersionProfile_AndMetadata_AreValidated()
    {
        TestHelpers.AssertInvalid(Valid() with { Schema = null }, "E_SCHEMA_REQUIRED", "$.schema");
        TestHelpers.AssertInvalid(Valid() with { Schema = "other" }, "E_SCHEMA_UNSUPPORTED", "$.schema");
        TestHelpers.AssertInvalid(Valid() with { SchemaVersion = null }, "E_SCHEMA_VERSION_REQUIRED", "$.schemaVersion");
        TestHelpers.AssertInvalid(Valid() with { SchemaVersion = 2 }, "E_SCHEMA_VERSION_UNSUPPORTED", "$.schemaVersion");
        TestHelpers.AssertInvalid(Valid() with { Profile = null }, "E_FIELD_REQUIRED", "$.profile");
        TestHelpers.AssertInvalid(Valid() with { Profile = (SetupProfile)42 }, "E_PROFILE_UNSUPPORTED", "$.profile");
        TestHelpers.AssertInvalid(Valid() with { Metadata = null }, "E_FIELD_REQUIRED", "$.metadata");
        TestHelpers.AssertInvalid(
            Valid() with { Metadata = Valid().Metadata! with { Generator = " " } },
            "E_FIELD_REQUIRED",
            "$.metadata.generator");
        TestHelpers.AssertInvalid(
            Valid() with { Metadata = Valid().Metadata! with { GeneratorVersion = null } },
            "E_FIELD_REQUIRED",
            "$.metadata.generatorVersion");

        SetupConfig validTimestamp = Valid() with
        {
            Metadata = Valid().Metadata! with { GeneratedAtUtc = "2026-12-24T15:59:59Z" },
        };
        TestHelpers.AssertValid(validTimestamp);

        foreach (string invalidTimestamp in new[]
        {
            "2026-12-24T15:59:59+00:00",
            "2026-12-24T15:59:59.000Z",
            "2026-12-24 15:59:59Z",
            "2026-02-30T15:59:59Z",
            "2026-12-24T15:59:59z",
            "not-a-time",
        })
        {
            SetupConfig invalid = Valid() with
            {
                Metadata = Valid().Metadata! with { GeneratedAtUtc = invalidTimestamp },
            };
            TestHelpers.AssertInvalid(
                invalid,
                "E_METADATA_TIMESTAMP_INVALID",
                "$.metadata.generatedAtUtc");
        }
    }

    [Fact]
    public void MissingTopLevelSections_ReportFieldLevelPaths()
    {
        var cases = new (SetupConfig Config, string Path)[]
        {
            (Valid() with { Metadata = null }, "$.metadata"),
            (Valid() with { Setup = null }, "$.setup"),
            (Valid() with { Preferences = null }, "$.preferences"),
            (Valid() with { Server = null }, "$.server"),
            (Valid() with { Client = null }, "$.client"),
            (Valid() with { Transport = null }, "$.transport"),
        };

        foreach (var (config, path) in cases)
        {
            TestHelpers.AssertInvalid(config, "E_FIELD_REQUIRED", path);
        }
    }

    [Fact]
    public void MissingNestedRequiredFields_AreReported()
    {
        SetupConfig server = Valid();
        TestHelpers.AssertInvalid(
            server with { Server = server.Server! with { Listen = null } },
            "E_FIELD_REQUIRED",
            "$.server.listen");
        TestHelpers.AssertInvalid(
            server with { Server = server.Server! with { Upstream = null } },
            "E_FIELD_REQUIRED",
            "$.server.upstream");
        TestHelpers.AssertInvalid(
            server with { Server = server.Server! with { Transport = null } },
            "E_FIELD_REQUIRED",
            "$.server.transport");
        TestHelpers.AssertInvalid(
            server with { Server = server.Server! with { PasswordRef = null } },
            "E_FIELD_REQUIRED",
            "$.server.passwordRef");

        SetupConfig client = Valid();
        TestHelpers.AssertInvalid(
            client with { Client = client.Client! with { Listen = null } },
            "E_FIELD_REQUIRED",
            "$.client.listen");
        TestHelpers.AssertInvalid(
            client with { Client = client.Client! with { Server = null } },
            "E_FIELD_REQUIRED",
            "$.client.server");
        TestHelpers.AssertInvalid(
            client with { Client = client.Client! with { Carrier = null } },
            "E_FIELD_REQUIRED",
            "$.client.carrier");
        TestHelpers.AssertInvalid(
            client with { Client = client.Client! with { PasswordRef = null } },
            "E_FIELD_REQUIRED",
            "$.client.passwordRef");

        SetupConfig preferences = Valid();
        TestHelpers.AssertInvalid(
            preferences with { Preferences = preferences.Preferences! with { Capture = null } },
            "E_FIELD_REQUIRED",
            "$.preferences.capture");
        TestHelpers.AssertInvalid(
            preferences with { Preferences = preferences.Preferences! with { Dns = null } },
            "E_FIELD_REQUIRED",
            "$.preferences.dns");
        TestHelpers.AssertInvalid(
            preferences with { Preferences = preferences.Preferences! with { Logging = null } },
            "E_FIELD_REQUIRED",
            "$.preferences.logging");

        SetupConfig transport = Valid();
        TestHelpers.AssertInvalid(
            transport with { Transport = transport.Transport! with { Obfuscation = null } },
            "E_FIELD_REQUIRED",
            "$.transport.obfuscation");
        TestHelpers.AssertInvalid(
            transport with { Transport = transport.Transport! with { Fec = null } },
            "E_FIELD_REQUIRED",
            "$.transport.fec");
        TestHelpers.AssertInvalid(
            transport with { Transport = transport.Transport! with { Streams = null } },
            "E_FIELD_REQUIRED",
            "$.transport.streams");
        TestHelpers.AssertInvalid(
            transport with { Transport = transport.Transport! with { Reorder = null } },
            "E_FIELD_REQUIRED",
            "$.transport.reorder");
        TestHelpers.AssertInvalid(
            transport with { Transport = transport.Transport! with { SizeDiscovery = null } },
            "E_FIELD_REQUIRED",
            "$.transport.sizeDiscovery");
        TestHelpers.AssertInvalid(
            transport with { Transport = transport.Transport! with { Multipath = null } },
            "E_FIELD_REQUIRED",
            "$.transport.multipath");
        TestHelpers.AssertInvalid(
            transport with { Transport = transport.Transport! with { Obfuscation = transport.Transport!.Obfuscation! with { Mode = null } } },
            "E_FIELD_REQUIRED",
            "$.transport.obfuscation.mode");
        TestHelpers.AssertInvalid(
            transport with { Transport = transport.Transport! with { Fec = transport.Transport!.Fec! with { Harq = null } } },
            "E_FIELD_REQUIRED",
            "$.transport.fec.harq");
        TestHelpers.AssertInvalid(
            transport with { Transport = transport.Transport! with { Streams = transport.Transport!.Streams! with { Enabled = null } } },
            "E_FIELD_REQUIRED",
            "$.transport.streams.enabled");
        TestHelpers.AssertInvalid(
            transport with { Transport = transport.Transport! with { Reorder = transport.Transport!.Reorder! with { Enabled = null } } },
            "E_FIELD_REQUIRED",
            "$.transport.reorder.enabled");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(int.MaxValue)]
    public void PortsOutsideRange_AreRejected(int port)
    {
        SetupConfig config = TestHelpers.WithEndpoint(
            Valid(),
            "server.listen",
            new EndpointConfig { Host = "0.0.0.0", Port = port });
        TestHelpers.AssertInvalid(config, "E_PORT_INVALID", "$.server.listen.port");

        config = TestHelpers.WithEndpoint(
            Valid(),
            "server.upstream",
            new EndpointConfig { Host = "198.51.100.10", Port = port });
        TestHelpers.AssertInvalid(config, "E_PORT_INVALID", "$.server.upstream.port");

        config = TestHelpers.WithEndpoint(
            Valid(),
            "client.listen",
            new EndpointConfig { Host = "127.0.0.1", Port = port });
        TestHelpers.AssertInvalid(config, "E_PORT_INVALID", "$.client.listen.port");

        config = TestHelpers.WithEndpoint(
            Valid(),
            "client.server",
            new EndpointConfig { Host = "vpn.example", Port = port });
        TestHelpers.AssertInvalid(config, "E_PORT_INVALID", "$.client.server.port");

        config = TestHelpers.WithEndpoint(
            Valid(),
            "lookSite",
            new EndpointConfig { Host = "look-site.example", Port = port });
        TestHelpers.AssertInvalid(config, "E_PORT_INVALID", "$.transport.obfuscation.lookSite.port");
    }

    [Fact]
    public void MissingPortsAndHosts_ReportRequiredPaths()
    {
        TestHelpers.AssertInvalid(
            TestHelpers.WithEndpoint(Valid(), "server.listen", new EndpointConfig { Host = "0.0.0.0", Port = null }),
            "E_FIELD_REQUIRED",
            "$.server.listen.port");
        TestHelpers.AssertInvalid(
            TestHelpers.WithEndpoint(Valid(), "lookSite", new EndpointConfig { Host = "look-site.example", Port = null }),
            "E_FIELD_REQUIRED",
            "$.transport.obfuscation.lookSite.port");
        TestHelpers.AssertInvalid(
            TestHelpers.WithEndpoint(Valid(), "server.listen", new EndpointConfig { Host = " ", Port = 443 }),
            "E_FIELD_REQUIRED",
            "$.server.listen.host");
        TestHelpers.AssertInvalid(
            TestHelpers.WithEndpoint(Valid(), "server.upstream", new EndpointConfig { Host = null, Port = 1080 }),
            "E_FIELD_REQUIRED",
            "$.server.upstream.host");
        TestHelpers.AssertInvalid(
            TestHelpers.WithEndpoint(Valid(), "client.listen", new EndpointConfig { Host = "", Port = 1080 }),
            "E_FIELD_REQUIRED",
            "$.client.listen.host");
        TestHelpers.AssertInvalid(
            TestHelpers.WithEndpoint(Valid(), "lookSite", new EndpointConfig { Host = "", Port = 443 }),
            "E_FIELD_REQUIRED",
            "$.transport.obfuscation.lookSite.host");
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("vpn.example")]
    [InlineData("1")]
    [InlineData("1.2.3")]
    [InlineData("256.0.0.1")]
    [InlineData("01.2.3.4")]
    [InlineData("2001:db8::zz")]
    [InlineData("[::1]")]
    [InlineData(" 127.0.0.1")]
    public void IpLiteralEndpoints_RejectDnsAndMalformedHosts(string host)
    {
        TestHelpers.AssertInvalid(
            TestHelpers.WithEndpoint(Valid(), "server.listen", new EndpointConfig { Host = host, Port = 443 }),
            "E_HOST_INVALID",
            "$.server.listen.host");
        TestHelpers.AssertInvalid(
            TestHelpers.WithEndpoint(Valid(), "server.upstream", new EndpointConfig { Host = host, Port = 1080 }),
            "E_HOST_INVALID",
            "$.server.upstream.host");
        TestHelpers.AssertInvalid(
            TestHelpers.WithEndpoint(Valid(), "client.listen", new EndpointConfig { Host = host, Port = 1080 }),
            "E_HOST_INVALID",
            "$.client.listen.host");
    }

    [Theory]
    [InlineData("bad_host.example")]
    [InlineData("-vpn.example")]
    [InlineData("vpn-.example")]
    [InlineData("a..example")]
    [InlineData("vpn.example.")]
    [InlineData("例子.example")]
    [InlineData("12345")]
    [InlineData("2001:db8::zz")]
    public void ClientServerTarget_RejectsMalformedDnsLiteral(string host)
    {
        TestHelpers.AssertInvalid(
            TestHelpers.WithEndpoint(Valid(), "client.server", new EndpointConfig { Host = host, Port = 443 }),
            "E_HOST_INVALID",
            "$.client.server.host");
    }

    [Fact]
    public void Ipv6AndDnsTargets_AreValidWhereAllowed()
    {
        SetupConfig config = Valid();
        config = TestHelpers.WithEndpoint(config, "server.listen", new EndpointConfig { Host = "::", Port = 443 });
        config = TestHelpers.WithEndpoint(config, "server.upstream", new EndpointConfig { Host = "2001:db8::10", Port = 1080 });
        config = TestHelpers.WithEndpoint(config, "client.listen", new EndpointConfig { Host = "::1", Port = 1080 });
        config = TestHelpers.WithEndpoint(config, "client.server", new EndpointConfig { Host = "::1", Port = 443 });
        TestHelpers.AssertValid(config);

        config = TestHelpers.WithEndpoint(Valid(), "client.server", new EndpointConfig { Host = "VPN.EXAMPLE", Port = 443 });
        config = TestHelpers.WithEndpoint(config, "client.listen", new EndpointConfig { Host = "192.0.2.10", Port = 80 });
        TestHelpers.AssertValid(config);
    }

    [Fact]
    public void CredentialReferences_AreValidatedWithoutHoldingSecrets()
    {
        SetupConfig config = Valid();
        config = TestHelpers.WithServer(config, config.Server! with
        {
            PasswordRef = new CredentialReference { Provider = null, Name = "TSUBASA_PASSWORD" },
        });
        TestHelpers.AssertInvalid(config, "E_FIELD_REQUIRED", "$.server.passwordRef.provider");

        config = TestHelpers.WithServer(Valid(), Valid().Server! with
        {
            PasswordRef = new CredentialReference { Provider = CredentialProvider.Environment, Name = null },
        });
        TestHelpers.AssertInvalid(config, "E_FIELD_REQUIRED", "$.server.passwordRef.name");

        foreach (string badName in new[] { "A=B", " A", "A ", "A\nB", new string('a', 257) })
        {
            config = TestHelpers.WithClient(Valid(), Valid().Client! with
            {
                PasswordRef = new CredentialReference { Provider = CredentialProvider.Environment, Name = badName },
            });
            TestHelpers.AssertInvalid(config, "E_CREDENTIAL_NAME_INVALID", "$.client.passwordRef.name");
        }

        SetupConfig secureStore = Valid();
        secureStore = TestHelpers.WithServer(secureStore, secureStore.Server! with
        {
            PasswordRef = new CredentialReference { Provider = CredentialProvider.SecureStore, Name = "service/key=1" },
        });
        TestHelpers.AssertValid(secureStore);

        config = TestHelpers.WithServer(Valid(), Valid().Server! with
        {
            PasswordRef = new CredentialReference { Provider = (CredentialProvider)99, Name = "ref" },
        });
        TestHelpers.AssertInvalid(config, "E_CREDENTIAL_PROVIDER_UNSUPPORTED", "$.server.passwordRef.provider");

        SetupConfig longName = Valid();
        longName = TestHelpers.WithServer(longName, longName.Server! with
        {
            PasswordRef = new CredentialReference { Provider = CredentialProvider.SecureStore, Name = new string('a', 256) },
        });
        TestHelpers.AssertValid(longName);
    }

    [Fact]
    public void QuicLook_RequiresValidSiteAndMatchingSni()
    {
        ObfuscationSetup quic = Valid().Transport!.Obfuscation!;
        SetupConfig config = TestHelpers.WithObfuscation(Valid(), quic with { LookSite = null, LookName = null });
        TestHelpers.AssertInvalid(config, "E_LOOK_SITE_REQUIRED", "$.transport.obfuscation.lookSite");

        config = TestHelpers.WithObfuscation(Valid(), quic with { LookName = null });
        TestHelpers.AssertInvalid(config, "E_LOOK_NAME_REQUIRED", "$.transport.obfuscation.lookName");

        config = TestHelpers.WithObfuscation(Valid(), quic with { LookName = "other.example" });
        TestHelpers.AssertInvalid(config, "E_LOOK_SNI_MISMATCH", "$.transport.obfuscation.lookName");

        config = TestHelpers.WithObfuscation(Valid(), quic with { LookName = "LOOK-SITE.EXAMPLE" });
        TestHelpers.AssertValid(config);

        config = TestHelpers.WithObfuscation(Valid(), quic with
        {
            LookSite = new EndpointConfig { Host = "203.0.113.9", Port = 443 },
            LookName = "203.0.113.9",
        });
        TestHelpers.AssertInvalid(config, "E_LOOK_SITE_INVALID", "$.transport.obfuscation.lookSite.host");
        TestHelpers.AssertInvalid(config, "E_LOOK_NAME_INVALID", "$.transport.obfuscation.lookName");

        config = TestHelpers.WithObfuscation(Valid(), quic with { ObfsPrefix = ObfsPrefixStyle.Tls });
        TestHelpers.AssertInvalid(config, "E_OBFS_PREFIX_UNEXPECTED", "$.transport.obfuscation.obfsPrefix");

        config = TestHelpers.WithObfuscation(Valid(), quic with { Mode = (ObfuscationMode)99 });
        TestHelpers.AssertInvalid(config, "E_OBFUSCATION_MODE_UNSUPPORTED", "$.transport.obfuscation.mode");
    }

    [Fact]
    public void LookSiteHosts_RejectIpLiteralsAndMalformedDns()
    {
        string[] invalidHosts =
        {
            "203.0.113.10",
            "127.0.0.1",
            "2001:db8::1",
            "bad_host.example",
            "-look.example",
            "look-.example",
            "a..example",
            "look-site.example.",
            "例子.example",
            "12345",
            new string('a', 64) + ".example",
        };

        foreach (string host in invalidHosts)
        {
            SetupConfig config = TestHelpers.WithObfuscation(Valid(), Valid().Transport!.Obfuscation! with
            {
                LookSite = new EndpointConfig { Host = host, Port = 443 },
                LookName = "look-site.example",
            });
            TestHelpers.AssertInvalid(config, "E_LOOK_SITE_INVALID", "$.transport.obfuscation.lookSite.host");
        }
    }

    [Fact]
    public void ExplicitObfs_IsMutuallyExclusiveWithLookFields()
    {
        SetupConfig obfs = TestHelpers.WithObfuscation(Valid(), new ObfuscationSetup
        {
            Mode = ObfuscationMode.Obfs,
            ObfsPrefix = ObfsPrefixStyle.Random,
            LookSite = null,
            LookName = null,
        });
        TestHelpers.AssertValid(obfs);

        foreach (ObfsPrefixStyle prefix in new[] { ObfsPrefixStyle.None, ObfsPrefixStyle.Random, ObfsPrefixStyle.Tls })
        {
            SetupConfig variant = TestHelpers.WithObfuscation(Valid(), new ObfuscationSetup
            {
                Mode = ObfuscationMode.Obfs,
                ObfsPrefix = prefix,
                LookSite = null,
                LookName = null,
            });
            TestHelpers.AssertValid(variant);
        }

        SetupConfig missingPrefix = TestHelpers.WithObfuscation(Valid(), new ObfuscationSetup
        {
            Mode = ObfuscationMode.Obfs,
            LookSite = null,
            LookName = null,
        });
        TestHelpers.AssertInvalid(missingPrefix, "E_OBFS_PREFIX_REQUIRED", "$.transport.obfuscation.obfsPrefix");

        SetupConfig withSite = TestHelpers.WithObfuscation(Valid(), new ObfuscationSetup
        {
            Mode = ObfuscationMode.Obfs,
            ObfsPrefix = ObfsPrefixStyle.Random,
            LookSite = new EndpointConfig { Host = "look-site.example", Port = 443 },
            LookName = null,
        });
        TestHelpers.AssertInvalid(withSite, "E_LOOK_SITE_UNEXPECTED", "$.transport.obfuscation.lookSite");

        SetupConfig withName = TestHelpers.WithObfuscation(Valid(), new ObfuscationSetup
        {
            Mode = ObfuscationMode.Obfs,
            ObfsPrefix = ObfsPrefixStyle.Random,
            LookSite = null,
            LookName = "look-site.example",
        });
        TestHelpers.AssertInvalid(withName, "E_LOOK_NAME_UNEXPECTED", "$.transport.obfuscation.lookName");

        SetupConfig both = TestHelpers.WithObfuscation(Valid(), new ObfuscationSetup
        {
            Mode = ObfuscationMode.Obfs,
            ObfsPrefix = ObfsPrefixStyle.Random,
            LookSite = new EndpointConfig { Host = "look-site.example", Port = 443 },
            LookName = "look-site.example",
        });
        TestHelpers.AssertInvalid(both, "E_LOOK_SITE_UNEXPECTED");
        TestHelpers.AssertInvalid(both, "E_LOOK_NAME_UNEXPECTED");

        SetupConfig invalidPrefix = TestHelpers.WithObfuscation(Valid(), new ObfuscationSetup
        {
            Mode = ObfuscationMode.Obfs,
            ObfsPrefix = (ObfsPrefixStyle)99,
        });
        TestHelpers.AssertInvalid(invalidPrefix, "E_OBFS_PREFIX_UNSUPPORTED", "$.transport.obfuscation.obfsPrefix");
    }

    [Fact]
    public void ServerAndClientCarrierCompatibility_IsEnforced()
    {
        var cases = new (TransportMode Server, CarrierMode Client, bool Valid)[]
        {
            (TransportMode.Auto, CarrierMode.Auto, true),
            (TransportMode.Auto, CarrierMode.Udp, true),
            (TransportMode.Auto, CarrierMode.FakeTcp, true),
            (TransportMode.Udp, CarrierMode.Udp, true),
            (TransportMode.Udp, CarrierMode.FakeTcp, false),
            (TransportMode.Udp, CarrierMode.Auto, false),
            (TransportMode.FakeTcp, CarrierMode.FakeTcp, true),
            (TransportMode.FakeTcp, CarrierMode.Udp, false),
            (TransportMode.FakeTcp, CarrierMode.Auto, false),
        };

        foreach (var (server, client, isValid) in cases)
        {
            SetupConfig config = Valid();
            config = TestHelpers.WithServer(config, config.Server! with { Transport = server });
            config = TestHelpers.WithClient(config, config.Client! with { Carrier = client });
            if (isValid)
            {
                TestHelpers.AssertValid(config);
            }
            else
            {
                TestHelpers.AssertInvalid(config, "E_CARRIER_CONFLICT", "$.client.carrier");
            }
        }

        SetupConfig invalidServer = TestHelpers.WithServer(Valid(), Valid().Server! with { Transport = (TransportMode)99 });
        TestHelpers.AssertInvalid(invalidServer, "E_TRANSPORT_UNSUPPORTED", "$.server.transport");
        SetupConfig invalidClient = TestHelpers.WithClient(Valid(), Valid().Client! with { Carrier = (CarrierMode)99 });
        TestHelpers.AssertInvalid(invalidClient, "E_CARRIER_UNSUPPORTED", "$.client.carrier");
    }

    [Fact]
    public void ServerAndClientPortConflicts_AreDetected()
    {
        SetupConfig conflict = TestHelpers.WithEndpoint(
            Valid(),
            "server.upstream",
            new EndpointConfig { Host = "127.0.0.1", Port = 443 });
        TestHelpers.AssertInvalid(conflict, "E_PORT_CONFLICT", "$.server.upstream");

        conflict = TestHelpers.WithEndpoint(
            Valid(),
            "server.upstream",
            new EndpointConfig { Host = "0.0.0.0", Port = 443 });
        TestHelpers.AssertInvalid(conflict, "E_PORT_CONFLICT", "$.server.upstream");

        SetupConfig listenLoopback = TestHelpers.WithEndpoint(
            Valid(),
            "server.listen",
            new EndpointConfig { Host = "127.0.0.1", Port = 443 });
        conflict = TestHelpers.WithEndpoint(
            listenLoopback,
            "server.upstream",
            new EndpointConfig { Host = "127.0.0.1", Port = 443 });
        TestHelpers.AssertInvalid(conflict, "E_PORT_CONFLICT", "$.server.upstream");

        SetupConfig allowedRemote = TestHelpers.WithEndpoint(
            listenLoopback,
            "server.upstream",
            new EndpointConfig { Host = "10.0.0.5", Port = 443 });
        TestHelpers.AssertValid(allowedRemote);

        SetupConfig allowedWildcard = TestHelpers.WithEndpoint(
            Valid(),
            "server.upstream",
            new EndpointConfig { Host = "198.51.100.10", Port = 443 });
        TestHelpers.AssertValid(allowedWildcard);

        SetupConfig ipv6Listen = TestHelpers.WithEndpoint(
            Valid(),
            "server.listen",
            new EndpointConfig { Host = "::", Port = 443 });
        conflict = TestHelpers.WithEndpoint(
            ipv6Listen,
            "server.upstream",
            new EndpointConfig { Host = "::1", Port = 443 });
        TestHelpers.AssertInvalid(conflict, "E_PORT_CONFLICT", "$.server.upstream");

        SetupConfig allowedIpv6 = TestHelpers.WithEndpoint(
            ipv6Listen,
            "server.upstream",
            new EndpointConfig { Host = "2001:db8::10", Port = 443 });
        TestHelpers.AssertValid(allowedIpv6);
    }

    [Fact]
    public void ClientLoopbackPortConflicts_AreDetected()
    {
        SetupConfig config = TestHelpers.WithEndpoint(
            Valid(),
            "client.listen",
            new EndpointConfig { Host = "127.0.0.1", Port = 443 });
        config = TestHelpers.WithEndpoint(
            config,
            "client.server",
            new EndpointConfig { Host = "localhost", Port = 443 });
        TestHelpers.AssertInvalid(config, "E_PORT_CONFLICT", "$.client.server");

        config = TestHelpers.WithEndpoint(
            TestHelpers.WithEndpoint(Valid(), "client.listen", new EndpointConfig { Host = "127.0.0.1", Port = 443 }),
            "client.server",
            new EndpointConfig { Host = "127.0.0.1", Port = 443 });
        TestHelpers.AssertInvalid(config, "E_PORT_CONFLICT", "$.client.server");

        config = TestHelpers.WithEndpoint(
            TestHelpers.WithEndpoint(Valid(), "client.listen", new EndpointConfig { Host = "::1", Port = 443 }),
            "client.server",
            new EndpointConfig { Host = "localhost", Port = 443 });
        TestHelpers.AssertInvalid(config, "E_PORT_CONFLICT", "$.client.server");

        config = TestHelpers.WithEndpoint(
            TestHelpers.WithEndpoint(Valid(), "client.listen", new EndpointConfig { Host = "0.0.0.0", Port = 443 }),
            "client.server",
            new EndpointConfig { Host = "localhost", Port = 443 });
        TestHelpers.AssertInvalid(config, "E_PORT_CONFLICT", "$.client.server");

        config = TestHelpers.WithEndpoint(
            TestHelpers.WithEndpoint(Valid(), "client.listen", new EndpointConfig { Host = "127.0.0.1", Port = 443 }),
            "client.server",
            new EndpointConfig { Host = "vpn.example", Port = 443 });
        TestHelpers.AssertValid(config);

        config = TestHelpers.WithEndpoint(
            TestHelpers.WithEndpoint(Valid(), "client.listen", new EndpointConfig { Host = "192.0.2.10", Port = 443 }),
            "client.server",
            new EndpointConfig { Host = "localhost", Port = 443 });
        TestHelpers.AssertValid(config);
    }

    [Fact]
    public void FecAndHarqBoundaries_AreEnforced()
    {
        SetupConfig baseConfig = Valid();
        FecSetup validFec = baseConfig.Transport!.Fec!;

        TestHelpers.AssertValid(TestHelpers.WithFec(baseConfig, validFec with { SourcesPerGeneration = 1 }));
        TestHelpers.AssertValid(TestHelpers.WithFec(baseConfig, validFec with { SourcesPerGeneration = 256 }));
        TestHelpers.AssertValid(TestHelpers.WithFec(baseConfig, validFec with { RepairsPerGeneration = 0, Harq = false }));
        TestHelpers.AssertValid(TestHelpers.WithFec(baseConfig, validFec with { RepairsPerGeneration = 256, Harq = true }));

        foreach (int sources in new[] { 0, -1, 257 })
        {
            TestHelpers.AssertInvalid(
                TestHelpers.WithFec(baseConfig, validFec with { SourcesPerGeneration = sources }),
                "E_FEC_SOURCES_RANGE",
                "$.transport.fec.sourcesPerGeneration");
        }

        foreach (int repairs in new[] { -1, 257 })
        {
            TestHelpers.AssertInvalid(
                TestHelpers.WithFec(baseConfig, validFec with { RepairsPerGeneration = repairs }),
                "E_FEC_REPAIRS_RANGE",
                "$.transport.fec.repairsPerGeneration");
        }

        TestHelpers.AssertInvalid(
            TestHelpers.WithFec(baseConfig, validFec with { RepairsPerGeneration = 0, Harq = true }),
            "E_FEC_HARQ_REQUIRES_FEC",
            "$.transport.fec.harq");
        TestHelpers.AssertInvalid(
            TestHelpers.WithFec(baseConfig, validFec with { SourcesPerGeneration = null }),
            "E_FIELD_REQUIRED",
            "$.transport.fec.sourcesPerGeneration");
        TestHelpers.AssertInvalid(
            TestHelpers.WithFec(baseConfig, validFec with { RepairsPerGeneration = null }),
            "E_FIELD_REQUIRED",
            "$.transport.fec.repairsPerGeneration");
    }

    [Fact]
    public void StreamWindow_AndReorderRanges_AreEnforced()
    {
        SetupConfig config = Valid();
        StreamsSetup streams = config.Transport!.Streams!;
        TestHelpers.AssertValid(TestHelpers.WithStreams(config, streams with { ConnectionWindowBytes = 262144 }));
        TestHelpers.AssertValid(TestHelpers.WithStreams(config, streams with { ConnectionWindowBytes = 1099511627776L }));
        TestHelpers.AssertValid(TestHelpers.WithStreams(config, streams with { Enabled = false }));
        foreach (long invalid in new[] { -1L, 0L, 262143L, 1099511627777L })
        {
            TestHelpers.AssertInvalid(
                TestHelpers.WithStreams(config, streams with { ConnectionWindowBytes = invalid }),
                "E_STREAMS_WINDOW_RANGE",
                "$.transport.streams.connectionWindowBytes");
        }

        TestHelpers.AssertInvalid(
            TestHelpers.WithStreams(config, streams with { ConnectionWindowBytes = null }),
            "E_FIELD_REQUIRED",
            "$.transport.streams.connectionWindowBytes");

        ReorderSetup reorder = config.Transport.Reorder!;
        TestHelpers.AssertValid(TestHelpers.WithReorder(config, reorder with { Depth = 1 }));
        TestHelpers.AssertValid(TestHelpers.WithReorder(config, reorder with { Depth = 1048576 }));
        TestHelpers.AssertValid(TestHelpers.WithReorder(config, reorder with { HoldMilliseconds = 1 }));
        TestHelpers.AssertValid(TestHelpers.WithReorder(config, reorder with { HoldMilliseconds = 60000 }));
        TestHelpers.AssertValid(TestHelpers.WithReorder(config, reorder with { LateAcceptMilliseconds = 0 }));
        TestHelpers.AssertValid(TestHelpers.WithReorder(config, reorder with { LateAcceptMilliseconds = 600000 }));

        foreach (int depth in new[] { -1, 0, 1048577 })
        {
            TestHelpers.AssertInvalid(
                TestHelpers.WithReorder(config, reorder with { Depth = depth }),
                "E_REORDER_DEPTH_RANGE",
                "$.transport.reorder.depth");
        }

        foreach (int hold in new[] { -1, 0, 60001 })
        {
            TestHelpers.AssertInvalid(
                TestHelpers.WithReorder(config, reorder with { HoldMilliseconds = hold }),
                "E_REORDER_HOLD_RANGE",
                "$.transport.reorder.holdMilliseconds");
        }

        foreach (int late in new[] { -1, 600001 })
        {
            TestHelpers.AssertInvalid(
                TestHelpers.WithReorder(config, reorder with { LateAcceptMilliseconds = late }),
                "E_REORDER_LATE_RANGE",
                "$.transport.reorder.lateAcceptMilliseconds");
        }

        TestHelpers.AssertInvalid(
            TestHelpers.WithReorder(config, reorder with { Depth = null }),
            "E_FIELD_REQUIRED",
            "$.transport.reorder.depth");
    }

    [Fact]
    public void Multipath_IsRejected_AndSizeDiscoveryIsRequired()
    {
        SetupConfig config = Valid();
        TestHelpers.AssertInvalid(
            config with { Transport = config.Transport! with { Multipath = true } },
            "E_MULTIPATH_UNSUPPORTED",
            "$.transport.multipath");
        TestHelpers.AssertValid(config with { Transport = config.Transport! with { SizeDiscovery = false } });
    }

    [Fact]
    public void SecurityPolicies_CannotBeDisabledByConfig()
    {
        SetupConfig config = Valid();

        TestHelpers.AssertInvalid(
            config with { Setup = config.Setup! with { MinimumPasswordBytes = 31 } },
            "E_PASSWORD_POLICY_WEAK",
            "$.setup.minimumPasswordBytes");
        TestHelpers.AssertInvalid(
            config with { Setup = config.Setup! with { MinimumPasswordBytes = 0 } },
            "E_PASSWORD_POLICY_WEAK",
            "$.setup.minimumPasswordBytes");
        TestHelpers.AssertInvalid(
            config with { Setup = config.Setup! with { ServerConfigFileMode = "0644" } },
            "E_CONFIG_MODE_INVALID",
            "$.setup.serverConfigFileMode");
        TestHelpers.AssertInvalid(
            config with { Setup = config.Setup! with { ServerConfigFileMode = "600" } },
            "E_CONFIG_MODE_INVALID",
            "$.setup.serverConfigFileMode");
        TestHelpers.AssertInvalid(
            config with { Setup = config.Setup! with { MinimumPasswordBytes = null } },
            "E_FIELD_REQUIRED",
            "$.setup.minimumPasswordBytes");
        TestHelpers.AssertInvalid(
            config with { Setup = config.Setup! with { ServerConfigFileMode = null } },
            "E_FIELD_REQUIRED",
            "$.setup.serverConfigFileMode");

        SetupConfig badDns = config with
        {
            Preferences = config.Preferences! with
            {
                Dns = config.Preferences.Dns! with { ProxyFallbackToDirect = true },
            },
        };
        TestHelpers.AssertInvalid(
            badDns,
            "E_DNS_DIRECT_FALLBACK_FORBIDDEN",
            "$.preferences.dns.proxyFallbackToDirect");

        LoggingPreferences logging = config.Preferences!.Logging!;
        TestHelpers.AssertInvalid(
            config with { Preferences = config.Preferences with { Logging = logging with { Telemetry = true } } },
            "E_TELEMETRY_FORBIDDEN",
            "$.preferences.logging.telemetry");
        TestHelpers.AssertInvalid(
            config with { Preferences = config.Preferences with { Logging = logging with { RecordPayloads = true } } },
            "E_LOG_PAYLOAD_FORBIDDEN",
            "$.preferences.logging.recordPayloads");
        TestHelpers.AssertInvalid(
            config with { Preferences = config.Preferences with { Logging = logging with { RecordFullTargets = true } } },
            "E_LOG_FULL_TARGET_FORBIDDEN",
            "$.preferences.logging.recordFullTargets");
        TestHelpers.AssertInvalid(
            config with { Preferences = config.Preferences with { Logging = logging with { Level = null } } },
            "E_FIELD_REQUIRED",
            "$.preferences.logging.level");
        TestHelpers.AssertInvalid(
            config with { Preferences = config.Preferences with { Logging = logging with { Telemetry = null } } },
            "E_FIELD_REQUIRED",
            "$.preferences.logging.telemetry");
        TestHelpers.AssertInvalid(
            config with { Preferences = config.Preferences with { Dns = config.Preferences.Dns! with { FakeIp = null } } },
            "E_FIELD_REQUIRED",
            "$.preferences.dns.fakeIp");

        SetupConfig userEditable = config with
        {
            Preferences = config.Preferences with
            {
                Capture = CapturePreference.SystemProxy,
                Dns = config.Preferences.Dns! with
                {
                    FakeIp = false,
                    Ipv6 = true,
                    HijackPort53 = false,
                },
                Logging = logging with { Level = LogLevel.Debug },
            },
        };
        TestHelpers.AssertValid(userEditable);

        TestHelpers.AssertInvalid(
            config with { Preferences = config.Preferences with { Capture = (CapturePreference)99 } },
            "E_CAPTURE_UNSUPPORTED",
            "$.preferences.capture");
        TestHelpers.AssertInvalid(
            config with { Preferences = config.Preferences with { Logging = logging with { Level = (LogLevel)99 } } },
            "E_LOG_LEVEL_UNSUPPORTED",
            "$.preferences.logging.level");
    }

    [Fact]
    public void MultipleErrors_AreAllReportedDeterministically()
    {
        SetupConfig config = Valid();
        config = TestHelpers.WithFec(config, config.Transport!.Fec! with { SourcesPerGeneration = 0, Harq = true });
        config = TestHelpers.WithObfuscation(config, config.Transport!.Obfuscation! with { LookName = "wrong.example" });
        config = config with { Metadata = config.Metadata! with { GeneratedAtUtc = "bad" } };

        IReadOnlyList<ConfigDiagnostic> first = TestHelpers.Validate(config);
        IReadOnlyList<ConfigDiagnostic> second = TestHelpers.Validate(config);
        Assert.Equal(first.Select(static d => (d.Code, d.Path)), second.Select(static d => (d.Code, d.Path)));
        Assert.Contains(first, d => d.Code == "E_FEC_SOURCES_RANGE");
        Assert.Contains(first, d => d.Code == "E_LOOK_SNI_MISMATCH");
        Assert.Contains(first, d => d.Code == "E_METADATA_TIMESTAMP_INVALID");
        Assert.DoesNotContain(first, d => d.Code == "E_FEC_HARQ_REQUIRES_FEC");
    }
}
