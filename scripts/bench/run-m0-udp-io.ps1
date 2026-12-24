#Requires -Version 7.0
<#
.SYNOPSIS
    Run the M0/G0 UDP syscall-batching PoC on E1 (Linux x64) and record real results.

.DESCRIPTION
    Publishes src/TsubasaSharp.UdpIoBench self-contained for linux-x64 from this Windows host,
    copies the publish archive to E1 under /tmp/tsubasa-udpio only, executes it under timeout,
    captures the raw JSON report, removes the remote directory, verifies that it is absent and
    that no benchmark process remains, and writes result.json, run.log, summary.md and (when
    -EvidencePath is given) an evidence Markdown note.

    Remote access is non-interactive SSH/SCP using the supplied identity file. The script refuses
    to start when /tmp/tsubasa-udpio already exists or when a TsubasaSharp.UdpIoBench process is
    present on the remote host. It never removes a pre-existing remote directory.

.PARAMETER OutDir
    Directory for result.json, run.log and summary.md. Relative paths resolve from the repo root.
    Default: docs/dev/benchmarks/udp-io.

.PARAMETER EvidencePath
    Optional Markdown evidence file. Empty means no evidence file is written.

.PARAMETER PublishDir
    Local self-contained publish directory. Must be under artifacts/udp-io (gitignored).
    Default: artifacts/udp-io/publish-linux-x64.

    .PARAMETER RemoteHost
    SSH destination. Default: $env:TSUBASA_REMOTE_HOST (E1).

.PARAMETER IdentityFile
    SSH private key path. Default: $env:TSUBASA_SSH_KEY.

.PARAMETER Dotnet
    dotnet.exe path. When empty, PATH, DOTNET_ROOT and $HOME\.dotnet are searched.

.PARAMETER Commit
    Commit recorded in the JSON. Default: git rev-parse HEAD in this repo (or 'unknown').

.PARAMETER Label
    Free-form label recorded in the JSON. Default: e1-loopback.

.PARAMETER Samples
    Timed samples per workload (>=3, default 5), excluding warmup.

.PARAMETER WarmupMs
    Warmup target per workload in milliseconds (default 300).

.PARAMETER SampleMs
    Adaptive sample duration target in milliseconds (default 600).

.PARAMETER Payloads
    Comma-separated UDP payload sizes in bytes (default 64,1200).

.PARAMETER BatchSizes
    Comma-separated batched sendmmsg/recvmmsg batch sizes (default 32,64).

.PARAMETER BufferBytes
    Requested SO_RCVBUF/SO_SNDBUF bytes (default 1048576).

.PARAMETER Cpu
    sched_setaffinity CPU index for the sender/benchmark thread (default 0). Stream mode
    requires a non-negative value; -1 leaves it unpinned and is only valid for roundtrip mode.

.PARAMETER Mode
    Measurement topology: 'stream' (default) uses two threads pinned to distinct CPUs with
    overlapping send and receive; 'roundtrip' is the single-thread send-then-receive baseline.

.PARAMETER ReceiverCpu
    Stream mode receiver CPU index. -1 (default) lets the benchmark pick the first allowed CPU
    different from -Cpu.

.PARAMETER StreamWindow
    Stream mode in-flight datagram cap; 0 (default) selects an automatic window from the
    effective SO_RCVBUF (capped at 8192). Requires -Mode stream when non-zero.

.PARAMETER FlowCheck
    Stream mode receive-progress publish/check interval in messages (default 64).

.PARAMETER FlowWait
    Stream mode sender wait: 'block' (Monitor.Wait/PulseAll, default) or 'spin' (SpinWait).

.PARAMETER PhaseTiming
    Roundtrip mode only. Record wall time spent in send vs receive sections per sample.

.PARAMETER SyscallProbeIterations
    getpid syscall probe iterations per round, 0 = disable (default 100000, five rounds).

.PARAMETER SkipPublish
    Reuse PublishDir instead of running dotnet publish. The required files must exist.

.PARAMETER Force
    Allow overwriting existing result.json, summary.md, run.log and evidence file.

.EXAMPLE
    pwsh -NoProfile -File scripts/bench/run-m0-udp-io.ps1 -OutDir docs/dev/benchmarks/udp-io -EvidencePath docs/dev/evidence/udp-io-m0.md -Force
#>
[CmdletBinding()]
param(
    [string]$OutDir = 'docs/dev/benchmarks/udp-io',
    [string]$EvidencePath = '',
    [string]$PublishDir = 'artifacts/udp-io/publish-linux-x64',
    [string]$RemoteHost = $env:TSUBASA_REMOTE_HOST,
    [string]$IdentityFile = $env:TSUBASA_SSH_KEY,
    [string]$Dotnet = '',
    [string]$Commit = '',
    [string]$Label = 'e1-loopback',
    [int]$Samples = 5,
    [int]$WarmupMs = 300,
    [int]$SampleMs = 600,
    [string]$Payloads = '64,1200',
    [string]$BatchSizes = '32,64',
    [int]$BufferBytes = 1048576,
    [int]$Cpu = 0,
    [string]$Mode = 'stream',
    [int]$ReceiverCpu = -1,
    [int]$StreamWindow = 0,
    [int]$FlowCheck = 64,
    [string]$FlowWait = 'block',
    [switch]$PhaseTiming,
    [int]$SyscallProbeIterations = 100000,
    [switch]$SkipPublish,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$script:Invariant = [System.Globalization.CultureInfo]::InvariantCulture
$script:Utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$script:LF = [string][char]10
$script:RemoteRoot = '/tmp/tsubasa-udpio'
$script:BenchName = 'TsubasaSharp.UdpIoBench'
$script:RepoRoot = ''
$script:ArtifactDir = ''
$script:RemotePrepared = $false
$script:CleanupVerified = $false
$script:SshExe = ''
$script:ScpExe = ''
$script:SshBaseArgs = @()
$script:SshDestination = ''

function ConvertTo-PsLiteral {
    param([string]$Value)
    return "'" + $Value.Replace("'", "''") + "'"
}

function ConvertTo-ShLiteral {
    param([string]$Value)
    return "'" + $Value.Replace("'", "'\''") + "'"
}

function ConvertTo-MdCell {
    param([string]$Value)
    $s = $Value.Replace('|', '\|')
    return $s.Replace([string][char]13, ' ').Replace([string][char]10, ' ')
}

function Format-Bool {
    param([bool]$Value)
    if ($Value) { return 'true' }
    return 'false'
}

function Format-Number {
    param([double]$Value, [string]$Format = 'N0')
    return $Value.ToString($Format, $script:Invariant)
}

function Get-TextTail {
    param([string]$Text, [int]$MaxChars = 3000)
    if ($null -eq $Text) { return '' }
    if ($Text.Length -le $MaxChars) { return $Text }
    return $Text.Substring($Text.Length - $MaxChars)
}

function Resolve-RepoPath {
    param([string]$RepoRoot, [string]$Path)
    if ([string]::IsNullOrWhiteSpace($Path)) { throw 'path must not be empty' }
    if ([System.IO.Path]::IsPathRooted($Path)) { return [System.IO.Path]::GetFullPath($Path) }
    return [System.IO.Path]::GetFullPath((Join-Path $RepoRoot $Path))
}

function Write-Utf8File {
    param([string]$Path, [string]$Text)
    $dir = [System.IO.Path]::GetDirectoryName($Path)
    if ($dir) { [void][System.IO.Directory]::CreateDirectory($dir) }
    if ($null -eq $Text) { $Text = '' }
    $normalized = $Text.Replace(([string][char]13 + [string][char]10), $script:LF)
    $normalized = $normalized.Replace([string][char]13, $script:LF)
    [System.IO.File]::WriteAllText($Path, $normalized, $script:Utf8NoBom)
}

function Invoke-ExternalCaptured {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [string[]]$Arguments = @(),
        [Parameter(Mandatory)][string]$StdoutPath,
        [Parameter(Mandatory)][string]$StderrPath,
        [int]$TimeoutMs = 120000,
        [string]$WorkingDirectory = ''
    )
    $outDir = [System.IO.Path]::GetDirectoryName($StdoutPath)
    if ($outDir) { [void][System.IO.Directory]::CreateDirectory($outDir) }
    $errDir = [System.IO.Path]::GetDirectoryName($StderrPath)
    if ($errDir) { [void][System.IO.Directory]::CreateDirectory($errDir) }

    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $FilePath
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    if ($WorkingDirectory) { $psi.WorkingDirectory = $WorkingDirectory }
    foreach ($argument in $Arguments) { $psi.ArgumentList.Add($argument) }

    $proc = [System.Diagnostics.Process]::new()
    $proc.StartInfo = $psi
    try {
        [void]$proc.Start()
        $outTask = $proc.StandardOutput.ReadToEndAsync()
        $errTask = $proc.StandardError.ReadToEndAsync()
        $exited = $proc.WaitForExit($TimeoutMs)
        $timedOut = $false
        if (-not $exited) {
            $timedOut = $true
            try { $proc.Kill($true) } catch { }
            [void]$proc.WaitForExit(15000)
        }
        $stdout = $outTask.GetAwaiter().GetResult()
        $stderr = $errTask.GetAwaiter().GetResult()
        $code = if ($proc.HasExited) { $proc.ExitCode } else { -1 }
        [System.IO.File]::WriteAllText($StdoutPath, $stdout, $script:Utf8NoBom)
        [System.IO.File]::WriteAllText($StderrPath, $stderr, $script:Utf8NoBom)
        return [ordered]@{
            exitCode = [int]$code
            timedOut = [bool]$timedOut
            stdout = [string]$stdout
            stderr = [string]$stderr
        }
    }
    finally {
        if ($proc) { $proc.Dispose() }
    }
}

