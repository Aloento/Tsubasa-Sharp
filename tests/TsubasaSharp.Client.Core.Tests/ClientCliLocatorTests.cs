namespace TsubasaSharp.Client.Core.Tests;

public sealed class ClientCliLocatorTests
{
    [Fact]
    public void Locate_NoCandidates_ThrowsStableNotFound()
    {
        using var temp = new TempTestDirectory();
        string emptyBase = temp.CreateDirectory(Path.Combine("empty app", "nested"));

        ClientCliNotFoundException error = Assert.Throws<ClientCliNotFoundException>(() =>
            ClientCliLocator.Locate(new ClientCliSearchContext
            {
                BaseDirectory = emptyBase,
                DotnetHostPath = "dotnet-fixture",
            }));

        Assert.Contains("The tsubasa-sharp CLI was not found", error.Message);
        Assert.Equal(ClientCliLocator.MissingMessage, error.Message);
    }

    [Fact]
    public void Locate_Precedence_ExplicitThenEnvironmentThenSiblingThenRepository()
    {
        using var temp = new TempTestDirectory();
        string baseDirectory = temp.CreateDirectory(Path.Combine("app with spaces", "bin"));
        string sibling = temp.CreateFile(Path.Combine("app with spaces", "bin", "tsubasa-sharp.exe"));
        string repositoryRelease = temp.CreateFile(Path.Combine(
            "app with spaces",
            "bin",
            "src",
            "TsubasaSharp.Cli",
            "bin",
            "Release",
            "net11.0",
            "tsubasa-sharp.exe"));
        string repositoryDebug = temp.CreateFile(Path.Combine(
            "app with spaces",
            "bin",
            "src",
            "TsubasaSharp.Cli",
            "bin",
            "Debug",
            "net11.0",
            "tsubasa-sharp.exe"));
        string environmentCli = temp.CreateFile(Path.Combine("configured cli", "env-cli.exe"));
        string explicitCli = temp.CreateFile(Path.Combine("configured cli", "explicit-cli.exe"));

        var withExplicit = new ClientCliSearchContext
        {
            ExplicitCliPath = explicitCli,
            EnvironmentCliPath = environmentCli,
            BaseDirectory = baseDirectory,
            DotnetHostPath = "dotnet-fixture",
        };
        ClientCliExecutable selected = ClientCliLocator.Locate(withExplicit);
        Assert.Equal(Path.GetFullPath(explicitCli), selected.ResolvedPath);
        Assert.Equal(Path.GetFullPath(explicitCli), selected.FileName);
        Assert.Empty(selected.LeadingArguments);

        var withEnvironment = withExplicit with { ExplicitCliPath = null };
        selected = ClientCliLocator.Locate(withEnvironment);
        Assert.Equal(Path.GetFullPath(environmentCli), selected.ResolvedPath);

        var withSibling = withEnvironment with { EnvironmentCliPath = null };
        selected = ClientCliLocator.Locate(withSibling);
        Assert.Equal(Path.GetFullPath(sibling), selected.ResolvedPath);

        File.Delete(sibling);
        selected = ClientCliLocator.Locate(withSibling);
        Assert.Equal(Path.GetFullPath(repositoryRelease), selected.ResolvedPath);

        File.Delete(repositoryRelease);
        selected = ClientCliLocator.Locate(withSibling);
        Assert.Equal(Path.GetFullPath(repositoryDebug), selected.ResolvedPath);
        Assert.True(File.Exists(repositoryDebug));
    }

