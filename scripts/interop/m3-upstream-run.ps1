param(
    [string]$Upstream = 'C:/CaChe/tsubasa-ref',
    [string]$Dotnet = (Join-Path $env:USERPROFILE '.dotnet/dotnet.exe'),
    [int]$PayloadBytes = 131072
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$go = (Get-Command go -ErrorAction Stop).Source
$relayDir = Join-Path $repo 'scripts/interop/m3-upstream-relay'
$clientProject = Join-Path $repo 'scripts/interop/m3-upstream-client/M3UpstreamInterop.csproj'
$relayExe = Join-Path $relayDir 'm3-upstream-relay.exe'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

Push-Location $Upstream
try {
    & $go build -o $relayExe (Join-Path $relayDir 'main.go')
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
} finally {
    Pop-Location
}
& $Dotnet build $clientProject -c Release --nologo -v minimal
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& $Dotnet (Join-Path $repo 'scripts/interop/m3-upstream-client/bin/Release/net11.0/M3UpstreamInterop.dll') --relay-exe $relayExe --size $PayloadBytes
exit $LASTEXITCODE