function Get-GitState {
    param([string]$RepoRoot, [string]$CommitOverride)
    $head = ''
    $dirty = $true
    $gitOk = $false
    try {
        $global:LASTEXITCODE = 0
        $headLine = & git -C $RepoRoot rev-parse HEAD 2>$null | Select-Object -First 1
        if ($LASTEXITCODE -eq 0 -and $null -ne $headLine) {
            $head = ([string]$headLine).Trim()
            $statusRows = @(& git -C $RepoRoot status --porcelain 2>$null)
            if ($LASTEXITCODE -eq 0) {
                $rowsWithText = @($statusRows | Where-Object { $_ -and ([string]$_).Trim().Length -gt 0 })
                $dirty = ($rowsWithText.Count -gt 0)
                $gitOk = $true
            }
        }
    }
    catch {
        $gitOk = $false
        $dirty = $true
    }
    $chosen = $head
    if (-not [string]::IsNullOrWhiteSpace($CommitOverride)) { $chosen = $CommitOverride.Trim() }
    if (-not $chosen) { $chosen = 'unknown' }
    return [ordered]@{
        commit = [string]$chosen
        head = [string]$head
        dirty = [bool]$dirty
        gitOk = [bool]$gitOk
    }
}

function ConvertTo-IntList {
    param([string]$Text, [string]$Name, [int]$Minimum, [int]$Maximum)
    if ([string]::IsNullOrWhiteSpace($Text)) { throw ($Name + ' requires a comma-separated list') }
    $set = [System.Collections.Generic.SortedSet[int]]::new()
    $parts = $Text.Split(',', [System.StringSplitOptions]::RemoveEmptyEntries -bor [System.StringSplitOptions]::TrimEntries)
    foreach ($part in $parts) {
        $value = 0
        if (-not [int]::TryParse($part, [System.Globalization.NumberStyles]::Integer, $script:Invariant, [ref]$value) -or $value -lt $Minimum -or $value -gt $Maximum) {
            throw ($Name + " expects integers in $Minimum..$Maximum; got '$part'")
        }
        [void]$set.Add($value)
    }
    if ($set.Count -eq 0) { throw ($Name + ' requires at least one value') }
    return @($set)
}

function Resolve-DotnetPath {
    param([string]$Explicit, [string]$RepoRoot)
    $candidates = [System.Collections.Generic.List[string]]::new()
    if (-not [string]::IsNullOrWhiteSpace($Explicit)) { $candidates.Add($Explicit) }
    $cmd = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    if ($cmd) { $candidates.Add([string]$cmd.Source) }
    if ($env:DOTNET_ROOT) { $candidates.Add((Join-Path $env:DOTNET_ROOT 'dotnet.exe')) }
    if ($env:USERPROFILE) { $candidates.Add((Join-Path $env:USERPROFILE '.dotnet\dotnet.exe')) }
    if ($env:HOME) { $candidates.Add((Join-Path $env:HOME '.dotnet\dotnet.exe')) }
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate -PathType Leaf)) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
    }
    throw 'dotnet.exe not found. Pass -Dotnet <path> (the repo pins .NET SDK 11.0.101 via global.json).'
}

