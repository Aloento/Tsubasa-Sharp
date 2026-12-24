[CmdletBinding()]
param(
    [string]$KeyPath = $env:TSUBASA_SSH_KEY,
    [string]$RemoteHost = $env:TSUBASA_REMOTE_HOST,
    [int]$PayloadBytes = 65536,
    [string]$RunLabel = '',
    [int]$TimeoutSeconds = 45,
    [switch]$SkipPublish
)

# End-to-end reproduction for the real Linux TUN + VpnHood.Net.TcpStack echo gate.
# Only E2 (<mesh-ip>) is supported by default. Remote state lives under
# /tmp/tsubasa-tun plus one tsubasa-m0tun interface and its 10.253.0.0/30 route;
# this script refuses to start if either already exists and verifies cleanup in finally.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($RunLabel)) {
    $RunLabel = $PayloadBytes.ToString([System.Globalization.CultureInfo]::InvariantCulture)
}
$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
Set-Location -LiteralPath $repoRoot
if ([string]::IsNullOrWhiteSpace($KeyPath)) { throw 'SSH key path is required: pass -KeyPath or set TSUBASA_SSH_KEY' }
if ([string]::IsNullOrWhiteSpace($RemoteHost)) { throw 'Remote host is required: pass -RemoteHost or set TSUBASA_REMOTE_HOST' }
if ($RemoteHost -notmatch '^[A-Za-z0-9._-]+@[A-Za-z0-9._-]+$') { throw '-RemoteHost must look like user@host' }
if (-not (Test-Path -LiteralPath $KeyPath -PathType Leaf)) { throw "SSH key not found: $KeyPath" }

$sshOptions = @('-i', $KeyPath, '-o', 'BatchMode=yes', '-o', 'ConnectTimeout=10', '-o', 'IdentitiesOnly=yes')
$work = Join-Path $repoRoot 'artifacts\tmp\tun-real'
$publishDir = Join-Path $work 'publish\linux-x64'
$stageRoot = Join-Path $work 'upload'
$stageDir = Join-Path $stageRoot 'tsubasa-tun'
$helperRunRoot = Join-Path $work 'helper-run'
$runLogsDir = Join-Path $helperRunRoot 'logs'
$evidenceDir = Join-Path $repoRoot 'docs\dev\evidence'

# 1. Build the trimmed, self-contained linux-x64 harness on this Windows host.
if (-not $SkipPublish) {
    $dotnet = Join-Path $HOME '.dotnet\dotnet.exe'
    if (-not (Test-Path -LiteralPath $dotnet -PathType Leaf)) { throw "dotnet not found at $dotnet" }
    if (Test-Path -LiteralPath $publishDir) { Remove-Item -LiteralPath $publishDir -Recurse -Force }
    & $dotnet publish (Join-Path $repoRoot 'scripts\tun-real-example\TunRealExample.csproj') -c Release -r linux-x64 `
        --self-contained true -p:PublishTrimmed=true -p:InvariantGlobalization=true -o $publishDir --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
}
if (-not (Test-Path -LiteralPath (Join-Path $publishDir 'TunRealExample') -PathType Leaf)) {
    throw "Published harness not found under $publishDir"
}

# 2. Refuse to run unless the remote host has none of our previous state.
$precheck = (& ssh @sshOptions $RemoteHost 'if ip link show dev tsubasa-m0tun >/dev/null 2>&1; then echo TUN_EXISTS; elif [ -e /tmp/tsubasa-tun ]; then echo DIR_EXISTS; else echo CLEAN; fi') -join "`n"
if ($LASTEXITCODE -ne 0 -or $precheck.Trim() -ne 'CLEAN') { throw "Remote precheck failed (need CLEAN): $precheck" }

# 3. Stage the publish output and scripts under one directory named tsubasa-tun, then
#    upload that directory to /tmp in one recursive scp, so every remote file is under /tmp/tsubasa-tun.
if (Test-Path -LiteralPath $stageRoot) { Remove-Item -LiteralPath $stageRoot -Recurse -Force }
$stagePublish = Join-Path $stageDir 'publish'
New-Item -ItemType Directory -Path $stagePublish, (Join-Path $stageDir 'logs') -Force | Out-Null
Copy-Item -Path (Join-Path $publishDir '*') -Destination $stagePublish -Recurse -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'client.py'), (Join-Path $PSScriptRoot 'remote-run.sh') -Destination $stageDir -Force
& scp @sshOptions -r $stageDir "${RemoteHost}:/tmp/"
if ($LASTEXITCODE -ne 0) { throw "scp upload failed with exit code $LASTEXITCODE" }
& ssh @sshOptions $RemoteHost 'chmod +x /tmp/tsubasa-tun/publish/TunRealExample /tmp/tsubasa-tun/remote-run.sh /tmp/tsubasa-tun/client.py'
if ($LASTEXITCODE -ne 0) { throw "remote chmod failed with exit code $LASTEXITCODE" }

