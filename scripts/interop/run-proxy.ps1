param(
    [string]$RepoRoot = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)),
    [string]$Dotnet = (Join-Path $env:USERPROFILE '.dotnet/dotnet.exe'),
    [string]$Configuration = 'Release',
    [string]$LogDirectory = 'artifacts/evidence/proxy-logs',
    [string]$Output = 'artifacts/benchmarks/proxy-result.json',
    [switch]$Obfs,
    [ValidateSet('random','none','tls')][string]$ObfsPrefix = 'random',
    [switch]$SkipBuild
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $RepoRoot).Path
if (-not [System.IO.Path]::IsPathRooted($LogDirectory)) { $LogDirectory = Join-Path $root $LogDirectory }
if (-not [System.IO.Path]::IsPathRooted($Output)) { $Output = Join-Path $root $Output }
$cliProject = Join-Path $root 'src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj'
if (-not $SkipBuild) {
    & $Dotnet build $cliProject -c $Configuration --nologo --verbosity minimal
    if ($LASTEXITCODE -ne 0) { throw "CLI build failed with exit code $LASTEXITCODE" }
}
$dll = Join-Path $root "src/TsubasaSharp.Cli/bin/$Configuration/net11.0/TsubasaSharp.Cli.dll"
if (-not (Test-Path -LiteralPath $dll)) { throw "CLI assembly not found: $dll" }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$harnessArgs = @('--dotnet', $Dotnet, '--cli-dll', $dll, '--log-dir', $LogDirectory, '--output', $Output)
if ($Obfs) { $harnessArgs += @('--obfs', '--obfs-prefix', $ObfsPrefix) }
& python (Join-Path $root 'scripts/interop/proxy-harness.py') @harnessArgs
exit $LASTEXITCODE