    [Fact]
    public void Locate_ConfiguredPathThatDoesNotExist_DoesNotFallBack()
    {
        using var temp = new TempTestDirectory();
        string baseDirectory = temp.CreateDirectory(Path.Combine("app", "bin"));
        string sibling = temp.CreateFile(Path.Combine("app", "bin", "tsubasa-sharp.exe"));
        string missing = Path.Combine(temp.Root, "missing cli", "tsubasa-sharp.exe");

        var environmentContext = new ClientCliSearchContext
        {
            EnvironmentCliPath = missing,
            BaseDirectory = baseDirectory,
            DotnetHostPath = "dotnet-fixture",
        };
        ClientCliNotFoundException environmentError = Assert.Throws<ClientCliNotFoundException>(() =>
            ClientCliLocator.Locate(environmentContext));
        Assert.Contains("TSUBASA_CLI_PATH", environmentError.Message);
        Assert.Contains("not found", environmentError.Message);
        Assert.True(File.Exists(sibling));

        var explicitContext = new ClientCliSearchContext
        {
            ExplicitCliPath = missing,
            EnvironmentCliPath = sibling,
            BaseDirectory = baseDirectory,
            DotnetHostPath = "dotnet-fixture",
        };
        ClientCliNotFoundException explicitError = Assert.Throws<ClientCliNotFoundException>(() =>
            ClientCliLocator.Locate(explicitContext));
        Assert.Contains("configured path", explicitError.Message);
        Assert.DoesNotContain("TSUBASA_CLI_PATH", explicitError.Message);
    }

    [Fact]
    public void Locate_Dll_LaunchesThroughDotnetHost_WithLiteralArguments()
    {
        using var temp = new TempTestDirectory();
        string dll = temp.CreateFile(Path.Combine("cli folder", "tsubasa-sharp.dll"));
        string profilePath = Path.Combine(temp.Root, "profile path with spaces", "profile.json");

        ClientCliExecutable executable = ClientCliLocator.Locate(new ClientCliSearchContext
        {
            ExplicitCliPath = dll,
            DotnetHostPath = "dotnet-fixture",
        });

        Assert.Equal("dotnet-fixture", executable.FileName);
        Assert.Equal(Path.GetFullPath(dll), executable.ResolvedPath);
        Assert.Equal(new[] { Path.GetFullPath(dll) }, executable.LeadingArguments.ToArray());

        string[] arguments = executable.BuildEngineArguments(profilePath).ToArray();
        Assert.Equal(
            new[]
            {
                Path.GetFullPath(dll),
                "socks5",
                "--profile",
                profilePath,
                "--listen",
                "127.0.0.1:0",
                "--protocol",
                "mixed",
                "--control",
            },
            arguments);
        Assert.Contains(arguments, argument => argument == profilePath && argument.Contains(' '));
    }

    [Fact]
    public void BuildEngineArguments_Apphost_KeepsProfilePathAsOneArgument()
    {
        using var temp = new TempTestDirectory();
        string cli = temp.CreateFile(Path.Combine("folder with spaces", "tsubasa-sharp.exe"));
        string profilePath = Path.Combine(temp.Root, "profiles with spaces", "profile.json");

        ClientCliExecutable executable = ClientCliLocator.Locate(new ClientCliSearchContext
        {
            ExplicitCliPath = cli,
            DotnetHostPath = "dotnet-fixture",
        });

        string[] arguments = executable.BuildEngineArguments(profilePath).ToArray();
        Assert.Equal(
            new[]
            {
                "socks5",
                "--profile",
                profilePath,
                "--listen",
                "127.0.0.1:0",
                "--protocol",
                "mixed",
                "--control",
            },
            arguments);
        Assert.True(arguments[2].Contains(' '));
        Assert.Equal(Path.GetFullPath(cli), executable.FileName);
        Assert.Empty(executable.LeadingArguments);
    }

    [Fact]
    public void Locate_AssemblyNameFallbacks_AreUsedInSiblingAndRepositorySearch()
    {
        using var temp = new TempTestDirectory();
        string baseDirectory = temp.CreateDirectory(Path.Combine("app with spaces", "bin"));
        string repositoryDll = temp.CreateFile(Path.Combine(
            "app with spaces",
            "bin",
            "src",
            "TsubasaSharp.Cli",
            "bin",
            "Debug",
            "net11.0",
            "TsubasaSharp.Cli.dll"));
        var context = new ClientCliSearchContext
        {
            BaseDirectory = baseDirectory,
            DotnetHostPath = "dotnet-fixture",
        };

        ClientCliExecutable fromRepository = ClientCliLocator.Locate(context);
        Assert.Equal(Path.GetFullPath(repositoryDll), fromRepository.ResolvedPath);
        Assert.Equal("dotnet-fixture", fromRepository.FileName);
        Assert.Equal(new[] { Path.GetFullPath(repositoryDll) }, fromRepository.LeadingArguments.ToArray());

        string sibling = temp.CreateFile(Path.Combine("app with spaces", "bin", "TsubasaSharp.Cli.exe"));
        ClientCliExecutable fromSibling = ClientCliLocator.Locate(context);
        Assert.Equal(Path.GetFullPath(sibling), fromSibling.ResolvedPath);
        Assert.Equal(Path.GetFullPath(sibling), fromSibling.FileName);
        Assert.Empty(fromSibling.LeadingArguments);
    }

