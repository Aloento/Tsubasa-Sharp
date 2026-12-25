namespace TsubasaSharp.SystemProxy.Tests;

public sealed class SystemProxyModelAndLedgerStoreTests
{
    private const string ValidWindowsJson = """{"schema":"tsubasa.system-proxy.ledger","version":1,"backendName":"windows-registry","endpoint":{"host":"127.0.0.1","port":7890},"original":{"windows":{"proxyEnable":{"kind":2,"dWordValue":1},"proxyServer":{"kind":0,"stringValue":"old.proxy.example.test:3128"},"proxyOverride":{"kind":1,"stringValue":"<local>"}}},"appliedAtUtc":"2025-01-02T03:04:05+00:00"}""";

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad host")]
    [InlineData("http://127.0.0.1")]
    [InlineData("127.0.0.1:7890")]
    [InlineData("[::1]")]
    [InlineData("user@proxy.example.test")]
    [InlineData("proxy.example.test/path")]
    [InlineData("proxy;other")]
    public void Endpoint_RejectsInvalidHosts(string host)
    {
        Assert.Throws<ArgumentException>(() => new SystemProxyEndpoint(host, 8080));
    }

    [Fact]
    public void Endpoint_RejectsNullHostAndInvalidPorts()
    {
        Assert.Throws<ArgumentNullException>(() => new SystemProxyEndpoint(null!, 8080));
        Assert.Throws<ArgumentException>(() => new SystemProxyEndpoint(new string('a', 254), 8080));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SystemProxyEndpoint("127.0.0.1", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SystemProxyEndpoint("127.0.0.1", -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SystemProxyEndpoint("127.0.0.1", 65536));
    }

    [Fact]
    public void Endpoint_AcceptsHostNamesAndIpLiterals_AndFormatsIpv6WithBrackets()
    {
        var loopback = SystemProxyEndpoint.Loopback(7890);
        Assert.Equal("127.0.0.1", loopback.Host);
        Assert.Equal(7890, loopback.Port);
        Assert.Equal("127.0.0.1:7890", loopback.ToString());
        Assert.Equal("localhost:8080", new SystemProxyEndpoint("localhost", 8080).ToString());
        Assert.Equal("[::1]:8080", new SystemProxyEndpoint("::1", 8080).ToString());
        Assert.Equal(new SystemProxyEndpoint("::1", 8080), new SystemProxyEndpoint("::1", 8080));
        Assert.NotEqual(loopback, new SystemProxyEndpoint("127.0.0.1", 7891));
    }

    [Fact]
    public void Endpoint_Json_RejectsUnknownMembers()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SystemProxyEndpoint>(
            """{"host":"127.0.0.1","port":7890,"extra":true}"""));
    }

    [Fact]
    public void ErrorModel_ExposesStableCodesAndReadableMessage()
    {
        string[] expected =
        [
            "Unsupported", "NotApplied", "SettingsUnavailable", "LedgerCorrupt",
            "LedgerUnavailable", "ApplyFailed", "RestoreFailed",
        ];
        Assert.Equal(expected, Enum.GetNames<SystemProxyErrorCode>());

        var inner = new IOException("disk full");
        var exception = new SystemProxyException(SystemProxyErrorCode.LedgerUnavailable, "ledger write failed", inner);
        Assert.Equal(SystemProxyErrorCode.LedgerUnavailable, exception.Code);
        Assert.Equal("ledger write failed", exception.Message);
        Assert.Same(inner, exception.InnerException);
        Assert.Equal(new SystemProxyError(SystemProxyErrorCode.LedgerUnavailable, "ledger write failed"), exception.Error);
    }

    [Fact]
    public void Snapshot_ComputedPropertiesReflectState()
    {
        var endpoint = SystemProxyEndpoint.Loopback(7890);
        var enabled = new SystemProxySnapshot
        {
            State = SystemProxyState.Enabled,
            BackendName = "test",
            Endpoint = endpoint,
        };
        Assert.True(enabled.Supported);
        Assert.True(enabled.Enabled);
        Assert.Equal("127.0.0.1", enabled.Host);
        Assert.Equal(7890, enabled.Port);

        var unsupported = new SystemProxySnapshot
        {
            State = SystemProxyState.Unsupported,
            BackendName = "test",
            LastError = new SystemProxyError(SystemProxyErrorCode.Unsupported, "nope"),
        };
        Assert.False(unsupported.Supported);
        Assert.False(unsupported.Enabled);
        Assert.Null(unsupported.Host);
        Assert.Null(unsupported.Port);
    }

    [Fact]
    public void LedgerStore_DefaultDirectory_IsUnderLocalAppDataWithLedgerFileName()
    {
        var store = new SystemProxyLedgerStore();
        Assert.EndsWith(Path.Combine("TsubasaSharp"), store.DirectoryPath);
        Assert.Equal(Path.Combine(store.DirectoryPath, SystemProxyLedgerStore.FileName), store.LedgerPath);
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(root))
        {
            Assert.Equal(Path.GetFullPath(Path.Combine(root, "TsubasaSharp")), store.DirectoryPath);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void LedgerStore_RejectsWhitespaceDirectory(string directory)
    {
        Assert.Throws<ArgumentException>(() => new SystemProxyLedgerStore(directory));
    }

    [Fact]
    public void LedgerStore_ReadAndDelete_AreHarmlessWhenNothingExists()
    {
        using var temp = new TempDirectory();
        var store = new SystemProxyLedgerStore(Path.Combine(temp.DirectoryPath, "absent"));
        Assert.False(store.Exists);
        Assert.Null(store.Read());
        store.Delete();
        Assert.False(Directory.Exists(store.DirectoryPath));
    }

    [Fact]
    public void LedgerStore_WriteRead_RoundTripsWindowsLedger_AndLeavesOnlyTheLedgerFile()
    {
        using var temp = new TempDirectory();
        var store = new SystemProxyLedgerStore(Path.Combine(temp.DirectoryPath, "app-data"));
        var endpoint = new SystemProxyEndpoint("::1", 8080);
        var ledger = ProxyTestData.WindowsLedger(ProxyTestData.WindowsOriginal(), endpoint);

        store.Write(ledger);

        Assert.True(store.Exists);
        Assert.Equal([store.LedgerPath], Directory.GetFileSystemEntries(store.DirectoryPath));
        var read = store.Read();
        Assert.NotNull(read);
        Assert.Equal(ledger.BackendName, read.BackendName);
        Assert.Equal(endpoint, read.Endpoint);
        Assert.Equal(ledger.AppliedAtUtc, read.AppliedAtUtc);
        Assert.Equal(ledger.Original.Windows, read.Original.Windows);
        Assert.NotNull(read.Original.Windows!.ProxyOverride);
        Assert.Equal(WindowsRegistryValueKind.ExpandString, read.Original.Windows.ProxyOverride.Kind);
        Assert.Null(read.Original.Linux);
        Assert.Null(read.Original.MacOs);

        using var document = JsonDocument.Parse(File.ReadAllText(store.LedgerPath));
        var root = document.RootElement;
        Assert.Equal("tsubasa.system-proxy.ledger", root.GetProperty("schema").GetString());
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal("windows-registry", root.GetProperty("backendName").GetString());
        Assert.Equal("::1", root.GetProperty("endpoint").GetProperty("host").GetString());
        Assert.Equal(8080, root.GetProperty("endpoint").GetProperty("port").GetInt32());
        Assert.Equal(2, root.GetProperty("original").GetProperty("windows").GetProperty("proxyEnable").GetProperty("kind").GetInt32());
    }

    [Fact]
    public void LedgerStore_WriteRead_RoundTripsLinuxLedger()
    {
        using var temp = new TempDirectory();
        var store = new SystemProxyLedgerStore(temp.DirectoryPath);
        var ledger = ProxyTestData.LinuxLedger();

        store.Write(ledger);
        var read = store.Read();

        Assert.NotNull(read);
        Assert.Equal(GsettingsSystemProxyBackend.BackendName, read.BackendName);
        Assert.Equal(ledger.Endpoint, read.Endpoint);
        Assert.Equal(ledger.AppliedAtUtc, read.AppliedAtUtc);
        Assert.Null(read.Original.Windows);
        Assert.Null(read.Original.MacOs);
        var linux = Assert.IsType<LinuxProxySettings>(read.Original.Linux);
        var original = ledger.Original.Linux!;
        Assert.Equal(original.Mode, linux.Mode);
        Assert.Equal(original.IgnoreHosts, linux.IgnoreHosts);
        Assert.Equal(original.Http, linux.Http);
        Assert.Equal(original.Https, linux.Https);
        Assert.Equal(original.Socks, linux.Socks);
    }

    [Fact]
    public void LedgerStore_WriteRead_RoundTripsMacOsLedger()
    {
        using var temp = new TempDirectory();
        var store = new SystemProxyLedgerStore(temp.DirectoryPath);
        var service = MacTestData.Service(
            "USB 10/100/1000 LAN",
            MacTestData.Proxy(true, "old.proxy.example.test", 3128),
            MacTestData.Proxy(false, string.Empty, 0),
            MacTestData.Proxy(true, "127.0.0.1", 1080),
            MacTestData.Auto(true, "http://pac.example.test/proxy.pac"),
            ["localhost", "*.local"]);
        var ledger = ProxyTestData.MacLedger([service]);

        store.Write(ledger);
        var read = store.Read();

        Assert.NotNull(read);
        Assert.Equal(MacOsSystemProxyBackend.BackendName, read.BackendName);
        Assert.Equal(ledger.Endpoint, read.Endpoint);
        Assert.Null(read.Original.Windows);
        Assert.Null(read.Original.Linux);
        var services = read.Original.MacOs!.Services;
        var restored = Assert.Single(services);
        Assert.Equal(service.ServiceName, restored.ServiceName);
        Assert.Equal(service.Web, restored.Web);
        Assert.Equal(service.SecureWeb, restored.SecureWeb);
        Assert.Equal(service.Socks, restored.Socks);
        Assert.Equal(service.AutoProxy, restored.AutoProxy);
        Assert.Equal(service.BypassDomains, restored.BypassDomains);
    }

    [Fact]
    public void LedgerStore_Write_AtomicallyReplacesPreviousLedger_WithoutTemporaryLeftovers()
    {
        using var temp = new TempDirectory();
        var store = new SystemProxyLedgerStore(temp.DirectoryPath);
        var original = ProxyTestData.WindowsOriginal();
        store.Write(ProxyTestData.WindowsLedger(original, SystemProxyEndpoint.Loopback(7890)));

        store.Write(ProxyTestData.WindowsLedger(original, new SystemProxyEndpoint("127.0.0.1", 7999)));

        var read = store.Read();
        Assert.NotNull(read);
        Assert.Equal(7999, read.Endpoint.Port);
        Assert.Equal(original, read.Original.Windows);
        Assert.Equal([store.LedgerPath], Directory.GetFileSystemEntries(temp.DirectoryPath));
    }

    [Fact]
    public void LedgerStore_Write_ValidatesTheLedgerBeforeTouchingDisk()
    {
        using var temp = new TempDirectory();
        var directory = Path.Combine(temp.DirectoryPath, "never-created");
        var store = new SystemProxyLedgerStore(directory);
        var invalid = new SystemProxyLedger
        {
            BackendName = WindowsSystemProxyBackend.BackendName,
            Endpoint = SystemProxyEndpoint.Loopback(7890),
            Original = new SystemProxyOriginalSettings { Linux = ProxyTestData.LinuxOriginal() },
            AppliedAtUtc = ProxyTestData.AppliedAt,
        };

        var exception = Assert.Throws<SystemProxyException>(() => store.Write(invalid));

        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, exception.Code);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void LedgerStore_Read_WithUtf8Bom_IsAccepted()
    {
        using var temp = new TempDirectory();
        var store = new SystemProxyLedgerStore(temp.DirectoryPath);
        var payload = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(ValidWindowsJson)).ToArray();
        File.WriteAllBytes(store.LedgerPath, payload);

        var ledger = store.Read();

        Assert.NotNull(ledger);
        Assert.Equal(7890, ledger.Endpoint.Port);
        Assert.Equal(WindowsRegistryValue.FromDWord(1), ledger.Original.Windows!.ProxyEnable);
    }

    public static TheoryData<string> CorruptLedgerTexts => new()
    {
        "not json",
        "{",
        "{}",
        "[]",
        "null",
        ValidWindowsJson.Replace("tsubasa.system-proxy.ledger", "some.other.schema", StringComparison.Ordinal),
        ValidWindowsJson.Replace("\"version\":1", "\"version\":2", StringComparison.Ordinal),
        ValidWindowsJson.Replace("\"backendName\":\"windows-registry\"", "\"backendName\":\"\"", StringComparison.Ordinal),
        ValidWindowsJson.Replace("\"port\":7890", "\"port\":0", StringComparison.Ordinal),
        ValidWindowsJson.Replace("\"host\":\"127.0.0.1\",\"port\":7890", "\"host\":\"127.0.0.1\",\"port\":7890,\"extra\":1", StringComparison.Ordinal),
        ValidWindowsJson.Replace("\"schema\":", "\"extra\":true,\"schema\":", StringComparison.Ordinal),
        ValidWindowsJson.Replace("\"version\":1,", "\"version\":1,\"version\":1,", StringComparison.Ordinal),
        ValidWindowsJson.Replace(",\"appliedAtUtc\":\"2025-01-02T03:04:05+00:00\"", string.Empty, StringComparison.Ordinal),
        ValidWindowsJson.Replace("{\"kind\":2,\"dWordValue\":1}", "{\"kind\":0,\"dWordValue\":1}", StringComparison.Ordinal),
        ValidWindowsJson.Replace(
            "\"original\":{\"windows\":",
            "\"original\":{\"linux\":{\"mode\":\"none\",\"ignoreHosts\":[],\"http\":{\"host\":\"\",\"port\":0},\"https\":{\"host\":\"\",\"port\":0},\"socks\":{\"host\":\"\",\"port\":0}},\"windows\":",
            StringComparison.Ordinal),
        ValidWindowsJson.Replace("\"backendName\":\"windows-registry\"", "\"backendName\":\"linux-gsettings\"", StringComparison.Ordinal),
        ValidWindowsJson + " trailing",
    };

    [Theory]
    [MemberData(nameof(CorruptLedgerTexts))]
    public void LedgerStore_Read_CorruptLedger_IsExplicitLedgerCorrupt_AndFileIsPreserved(string text)
    {
        using var temp = new TempDirectory();
        var store = new SystemProxyLedgerStore(temp.DirectoryPath);
        var bytes = Encoding.UTF8.GetBytes(text);
        File.WriteAllBytes(store.LedgerPath, bytes);

        var exception = Assert.Throws<SystemProxyException>(() => store.Read());

        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, exception.Code);
        Assert.Contains("ledger", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(bytes, File.ReadAllBytes(store.LedgerPath));
    }

    [Fact]
    public void LedgerStore_Read_UnreadableLedgerPath_IsLedgerUnavailable()
    {
        using var temp = new TempDirectory();
        var store = new SystemProxyLedgerStore(temp.DirectoryPath);
        Directory.CreateDirectory(store.LedgerPath);

        var exception = Assert.Throws<SystemProxyException>(() => store.Read());

        Assert.Equal(SystemProxyErrorCode.LedgerUnavailable, exception.Code);
        Assert.IsType<UnauthorizedAccessException>(exception.InnerException);
    }

    [Fact]
    public void LedgerStore_Write_WhenTargetIsNotAFile_IsLedgerUnavailable_CleansTempFile_AndKeepsTarget()
    {
        using var temp = new TempDirectory();
        var store = new SystemProxyLedgerStore(temp.DirectoryPath);
        Directory.CreateDirectory(store.LedgerPath);
        File.WriteAllText(Path.Combine(store.LedgerPath, "keep.txt"), "keep");

        var exception = Assert.Throws<SystemProxyException>(() =>
            store.Write(ProxyTestData.WindowsLedger()));

        Assert.Equal(SystemProxyErrorCode.LedgerUnavailable, exception.Code);
        Assert.True(Directory.Exists(store.LedgerPath));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(store.LedgerPath, "keep.txt")));
        Assert.Empty(Directory.GetFiles(temp.DirectoryPath, ".*.tmp"));
    }

    [Fact]
    public void LedgerStore_Write_WhenDirectoryPathIsAFile_IsLedgerUnavailable_AndLeavesItAlone()
    {
        using var temp = new TempDirectory();
        var blocked = Path.Combine(temp.DirectoryPath, "blocked");
        File.WriteAllText(blocked, "keep");
        var store = new SystemProxyLedgerStore(blocked);

        var exception = Assert.Throws<SystemProxyException>(() =>
            store.Write(ProxyTestData.WindowsLedger()));

        Assert.Equal(SystemProxyErrorCode.LedgerUnavailable, exception.Code);
        Assert.Equal("keep", File.ReadAllText(blocked));
    }

    [Fact]
    public void LedgerStore_Delete_RemovesLedger_AndIsIdempotent()
    {
        using var temp = new TempDirectory();
        var store = new SystemProxyLedgerStore(temp.DirectoryPath);
        store.Write(ProxyTestData.WindowsLedger());
        Assert.True(store.Exists);

        store.Delete();

        Assert.False(store.Exists);
        Assert.Null(store.Read());
        store.Delete();
    }

    [Fact]
    public void LedgerStore_Delete_WhenTargetIsDirectory_IsLedgerUnavailable()
    {
        using var temp = new TempDirectory();
        var store = new SystemProxyLedgerStore(temp.DirectoryPath);
        Directory.CreateDirectory(store.LedgerPath);

        var exception = Assert.Throws<SystemProxyException>(() => store.Delete());

        Assert.Equal(SystemProxyErrorCode.LedgerUnavailable, exception.Code);
        Assert.True(Directory.Exists(store.LedgerPath));
    }
}
