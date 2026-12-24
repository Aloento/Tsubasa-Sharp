[CmdletBinding()]
param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path,
    [string]$KeyPath = $env:TSUBASA_SSH_KEY,
    [string]$RemoteHost = $env:TSUBASA_REMOTE_HOST,
    [string]$UpstreamPath = 'C:/CaChe/tsubasa-ref',
    [int]$Rounds = 3,
    [int]$PayloadBytes = 1200,
    [int]$Pps = 2000,
    [double]$WarmupSeconds = 2,
    [double]$SettleSeconds = 1,
    [double]$DurationSeconds = 10,
    [double]$DrainSeconds = 2,
    [int]$ShortRounds = 0,
    [int]$ShortPayloadBytes = 1100,
    [string]$EvidenceDir = '',
    [string]$BenchmarkDir = '',
    [string]$CsharpRuntimeEnv = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (Get-Variable -Name PSNativeCommandUseErrorActionPreference -ErrorAction SilentlyContinue) {
    $PSNativeCommandUseErrorActionPreference = $false
}
$Inv = [System.Globalization.CultureInfo]::InvariantCulture

function Write-Step([string]$Message) {
    Write-Host ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $Message)
}

function Invoke-BuildCommand {
    param(
        [Parameter(Mandatory = $true)][string]$Exe,
        [Parameter(Mandatory = $true)][string[]]$ArgList,
        [Parameter(Mandatory = $true)][string]$LogPath,
        [Parameter(Mandatory = $true)][string]$WorkingDir
    )
    $stdoutPath = $LogPath + '.stdout'
    $stderrPath = $LogPath + '.stderr'
    $p = Start-Process -FilePath $Exe -ArgumentList $ArgList -WorkingDirectory $WorkingDir -NoNewWindow -Wait -PassThru -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath
    $stdout = if (Test-Path -LiteralPath $stdoutPath) { Get-Content -Raw -LiteralPath $stdoutPath } else { '' }
    $stderr = if (Test-Path -LiteralPath $stderrPath) { Get-Content -Raw -LiteralPath $stderrPath } else { '' }
    Set-Content -LiteralPath $LogPath -Value ([string]$stdout + [Environment]::NewLine + [string]$stderr) -Encoding utf8NoBOM
    Write-Host ("--- build {0} exit={1} ---" -f (Split-Path -Leaf $LogPath), $p.ExitCode)
    Write-Host ([string]$stdout)
    if ([string]$stderr -ne '') { Write-Host ([string]$stderr) }
    return $p.ExitCode
}

function Invoke-RemoteCapture {
    param(
        [Parameter(Mandatory = $true)][string]$Command,
        [Parameter(Mandatory = $true)][string]$LogPath,
        [string]$Label = 'remote',
        [switch]$Quiet
    )
    $lines = @()
    $rc = 0
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        if (-not $Quiet) { Write-Step ("ssh {0} (attempt {1})" -f $Label, $attempt) }
        $out = & $sshExe @sshBase $RemoteHost $Command 2>&1
        $rc = $LASTEXITCODE
        $lines = @($out | ForEach-Object { [string]$_ })
        if ($rc -ne 255 -and $rc -ne -1) { break }
        if ($attempt -lt 4) {
            if (-not $Quiet) { Write-Host ("ssh transport error rc={0}; retrying in 3s" -f $rc) }
            Start-Sleep -Seconds 3
        }
    }
    Set-Content -LiteralPath $LogPath -Value ($lines -join [char]10) -Encoding utf8NoBOM
    if (-not $Quiet -and $lines.Count -gt 0) { Write-Host ($lines -join [char]10) }
    return [pscustomobject]@{ rc = $rc; text = ($lines -join [char]10); log = $LogPath }
}

function Invoke-ScpCapture {
    param(
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [Parameter(Mandatory = $true)][string]$LogPath,
        [string]$Label = 'scp'
    )
    $lines = @()
    $rc = 0
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        Write-Step ("scp {0} (attempt {1})" -f $Label, $attempt)
        $out = & $scpExe @scpBase @Arguments 2>&1
        $rc = $LASTEXITCODE
        $lines = @($out | ForEach-Object { [string]$_ })
        if ($rc -ne 255 -and $rc -ne -1) { break }
        if ($attempt -lt 4) {
            Write-Host ("scp transport error rc={0}; retrying in 3s" -f $rc)
            Start-Sleep -Seconds 3
        }
    }
    Set-Content -LiteralPath $LogPath -Value ($lines -join [char]10) -Encoding utf8NoBOM
    if ($lines.Count -gt 0) { Write-Host ($lines -join [char]10) }
    return $rc
}

