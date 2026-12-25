$ErrorActionPreference = 'Continue'
$root = '<repo>'
Set-Location -LiteralPath $root
$log = Join-Path $root 'docs/dev/evidence/aws-lc-refresh-2026-12-25/platform-limits.log'
if (Test-Path -LiteralPath $log) { Remove-Item -LiteralPath $log }
function Add-Log([string]$text) { Add-Content -LiteralPath $log -Value $text -Encoding utf8 }
Add-Log ('capturedAt=' + (Get-Date -Format o))
Add-Log '--- UDP benchmark: build Release on Windows ---'
& '<user-home>/.dotnet/dotnet.exe' build src/TsubasaSharp.UdpIoBench/TsubasaSharp.UdpIoBench.csproj -c Release --nologo -v minimal 2>&1 | ForEach-Object { Add-Log $_ }
Add-Log ('udp-build-exit=' + $LASTEXITCODE)
Add-Log '--- UDP benchmark: attempt to run the existing roundtrip mode on Windows ---'
& '<user-home>/.dotnet/dotnet.exe' src/TsubasaSharp.UdpIoBench/bin/Release/net11.0/TsubasaSharp.UdpIoBench.dll --mode roundtrip --json <repo>/docs/dev/evidence/aws-lc-refresh-2026-12-25/udp-io-windows-attempt.json 2>&1 | ForEach-Object { Add-Log $_ }
Add-Log ('udp-run-exit=' + $LASTEXITCODE)
Add-Log '--- WSL availability ---'
$wsl = Get-Command wsl.exe -ErrorAction SilentlyContinue
if ($wsl) { $out = & $wsl.Source --status 2>&1; Add-Log ('wsl --status exit=' + $LASTEXITCODE); $out | ForEach-Object { Add-Log ([string]$_) } } else { Add-Log 'wsl.exe not found' }
$wsl2 = Get-Command wsl.exe -ErrorAction SilentlyContinue
if ($wsl2) { $out2 = & $wsl2.Source -l -q 2>&1; Add-Log ('wsl -l -q exit=' + $LASTEXITCODE); $out2 | ForEach-Object { Add-Log ([string]$_) } }
Add-Log '--- Docker availability ---'
$docker = Get-Command docker -ErrorAction SilentlyContinue; if ($docker) { Add-Log $docker.Source } else { Add-Log 'docker not found on PATH' }
Add-Log '--- Remote UDP runner prerequisites ---'
Add-Log ('TSUBASA_REMOTE_HOST set=' + [bool]$env:TSUBASA_REMOTE_HOST)
Add-Log ('TSUBASA_SSH_KEY set=' + [bool]$env:TSUBASA_SSH_KEY)
$sshConfig = Join-Path $HOME '.ssh/config'
if (Test-Path -LiteralPath $sshConfig) { Select-String -LiteralPath $sshConfig -Pattern '^Host ' | ForEach-Object { Add-Log ('ssh-config-host=' + $_.Line.Trim()) } } else { Add-Log 'no ~/.ssh/config' }
Add-Log '--- NativeAOT / MSVC toolchain checks ---'
$cl = Get-Command cl.exe -ErrorAction SilentlyContinue; Add-Log ('cl.exe on PATH=' + [bool]$cl)
$link = Get-Command link.exe -ErrorAction SilentlyContinue; Add-Log ('link.exe on PATH=' + [bool]$link)
$vswhere = 'C:/Program Files (x86)/Microsoft Visual Studio/Installer/vswhere.exe'
Add-Log ('vswhere exists=' + (Test-Path -LiteralPath $vswhere))
if (Test-Path -LiteralPath $vswhere) { & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>&1 | ForEach-Object { Add-Log ('vswhere-installpath=' + [string]$_) } ; Add-Log ('vswhere-exit=' + $LASTEXITCODE) }
Add-Log ('Windows Kits 10 bin exists=' + (Test-Path -LiteralPath 'C:/Program Files (x86)/Windows Kits/10/bin'))
Write-Output 'platform-limits log written'