    [Fact]
    public void Locate_CanonicalNameWinsOverAssemblyNameFallback()
    {
        using var temp = new TempTestDirectory();
        string baseDirectory = temp.CreateDirectory(Path.Combine("app", "bin"));
        string legacySibling = temp.CreateFile(Path.Combine("app", "bin", "TsubasaSharp.Cli.exe"));
        string canonicalSibling = temp.CreateFile(Path.Combine("app", "bin", "tsubasa-sharp.exe"));
        var context = new ClientCliSearchContext
        {
            BaseDirectory = baseDirectory,
            DotnetHostPath = "dotnet-fixture",
        };

        Assert.Equal(Path.GetFullPath(canonicalSibling), ClientCliLocator.Locate(context).ResolvedPath);

        File.Delete(canonicalSibling);

        // A sibling assembly-name fallback still outranks repository-tree output.
        Assert.Equal(Path.GetFullPath(legacySibling), ClientCliLocator.Locate(context).ResolvedPath);

        File.Delete(legacySibling);
        temp.CreateFile(Path.Combine(
            "app", "bin", "src", "TsubasaSharp.Cli", "bin", "Debug", "net11.0", "TsubasaSharp.Cli.exe"));
        string canonicalRepository = temp.CreateFile(Path.Combine(
            "app", "bin", "src", "TsubasaSharp.Cli", "bin", "Debug", "net11.0", "tsubasa-sharp.exe"));

        Assert.Equal(Path.GetFullPath(canonicalRepository), ClientCliLocator.Locate(context).ResolvedPath);
    }

    [Theory]
    [InlineData(ClientProxyProtocol.Mixed, "mixed")]
    [InlineData(ClientProxyProtocol.HttpOnly, "http")]
    [InlineData(ClientProxyProtocol.Socks5Only, "socks5")]
    public void BuildEngineArguments_ProtocolSelection_IsExplicitBeforeControl(ClientProxyProtocol protocol, string token)
    {
        using var temp = new TempTestDirectory();
        string cli = temp.CreateFile(Path.Combine("cli folder", "tsubasa-sharp.exe"));
        ClientCliExecutable executable = ClientCliLocator.Locate(new ClientCliSearchContext
        {
            ExplicitCliPath = cli,
            DotnetHostPath = "dotnet-fixture",
        });

        string[] arguments = executable.BuildEngineArguments("profile folder/profile.json", protocol).ToArray();

        Assert.Equal(
            new[]
            {
                "socks5",
                "--profile",
                "profile folder/profile.json",
                "--listen",
                "127.0.0.1:0",
                "--protocol",
                token,
                "--control",
            },
            arguments);
        Assert.DoesNotContain("--proxy-username", arguments);
        Assert.DoesNotContain("--proxy-passphrase", arguments);
    }

    [Fact]
    public void BuildEngineArguments_UndefinedProtocol_RejectsInsteadOfLaunchingAmbiguously()
    {
        using var temp = new TempTestDirectory();
        string cli = temp.CreateFile(Path.Combine("cli", "tsubasa-sharp.exe"));
        ClientCliExecutable executable = ClientCliLocator.Locate(new ClientCliSearchContext
        {
            ExplicitCliPath = cli,
            DotnetHostPath = "dotnet-fixture",
        });

        Assert.Throws<ArgumentOutOfRangeException>(() => executable.BuildEngineArguments("profile.json", (ClientProxyProtocol)99));
    }
}
