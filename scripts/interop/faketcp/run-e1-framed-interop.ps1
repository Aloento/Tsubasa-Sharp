param(
    [string]$E1Host = $env:TSUBASA_REMOTE_HOST,
    [string]$KeyPath = $env:TSUBASA_SSH_KEY,
    [string]$Harness = 'benchmarks/tmp/faketcp/publish-framed/linux-x64/FakeTcpHarness',
    [string]$UpstreamServer = 'artifacts/faketcp/upstream-linux/tsubasa-server',
    [string]$LogPath = 'artifacts/evidence/faketcp-linux-raw/upstream-interop-framed-attempt.log'
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $PSScriptRoot))
Set-Location $repo
if ([string]::IsNullOrWhiteSpace($KeyPath)) { throw 'SSH key path is required: pass -KeyPath or set TSUBASA_SSH_KEY' }
if ([string]::IsNullOrWhiteSpace($E1Host)) { throw 'Remote host is required: pass -E1Host or set TSUBASA_REMOTE_HOST' }
if ($E1Host -notmatch '^[A-Za-z0-9._-]+@[A-Za-z0-9._-]+$') { throw '-E1Host must look like user@host' }
if (-not (Test-Path -LiteralPath $KeyPath)) { throw "SSH key not found: $KeyPath" }
if (-not (Test-Path -LiteralPath $Harness)) { throw "Harness missing: $Harness" }
if (-not (Test-Path -LiteralPath $UpstreamServer)) { throw "Upstream server missing: $UpstreamServer" }
$remote = '/tmp/tsubasa-faketcp-framed'
$sshArgs = @('-i', $KeyPath, '-o', 'BatchMode=yes', '-o', 'ConnectTimeout=10', '-o', 'IdentitiesOnly=yes')
$remoteScript = Join-Path $PSScriptRoot 'remote-run-framed.sh'
$setup = "set -e; mkdir -p $remote/harness $remote/upstream; echo remote_setup_ok"
& ssh @sshArgs $E1Host $setup; if ($LASTEXITCODE -ne 0) { throw 'remote mkdir failed' }
& scp -B -i $KeyPath -o ConnectTimeout=10 -o IdentitiesOnly=yes -- $Harness "${E1Host}:$remote/harness/FakeTcpHarness"; if ($LASTEXITCODE -ne 0) { throw 'scp harness failed' }
& scp -B -i $KeyPath -o ConnectTimeout=10 -o IdentitiesOnly=yes -- $UpstreamServer "${E1Host}:$remote/upstream/tsubasa-server"; if ($LASTEXITCODE -ne 0) { throw 'scp server failed' }
& scp -B -i $KeyPath -o ConnectTimeout=10 -o IdentitiesOnly=yes -- (Join-Path $PSScriptRoot 'udp_echo.py') "${E1Host}:$remote/udp_echo.py"; if ($LASTEXITCODE -ne 0) { throw 'scp udp_echo failed' }
& scp -B -i $KeyPath -o ConnectTimeout=10 -o IdentitiesOnly=yes -- $remoteScript "${E1Host}:$remote/remote-run-framed.sh"; if ($LASTEXITCODE -ne 0) { throw 'scp remote script failed' }
$lines = & ssh @sshArgs $E1Host "chmod 700 $remote/remote-run-framed.sh $remote/harness/FakeTcpHarness $remote/upstream/tsubasa-server && sudo -n bash $remote/remote-run-framed.sh" 2>&1 | ForEach-Object { "$_" }
$rc = $LASTEXITCODE
$lines | Set-Content -LiteralPath $LogPath -Encoding utf8
$lines | Select-Object -Last 45
Write-Output "E1_FRAMED_INTEROP_EXIT=$rc"
exit $rc