$runExit = 1
$cleanupSucceeded = $false
try {
    # 4. Run the wrapper on E2. It captures baseline, runs the harness (which creates, configures and deletes the TUN),
    #    captures the after snapshot, and removes any leftover tsubasa-m0tun in its EXIT trap.
    & ssh @sshOptions $RemoteHost "cd /tmp/tsubasa-tun && RUN_LABEL=$RunLabel PAYLOAD_BYTES=$PayloadBytes TIMEOUT_SECONDS=$TimeoutSeconds ./remote-run.sh"
    $runExit = $LASTEXITCODE
    if ($runExit -ne 0) { Write-Warning "remote-run.sh exited $runExit; fetching logs before cleanup" }

    # 5. Fetch this run's logs and copy them under docs/dev/evidence/tun-real-*.
    if (Test-Path -LiteralPath $helperRunRoot) { Remove-Item -LiteralPath $helperRunRoot -Recurse -Force }
    New-Item -ItemType Directory -Path $helperRunRoot -Force | Out-Null
    & scp @sshOptions -r "${RemoteHost}:/tmp/tsubasa-tun/logs" $helperRunRoot
    if ($LASTEXITCODE -ne 0) { throw "scp log download failed with exit code $LASTEXITCODE" }
    New-Item -ItemType Directory -Path $evidenceDir -Force | Out-Null
    foreach ($kind in @('baseline', 'after')) {
        $src = Join-Path $runLogsDir "$kind-$RunLabel.txt"
        if (-not (Test-Path -LiteralPath $src -PathType Leaf)) { throw "Fetched log missing: $src" }
        Copy-Item -LiteralPath $src -Destination (Join-Path $evidenceDir "tun-real-$kind-$RunLabel.txt") -Force
    }
    $harnessLog = Join-Path $runLogsDir "harness-$RunLabel.log"
    if (-not (Test-Path -LiteralPath $harnessLog -PathType Leaf)) { throw "Fetched log missing: $harnessLog" }
    Copy-Item -LiteralPath $harnessLog -Destination (Join-Path $evidenceDir "tun-real-harness-$RunLabel.log") -Force
    Select-String -LiteralPath $harnessLog -Pattern ' STATS | RESULT:' | ForEach-Object { Write-Host $_.Line }
}
finally {
    # 6. Always remove only our remote interface/workspace and verify the end state. The cleanup script is
    #    base64-piped to bash so its pgrep patterns are not in the remote bash argv (no self-match).
    $cleanupScript = @'
set -u
echo "== helper cleanup (UTC) =="; date -u +%FT%TZ
if ip link show dev tsubasa-m0tun >/dev/null 2>&1; then sudo -n ip link del tsubasa-m0tun && echo "deleted leftover tsubasa-m0tun"; else echo "OK: interface tsubasa-m0tun absent"; fi
if [ -e /tmp/tsubasa-tun ]; then
  target=$(readlink -f /tmp/tsubasa-tun)
  echo "resolved target=$target"
  if [ "$target" = "/tmp/tsubasa-tun" ]; then rm -rf -- "$target" && echo "removed /tmp/tsubasa-tun"; else echo "REFUSING unexpected target"; exit 1; fi
else
  echo "OK: /tmp/tsubasa-tun already absent"
fi
fail=0
if ip link show dev tsubasa-m0tun >/dev/null 2>&1; then echo "FAIL: interface tsubasa-m0tun exists"; fail=1; else echo "OK: interface tsubasa-m0tun absent"; fi
if ip -4 route show 10.253.0.0/30 | grep -q .; then echo "FAIL: route 10.253.0.0/30 exists"; fail=1; else echo "OK: route 10.253.0.0/30 absent"; fi
if ip route show table all | grep -F -q -e "10.253." -e tsubasa; then echo "FAIL: route-table entry exists"; fail=1; else echo "OK: no 10.253/tsubasa route entries"; fi
if [ -e /tmp/tsubasa-tun ]; then echo "FAIL: /tmp/tsubasa-tun exists"; fail=1; else echo "OK: /tmp/tsubasa-tun absent"; fi
if pgrep -af "[T]unRealExample" >/dev/null 2>&1; then echo "FAIL: TunRealExample process exists"; pgrep -af "[T]unRealExample"; fail=1; else echo "OK: no TunRealExample process"; fi
if pgrep -af "[c]lient.py" >/dev/null 2>&1; then echo "FAIL: client.py process exists"; pgrep -af "[c]lient.py"; fail=1; else echo "OK: no client.py process"; fi
echo "== links =="; ip -br link
if [ "$fail" -ne 0 ]; then echo "HELPER CLEANUP: FAIL"; exit 1; fi
echo "HELPER CLEANUP: PASS"
'@
    $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($cleanupScript))
    $cleanupOutput = & ssh @sshOptions $RemoteHost "echo '$b64' | base64 -d | bash" 2>&1
    $cleanupExit = $LASTEXITCODE
    $cleanupText = ($cleanupOutput | Out-String)
    Write-Host $cleanupText
    if (Test-Path -LiteralPath $evidenceDir) {
        $cleanupFile = Join-Path $evidenceDir 'tun-real-helper-final-cleanup.txt'
        [System.IO.File]::WriteAllText($cleanupFile, $cleanupText, [System.Text.UTF8Encoding]::new($false))
    }
    $cleanupSucceeded = ($cleanupExit -eq 0)
}

if (-not $cleanupSucceeded) { throw 'Remote cleanup verification failed.' }
if ($runExit -ne 0) { throw "Real TUN echo run failed (remote-run.sh exit $runExit); logs were fetched." }
Write-Host "PASS: helper run payload=$PayloadBytes label=$RunLabel; evidence under docs/dev/evidence/tun-real-*"
