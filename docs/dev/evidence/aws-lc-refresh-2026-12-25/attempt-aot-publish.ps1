$ErrorActionPreference = 'Continue'
$root = '<repo>'
Set-Location -LiteralPath $root
$log = Join-Path $root 'docs/dev/evidence/aws-lc-refresh-2026-12-25/aot-publish-attempt.log'
if (Test-Path -LiteralPath $log) { Remove-Item -LiteralPath $log }
function Add-Log([string]$text) { Add-Content -LiteralPath $log -Value $text -Encoding utf8 }
$out = Join-Path $env:TEMP ('tsubasa-bench-aot-attempt-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
Add-Log ('start=' + (Get-Date -Format o))
Add-Log ('head=' + ((& git rev-parse HEAD).Trim()))
Add-Log ('publishOut=' + $out)
Add-Log '--- command: dotnet publish src/TsubasaSharp.Benchmarks/TsubasaSharp.Benchmarks.csproj -c Release -r win-x64 -p:PublishAot=true -p:SelfContained=true -p:IlcInstructionSet=native -o <temp> ---'
& '<user-home>/.dotnet/dotnet.exe' publish src/TsubasaSharp.Benchmarks/TsubasaSharp.Benchmarks.csproj -c Release -r win-x64 -p:PublishAot=true -p:SelfContained=true -p:IlcInstructionSet=native -o $out 2>&1 | ForEach-Object { Add-Log $_ }
$code = $LASTEXITCODE
Add-Log ('exitCode=' + $code)
Add-Log ('outputExists=' + (Test-Path -LiteralPath $out))
if (Test-Path -LiteralPath $out) { Add-Log ('outputFiles=' + ((Get-ChildItem -LiteralPath $out -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Name) -join ',')) }
Add-Log ('end=' + (Get-Date -Format o))
Write-Output ('aot publish attempt exit=' + $code)