function Resolve-DocOutputDir {
    param([string]$Path, [string]$AllowedPrefix, [string]$Label)
    if ([string]::IsNullOrWhiteSpace($Path)) { return $null }
    $full = if ([IO.Path]::IsPathRooted($Path)) { [IO.Path]::GetFullPath($Path) } else { [IO.Path]::GetFullPath((Join-Path $repoFull $Path)) }
    $rel = [IO.Path]::GetRelativePath($repoFull, $full).Replace('\', '/')
    # EvidenceDir prefixes end in '-' to allow any m2-netem-* label (e.g. m2-netem-baseline).
    # Directory prefixes (benchmark dir) require an exact match or a descendant path.
    $ok = ($rel -eq $AllowedPrefix) -or ($rel.StartsWith($AllowedPrefix + '/')) -or ($AllowedPrefix.EndsWith('-') -and $rel.StartsWith($AllowedPrefix))
    if (-not $ok) { throw ("{0} must stay under {1} (got relative path '{2}')" -f $Label, $AllowedPrefix, $rel) }
    if (Test-Path -LiteralPath $full) {
        $existing = @(Get-ChildItem -LiteralPath $full -Force -ErrorAction SilentlyContinue)
        if ($existing.Count -gt 0) { throw ("{0} is not empty: {1}; choose a new label or preserve existing evidence" -f $Label, $full) }
    }
    return $full
}

function Get-BlockText {
    param([string]$Text, [string]$Name)
    $pattern = '(?s)' + [regex]::Escape($Name + '_BEGIN') + '\r?\n(.*?)' + [regex]::Escape($Name + '_END')
    $m = [regex]::Match($Text, $pattern)
    if (-not $m.Success) { return $null }
    return $m.Groups[1].Value.Trim()
}

$repoFull = [IO.Path]::GetFullPath((Resolve-Path -LiteralPath $RepoRoot).Path).TrimEnd('\', '/')
if ([string]::IsNullOrWhiteSpace($KeyPath)) { throw 'SSH key path is required: pass -KeyPath or set TSUBASA_SSH_KEY' }
if ([string]::IsNullOrWhiteSpace($RemoteHost)) { throw 'Remote host is required: pass -RemoteHost or set TSUBASA_REMOTE_HOST' }
$keyFull = [IO.Path]::GetFullPath($KeyPath)
if (-not (Test-Path -LiteralPath $keyFull -PathType Leaf)) { throw ("SSH key not found: " + $keyFull) }
$sshExe = (Get-Command ssh -ErrorAction Stop).Source
$scpExe = (Get-Command scp -ErrorAction Stop).Source
$gitExe = (Get-Command git -ErrorAction Stop).Source
$goExe = (Get-Command go -ErrorAction Stop).Source
$tarExe = (Get-Command tar -ErrorAction Stop).Source
$dotnetExe = Join-Path $HOME '.dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnetExe -PathType Leaf)) { throw ("dotnet not found: " + $dotnetExe) }

$evidenceFull = Resolve-DocOutputDir -Path $EvidenceDir -AllowedPrefix 'docs/dev/evidence/m2-netem-' -Label 'EvidenceDir'
$benchmarkFull = Resolve-DocOutputDir -Path $BenchmarkDir -AllowedPrefix 'docs/dev/benchmarks/m2-netem-baseline' -Label 'BenchmarkDir'

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$artifactsRoot = Join-Path $repoFull 'artifacts\m2-netem'
$workRoot = Join-Path $artifactsRoot ("runs\" + $stamp)
if (Test-Path -LiteralPath $workRoot) { throw ("run directory already exists: " + $workRoot) }
$bundleDir = Join-Path $workRoot 'bundle'
$binDir = Join-Path $bundleDir 'bin'
$logsDir = Join-Path $workRoot 'logs'
$preflightLogs = Join-Path $workRoot 'controller-logs'
foreach ($d in @($workRoot, $bundleDir, $binDir, $logsDir, $preflightLogs)) { New-Item -ItemType Directory -Force -Path $d | Out-Null }

foreach ($k in @('DOTNET_CLI_TELEMETRY_OPTOUT', 'DOTNET_NOLOGO')) { Set-Item -Path ("Env:" + $k) -Value '1' }

$sshBase = @('-i', $keyFull, '-o', 'BatchMode=yes', '-o', 'ConnectTimeout=15', '-o', 'IdentitiesOnly=yes')
$scpBase = @('-i', $keyFull, '-o', 'BatchMode=yes', '-o', 'ConnectTimeout=15', '-o', 'IdentitiesOnly=yes')

$uploaded = $false
$exitCode = 0
$mainError = $null
$cleanupErrors = New-Object System.Collections.Generic.List[string]
$rawDir = Join-Path $workRoot 'collected\results'
$buildCommandStrings = New-Object System.Collections.Generic.List[string]
$buildInfo = $null

try {
    Write-Step ("repo=" + $repoFull + " workRoot=" + $workRoot)
    $repoCommit = ((& $gitExe -C $repoFull rev-parse HEAD) | Out-String).Trim()
    $repoStatus = @(& $gitExe -C $repoFull status --porcelain)
    $upstreamCommit = ((& $gitExe -C $UpstreamPath rev-parse HEAD) | Out-String).Trim()
    $upstreamStatus = @(& $gitExe -C $UpstreamPath status --porcelain)
    if ($repoCommit -notmatch '^[0-9a-f]{40}$') { throw 'cannot read repo HEAD commit' }
    if ($upstreamCommit -notmatch '^[0-9a-f]{40}$') { throw 'cannot read upstream HEAD commit' }
    Write-Step ("repo HEAD=" + $repoCommit + " upstream HEAD=" + $upstreamCommit)
    if ($upstreamStatus.Count -gt 0) { Write-Host ("WARNING: upstream has local changes: " + ($upstreamStatus -join '; ')) }

    $dotnetSdk = ((& $dotnetExe --version) | Out-String).Trim()
    $dotnetRuntimes = @(& $dotnetExe --list-runtimes)
    $dotnetInfo = ((& $dotnetExe --info) | Out-String)
    Set-Content -LiteralPath (Join-Path $preflightLogs 'dotnet-info.txt') -Value $dotnetInfo -Encoding utf8NoBOM

    # ---- netembench publish ----
    $benchProj = Join-Path $repoFull 'src\TsubasaSharp.NetemBench\TsubasaSharp.NetemBench.csproj'
    $benchArtifacts = Join-Path $artifactsRoot 'dotnet\netembench'
    $benchArgs = @('publish', $benchProj, '-c', 'Release', '-r', 'linux-x64', '--self-contained', 'true', '-p:PublishSingleFile=false', '-p:DebugType=None', '-p:DebugSymbols=false', '--artifacts-path', $benchArtifacts, '-v', 'minimal')
    $buildCommandStrings.Add('dotnet ' + ($benchArgs -join ' '))
    $rc = Invoke-BuildCommand -Exe $dotnetExe -ArgList $benchArgs -LogPath (Join-Path $logsDir 'publish-netembench.log') -WorkingDir $repoFull
    if ($rc -ne 0) { throw ("dotnet publish netembench failed rc=" + $rc) }
    $benchExe = Get-ChildItem -LiteralPath (Join-Path $benchArtifacts 'publish') -Recurse -File -Filter 'TsubasaSharp.NetemBench' | Where-Object { $_.Directory.Name -like 'release*' } | Select-Object -First 1
    if ($null -eq $benchExe) { throw 'netembench publish output not found' }
    $dst = Join-Path $binDir 'netembench'
    New-Item -ItemType Directory -Force -Path $dst | Out-Null
    Copy-Item -Path (Join-Path $benchExe.Directory.FullName '*') -Destination $dst -Recurse -Force
    if (-not (Test-Path -LiteralPath (Join-Path $dst 'TsubasaSharp.NetemBench'))) { throw 'netembench executable copy missing' }

    # ---- CLI publish ----
    $cliProj = Join-Path $repoFull 'src\TsubasaSharp.Cli\TsubasaSharp.Cli.csproj'
    $cliArtifacts = Join-Path $artifactsRoot 'dotnet\cli'
    $cliArgs = @('publish', $cliProj, '-c', 'Release', '-r', 'linux-x64', '--self-contained', 'true', '-p:PublishSingleFile=false', '-p:DebugType=None', '-p:DebugSymbols=false', '--artifacts-path', $cliArtifacts, '-v', 'minimal')
    $buildCommandStrings.Add('dotnet ' + ($cliArgs -join ' '))
    $rc = Invoke-BuildCommand -Exe $dotnetExe -ArgList $cliArgs -LogPath (Join-Path $logsDir 'publish-cli.log') -WorkingDir $repoFull
    if ($rc -ne 0) { throw ("dotnet publish cli failed rc=" + $rc) }
    $cliExe = Get-ChildItem -LiteralPath (Join-Path $cliArtifacts 'publish') -Recurse -File -Filter 'TsubasaSharp.Cli' | Where-Object { $_.Directory.Name -like 'release*' } | Select-Object -First 1
    if ($null -eq $cliExe) { throw 'CLI publish output not found' }
    $dstCli = Join-Path $binDir 'cli'
    New-Item -ItemType Directory -Force -Path $dstCli | Out-Null
    Copy-Item -Path (Join-Path $cliExe.Directory.FullName '*') -Destination $dstCli -Recurse -Force
    if (-not (Test-Path -LiteralPath (Join-Path $dstCli 'TsubasaSharp.Cli'))) { throw 'CLI executable copy missing' }

    # ---- upstream Go copy (git archive outside the product) and linux build ----
    $upstreamShort = $upstreamCommit.Substring(0, 12)
    $upstreamCopy = Join-Path $repoFull ("benchmarks\tmp\tsubasa-netem-upstream-" + $upstreamShort)
    if (-not (Test-Path -LiteralPath (Join-Path $upstreamCopy 'go.mod'))) {
        if (Test-Path -LiteralPath $upstreamCopy) { Remove-Item -LiteralPath $upstreamCopy -Recurse -Force }
        $zipPath = Join-Path $workRoot 'upstream-src.zip'
        & $gitExe -C $UpstreamPath archive --format=zip -o $zipPath $upstreamCommit 2>&1 | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'git archive upstream failed' }
        New-Item -ItemType Directory -Force -Path $upstreamCopy | Out-Null
        Expand-Archive -LiteralPath $zipPath -DestinationPath $upstreamCopy -Force
    }
    $goOutDir = Join-Path $binDir 'go'
    New-Item -ItemType Directory -Force -Path $goOutDir | Out-Null
    $oldGoEnv = @{ GOOS = $env:GOOS; GOARCH = $env:GOARCH; CGO_ENABLED = $env:CGO_ENABLED; GOTOOLCHAIN = $env:GOTOOLCHAIN }
    try {
        $env:GOOS = 'linux'
        $env:GOARCH = 'amd64'
        $env:CGO_ENABLED = '0'
        $env:GOTOOLCHAIN = 'auto'
        $goVersion = ((& $goExe version) | Out-String).Trim()
        $goToolchain = ((& $goExe -C $upstreamCopy env GOVERSION) | Out-String).Trim()
        $goEnvText = ((& $goExe -C $upstreamCopy env GOOS GOARCH CGO_ENABLED GOTOOLCHAIN GOVERSION GOFLAGS) | Out-String)
        Set-Content -LiteralPath (Join-Path $preflightLogs 'go-build-env.txt') -Value $goEnvText -Encoding utf8NoBOM
        $goClientArgs = @('build', '-trimpath', '-o', (Join-Path $goOutDir 'tsubasa-client'), './cmd/tsubasa-client')
        $goServerArgs = @('build', '-trimpath', '-o', (Join-Path $goOutDir 'tsubasa-server'), './cmd/tsubasa-server')
        $buildCommandStrings.Add('(cd benchmarks/tmp/' + (Split-Path $upstreamCopy -Leaf) + '; GOOS=linux GOARCH=amd64 CGO_ENABLED=0 go build -trimpath -o artifacts ... ' + ($goClientArgs -join ' ') + ')')
        $buildCommandStrings.Add('(cd benchmarks/tmp/' + (Split-Path $upstreamCopy -Leaf) + '; GOOS=linux GOARCH=amd64 CGO_ENABLED=0 go build -trimpath -o artifacts ... ' + ($goServerArgs -join ' ') + ')')
        $rc = Invoke-BuildCommand -Exe $goExe -ArgList $goClientArgs -LogPath (Join-Path $logsDir 'go-client.log') -WorkingDir $upstreamCopy
        if ($rc -ne 0) { throw ("go build client failed rc=" + $rc) }
        $rc = Invoke-BuildCommand -Exe $goExe -ArgList $goServerArgs -LogPath (Join-Path $logsDir 'go-server.log') -WorkingDir $upstreamCopy
        if ($rc -ne 0) { throw ("go build server failed rc=" + $rc) }
    } finally {
        foreach ($k in $oldGoEnv.Keys) {
            if ($null -eq $oldGoEnv[$k]) { Remove-Item -Path ("Env:" + $k) -ErrorAction SilentlyContinue } else { Set-Item -Path ("Env:" + $k) -Value $oldGoEnv[$k] }
        }
    }
    foreach ($n in @('tsubasa-client', 'tsubasa-server')) {
        if (-not (Test-Path -LiteralPath (Join-Path $goOutDir $n))) { throw ("go binary missing: " + $n) }
    }

    # ---- bundle (does not include upstream source) ----
    Copy-Item -LiteralPath (Join-Path $repoFull 'scripts\bench\m2-netem\netem_bench.py') -Destination (Join-Path $bundleDir 'netem_bench.py')
    Copy-Item -LiteralPath (Join-Path $repoFull 'scripts\bench\m2-netem\run-remote.sh') -Destination (Join-Path $bundleDir 'run-remote.sh')
    [IO.File]::WriteAllText((Join-Path $bundleDir '.netem-bench-owner'), 'tsubasa-netem-bench-v1', [System.Text.UTF8Encoding]::new($false))

    $buildInfo = [ordered]@{
        schema = 'tsubasa-netem-build-info/1'
        generated_at_utc = (Get-Date).ToUniversalTime().ToString('o')
        repo_commit = $repoCommit
        repo_worktree_status_at_build = @($repoStatus)
        upstream_commit = $upstreamCommit
        upstream_worktree_status_at_build = @($upstreamStatus)
        upstream_source = 'git archive of read-only C:/CaChe/tsubasa-ref into gitignored benchmarks/tmp; not shipped in bundle and not committed'
        csharp_runtime_env = $CsharpRuntimeEnv
        dotnet_sdk = $dotnetSdk
        dotnet_runtimes = @($dotnetRuntimes)
        go_version = $goVersion
        go_toolchain_effective_in_module = $goToolchain
        publish_mode = 'self-contained linux-x64, PublishSingleFile=false; runtime files are beside the apphost inside the bundle; no single-file extraction expected'
        build_commands = @($buildCommandStrings)
        host = [ordered]@{
            os = [Environment]::OSVersion.VersionString
            is64bit = [Environment]::Is64BitOperatingSystem
            machine = [Environment]::MachineName
            powershell = $PSVersionTable.PSVersion.ToString()
        }
        controller = 'scripts/bench/m2-netem/run-e2.ps1'
    }
    ($buildInfo | ConvertTo-Json -Depth 12) | Set-Content -LiteralPath (Join-Path $bundleDir 'build-info.json') -Encoding utf8NoBOM

    $bundleTar = Join-Path $workRoot 'bundle.tar.gz'
    & $tarExe -czf $bundleTar -C $bundleDir . 2>&1 | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'tar bundle failed' }
    Write-Step ("bundle tar bytes=" + (Get-Item -LiteralPath $bundleTar).Length)

    # ---- remote checks, upload, run ----
    Write-Step 'checking remote prerequisites and that /tmp/tsubasa-netem does not exist'
    $precheck = 'set -e; command -v python3 >/dev/null; command -v ip >/dev/null; command -v tc >/dev/null; command -v sudo >/dev/null; command -v tar >/dev/null; command -v timeout >/dev/null; command -v setsid >/dev/null; command -v nohup >/dev/null; if [ -e /tmp/tsubasa-netem ]; then echo REMOTE_TMP_PRESENT; exit 3; fi; echo REMOTE_TMP_ABSENT'
    $r = Invoke-RemoteCapture -Command $precheck -LogPath (Join-Path $preflightLogs 'remote-precheck.log') -Label 'precheck'
    if ($r.rc -ne 0 -or $r.text -notmatch '(?m)^REMOTE_TMP_ABSENT$') { throw ("remote precheck failed rc=" + $r.rc + " (remote /tmp/tsubasa-netem must be absent and tools available)") }

    $r = Invoke-RemoteCapture -Command 'mkdir -p /tmp/tsubasa-netem && printf %s tsubasa-netem-bench-v1 > /tmp/tsubasa-netem/.netem-bench-owner && echo REMOTE_DIR_CREATED' -LogPath (Join-Path $preflightLogs 'remote-mkdir.log') -Label 'mkdir'
    if ($r.rc -ne 0 -or $r.text -notmatch 'REMOTE_DIR_CREATED') { throw 'failed to create remote temp dir' }
    $uploaded = $true

    $rc = Invoke-ScpCapture -Arguments @($bundleTar, ($RemoteHost + ':/tmp/tsubasa-netem/bundle.tar.gz')) -LogPath (Join-Path $preflightLogs 'scp-bundle.log') -Label 'bundle'
    if ($rc -ne 0) { throw ("scp bundle failed rc=" + $rc) }
    $extract = 'set -e; tar -xzf /tmp/tsubasa-netem/bundle.tar.gz -C /tmp/tsubasa-netem; chmod -R u+rwX /tmp/tsubasa-netem; chmod +x /tmp/tsubasa-netem/bin/cli/TsubasaSharp.Cli /tmp/tsubasa-netem/bin/netembench/TsubasaSharp.NetemBench /tmp/tsubasa-netem/bin/go/tsubasa-client /tmp/tsubasa-netem/bin/go/tsubasa-server; test -x /tmp/tsubasa-netem/bin/cli/TsubasaSharp.Cli; test -x /tmp/tsubasa-netem/bin/netembench/TsubasaSharp.NetemBench; test -x /tmp/tsubasa-netem/bin/go/tsubasa-client; test -x /tmp/tsubasa-netem/bin/go/tsubasa-server; echo EXTRACT_OK'
    $r = Invoke-RemoteCapture -Command $extract -LogPath (Join-Path $preflightLogs 'remote-extract.log') -Label 'extract'
    if ($r.rc -ne 0 -or $r.text -notmatch 'EXTRACT_OK') { throw 'remote bundle extraction/chmod failed' }

    $warmText = $WarmupSeconds.ToString($Inv)
    $settleText = $SettleSeconds.ToString($Inv)
    $durationText = $DurationSeconds.ToString($Inv)
    $drainText = $DrainSeconds.ToString($Inv)
    $remoteRunArgs = '--binary-dir /tmp/tsubasa-netem/bin --results-dir /tmp/tsubasa-netem/results --rounds ' + $Rounds + ' --payload-bytes ' + $PayloadBytes + ' --pps ' + $Pps + ' --warmup-seconds ' + $warmText + ' --settle-seconds ' + $settleText + ' --duration-seconds ' + $durationText + ' --drain-seconds ' + $drainText + ' --short-rounds ' + $ShortRounds + ' --short-payload-bytes ' + $ShortPayloadBytes
    if ($CsharpRuntimeEnv) { $remoteRunArgs += ' --csharp-env "' + $CsharpRuntimeEnv + '"' }
    $launchCmd = 'cd /tmp/tsubasa-netem && (sudo -n nohup setsid bash /tmp/tsubasa-netem/run-remote.sh ' + $remoteRunArgs + ' > /tmp/tsubasa-netem/launcher.log 2>&1 < /dev/null &) && echo LAUNCHED'
    $r = Invoke-RemoteCapture -Command $launchCmd -LogPath (Join-Path $preflightLogs 'remote-launch.log') -Label 'launch'
    if ($r.rc -ne 0 -or $r.text -notmatch '(?m)^LAUNCHED$') { throw ("failed to launch detached remote harness rc=" + $r.rc) }
    $runDeadline = (Get-Date).ToUniversalTime().AddSeconds(600 + 90)
    $runRc = $null
    $lastProgress = ''
    while ((Get-Date).ToUniversalTime() -lt $runDeadline) {
        Start-Sleep -Seconds 3
        $pollCmd = 'if [ -f /tmp/tsubasa-netem/run.exit ]; then echo EXIT=$(cat /tmp/tsubasa-netem/run.exit); else echo RUNNING; if [ -f /tmp/tsubasa-netem/run.log ]; then tail -n 1 /tmp/tsubasa-netem/run.log; fi; fi'
        $poll = Invoke-RemoteCapture -Command $pollCmd -LogPath (Join-Path $preflightLogs 'run-poll.log') -Label 'poll' -Quiet
        if ($poll.rc -eq 0 -and $poll.text -match '(?m)^EXIT=(\d+)$') {
            $runRc = [int]$Matches[1]
            break
        }
        if ($poll.rc -ne 0) {
            Write-Host ("NOTE: poll transport error rc={0}; will retry" -f $poll.rc)
        } else {
            $progressLines = @($poll.text -split [char]10 | Where-Object { $_ -and $_ -ne 'RUNNING' })
            if ($progressLines.Count -gt 0 -and $progressLines[-1] -ne $lastProgress) {
                $lastProgress = $progressLines[-1]
                Write-Host ("  progress: " + $lastProgress)
            }
        }
    }
    if ($null -eq $runRc) { throw 'remote harness did not finish before the controller poll deadline (~690s)' }
    $fetch = Invoke-RemoteCapture -Command 'if [ -f /tmp/tsubasa-netem/run.log ]; then cat /tmp/tsubasa-netem/run.log; fi' -LogPath (Join-Path $workRoot 'remote-run.log') -Label 'fetch-run-log'
    if ($runRc -ne 0) { throw ("remote harness failed rc=" + $runRc + " (log: " + $fetch.log + ")") }
    Write-Step 'remote harness completed successfully'
} catch {
    $exitCode = 1
    $mainError = $_.Exception.Message
    Write-Host ("MAIN ERROR: " + $mainError) -ForegroundColor Red
} finally {
    if ($uploaded) {
        # 1) Idempotent remote cleanup, even if the harness already cleaned up or failed.
        try {
            $sc = Invoke-RemoteCapture -Command 'if [ -f /tmp/tsubasa-netem/state.json ]; then echo STATE_PRESENT; else echo STATE_ABSENT; fi' -LogPath (Join-Path $preflightLogs 'remote-state-check.log') -Label 'state-check'
            if ($sc.rc -eq 0 -and $sc.text -match '(?m)^STATE_PRESENT$') {
                $c = Invoke-RemoteCapture -Command 'sudo -n python3 /tmp/tsubasa-netem/netem_bench.py --cleanup-only --results-dir /tmp/tsubasa-netem/results' -LogPath (Join-Path $workRoot 'cleanup-only.log') -Label 'cleanup-only'
                if ($c.rc -ne 0) { $cleanupErrors.Add('remote cleanup-only rc=' + $c.rc); $exitCode = 1 }
            }
        } catch {
            $cleanupErrors.Add('cleanup-only exception: ' + $_.Exception.Message); $exitCode = 1
        }

        # 2) Collect remote results (including the latest cleanup artifacts) before deleting the temp root.
        try {
            $tarCmd = 'if [ -d /tmp/tsubasa-netem/results ]; then sudo -n tar -czf /tmp/tsubasa-netem/results.tar.gz -C /tmp/tsubasa-netem results && echo RESULTS_TARRED; else echo NO_RESULTS_DIR; fi'
            $t = Invoke-RemoteCapture -Command $tarCmd -LogPath (Join-Path $preflightLogs 'remote-results-tar.log') -Label 'results-tar'
            if ($t.rc -eq 0 -and $t.text -match '(?m)^RESULTS_TARRED$') {
                $localResultsTar = Join-Path $workRoot 'results.tar.gz'
                $rc = Invoke-ScpCapture -Arguments @(($RemoteHost + ':/tmp/tsubasa-netem/results.tar.gz'), $localResultsTar) -LogPath (Join-Path $preflightLogs 'scp-results.log') -Label 'results'
                if ($rc -ne 0) { $cleanupErrors.Add('scp results rc=' + $rc); $exitCode = 1 }
                else {
                    $collected = Join-Path $workRoot 'collected'
                    New-Item -ItemType Directory -Force -Path $collected | Out-Null
                    & $tarExe -xzf $localResultsTar -C $collected 2>&1 | Out-Host
                    if ($LASTEXITCODE -ne 0) { $cleanupErrors.Add('local extraction of remote results failed'); $exitCode = 1 }
                    elseif (-not (Test-Path -LiteralPath (Join-Path $rawDir 'summary.json'))) {
                        Write-Host 'NOTE: remote results have no summary.json (run failed or was partial); raw logs were still collected.'
                    }
                }
            } else {
                Write-Host 'NOTE: no remote results directory to collect.'
            }
        } catch {
            $cleanupErrors.Add('results collection exception: ' + $_.Exception.Message); $exitCode = 1
        }

        # 3) Remove only our marker-owned temp root.
        try {
            $rmCmd = 'if test -f /tmp/tsubasa-netem/.netem-bench-owner && test "$(tr -d "\r\n" < /tmp/tsubasa-netem/.netem-bench-owner)" = "tsubasa-netem-bench-v1"; then sudo -n rm -rf -- /tmp/tsubasa-netem; fi; if [ -e /tmp/tsubasa-netem ]; then echo TMP_STILL_PRESENT; else echo TMP_REMOVED; fi'
            $rm = Invoke-RemoteCapture -Command $rmCmd -LogPath (Join-Path $workRoot 'remote-remove.log') -Label 'remove-temp'
            if ($rm.rc -ne 0 -or $rm.text -notmatch 'TMP_REMOVED' -or $rm.text -match 'TMP_STILL_PRESENT') { $cleanupErrors.Add('remote temp root not removed'); $exitCode = 1 }
        } catch {
            $cleanupErrors.Add('remote removal exception: ' + $_.Exception.Message); $exitCode = 1
        }

        # 4) Independent post-cleanup verification (does not rely on the harness process).
        try {
            $verifyCmd = 'echo "VERIFY_UTC=$(date -u +%Y-%m-%dT%H:%M:%SZ)"; echo "NETNS_BEGIN"; ip netns list 2>&1 || true; echo "NETNS_END"; echo "LINKS_BEGIN"; ip -o link show | grep -E "tsubasa-(vcli|vsrv)" || true; echo "LINKS_END"; echo "PROCS_BEGIN"; ps -eo pid,comm,args | grep -E "[T]subasaSharp|[t]subasa-client|[t]subasa-server|[N]etemBench" || true; echo "PROCS_END"; echo "QDISC_BEGIN"; tc qdisc show 2>/dev/null | grep -i tsubasa || true; echo "QDISC_END"; echo "TMPDIR_STATE=$(if [ -e /tmp/tsubasa-netem ]; then echo PRESENT; else echo ABSENT; fi)"; echo "NETNS_DIR_STATE=$(if [ -e /var/run/netns ]; then echo PRESENT; else echo ABSENT; fi)"'
            $v = Invoke-RemoteCapture -Command $verifyCmd -LogPath (Join-Path $workRoot 'cleanup-verify.txt') -Label 'verify-cleanup'
            if ($v.rc -ne 0) { $cleanupErrors.Add('verification ssh rc=' + $v.rc); $exitCode = 1 }
            foreach ($blk in @('NETNS', 'LINKS', 'PROCS', 'QDISC')) {
                $body = Get-BlockText -Text $v.text -Name $blk
                if ($null -eq $body) { $cleanupErrors.Add('verification block missing: ' + $blk); $exitCode = 1 }
                elseif ($body -ne '') { $cleanupErrors.Add('verification block not empty: ' + $blk + ' -> ' + $body); $exitCode = 1 }
            }
            if ($v.text -notmatch '(?m)^TMPDIR_STATE=ABSENT$') { $cleanupErrors.Add('verification: /tmp/tsubasa-netem not absent'); $exitCode = 1 }
            if ($v.text -notmatch '(?m)^NETNS_DIR_STATE=ABSENT$') { $cleanupErrors.Add('verification: /var/run/netns not absent'); $exitCode = 1 }
        } catch {
            $cleanupErrors.Add('verification exception: ' + $_.Exception.Message); $exitCode = 1
        }
    }

    # 5) Copy final evidence into the allowed doc locations when requested.
    try {
        if (($null -ne $evidenceFull) -or ($null -ne $benchmarkFull)) {
            if (-not (Test-Path -LiteralPath (Join-Path $rawDir 'summary.json'))) {
                Write-Host 'NOTE: not copying evidence into docs because no summary.json was collected.'
            } else {
                if ($null -ne $evidenceFull) {
                    New-Item -ItemType Directory -Force -Path $evidenceFull | Out-Null
                    Copy-Item -Path (Join-Path $rawDir '*') -Destination $evidenceFull -Recurse -Force
                    $ctrlDir = Join-Path $evidenceFull 'controller'
                    New-Item -ItemType Directory -Force -Path $ctrlDir | Out-Null
                    foreach ($f in @('remote-run.log', 'cleanup-only.log', 'remote-remove.log', 'cleanup-verify.txt', 'remote-results-tar.log')) {
                        $src = Join-Path $workRoot $f
                        if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination (Join-Path $ctrlDir $f) -Force }
                    }
                    Copy-Item -LiteralPath $preflightLogs -Destination (Join-Path $ctrlDir 'controller-logs') -Recurse -Force
                    Copy-Item -LiteralPath $logsDir -Destination (Join-Path $ctrlDir 'build-logs') -Recurse -Force
                }
                if ($null -ne $benchmarkFull) {
                    New-Item -ItemType Directory -Force -Path $benchmarkFull | Out-Null
                    foreach ($f in @('summary.json', 'build-info.json', 'environment.json')) {
                        $src = Join-Path $rawDir $f
                        if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination (Join-Path $benchmarkFull $f) -Force }
                    }
                }
            }
        }
    } catch {
        $cleanupErrors.Add('copy evidence exception: ' + $_.Exception.Message); $exitCode = 1
    }
}