function Resolve-OpenSshTool {
    param([string]$Name)
    $cmd = Get-Command ($Name + '.exe') -ErrorAction SilentlyContinue
    if ($cmd) { return [string]$cmd.Source }
    $sys = Join-Path $env:WINDIR ('System32\OpenSSH\' + $Name + '.exe')
    if (Test-Path -LiteralPath $sys -PathType Leaf) { return $sys }
    throw ($Name + '.exe not found on PATH or in System32\OpenSSH')
}

function Resolve-TarTool {
    $cmd = Get-Command tar.exe -ErrorAction SilentlyContinue
    if ($cmd) { return [string]$cmd.Source }
    $sys = Join-Path $env:WINDIR 'System32\tar.exe'
    if (Test-Path -LiteralPath $sys -PathType Leaf) { return $sys }
    throw 'tar.exe not found'
}

function Get-PreflightScriptText {
    $lines = @(
        'set -eu',
        'root=/tmp/tsubasa-udpio',
        'if ls -d "$root" >/dev/null 2>&1; then',
        '  echo "REMOTE_ROOT_EXISTS: refusing to reuse or delete it"',
        '  ls -ld "$root" 2>&1 || true',
        '  exit 77',
        'fi',
        'if pgrep -af "[T]subasaSharp.UdpIoBench" >/dev/null 2>&1; then',
        '  echo "LEFTOVER_BENCH_PROCESS: refusing to run"',
        '  pgrep -af "[T]subasaSharp.UdpIoBench" || true',
        '  exit 78',
        'fi',
        'echo "uname: $(uname -srm)"',
        'echo "os_pretty: $(. /etc/os-release; printf "%s" "$PRETTY_NAME")"',
        'echo "cpu_model: $(awk -F: ''/^model name/{sub(/^[ \t]+/, "", $2); print $2; exit}'' /proc/cpuinfo)"',
        'echo "nproc: $(nproc)"',
        'echo "cgroup_cpuset: $(cat /sys/fs/cgroup/cpuset.cpus.effective 2>/dev/null || echo unavailable)"',
        'echo "mem_kb: $(awk ''/^MemTotal:/{print $2}'' /proc/meminfo)"',
        'echo "dotnet: $(command -v dotnet 2>/dev/null || echo absent)"',
        'echo "timeout: $(command -v timeout)"',
        'echo "tar: $(command -v tar)"',
        'umask 077',
        'mkdir -m 700 "$root"',
        'echo "REMOTE_ROOT_CREATED: $root"'
    )
    return ($lines -join $script:LF) + $script:LF
}

function Get-RunScriptText {
    param([Parameter(Mandatory)][string]$BenchLine)
    $lines = @(
        'set -eu',
        'umask 077',
        'export DOTNET_EnableDiagnostics=0',
        'root=/tmp/tsubasa-udpio',
        'cleanup() { rm -rf -- "$root"; }',
        'trap cleanup EXIT',
        'trap ''exit 130'' INT',
        'trap ''exit 143'' TERM HUP',
        'cd "$root"',
        'tar -xzf publish.tar.gz',
        'rm -f publish.tar.gz',
        'chmod -R u+rwX .',
        'chmod u+x ./TsubasaSharp.UdpIoBench',
        'set +e',
        $BenchLine,
        'rc=$?',
        'set -e',
        '{',
        '  echo ''----- remote app stdout -----''',
        '  cat "$root/stdout.log" 2>/dev/null || true',
        '  echo ''----- remote app stderr -----''',
        '  cat "$root/stderr.log" 2>/dev/null || true',
        '  echo "----- remote app exit: $rc -----"',
        '} >&2',
        'if [ "$rc" -ne 0 ]; then exit "$rc"; fi',
        'if [ ! -s "$root/result.json" ]; then echo ''result.json missing or empty'' >&2; exit 90; fi',
        'cat "$root/result.json"'
    )
    return ($lines -join $script:LF) + $script:LF
}

function Get-CleanupScriptText {
    $lines = @(
        'set -u',
        'root=/tmp/tsubasa-udpio',
        'rc=0',
        'if [ -e "$root" ]; then',
        '  echo "NOTE remote root present before verification cleanup"',
        '  rm -rf -- "$root"',
        'fi',
        'if pgrep -af "[T]subasaSharp.UdpIoBench" >/dev/null 2>&1; then',
        '  echo "NOTE bench process present before verification cleanup"',
        '  pgrep -af "[T]subasaSharp.UdpIoBench" || true',
        '  pkill -TERM -f "[T]subasaSharp.UdpIoBench" || true',
        '  sleep 1',
        '  if pgrep -af "[T]subasaSharp.UdpIoBench" >/dev/null 2>&1; then',
        '    pkill -KILL -f "[T]subasaSharp.UdpIoBench" || true',
        '    sleep 0.2',
        '  fi',
        'fi',
        'if ls -d "$root" >/dev/null 2>&1; then',
        '  echo "REMOTE_ROOT_PRESENT"',
        '  ls -ld "$root" 2>&1 || true',
        '  rc=1',
        'else',
        '  echo "REMOTE_ROOT_ABSENT (ls -d $root exited nonzero)"',
        'fi',
        'if pgrep -af "[T]subasaSharp.UdpIoBench" >/dev/null 2>&1; then',
        '  echo "BENCH_PROCESS_PRESENT"',
        '  pgrep -af "[T]subasaSharp.UdpIoBench" || true',
        '  rc=1',
        'else',
        '  echo "NO_BENCH_PROCESS"',
        'fi',
        'exit "$rc"'
    )
    return ($lines -join $script:LF) + $script:LF
}

function Invoke-CleanupVerification {
    param([string]$StdoutPath, [string]$StderrPath, [int]$TimeoutMs = 30000)
    $remoteScript = Get-CleanupScriptText
    $remoteArgs = @($script:SshBaseArgs) + @($script:SshDestination, $remoteScript)
    return Invoke-ExternalCaptured -FilePath $script:SshExe -Arguments $remoteArgs -StdoutPath $StdoutPath -StderrPath $StderrPath -TimeoutMs $TimeoutMs -WorkingDirectory $script:RepoRoot
}

function New-SummaryMarkdown {
    param(
        [Parameter(Mandatory)]$Report,
        [Parameter(Mandatory)][string]$DotnetVersion,
        [Parameter(Mandatory)][string]$ReproCommand,
        [bool]$CleanupVerified = $false
    )
    $lines = [System.Collections.Generic.List[string]]::new()
    $generatedUtc = ([datetimeoffset]$Report.generatedAtUtc).UtcDateTime.ToString('yyyy-MM-dd HH:mm:ss') + ' UTC'
    $workloads = @($Report.workloads)
    $comparisons = @($Report.comparisons)
    $isStream = ([string]$Report.parameters.mode -eq 'stream')
    $sampleCountPerWorkload = @($workloads[0].samples).Count
    $allSampleCount = 0
    foreach ($w in $workloads) { $allSampleCount += @($w.samples).Count }
    $h = $Report.host
    $rt = $Report.runtime

    $lines.Add('# UDP 批量 I/O 基准 — E1 回环（schema/2）')
    $lines.Add('')
    $lines.Add('生成时间 ' + $generatedUtc + '，执行主机 E1（E1），脚本 scripts/bench/run-m0-udp-io.ps1。')
    $lines.Add('原始数据：[result.json](./result.json)；远端控制台：[run.log](./run.log)。')
    $lines.Add('')
    $lines.Add('## 结果')
    $lines.Add('')
    $lines.Add('每条消息是一个 UDP 数据报，在 127.0.0.1 发送一次并由回环接收一次；pps = 接收消息数 / 墙钟秒。每个 workload 预热后取 ' + $sampleCountPerWorkload + ' 个样本（轮次内各 workload 交错，奇数轮逆序），表中为中位数。')
    $lines.Add('')
    $lines.Add('| 负载 (B) | 批量大小 | 逐包中位 pps | 批量中位 pps | 中位 pps 比 | 配对倍速中位（范围） | syscalls/msg（逐包 → 批量） | CPU ms/msg（逐包 → 批量） |')
    $lines.Add('| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |')
    $fasterByMedian = 0
    $minPaired = [double]::MaxValue
    $maxPaired = [double]::MinValue
    foreach ($c in $comparisons) {
        if ([double]$c.speedup -gt 1.0) { $fasterByMedian++ }
        if ([double]$c.medianPairedSpeedup -lt $minPaired) { $minPaired = [double]$c.medianPairedSpeedup }
        if ([double]$c.medianPairedSpeedup -gt $maxPaired) { $maxPaired = [double]$c.medianPairedSpeedup }
        $lines.Add('| ' + $c.payloadBytes + ' | ' + $c.batchSize + ' | ' + (Format-Number ([double]$c.perPacketMedianPps)) + ' | ' + (Format-Number ([double]$c.batchMedianPps)) + ' | ' + (Format-Number ([double]$c.speedup) '0.00') + '× | ' + (Format-Number ([double]$c.medianPairedSpeedup) '0.00') + '×（' + (Format-Number ([double]$c.minPairedSpeedup) '0.00') + '–' + (Format-Number ([double]$c.maxPairedSpeedup) '0.00') + '×） | ' + ([double]$c.perPacketSyscallsPerMessage).ToString('0.0000', $script:Invariant) + ' → ' + ([double]$c.batchSyscallsPerMessage).ToString('0.0000', $script:Invariant) + ' | ' + ([double]$c.perPacketMedianCpuMsPerMessage).ToString('0.00000', $script:Invariant) + ' → ' + ([double]$c.batchMedianCpuMsPerMessage).ToString('0.00000', $script:Invariant) + ' |')
    }
    $lines.Add('')
    $lines.Add('按中位 pps：' + $fasterByMedian + ' / ' + $comparisons.Count + ' 个批量用例高于逐包；配对倍速中位数范围 ' + (Format-Number $minPaired '0.00') + '×–' + (Format-Number $maxPaired '0.00') + '×（配对倍速 = 同一轮样本中批量 pps / 逐包 pps，再取中位数）。')
    $lines.Add('是否“明显高于逐包”需结合配对范围与中位数判断；若中位倍速接近 1、配对范围跨过 1，或逐包与批量的样本分布明显重叠，则本次数据不支持该结论。')
    $lines.Add('')
    $lines.Add('完整性：' + $workloads.Count + ' 个 workload 的 self-test 全部通过；' + $allSampleCount + ' 个计时样本均满足发送数 = 接收数、发送字节 = 接收字节 = 消息数 × 负载字节、总 syscall 数 = send + recv 计数。')
    $lines.Add('')
    $lines.Add('## 逐 workload 中位数')
    $lines.Add('')
    $lines.Add('| 负载 (B) | 批量 | 每样本消息数 | 发送 syscall | 接收 syscall | 总 syscall | syscalls/msg | CPU ms/msg | user ms | system ms | 主动切换 | 被动切换 | send 阶段 ms | recv 阶段 ms | 流控窗口 |')
    $lines.Add('| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |')
    foreach ($w in $workloads) {
        $sendPhase = if ($null -ne $w.medianSendPhaseMs) { Format-Number ([double]$w.medianSendPhaseMs) '0.0' } else { '—' }
        $recvPhase = if ($null -ne $w.medianRecvPhaseMs) { Format-Number ([double]$w.medianRecvPhaseMs) '0.0' } else { '—' }
        $window = if ($null -ne $w.streamWindowMessages) { [string]$w.streamWindowMessages } else { '—' }
        $lines.Add('| ' + $w.payloadBytes + ' | ' + $w.batchSize + ' | ' + (Format-Number ([double]$w.medianMessagesReceived)) + ' | ' + (Format-Number ([double]$w.medianSendSyscalls)) + ' | ' + (Format-Number ([double]$w.medianRecvSyscalls)) + ' | ' + (Format-Number ([double]$w.medianTotalSyscalls)) + ' | ' + ([double]$w.medianSyscallsPerMessage).ToString('0.0000', $script:Invariant) + ' | ' + ([double]$w.medianCpuMsPerMessage).ToString('0.00000', $script:Invariant) + ' | ' + (Format-Number ([double]$w.medianUserCpuMs) '0.0') + ' | ' + (Format-Number ([double]$w.medianSystemCpuMs) '0.0') + ' | ' + (Format-Number ([double]$w.medianVoluntaryContextSwitches)) + ' | ' + (Format-Number ([double]$w.medianInvoluntaryContextSwitches)) + ' | ' + $sendPhase + ' | ' + $recvPhase + ' | ' + $window + ' |')
    }
    $lines.Add('')
    $lines.Add('CPU 口径：每样本前后各读一次 getrusage(RUSAGE_SELF)，取 user+system 的毫秒差，覆盖进程内全部线程（包含接收线程，若为 stream）；CPU ms/msg = CPU 毫秒差 / 该样本接收消息数。缓存与后台线程的影响使这些值略高于纯内联成本，只用于同轮相对比较。')
    if ($null -ne $Report.syscallProbe) {
        $lines.Add('syscall 探针：libc getpid 经 P/Invoke 在绑定的主线程紧循环调用；每轮 ' + $Report.syscallProbe.iterationsPerRound + ' 次 × ' + $Report.syscallProbe.rounds + ' 轮，中位 ' + (Format-Number ([double]$Report.syscallProbe.medianNsPerCall) '0.0') + ' ns/call。它只给 syscall 进入/退出成本量级作下界参考，不等于 sendto/recvmmsg 的完整成本。')
    }
    if ([bool]$Report.parameters.phaseTiming) {
        $lines.Add('阶段计时：已启用（仅 roundtrip）。每个迭代在 send 前、send 后、recv 后各读一次 Stopwatch.GetTimestamp；send 阶段 ms 与 recv 阶段 ms 为该样本内累计的墙钟时间。它多出 3 次时间戳读取/迭代，会给逐包路径带来更大的相对开销，因此仅作诊断，正式 pps 对比应在关闭阶段计时的运行中读取。')
    } else {
        $lines.Add('阶段计时：未启用（默认；避免每迭代 3 次 Stopwatch.GetTimestamp 给逐包路径带来更大的相对开销）。')
    }
    $lines.Add('')
    $lines.Add('## 环境')
    $lines.Add('')
    $lines.Add('| 项目 | 值 |')
    $lines.Add('| --- | --- |')
    $reqCpuText = if ($null -ne $h.requestedCpu) { [string]$h.requestedCpu } else { 'none' }
    $receiverCpuText = if ($null -ne $h.receiverCpuRequested) { [string]$h.receiverCpuRequested } else { 'n/a' }
    $receiverObsText = if ($null -ne $h.receiverCpuObserved) { [string]$h.receiverCpuObserved } else { 'n/a' }
    $affinityText = if ($isStream) {
        'sender requested ' + $reqCpuText + ' observed ' + $h.cpuObservedStart + '→' + $h.cpuObservedEnd + ', receiver requested ' + $receiverCpuText + ' observed ' + $receiverObsText + '; allowed ' + $h.cpuAllowedAtStart + ' → ' + $h.cpuAllowedAfterPin + ' → ' + $h.cpuAllowedAtEnd
    } else {
        'requested ' + $reqCpuText + '; observed CPU ' + $h.cpuObservedStart + '→' + $h.cpuObservedEnd + '; allowed ' + $h.cpuAllowedAtStart + ' → ' + $h.cpuAllowedAfterPin + ' → ' + $h.cpuAllowedAtEnd
    }
    $cgroupMax = if ([string]::IsNullOrWhiteSpace([string]$h.cgroupCpuMax)) { 'unavailable' } else { [string]$h.cgroupCpuMax }
    $mib = 1048576.0
    $lines.Add('| CPU | ' + (ConvertTo-MdCell ([string]$h.cpuModel + '; ' + $h.processorCount + ' logical CPUs (' + $h.onlineCpus + ' online); cgroup cpuset ' + $h.cgroupCpuset + '; cgroup cpu.max ' + $cgroupMax)) + ' |')
    $lines.Add('| CPU 拓扑 | ' + (ConvertTo-MdCell ('physicalCoresUsed=' + $h.physicalCoresUsed + '; threadSiblings=' + $h.threadSiblings)) + ' |')
    $lines.Add('| CPU 亲和性 | ' + (ConvertTo-MdCell $affinityText) + ' |')
    $lines.Add('| 系统 | ' + (ConvertTo-MdCell ([string]$h.osPrettyName + ' (version ' + $h.osVersionId + '); kernel ' + $h.kernelRelease + '; ' + $h.architecture)) + ' |')
    $lines.Add('| 内存 | ' + (Format-Number ([double]$h.memoryTotalBytes / $mib)) + ' MiB total; available ' + (Format-Number ([double]$h.memoryAvailableBytesAtStart / $mib)) + ' MiB at start, ' + (Format-Number ([double]$h.memoryAvailableBytesAtEnd / $mib)) + ' MiB at end |')
    $lines.Add('| 负载均值 | ' + (ConvertTo-MdCell ([string]$h.loadAverageStart + ' at start; ' + $h.loadAverageEnd + ' at end')) + ' |')
    $lines.Add('| 运行时 | ' + (ConvertTo-MdCell ([string]$rt.frameworkDescription + '; Environment.Version ' + $rt.environmentVersion + '; RID ' + $rt.runtimeIdentifier + '; ' + $rt.osArchitecture + '/' + $rt.processArchitecture + '; 64-bit=' + (Format-Bool ([bool]$rt.is64BitProcess)))) + ' |')
    $lines.Add('| 提交 | ' + (ConvertTo-MdCell ([string]$Report.commit + ' (commitDirty=' + (Format-Bool ([bool]$Report.commitDirty)) + '); label ' + $Report.label)) + ' |')
    $lines.Add('| 发布工具链 | self-contained linux-x64 publish using .NET SDK ' + $DotnetVersion + ' on the Windows host |')
    $lines.Add('| 远端暂存 | /tmp/tsubasa-udpio only; cleanup verified=' + (Format-Bool $CleanupVerified) + ' |')
    $lines.Add('')
    $lines.Add('## 方法')
    $lines.Add('')
    if ($isStream) {
        $lines.Add('- 范围：单进程、' + [string]$Report.methodology.topology + '。预热后每 workload ' + $sampleCountPerWorkload + ' 个样本，轮内按 workload 交错，奇数轮逆序。')
    } else {
        $lines.Add('- 范围：单进程、单基准线程、127.0.0.1 IPv4 UDP 回环。每个迭代先发送 B 个数据报，再接收同样 B 个（收发不重叠）；预热后每 workload ' + $sampleCountPerWorkload + ' 个样本，轮内交错，奇数轮逆序。')
    }
    $lines.Add('- 逐包：每条数据报一次 sendto + 一次 recvfrom（libc P/Invoke）。批量：每 B 条数据报一次 sendmmsg + 一次 recvmmsg（批量大小 ' + (@($Report.parameters.batchSizes) -join ', ') + '）；启动时校验 Linux x64 结构体布局。')
    $lines.Add('- 计数：消息为完成的数据报；字节为每个方向的 UDP 负载字节；syscall 数为 libc P/Invoke 调用次数，包含 EINTR 重试与短返回的续传。每样本消息数按预热吞吐自适应，目标时长 ' + $Report.parameters.sampleTargetMs + ' ms，见 result.json 的 messagesPerSample。')
    $sndSet = @($workloads | ForEach-Object { [string]$_.socket.sendSocketSndBufEffectiveBytes } | Sort-Object -Unique) -join ' / '
    $rcvSet = @($workloads | ForEach-Object { [string]$_.socket.receiveSocketRcvBufEffectiveBytes } | Sort-Object -Unique) -join ' / '
    $lines.Add('- 校验：每个 workload 计时前用不同槽位内容自检；消息数或字节不匹配即中止。请求 socket 缓冲 = ' + $Report.parameters.bufferBytesRequested + ' B；发送 socket 有效 SO_SNDBUF = ' + $sndSet + ' B，接收 socket 有效 SO_RCVBUF = ' + $rcvSet + ' B。')
    if ($isStream) {
        $lines.Add('- 流控：stream 使用的流控参数见上方 workload 表的“流控窗口”列与 parameters（streamWindowMessages / streamFlowCheckMessages / streamFlowWait）。recvmmsg 使用 MSG_WAITFORONE，在有数据时尽量一次排空，另带 5s 超时以防丢包后挂死。')
        $lines.Add('- 限制：回环微基准仅测 syscall 批量；E1 只有 2 个逻辑 CPU 且为同一物理核的 SMT 兄弟（见 CPU 拓扑），两线程无法获得独立执行资源。这不代表 NIC、多流、加密或一般网络栈容量；宿主其他活动未受控。')
    } else {
        $lines.Add('- 限制：回环微基准（单线程、串行收发）仅测 syscall 批量，不代表 NIC、多流、加密或一般网络栈容量；宿主其他活动未受控。')
    }
    $lines.Add('')
    $lines.Add('## 复现')
    $lines.Add('')
    $lines.Add('在仓库根目录、Windows 主机上运行（PowerShell 7、git、Windows OpenSSH、.NET SDK 11；使用本机默认 IdentityFile）：')
    $lines.Add('')
    $lines.Add('~~~powershell')
    $lines.Add($ReproCommand)
    $lines.Add('~~~')
    $lines.Add('')
    $lines.Add('脚本把项目发布为 linux-x64 self-contained，只暂存 /tmp/tsubasa-udpio 到 E1，用 timeout 运行，从 stdout 取回 JSON，删除目录并确认目录不存在且没有残留基准进程。详细说明与结论见 docs/dev/benchmarks/udp-io/ 和 docs/dev/evidence/udp-io-*.md。')
    return ($lines -join $script:LF) + $script:LF
}

function New-EvidenceMarkdown {
    param(
        [Parameter(Mandatory)]$Report,
        [Parameter(Mandatory)]$Context,
        [Parameter(Mandatory)][string]$ResultLink,
        [Parameter(Mandatory)][string]$SummaryLink,
        [Parameter(Mandatory)][string]$RunLogLink
    )
    $lines = [System.Collections.Generic.List[string]]::new()
    $finishedUtc = ([datetimeoffset]$Report.generatedAtUtc).UtcDateTime.ToString('yyyy-MM-dd HH:mm:ss') + ' UTC'
    $startedUtc = ([datetimeoffset]$Report.startedAtUtc).UtcDateTime.ToString('yyyy-MM-dd HH:mm:ss') + ' UTC'
    $workloads = @($Report.workloads)
    $comparisons = @($Report.comparisons)
    $isStream = ([string]$Report.parameters.mode -eq 'stream')
    $allSampleCount = 0
    foreach ($w in $workloads) { $allSampleCount += @($w.samples).Count }

    $speeds = @($comparisons | ForEach-Object { [double]$_.speedup })
    $minSpeed = $speeds[0]
    $maxSpeed = $speeds[0]
    $fasterCount = 0
    foreach ($speed in $speeds) {
        if ($speed -lt $minSpeed) { $minSpeed = $speed }
        if ($speed -gt $maxSpeed) { $maxSpeed = $speed }
        if ($speed -gt 1.0) { $fasterCount++ }
    }
    $speedRange = (Format-Number $minSpeed '0.00') + 'x–' + (Format-Number $maxSpeed '0.00') + 'x'
    $claim = if ($fasterCount -eq $comparisons.Count) {
        'All ' + $comparisons.Count + ' tested payload/batch combinations achieved higher median pps with sendmmsg/recvmmsg batching than with per-packet sendto/recvfrom (speedup ' + $speedRange + ').'
    } else {
        ([string]$fasterCount) + ' of ' + $comparisons.Count + ' tested payload/batch combinations achieved higher median pps with sendmmsg/recvmmsg batching than with per-packet sendto/recvfrom (speedup ' + $speedRange + ').'
    }
    if ($fasterCount -ne $comparisons.Count) {
        $claim += ' This run does not establish the M0/G0 claim that batch I/O pps is clearly above the per-packet syscall baseline; note the kernel-bound limitation below.'
    }

    $lines.Add('# Evidence — M0/G0 UDP batch I/O benchmark (Linux loopback, E1)')
    $lines.Add('')
    $lines.Add('- Run finished (UTC): ' + $finishedUtc + ' (started ' + $startedUtc + '; duration ' + (Format-Number ([double]$Report.durationSeconds) '0.00') + ' s)')
    $lines.Add('- Label: ' + $Report.label + '; recorded commit: ' + $Report.commit + '; commitDirty: ' + (Format-Bool ([bool]$Report.commitDirty)) + '; git HEAD: ' + $Context['GitHead'])
    $lines.Add('- Raw artifacts: [result.json](' + $ResultLink + '), [summary.md](' + $SummaryLink + '), [run.log](' + $RunLogLink + ')')
    $lines.Add('')
    $lines.Add('## Claim and result')
    $lines.Add('')
    $lines.Add($claim + ' These are actual measurements from the C# libc P/Invoke PoC in src/TsubasaSharp.UdpIoBench, produced on E1 during this run; no numbers are simulated or copied from another run.')
    $lines.Add('')
    $lines.Add('| Payload (B) | Batch | Per-packet median pps | Batched median pps | Speedup | Per-packet → batch syscalls/message |')
    $lines.Add('| ---: | ---: | ---: | ---: | ---: | ---: |')
    foreach ($c in $comparisons) {
        $lines.Add('| ' + $c.payloadBytes + ' | ' + $c.batchSize + ' | ' + (Format-Number ([double]$c.perPacketMedianPps)) + ' | ' + (Format-Number ([double]$c.batchMedianPps)) + ' | ' + (Format-Number ([double]$c.speedup) '0.00') + '× | ' + ([double]$c.perPacketSyscallsPerMessage).ToString('0.0000', $script:Invariant) + ' → ' + ([double]$c.batchSyscallsPerMessage).ToString('0.0000', $script:Invariant) + ' |')
    }
    $lines.Add('')
    $lines.Add('Data-integrity checks: all ' + $workloads.Count + ' workload self-tests passed; all ' + $allSampleCount + ' timed samples had messagesSent == messagesReceived and bytesSent == bytesReceived; each sample had bytesSent == messagesSent * payloadBytes and totalSyscalls == sendSyscalls + recvSyscalls. Raw per-sample counters are in result.json.')
    $lines.Add('')
    if ($fasterCount -ne $comparisons.Count) {
        $lines.Add('Outcome: syscall counts fell as designed, but median pps did not improve in every tested case. This run is a real measurement of the tested topology and does not, by itself, satisfy the G0 batching-pps criterion.')
        $lines.Add('')
    }
    $lines.Add('### Per-sample pps')
    $lines.Add('')
    $lines.Add('| Payload (B) | Mode | Batch | Samples in order (pps) | Median pps | Min–max pps |')
    $lines.Add('| ---: | --- | ---: | --- | ---: | ---: |')
    foreach ($w in $workloads) {
        $sampleText = (@($w.samples | ForEach-Object { Format-Number ([double]$_.pps) 'N0' }) -join ', ')
        $lines.Add('| ' + $w.payloadBytes + ' | ' + $w.mode + ' | ' + $w.batchSize + ' | ' + $sampleText + ' | ' + (Format-Number ([double]$w.medianPps)) + ' | ' + (Format-Number ([double]$w.minPps)) + '–' + (Format-Number ([double]$w.maxPps)) + ' |')
    }
    $lines.Add('')
    $lines.Add('## Environment (from raw JSON)')
    $lines.Add('')
    $h = $Report.host
    $rt = $Report.runtime
    $reqCpuText = if ($null -ne $h.requestedCpu) { [string]$h.requestedCpu } else { 'none' }
    $receiverCpuText = if ($null -ne $h.receiverCpuRequested) { [string]$h.receiverCpuRequested } else { 'n/a' }
    $receiverObsText = if ($null -ne $h.receiverCpuObserved) { [string]$h.receiverCpuObserved } else { 'n/a' }
    $affinityText = if ($isStream) {
        'sender requested ' + $reqCpuText + ' observed ' + $h.cpuObservedStart + '→' + $h.cpuObservedEnd + ', receiver requested ' + $receiverCpuText + ' observed ' + $receiverObsText + '; allowed at start ' + $h.cpuAllowedAtStart + ', after pin ' + $h.cpuAllowedAfterPin + ', at end ' + $h.cpuAllowedAtEnd
    } else {
        'requested ' + $reqCpuText + '; observed CPU ' + $h.cpuObservedStart + '→' + $h.cpuObservedEnd + '; allowed at start ' + $h.cpuAllowedAtStart + ', after pin ' + $h.cpuAllowedAfterPin + ', at end ' + $h.cpuAllowedAtEnd
    }
    $mib = 1048576.0
    $lines.Add('- CPU: ' + $h.cpuModel + '; ' + $h.processorCount + ' logical CPUs online (' + $h.onlineCpus + '); cgroup cpuset ' + $h.cgroupCpuset)
    $lines.Add('- CPU affinity: ' + $affinityText)
    $lines.Add('- Memory: ' + (Format-Number ([double]$h.memoryTotalBytes / $mib)) + ' MiB total; available ' + (Format-Number ([double]$h.memoryAvailableBytesAtStart / $mib)) + ' MiB at start → ' + (Format-Number ([double]$h.memoryAvailableBytesAtEnd / $mib)) + ' MiB at end')
    $lines.Add('- Load average: ' + $h.loadAverageStart + ' → ' + $h.loadAverageEnd)
    $lines.Add('- OS: ' + $h.osPrettyName + ' (version ' + $h.osVersionId + '); kernel ' + $h.kernelRelease + '; machine ' + $h.machineName + '; architecture ' + $h.architecture)
    $lines.Add('- Runtime: ' + $rt.frameworkDescription + '; Environment.Version ' + $rt.environmentVersion + '; RID ' + $rt.runtimeIdentifier + '; ' + $rt.osArchitecture + '/' + $rt.processArchitecture + '; 64-bit=' + (Format-Bool ([bool]$rt.is64BitProcess)))
    $lines.Add('- Commit: ' + $Report.commit + '; commitDirty=' + (Format-Bool ([bool]$Report.commitDirty)) + '; label ' + $Report.label)
    $lines.Add('- Publish toolchain: .NET SDK ' + $Context['DotnetVersion'] + ' at ' + $Context['DotnetExe'] + ' on the Windows host, self-contained linux-x64 publish')
    $flowParams = if ($isStream) { '; streamWindowMessages=' + $Report.parameters.streamWindowMessages + '; streamFlowCheckMessages=' + $Report.parameters.streamFlowCheckMessages } else { '' }
    $lines.Add('- Parameters: mode=' + $Report.parameters.mode + '; payloads=' + (@($Report.parameters.payloads) -join ',') + '; batchSizes=' + (@($Report.parameters.batchSizes) -join ',') + '; samples=' + $Report.parameters.samples + '; warmupTargetMs=' + $Report.parameters.warmupTargetMs + '; sampleTargetMs=' + $Report.parameters.sampleTargetMs + '; bufferBytesRequested=' + $Report.parameters.bufferBytesRequested + $flowParams)
    $lines.Add('- Host staging: /tmp/tsubasa-udpio only; no system packages were installed and no config/services were changed.')
    $lines.Add('')
    $lines.Add('## Remote host preflight')
    $lines.Add('')
    $lines.Add('The runner refused to execute if /tmp/tsubasa-udpio already existed or a benchmark process was present. Preflight exit code ' + $Context['PreflightExit'] + '; output:')
    $lines.Add('')
    $lines.Add('~~~text')
    $lines.Add($Context['PreflightStdout'].TrimEnd())
    $lines.Add('~~~')
    if ($Context['PreflightStderr'].Trim().Length -gt 0) {
        $lines.Add('')
        $lines.Add('Preflight stderr:')
        $lines.Add('')
        $lines.Add('~~~text')
        $lines.Add($Context['PreflightStderr'].TrimEnd())
        $lines.Add('~~~')
    }
    $lines.Add('')
    $lines.Add('## Commands executed')
    $lines.Add('')
    $lines.Add('Working directory: ' + $Context['RepoRoot'] + '. The runner invoked child processes with ProcessStartInfo.ArgumentList; command lines below are equivalent PowerShell forms. For SSH steps, the angle-bracket placeholder is the single multiline remote command argument shown in the following fenced block.')
    $lines.Add('')
    $lines.Add('### Publish (local Windows host)')
    $lines.Add('')
    $lines.Add('~~~powershell')
    $lines.Add($Context['PublishCmd'])
    $lines.Add('~~~')
    $lines.Add('')
    $lines.Add('Published ' + $Context['PublishFileCount'] + ' files (' + (Format-Number ([double]$Context['PublishBytes'])) + ' bytes); archive size ' + (Format-Number ([double]$Context['TarBytes'])) + ' bytes.')
    $lines.Add('')
    $lines.Add('### Archive')
    $lines.Add('')
    $lines.Add('~~~powershell')
    $lines.Add($Context['TarCmd'])
    $lines.Add('~~~')
    $lines.Add('')
    $lines.Add('### Preflight SSH')
    $lines.Add('')
    $lines.Add('~~~powershell')
    $lines.Add($Context['PreflightCmd'])
    $lines.Add('~~~')
    $lines.Add('')
    $lines.Add('~~~bash')
    $lines.Add($Context['PreflightScript'].TrimEnd())
    $lines.Add('~~~')
    $lines.Add('')
    $lines.Add('### Copy publish archive (SCP)')
    $lines.Add('')
    $lines.Add('~~~powershell')
    $lines.Add($Context['ScpCmd'])
    $lines.Add('~~~')
    $lines.Add('')
    $lines.Add('### Run benchmark on E1')
    $lines.Add('')
    $lines.Add('~~~powershell')
    $lines.Add($Context['RunCmd'])
    $lines.Add('~~~')
    $lines.Add('')
    $lines.Add('~~~bash')
    $lines.Add($Context['RunScript'].TrimEnd())
    $lines.Add('~~~')
    $lines.Add('')
    $lines.Add('Remote app argv recorded in result.json.commandLine:')
    $lines.Add('')
    $lines.Add('~~~text')
    $lines.Add((@($Report.commandLine) -join ' '))
    $lines.Add('~~~')
    $lines.Add('')
    $lines.Add('### Cleanup verification SSH')
    $lines.Add('')
    $lines.Add('~~~powershell')
    $lines.Add($Context['CleanupCmd'])
    $lines.Add('~~~')
    $lines.Add('')
    $lines.Add('~~~bash')
    $lines.Add($Context['CleanupScript'].TrimEnd())
    $lines.Add('~~~')
    $lines.Add('')
    $lines.Add('Cleanup verification exit code: ' + $Context['CleanupExit'] + '; stdout:')
    $lines.Add('')
    $lines.Add('~~~text')
    $lines.Add($Context['CleanupStdout'].TrimEnd())
    $lines.Add('~~~')
    if ($Context['CleanupStderr'].Trim().Length -gt 0) {
        $lines.Add('')
        $lines.Add('Cleanup verification stderr:')
        $lines.Add('')
        $lines.Add('~~~text')
        $lines.Add($Context['CleanupStderr'].TrimEnd())
        $lines.Add('~~~')
    }
    if ($Context['CleanupStdout'] -match 'NOTE ') {
        $lines.Add('')
        $lines.Add('Note: the verification step found residual remote state and removed it before the final checks; see the cleanup output above.')
    }
    $lines.Add('')
    $lines.Add('## Reproduce')
    $lines.Add('')
    $lines.Add('From ' + $Context['RepoRoot'] + ':')
    $lines.Add('')
    $lines.Add('~~~powershell')
    $lines.Add($Context['RunnerCmd'])
    $lines.Add('~~~')
    $lines.Add('')
    $lines.Add('## Notes')
    $lines.Add('')
    $lines.Add('- Remote artifacts were restricted to /tmp/tsubasa-udpio. The remote script has an EXIT trap that removes that directory; the separate verification SSH command above confirms it is absent and that no benchmark process remains.')
    if ($isStream) {
        $lines.Add('- This is a loopback microbenchmark of syscall batching with two threads pinned to distinct CPUs (sender and receiver; send and receive overlap); on E1 the two available vCPUs are SMT siblings of one physical core. See summary.md for scope and limits. It does not claim NIC, multi-flow, encryption, or general network-stack capacity.')
    } else {
        $lines.Add('- This is a single-thread loopback microbenchmark of syscall batching (send and receive do not overlap); see summary.md for scope and limits. It does not claim NIC, multi-flow, encryption, or general network-stack capacity.')
    }
    if ([bool]$Report.commitDirty) {
        $lines.Add('- commitDirty=true records that the working tree (including this milestone work) was uncommitted when the run started; the recorded commit is git HEAD at that time.')
    }
    return ($lines -join $script:LF) + $script:LF
}

$exitCode = 0

try {
    if (-not $IsWindows) {
        throw 'run-m0-udp-io.ps1 is intended for the Windows host (PowerShell 7, Windows OpenSSH, .NET SDK).'
    }
    if ($Samples -lt 3 -or $Samples -gt 1000) { throw '-Samples must be in 3..1000' }
    if ($WarmupMs -lt 1 -or $WarmupMs -gt 600000) { throw '-WarmupMs must be in 1..600000' }
    if ($SampleMs -lt 1 -or $SampleMs -gt 600000) { throw '-SampleMs must be in 1..600000' }
    if ($BufferBytes -lt 4096 -or $BufferBytes -gt 1073741824) { throw '-BufferBytes must be in 4096..1073741824' }
    if ($Cpu -lt -1 -or $Cpu -gt 1023) { throw '-Cpu must be -1 (unpinned) or 0..1023' }
    $modeName = $Mode.ToLowerInvariant()
    if ($modeName -ne 'stream' -and $modeName -ne 'roundtrip') { throw '-Mode must be stream or roundtrip' }
    if ($ReceiverCpu -lt -1 -or $ReceiverCpu -gt 1023) { throw '-ReceiverCpu must be -1 (auto) or 0..1023' }
    if ($modeName -eq 'stream' -and $Cpu -lt 0) { throw '-Mode stream requires -Cpu <sender-cpu> (>= 0)' }
    if ($modeName -eq 'roundtrip' -and $ReceiverCpu -ge 0) { throw '-ReceiverCpu requires -Mode stream' }
    if ($modeName -eq 'stream' -and $ReceiverCpu -eq $Cpu) { throw '-ReceiverCpu must differ from -Cpu' }
    if ($StreamWindow -lt 0 -or $StreamWindow -gt 1000000) { throw '-StreamWindow must be 0 (auto) or 1..1000000' }
    if ($FlowCheck -lt 1 -or $FlowCheck -gt 1000000) { throw '-FlowCheck must be in 1..1000000' }
    $flowWaitMode = $FlowWait.ToLowerInvariant()
    if ($flowWaitMode -ne 'block' -and $flowWaitMode -ne 'spin') { throw '-FlowWait must be block or spin' }
    if ($SyscallProbeIterations -lt 0 -or $SyscallProbeIterations -gt 10000000) { throw '-SyscallProbeIterations must be in 0..10000000' }
    if ($modeName -eq 'roundtrip' -and ($StreamWindow -ne 0 -or $FlowCheck -ne 64 -or $flowWaitMode -ne 'block')) { throw '-StreamWindow/-FlowCheck/-FlowWait require -Mode stream' }
    if ($modeName -eq 'stream' -and $PhaseTiming) { throw '-PhaseTiming is only supported with -Mode roundtrip' }
    if ([string]::IsNullOrWhiteSpace($RemoteHost)) { throw 'Remote host is required: pass -RemoteHost or set TSUBASA_REMOTE_HOST' }
    if ([string]::IsNullOrWhiteSpace($IdentityFile)) { throw 'SSH key path is required: pass -IdentityFile or set TSUBASA_SSH_KEY' }
    if ($RemoteHost -notmatch '^[A-Za-z0-9._-]+@[A-Za-z0-9._-]+$') { throw '-RemoteHost must look like user@host' }

    [int[]]$payloadList = @(ConvertTo-IntList -Text $Payloads -Name '-Payloads' -Minimum 16 -Maximum 65507)
    [int[]]$batchList = @(ConvertTo-IntList -Text $BatchSizes -Name '-BatchSizes' -Minimum 2 -Maximum 1024)
    if ($payloadList.Count -eq 0 -or $batchList.Count -eq 0) { throw 'payload and batch lists must not be empty' }

    $repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
    $script:RepoRoot = $repoRoot
    $outDirFull = Resolve-RepoPath -RepoRoot $repoRoot -Path $OutDir
    $publishDirFull = Resolve-RepoPath -RepoRoot $repoRoot -Path $PublishDir
    $artifactDirFull = [System.IO.Path]::GetFullPath((Join-Path $repoRoot 'artifacts\udp-io'))
    $script:ArtifactDir = $artifactDirFull
    $artifactPrefix = $artifactDirFull + [System.IO.Path]::DirectorySeparatorChar
    $publishFull = [System.IO.Path]::GetFullPath($publishDirFull)
    if (-not $publishFull.StartsWith($artifactPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw ('-PublishDir must be under artifacts/udp-io (got ' + $publishDirFull + ')')
    }
    $evidenceFull = ''
    if (-not [string]::IsNullOrWhiteSpace($EvidencePath)) { $evidenceFull = Resolve-RepoPath -RepoRoot $repoRoot -Path $EvidencePath }

    if (Test-Path -LiteralPath $outDirFull -PathType Leaf) { throw ('-OutDir is an existing file: ' + $outDirFull) }
    if ($evidenceFull -and (Test-Path -LiteralPath $evidenceFull -PathType Container)) { throw ('-EvidencePath is an existing directory: ' + $evidenceFull) }
    $outputPaths = @((Join-Path $outDirFull 'result.json'), (Join-Path $outDirFull 'summary.md'), (Join-Path $outDirFull 'run.log'))
    if ($evidenceFull) { $outputPaths += $evidenceFull }
    $existingOutputs = @($outputPaths | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
    if ($existingOutputs.Count -gt 0 -and -not $Force) {
        throw ('output already exists (' + ($existingOutputs -join ', ') + '); pass -Force to overwrite')
    }

    $identityCandidate = $IdentityFile
    if ($identityCandidate.StartsWith('~/') -or $identityCandidate.StartsWith('~\')) {
        $identityCandidate = Join-Path $HOME $identityCandidate.Substring(2)
    }
    $identityFull = [System.IO.Path]::GetFullPath($identityCandidate)
    if (-not (Test-Path -LiteralPath $identityFull -PathType Leaf)) { throw ('SSH identity file not found: ' + $identityFull) }

    $script:SshExe = Resolve-OpenSshTool -Name 'ssh'
    $script:ScpExe = Resolve-OpenSshTool -Name 'scp'
    $tarExe = Resolve-TarTool
    $script:SshDestination = $RemoteHost
    $script:SshBaseArgs = @('-i', $identityFull, '-o', 'BatchMode=yes', '-o', 'ConnectTimeout=10', '-o', 'IdentitiesOnly=yes', '-o', 'ServerAliveInterval=15', '-o', 'ServerAliveCountMax=6')

    $dotnetExe = Resolve-DotnetPath -Explicit $Dotnet -RepoRoot $repoRoot
    $dotnetVersionResult = Invoke-ExternalCaptured -FilePath $dotnetExe -Arguments @('--version') -StdoutPath (Join-Path $artifactDirFull 'dotnet-version.stdout.log') -StderrPath (Join-Path $artifactDirFull 'dotnet-version.stderr.log') -TimeoutMs 60000 -WorkingDirectory $repoRoot
    if ($dotnetVersionResult['exitCode'] -ne 0 -or $dotnetVersionResult['timedOut']) {
        throw ('dotnet --version failed: ' + (Get-TextTail $dotnetVersionResult['stderr'] 1000))
    }
    $dotnetVersion = $dotnetVersionResult['stdout'].Trim()
    if (-not $dotnetVersion) { $dotnetVersion = 'unknown' }

    $gitInfo = Get-GitState -RepoRoot $repoRoot -CommitOverride $Commit
    Write-Host ('[udpio] repo: ' + $repoRoot)
    Write-Host ('[udpio] commit: ' + $gitInfo['commit'] + ' (dirty=' + (Format-Bool $gitInfo['dirty']) + '), label: ' + $Label + ', .NET SDK ' + $dotnetVersion)

    $projectPath = Join-Path $repoRoot 'src\TsubasaSharp.UdpIoBench\TsubasaSharp.UdpIoBench.csproj'
    $publishOutPath = Join-Path $artifactDirFull 'publish.stdout.log'
    $publishErrPath = Join-Path $artifactDirFull 'publish.stderr.log'
    if (-not $SkipPublish) {
        if (-not (Test-Path -LiteralPath $projectPath -PathType Leaf)) { throw ('project not found: ' + $projectPath) }
        if (Test-Path -LiteralPath $publishFull) {
            Remove-Item -LiteralPath $publishFull -Recurse -Force
        }
        [void][System.IO.Directory]::CreateDirectory($publishFull)
        Write-Host '[udpio] publishing self-contained linux-x64 build ...'
        $publishArgs = @('publish', $projectPath, '-c', 'Release', '-r', 'linux-x64', '--self-contained', 'true', '--nologo', '-v', 'minimal', '-o', $publishFull)
        $publishResult = Invoke-ExternalCaptured -FilePath $dotnetExe -Arguments $publishArgs -StdoutPath $publishOutPath -StderrPath $publishErrPath -TimeoutMs 300000 -WorkingDirectory $repoRoot
        if ($publishResult['exitCode'] -ne 0 -or $publishResult['timedOut']) {
            throw ('dotnet publish failed (exit=' + $publishResult['exitCode'] + ', timedOut=' + (Format-Bool $publishResult['timedOut']) + '): ' + (Get-TextTail $publishResult['stdout'] 2000) + (Get-TextTail $publishResult['stderr'] 2000))
        }
    }
    else {
        Write-Host '[udpio] -SkipPublish: reusing existing publish directory'
    }
    foreach ($requiredName in @('TsubasaSharp.UdpIoBench', 'TsubasaSharp.UdpIoBench.dll', 'libcoreclr.so')) {
        if (-not (Test-Path -LiteralPath (Join-Path $publishFull $requiredName) -PathType Leaf)) {
            throw ('published file missing: ' + (Join-Path $publishFull $requiredName))
        }
    }
    $publishFiles = @(Get-ChildItem -LiteralPath $publishFull -File -Recurse)
    $publishBytes = [double]($publishFiles | Measure-Object -Property Length -Sum).Sum
    $publishFileCount = $publishFiles.Count

    $tarPath = Join-Path $artifactDirFull 'publish-linux-x64.tar.gz'
    if (Test-Path -LiteralPath $tarPath) { Remove-Item -LiteralPath $tarPath -Force }
    Write-Host '[udpio] creating publish archive ...'
    $tarArgs = @('-czf', $tarPath, '-C', $publishFull, '.')
    $tarResult = Invoke-ExternalCaptured -FilePath $tarExe -Arguments $tarArgs -StdoutPath (Join-Path $artifactDirFull 'tar.stdout.log') -StderrPath (Join-Path $artifactDirFull 'tar.stderr.log') -TimeoutMs 120000 -WorkingDirectory $repoRoot
    if ($tarResult['exitCode'] -ne 0 -or $tarResult['timedOut']) {
        throw ('tar failed (exit=' + $tarResult['exitCode'] + '): ' + (Get-TextTail $tarResult['stderr'] 1000))
    }
    if (-not (Test-Path -LiteralPath $tarPath -PathType Leaf) -or (Get-Item -LiteralPath $tarPath).Length -le 0) { throw 'tar archive missing or empty' }
    $tarBytes = [double](Get-Item -LiteralPath $tarPath).Length

    $publishCmdDisplay = '& ' + (ConvertTo-PsLiteral $dotnetExe) + ' publish ' + (ConvertTo-PsLiteral $projectPath) + ' -c Release -r linux-x64 --self-contained true --nologo -v minimal -o ' + (ConvertTo-PsLiteral $publishFull)
    $tarCmdDisplay = '& ' + (ConvertTo-PsLiteral $tarExe) + ' -czf ' + (ConvertTo-PsLiteral $tarPath) + ' -C ' + (ConvertTo-PsLiteral $publishFull) + ' .'
    $scpCmdDisplay = 'scp -B -o BatchMode=yes -o ConnectTimeout=10 -o IdentitiesOnly=yes -i ' + (ConvertTo-PsLiteral $identityFull) + ' ' + (ConvertTo-PsLiteral $tarPath) + ' ' + (ConvertTo-PsLiteral ($RemoteHost + ':/tmp/tsubasa-udpio/publish.tar.gz'))
    $sshPrefixDisplay = 'ssh -i ' + (ConvertTo-PsLiteral $identityFull) + ' -o BatchMode=yes -o ConnectTimeout=10 -o IdentitiesOnly=yes ' + $RemoteHost

    $preflightScript = Get-PreflightScriptText
    Write-Utf8File -Path (Join-Path $artifactDirFull 'preflight.remote.sh') -Text $preflightScript
    Write-Host '[udpio] preflight E1 (remote root absent, no leftover bench process) ...'
    $preflightOutPath = Join-Path $artifactDirFull 'preflight.stdout.log'
    $preflightErrPath = Join-Path $artifactDirFull 'preflight.stderr.log'
    $preflightResult = Invoke-ExternalCaptured -FilePath $script:SshExe -Arguments (@($script:SshBaseArgs) + @($RemoteHost, $preflightScript)) -StdoutPath $preflightOutPath -StderrPath $preflightErrPath -TimeoutMs 30000 -WorkingDirectory $repoRoot
    if ($preflightResult['exitCode'] -ne 0 -or $preflightResult['timedOut'] -or $preflightResult['stdout'] -notmatch 'REMOTE_ROOT_CREATED') {
        throw ('remote preflight failed (exit=' + $preflightResult['exitCode'] + ', timedOut=' + (Format-Bool $preflightResult['timedOut']) + '): ' + (Get-TextTail $preflightResult['stdout'] 2000) + (Get-TextTail $preflightResult['stderr'] 2000))
    }
    $script:RemotePrepared = $true
    Write-Host ('[udpio] preflight OK: ' + (($preflightResult['stdout'].Trim() -split [string][char]10) -join '; '))

    Write-Host '[udpio] copying archive to E1:/tmp/tsubasa-udpio ...'
    $scpArgs = @('-B', '-o', 'BatchMode=yes', '-o', 'ConnectTimeout=10', '-o', 'IdentitiesOnly=yes', '-i', $identityFull, $tarPath, ($RemoteHost + ':/tmp/tsubasa-udpio/publish.tar.gz'))
    $scpResult = Invoke-ExternalCaptured -FilePath $script:ScpExe -Arguments $scpArgs -StdoutPath (Join-Path $artifactDirFull 'scp.stdout.log') -StderrPath (Join-Path $artifactDirFull 'scp.stderr.log') -TimeoutMs 180000 -WorkingDirectory $repoRoot
    if ($scpResult['exitCode'] -ne 0 -or $scpResult['timedOut']) {
        throw ('scp failed (exit=' + $scpResult['exitCode'] + ', timedOut=' + (Format-Bool $scpResult['timedOut']) + '): ' + (Get-TextTail $scpResult['stderr'] 2000))
    }

    $workloadCount = $payloadList.Count * (1 + $batchList.Count)
    $runTimeoutSec = [int][Math]::Ceiling((($WarmupMs + ($Samples * $SampleMs)) / 1000.0) * $workloadCount * 1.5 + 15)
    if ($runTimeoutSec -lt 30) { $runTimeoutSec = 30 }
    $appTokens = @('./TsubasaSharp.UdpIoBench', '--json', '"$root/result.json"', '--commit', (ConvertTo-ShLiteral ([string]$gitInfo['commit'])))
    if ($gitInfo['dirty']) { $appTokens += '--commit-dirty' }
    $appTokens += @('--mode', $modeName, '--label', (ConvertTo-ShLiteral $Label), '--payloads', (ConvertTo-ShLiteral ($payloadList -join ',')), '--batch-sizes', (ConvertTo-ShLiteral ($batchList -join ',')), '--samples', [string]$Samples, '--warmup-ms', [string]$WarmupMs, '--sample-ms', [string]$SampleMs, '--buffer-bytes', [string]$BufferBytes)
    if ($Cpu -ge 0) { $appTokens += @('--cpu', [string]$Cpu) }
    if ($ReceiverCpu -ge 0) { $appTokens += @('--receiver-cpu', [string]$ReceiverCpu) }
    $appTokens += @('--stream-window', [string]$StreamWindow, '--flow-check', [string]$FlowCheck, '--flow-wait', $flowWaitMode, '--syscall-probe-iterations', [string]$SyscallProbeIterations)
    if ($PhaseTiming) { $appTokens += '--phase-timing' }
    $benchLine = 'timeout --signal=TERM --kill-after=5s ' + $runTimeoutSec + 's ' + ($appTokens -join ' ') + ' > "$root/stdout.log" 2> "$root/stderr.log"'
    $runScript = Get-RunScriptText -BenchLine $benchLine
    Write-Utf8File -Path (Join-Path $artifactDirFull 'run.remote.sh') -Text $runScript

    $runOutPath = Join-Path $artifactDirFull 'remote-run.stdout.json'
    $runErrPath = Join-Path $artifactDirFull 'remote-run.stderr.log'
    Write-Host ('[udpio] running benchmark on E1 (mode=' + $modeName + ', samples=' + $Samples + ', payloads=' + ($payloadList -join ',') + ', batches=' + ($batchList -join ',') + ', timeout=' + $runTimeoutSec + 's) ...')
    $runResult = Invoke-ExternalCaptured -FilePath $script:SshExe -Arguments (@($script:SshBaseArgs) + @($RemoteHost, $runScript)) -StdoutPath $runOutPath -StderrPath $runErrPath -TimeoutMs (($runTimeoutSec + 45) * 1000) -WorkingDirectory $repoRoot
    if ($runResult['exitCode'] -ne 0 -or $runResult['timedOut']) {
        $message = 'remote benchmark failed (exit=' + $runResult['exitCode'] + ', timedOut=' + (Format-Bool $runResult['timedOut']) + ')' + [Environment]::NewLine + '--- stderr tail ---' + [Environment]::NewLine + (Get-TextTail $runResult['stderr'] 5000) + [Environment]::NewLine + '--- stdout tail ---' + [Environment]::NewLine + (Get-TextTail $runResult['stdout'] 2000)
        throw $message
    }

    Write-Host '[udpio] verifying cleanup (root absent, no bench process) ...'
    $cleanupOutPath = Join-Path $artifactDirFull 'cleanup.stdout.log'
    $cleanupErrPath = Join-Path $artifactDirFull 'cleanup.stderr.log'
    $cleanupResult = Invoke-CleanupVerification -StdoutPath $cleanupOutPath -StderrPath $cleanupErrPath
    if ($cleanupResult['exitCode'] -ne 0 -or $cleanupResult['timedOut'] -or $cleanupResult['stdout'] -notmatch '(?m)^REMOTE_ROOT_ABSENT' -or $cleanupResult['stdout'] -notmatch '(?m)^NO_BENCH_PROCESS\s*$') {
        throw ('cleanup verification failed (exit=' + $cleanupResult['exitCode'] + ', timedOut=' + (Format-Bool $cleanupResult['timedOut']) + '): ' + (Get-TextTail $cleanupResult['stdout'] 2000) + (Get-TextTail $cleanupResult['stderr'] 2000))
    }
    $script:CleanupVerified = $true
    $script:RemotePrepared = $false
    Write-Host '[udpio] cleanup verified: REMOTE_ROOT_ABSENT and NO_BENCH_PROCESS'

    $rawText = [System.IO.File]::ReadAllText($runOutPath, [System.Text.Encoding]::UTF8)
    if ([string]::IsNullOrWhiteSpace($rawText)) { throw 'remote stdout was empty; no JSON report' }
    $report = $rawText | ConvertFrom-Json -Depth 64
    if ($null -eq $report.PSObject.Properties['schema'] -or [string]$report.schema -ne 'tsubasa-udp-io-bench/2') {
        throw 'unexpected JSON schema in remote output'
    }
    if ([string]$report.parameters.mode -ne $modeName) { throw ('mode mismatch in JSON: ' + [string]$report.parameters.mode + ' vs ' + $modeName) }
    if ($modeName -eq 'stream') {
        if ($null -eq $report.host.receiverCpuRequested -or $null -eq $report.host.receiverCpuObserved) { throw 'receiver CPU is missing from stream JSON' }
        if ([int]$report.host.receiverCpuRequested -eq [int]$report.host.requestedCpu) { throw 'receiver CPU equals sender CPU in JSON' }
    }
    $expectedWorkloads = $payloadList.Count * (1 + $batchList.Count)
    if (@($report.workloads).Count -ne $expectedWorkloads) { throw ('unexpected workload count: ' + @($report.workloads).Count + ' != ' + $expectedWorkloads) }
    if (@($report.comparisons).Count -ne ($payloadList.Count * $batchList.Count)) { throw 'unexpected comparison count' }
    if ([int]$report.parameters.samples -ne $Samples) { throw 'samples mismatch in JSON' }
    if ([string]$report.commit -ne [string]$gitInfo['commit']) { throw ('commit mismatch in JSON: ' + [string]$report.commit + ' vs ' + [string]$gitInfo['commit']) }
    if ([bool]$report.commitDirty -ne [bool]$gitInfo['dirty']) { throw 'commitDirty mismatch in JSON' }

    $sampleCount = 0
    foreach ($w in @($report.workloads)) {
        if (-not [bool]$w.selfTest.passed) { throw ('self-test not passed for payload ' + $w.payloadBytes + ', batch ' + $w.batchSize) }
        if (@($w.samples).Count -ne $Samples) { throw ('sample count mismatch for payload ' + $w.payloadBytes + ', batch ' + $w.batchSize) }
        foreach ($s in @($w.samples)) {
            $sampleCount++
            if ([long]$s.messagesSent -ne [long]$s.messagesReceived) { throw 'message count mismatch in a sample' }
            if ([long]$s.bytesSent -ne [long]$s.bytesReceived) { throw 'byte count mismatch in a sample' }
            if ([long]$s.bytesSent -ne ([long]$s.messagesSent * [long]$w.payloadBytes)) { throw 'bytesSent is not messagesSent * payloadBytes' }
            if ([long]$s.totalSyscalls -ne ([long]$s.sendSyscalls + [long]$s.recvSyscalls)) { throw 'totalSyscalls != sendSyscalls + recvSyscalls' }
            if ([double]$s.pps -le 0 -or [long]$s.messagesReceived -le 0) { throw 'non-positive pps/messages in sample' }
        }
        if ([double]$w.medianPps -le 0) { throw 'non-positive median pps' }
    }
    if ($sampleCount -ne $Samples * $expectedWorkloads) { throw 'total sample count mismatch' }
    foreach ($c in @($report.comparisons)) {
        if ([double]$c.speedup -le 0) { throw 'non-positive speedup in comparison' }
    }

    $speeds = @($report.comparisons | ForEach-Object { [double]$_.speedup })
    $minSpeed = $speeds[0]
    $maxSpeed = $speeds[0]
    $fasterCount = 0
    foreach ($speed in $speeds) {
        if ($speed -lt $minSpeed) { $minSpeed = $speed }
        if ($speed -gt $maxSpeed) { $maxSpeed = $speed }
        if ($speed -gt 1.0) { $fasterCount++ }
    }

    $runnerParts = [System.Collections.Generic.List[string]]::new()
    $runnerParts.Add('pwsh -NoProfile -File scripts/bench/run-m0-udp-io.ps1')
    $runnerParts.Add('-OutDir ' + (ConvertTo-PsLiteral $OutDir))
    if ($evidenceFull) { $runnerParts.Add('-EvidencePath ' + (ConvertTo-PsLiteral $EvidencePath)) }
    $runnerParts.Add('-Samples ' + $Samples)
    $runnerParts.Add('-WarmupMs ' + $WarmupMs)
    $runnerParts.Add('-SampleMs ' + $SampleMs)
    $runnerParts.Add('-Payloads ' + (ConvertTo-PsLiteral ($payloadList -join ',')))
    $runnerParts.Add('-BatchSizes ' + (ConvertTo-PsLiteral ($batchList -join ',')))
    $runnerParts.Add('-BufferBytes ' + $BufferBytes)
    $runnerParts.Add('-Mode ' + $modeName)
    $runnerParts.Add('-Label ' + (ConvertTo-PsLiteral $Label))
    if ($Cpu -ge 0) { $runnerParts.Add('-Cpu ' + $Cpu) }
    if ($ReceiverCpu -ge 0) { $runnerParts.Add('-ReceiverCpu ' + $ReceiverCpu) }
    if ($StreamWindow -ne 0) { $runnerParts.Add('-StreamWindow ' + $StreamWindow) }
    if ($FlowCheck -ne 64) { $runnerParts.Add('-FlowCheck ' + $FlowCheck) }
    if ($flowWaitMode -ne 'block') { $runnerParts.Add('-FlowWait ' + $flowWaitMode) }
    if ($PhaseTiming) { $runnerParts.Add('-PhaseTiming') }
    if ($SyscallProbeIterations -ne 100000) { $runnerParts.Add('-SyscallProbeIterations ' + $SyscallProbeIterations) }
    if ($Commit) { $runnerParts.Add('-Commit ' + (ConvertTo-PsLiteral $Commit)) }
    if ($PublishDir -ne 'artifacts/udp-io/publish-linux-x64') { $runnerParts.Add('-PublishDir ' + (ConvertTo-PsLiteral $PublishDir)) }
    $defaultIdentity = if ($env:TSUBASA_SSH_KEY) { [System.IO.Path]::GetFullPath($env:TSUBASA_SSH_KEY) } else { '' }
    if ($identityFull -ne $defaultIdentity) { $runnerParts.Add('-IdentityFile ' + (ConvertTo-PsLiteral $IdentityFile)) }
    if ($Dotnet) { $runnerParts.Add('-Dotnet ' + (ConvertTo-PsLiteral $Dotnet)) }
    if ($SkipPublish) { $runnerParts.Add('-SkipPublish') }
    if ($Force) { $runnerParts.Add('-Force') }
    $runnerCmd = $runnerParts -join ' '

    $summaryText = New-SummaryMarkdown -Report $report -DotnetVersion $dotnetVersion -ReproCommand $runnerCmd -CleanupVerified $script:CleanupVerified

    $evidenceText = ''
    $resultLink = ''
    $summaryLink = ''
    $runLogLink = ''
    if ($evidenceFull) {
        $evidenceDir = [System.IO.Path]::GetDirectoryName($evidenceFull)
        $relOut = [System.IO.Path]::GetRelativePath($evidenceDir, $outDirFull).Replace('\', '/')
        if ($relOut -eq '.') {
            $resultLink = 'result.json'
            $summaryLink = 'summary.md'
            $runLogLink = 'run.log'
        }
        else {
            $resultLink = $relOut + '/result.json'
            $summaryLink = $relOut + '/summary.md'
            $runLogLink = $relOut + '/run.log'
        }
        $context = @{
            RepoRoot = $repoRoot
            GitHead = [string]$gitInfo['head']
            DotnetExe = $dotnetExe
            DotnetVersion = $dotnetVersion
            PublishCmd = $publishCmdDisplay
            TarCmd = $tarCmdDisplay
            ScpCmd = $scpCmdDisplay
            SshPrefix = $sshPrefixDisplay
            PreflightScript = $preflightScript
            RunScript = $runScript
            CleanupScript = (Get-CleanupScriptText)
            PreflightCmd = $sshPrefixDisplay + ' "<preflight script below>"'
            RunCmd = $sshPrefixDisplay + ' "<benchmark script below>"'
            CleanupCmd = $sshPrefixDisplay + ' "<cleanup verification script below>"'
            PreflightStdout = [string]$preflightResult['stdout']
            PreflightStderr = [string]$preflightResult['stderr']
            PreflightExit = [string]$preflightResult['exitCode']
            CleanupStdout = [string]$cleanupResult['stdout']
            CleanupStderr = [string]$cleanupResult['stderr']
            CleanupExit = [string]$cleanupResult['exitCode']
            RunnerCmd = $runnerCmd
            PublishBytes = $publishBytes
            PublishFileCount = $publishFileCount
            TarBytes = $tarBytes
        }
        $evidenceText = New-EvidenceMarkdown -Report $report -Context $context -ResultLink $resultLink -SummaryLink $summaryLink -RunLogLink $runLogLink
    }

    [void][System.IO.Directory]::CreateDirectory($outDirFull)
    Write-Utf8File -Path (Join-Path $outDirFull 'result.json') -Text ($rawText.TrimEnd() + $script:LF)
    Write-Utf8File -Path (Join-Path $outDirFull 'run.log') -Text ([string]$runResult['stderr'])
    Write-Utf8File -Path (Join-Path $outDirFull 'summary.md') -Text $summaryText
    if ($evidenceFull) { Write-Utf8File -Path $evidenceFull -Text $evidenceText }

    Write-Host ('[udpio] result: ' + $fasterCount + '/' + $speeds.Count + ' batched cases faster; speedup ' + (Format-Number $minSpeed '0.00') + 'x..' + (Format-Number $maxSpeed '0.00') + 'x')
    $evSuffix = if ($evidenceFull) { ', ' + $evidenceFull } else { '' }
    Write-Host ('[udpio] wrote ' + (Join-Path $outDirFull 'result.json') + ', summary.md, run.log' + $evSuffix)
}
catch {
    $exitCode = 1
    [Console]::Error.WriteLine('[udpio] ERROR: ' + $_.Exception.Message)
    if ($_.ScriptStackTrace) { [Console]::Error.WriteLine($_.ScriptStackTrace) }
}
finally {
    if ($script:RemotePrepared) {
        Write-Host '[udpio] finally: verifying/cleaning remote /tmp/tsubasa-udpio ...'
        try {
            $cleanupOutPath = Join-Path $script:ArtifactDir 'cleanup-finally.stdout.log'
            $cleanupErrPath = Join-Path $script:ArtifactDir 'cleanup-finally.stderr.log'
            $r = Invoke-CleanupVerification -StdoutPath $cleanupOutPath -StderrPath $cleanupErrPath
            if ($r['exitCode'] -ne 0 -or $r['timedOut']) {
                Write-Warning ('finally cleanup check failed: exit=' + $r['exitCode'])
                if ($exitCode -eq 0) { $exitCode = 1 }
            }
            else {
                Write-Host ($r['stdout'].Trim())
            }
        }
        catch {
            Write-Warning ('finally cleanup check error: ' + $_.Exception.Message)
            if ($exitCode -eq 0) { $exitCode = 1 }
        }
    }
}

exit $exitCode
