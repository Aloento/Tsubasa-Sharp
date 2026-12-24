param(
    [string]$RepoRoot = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)),
    [string]$Dotnet = (Join-Path $env:USERPROFILE '.dotnet/dotnet.exe'),
    [string]$UpstreamDir = 'artifacts/m1/upstream',
    [string]$LogDirectory = 'docs/dev/evidence/m4-obfs-interop-logs',
    [string]$Output = 'docs/dev/benchmarks/m4-obfs/interop-result.json',
    [string]$Commit = '',
    [switch]$SkipBuild
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $RepoRoot).Path
function Resolve-FromRoot([string]$p) { if ([System.IO.Path]::IsPathRooted($p)) { $p } else { Join-Path $root $p } }
$logDirPath = Resolve-FromRoot $LogDirectory
$outputPath = Resolve-FromRoot $Output
$upstreamPath = Resolve-FromRoot $UpstreamDir
$cliProject = Join-Path $root 'src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj'
if (-not $SkipBuild) {
    & $Dotnet build $cliProject -c Release --nologo --verbosity minimal
    if ($LASTEXITCODE -ne 0) { throw "CLI build failed with exit code $LASTEXITCODE" }
}
$cliDll = Join-Path $root 'src/TsubasaSharp.Cli/bin/Release/net11.0/TsubasaSharp.Cli.dll'
if (-not (Test-Path -LiteralPath $cliDll)) { throw "CLI assembly not found: $cliDll" }
if (-not (Test-Path -LiteralPath (Join-Path $upstreamPath 'tsubasa-server.exe')) -or -not (Test-Path -LiteralPath (Join-Path $upstreamPath 'tsubasa-client.exe'))) { throw "upstream binaries missing in $upstreamPath" }
if (-not $Commit) { $Commit = (& git -C $root rev-parse HEAD).Trim(); if ($LASTEXITCODE -ne 0) { throw 'git rev-parse failed' } }
$cliHash = (Get-FileHash -LiteralPath $cliDll -Algorithm SHA256).Hash.ToLowerInvariant()
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
& python (Join-Path $root 'scripts/interop/m4-obfs-interop.py') --dotnet $Dotnet --cli-dll $cliDll --upstream-dir $upstreamPath --log-dir $logDirPath --output $outputPath --commit $Commit --cli-sha256 $cliHash
exit $LASTEXITCODE