if ($cleanupErrors.Count -gt 0) {
    Write-Host 'CLEANUP/VERIFICATION ERRORS:' -ForegroundColor Red
    foreach ($e in $cleanupErrors) { Write-Host ('  - ' + $e) -ForegroundColor Red }
}
if ($mainError) { Write-Host ('MAIN ERROR: ' + $mainError) -ForegroundColor Red }
if ($exitCode -ne 0) {
    Write-Step ("FAILED; run directory: " + $workRoot)
    exit $exitCode
}
Write-Step ("OK; run directory: " + $workRoot)
if (Test-Path -LiteralPath (Join-Path $rawDir 'summary.json')) {
    try {
        $summary = Get-Content -Raw -LiteralPath (Join-Path $rawDir 'summary.json') | ConvertFrom-Json
        foreach ($b in @('csharp', 'go')) {
            $agg = $summary.aggregates.$b
            Write-Host ("AGG {0}: n={1} echo_goodput_mbps_median={2} echo_loss_fraction_median={3} cpu_seconds_per_gb_median={4} qdisc_drops_median={5}" -f $b, $agg.n_rounds, $agg.medians.echo_goodput_mbps, $agg.medians.echo_loss_fraction, $agg.medians.cpu_seconds_per_gb, $agg.medians.qdisc_drops_total)
        }
        if ($null -ne $summary.secondary_1100_bytes -and $summary.secondary_1100_bytes.executed) {
            foreach ($b in @('csharp', 'go')) {
                $agg = $summary.secondary_1100_bytes.aggregates.$b
                if ($null -ne $agg) { Write-Host ("SHORT1100 {0}: n={1} echo_goodput_mbps_median={2} echo_loss_fraction_median={3}" -f $b, $agg.n_rounds, $agg.medians.echo_goodput_mbps, $agg.medians.echo_loss_fraction) }
            }
        }
    } catch { Write-Host ('NOTE: could not print local summary: ' + $_.Exception.Message) }
}
exit 0
