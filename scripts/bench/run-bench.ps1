#Requires -Version 7.0
<#
.SYNOPSIS
    同机基准：C# TsubasaSharp.Benchmarks 对 Go 上游 oracle（hotloop），绑定同一逻辑 CPU。

.DESCRIPTION
    脚本先以 Release 构建 src/TsubasaSharp.Benchmarks，然后让 C# 与 Go 两个独立进程逐轮串行运行，
    每轮交替先后顺序（第 1 轮 C# -> Go，第 2 轮 Go -> C#，...）。每个基准进程启动后立即通过
    Start-Process -PassThru 返回的对象设置 ProcessorAffinity，将 dotnet.exe / go-hotloop.exe 自身
    绑定到 -Cpu 指定的同一个逻辑 CPU。每轮输出原始 JSON 与 stdout/stderr 日志到 <OutDir>/raw/，
    并生成 summary.json 与中文 summary.md。

    需要显式提供 Go oracle 二选一：
      -GoOracleExe <path>   已有 Go 上游 oracle 可执行文件（例如本机 artifacts/bench/go-hotloop.exe）。
      -GoSourceDir <dir>    上游 tsubasa 源码副本（有 go.mod 和 internal/）。脚本复制到临时目录，
                            写入 cmd/hotloop/main.go 与 internal/vaes/vaes_width.go（来自
                            benchmarks/oracle-upstream/），执行 go build 后运行；不修改原目录。

    脚本仅支持 Windows + PowerShell 7（依赖 Windows 的 ProcessorAffinity）。输出目录若已有
    基准结果会拒绝覆盖；确认覆盖请加 -Force（只删除本脚本生成的文件名）。
    运行时设置 DOTNET_CLI_TELEMETRY_OPTOUT=1、DOTNET_NOLOGO=1；全程无交互式输入。

.PARAMETER OutDir
    输出目录，默认 artifacts/benchmarks（相对仓库根目录）。生成 raw/、summary.json、summary.md。

.PARAMETER Runs
    轮数，默认 3。每轮各运行 C# 与 Go 一次，顺序逐轮交替。

.PARAMETER Cpu
    绑定的逻辑 CPU 索引（当前 Windows 处理器组内 0..62），默认 0。两个进程绑定到同一个 CPU。

.PARAMETER CpuNote
    可选：选定该 CPU 的原因或备注（例如“对比多个 CPU 后选定”），会写入 summary.json 的 pinning.note 与 summary.md。

.PARAMETER Sources
    每代源包数量，默认 16。

.PARAMETER Repairs
    每代修复符号数量，默认 4。

.PARAMETER Payload
    每个源包的明文字节数，默认 1200。

.PARAMETER WarmupMs
    预热毫秒数，默认 1500。

.PARAMETER MeasureMs
    每个样本测量毫秒数，默认 3000。

.PARAMETER Samples
    每个进程每轮测量样本数，默认 5。

.PARAMETER GoOracleExe
    现有 Go oracle 可执行文件路径；与 -GoSourceDir 二选一（相对路径按仓库根目录解析）。

.PARAMETER GoSourceDir
    上游 tsubasa 源码副本目录；与 -GoOracleExe 二选一（相对路径按仓库根目录解析）。

.PARAMETER Go
    go 编译器（名称或路径），默认 go；仅在使用 -GoSourceDir 时必需。

.PARAMETER Dotnet
    dotnet 可执行文件（名称或路径）。默认依次尝试 PATH、DOTNET_ROOT、%USERPROFILE%\.dotnet\dotnet.exe。

.PARAMETER Commit
    写入基准 JSON 与汇总的 commit；默认取 git HEAD（无 git 时取 TSUBASA_COMMIT 或 unknown）。

.PARAMETER SkipBuild
    跳过 C# Release 构建（需已有构建产物；仅用于调试，不推荐用于正式结果）。

.PARAMETER Force
    允许覆盖 OutDir 中本脚本已有的结果（只清理脚本已知的生成文件名，不删除其他文件）。

.EXAMPLE
    pwsh -File scripts/bench/run-bench.ps1 -OutDir artifacts/benchmarks -GoOracleExe artifacts/bench/go-hotloop.exe

.EXAMPLE
    pwsh -File scripts/bench/run-bench.ps1 -OutDir artifacts/benchmarks -GoSourceDir C:/CaChe/tsubasa-ref

.EXAMPLE
    pwsh -File scripts/bench/run-bench.ps1 -OutDir $env:TEMP/bench-smoke -Runs 1 -WarmupMs 500 -MeasureMs 1000 -Samples 2 -GoOracleExe artifacts/bench/go-hotloop.exe
#>
[CmdletBinding()]
param(
    [string]$OutDir = 'artifacts/benchmarks',
    [int]$Runs = 3,
    [int]$Cpu = 0,
    [string]$CpuNote = '',
    [int]$Sources = 16,
    [int]$Repairs = 4,
    [int]$Payload = 1200,
    [int]$WarmupMs = 1500,
    [int]$MeasureMs = 3000,
    [int]$Samples = 5,
    [string]$GoOracleExe = '',
    [string]$GoSourceDir = '',
    [string]$Go = 'go',
    [string]$Dotnet = '',
    [string]$Commit = '',
    [switch]$SkipBuild,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

$script:Invariant = [System.Globalization.CultureInfo]::InvariantCulture
$script:Utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$script:StepTag = '[bench]'
$script:AllResultsRegex = '^(round-\d{2,}-(csharp|go)\.(json|stdout\.log|stderr\.log)|build-csharp\.(stdout|stderr)\.log|dotnet-info(\.stderr)?\.log|go-build\.(stdout|stderr)\.log)$'

function Write-Step {
    param([string]$Message)
    Write-Host ($script:StepTag + ' ' + $Message)
}

function Write-Utf8File {
    param([string]$Path, [string]$Text)
    $dir = [System.IO.Path]::GetDirectoryName($Path)
    if ($dir) { [void][System.IO.Directory]::CreateDirectory($dir) }
    $normalized = $Text -replace "`r`n", "`n"
    [System.IO.File]::WriteAllText($Path, $normalized, $script:Utf8NoBom)
}

function Format-Number {
    param([double]$Value, [int]$Digits = 3)
    return $Value.ToString('F' + $Digits, $script:Invariant)
}

function Get-Median {
    param([double[]]$Values)
    if ($null -eq $Values -or $Values.Count -eq 0) { throw 'Get-Median 需要至少一个数值' }
    $sorted = @($Values | Sort-Object)
    $n = $sorted.Count
    $mid = [int][Math]::Floor($n / 2)
    if (($n % 2) -eq 1) { return [double]$sorted[$mid] }
    return ([double]$sorted[$mid - 1] + [double]$sorted[$mid]) / 2.0
}

function ConvertTo-QuotedArgument {
    param([AllowEmptyString()][string]$Value)
    if ($Value.Length -gt 0 -and $Value -notmatch '[\s"]') { return $Value }
    $sb = [System.Text.StringBuilder]::new()
    [void]$sb.Append([char]34)
    $backslashes = 0
    foreach ($ch in $Value.ToCharArray()) {
        if ($ch -eq [char]92) { $backslashes++; continue }
        if ($ch -eq [char]34) {
            if ($backslashes -gt 0) { [void]$sb.Append([char]92, $backslashes * 2) }
            [void]$sb.Append([char]92)
            [void]$sb.Append([char]34)
            $backslashes = 0
            continue
        }
        if ($backslashes -gt 0) { [void]$sb.Append([char]92, $backslashes); $backslashes = 0 }
        [void]$sb.Append($ch)
    }
    if ($backslashes -gt 0) { [void]$sb.Append([char]92, $backslashes * 2) }
    [void]$sb.Append([char]34)
    return $sb.ToString()
}

function Format-CommandLine {
    param([string[]]$Arguments)
    return ((@($Arguments | ForEach-Object { ConvertTo-QuotedArgument ([string]$_) })) -join ' ')
}

function ConvertTo-MdCell {
    param([AllowEmptyString()][string]$Value)
    return $Value.Replace('|', '\|').Replace([string][char]13, ' ').Replace([string][char]10, ' ')
}

function Get-LogTail {
    param([string]$Path, [int]$Lines = 15)
    if (Test-Path -LiteralPath $Path -PathType Leaf) {
        return @(Get-Content -LiteralPath $Path -Tail $Lines -ErrorAction SilentlyContinue)
    }
    return @()
}

function Invoke-LoggedProcess {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][string[]]$Arguments,
        [Parameter(Mandatory = $true)][string]$StdoutPath,
        [Parameter(Mandatory = $true)][string]$StderrPath,
        [string]$WorkingDirectory = '',
        [long]$AffinityMask = 0
    )
    $argString = (@($Arguments | ForEach-Object { ConvertTo-QuotedArgument ([string]$_) }) -join ' ')
    $startParams = @{
        FilePath = $FilePath
        ArgumentList = $argString
        PassThru = $true
        RedirectStandardOutput = $StdoutPath
        RedirectStandardError = $StderrPath
        WindowStyle = 'Hidden'
    }
    if ($WorkingDirectory) { $startParams['WorkingDirectory'] = $WorkingDirectory }
    $proc = Start-Process @startParams
    try {
        if ($AffinityMask -ne 0) {
            try {
                $proc.ProcessorAffinity = [IntPtr]([int64]$AffinityMask)
                $actual = [int64]$proc.ProcessorAffinity
            } catch {
                if ($proc.HasExited) {
                    throw ("无法设置进程 CPU 亲和性：进程已退出（退出码 {0}）。{1}" -f $proc.ExitCode, $_.Exception.Message)
                }
                throw ("无法设置进程 CPU 亲和性: {0}" -f $_.Exception.Message)
            }
            if ($actual -ne [int64]$AffinityMask) {
                throw ("CPU 亲和性校验失败：请求 0x{0}，实际 0x{1}" -f ([int64]$AffinityMask).ToString('X'), $actual.ToString('X'))
            }
        }
        $proc.WaitForExit()
        return $proc.ExitCode
    } catch {
        if (-not $proc.HasExited) {
            try { $proc.Kill($true) } catch { }
            try { [void]$proc.WaitForExit(5000) } catch { }
        }
        throw
    } finally {
        try { $proc.Dispose() } catch { }
    }
}

function Get-Sha256 {
    param([string]$Path)
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Resolve-Dotnet {
    param([string]$Requested)
    if ($Requested) {
        if (Test-Path -LiteralPath $Requested -PathType Leaf) { return (Resolve-Path -LiteralPath $Requested).Path }
        $cmd = Get-Command $Requested -ErrorAction SilentlyContinue
        if ($cmd -and $cmd.Source) { return [string]$cmd.Source }
        throw ("找不到 dotnet: {0}。请用 -Dotnet 指定 dotnet.exe，例如 %USERPROFILE%/.dotnet/dotnet.exe。" -f $Requested)
    }
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd -and $cmd.Source) { return [string]$cmd.Source }
    $root = [Environment]::GetEnvironmentVariable('DOTNET_ROOT')
    if ($root) {
        $candidate = Join-Path $root 'dotnet.exe'
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { return (Resolve-Path -LiteralPath $candidate).Path }
    }
    $profileDir = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)
    $candidate = Join-Path $profileDir '.dotnet/dotnet.exe'
    if (Test-Path -LiteralPath $candidate -PathType Leaf) { return (Resolve-Path -LiteralPath $candidate).Path }
    throw '找不到 dotnet。请安装 .NET SDK（global.json 要求 11.0.101），或用 -Dotnet 指定 dotnet.exe 路径（例如 %USERPROFILE%/.dotnet/dotnet.exe）。'
}

function Find-Go {
    param([string]$Requested)
    if ($Requested -and (Test-Path -LiteralPath $Requested -PathType Leaf)) { return (Resolve-Path -LiteralPath $Requested).Path }
    $cmd = Get-Command $Requested -ErrorAction SilentlyContinue
    if ($cmd -and $cmd.Source) { return [string]$cmd.Source }
    return $null
}

function Get-GoVersionText {
    param([string]$GoCompiler, [string]$Directory = '')
    if (-not $GoCompiler) { return $null }
    $pushed = $false
    if ($Directory) { Push-Location -LiteralPath $Directory; $pushed = $true }
    try {
        $out = & $GoCompiler version 2>&1
        if ($LASTEXITCODE -ne 0) { return $null }
        $first = [string]($out | Select-Object -First 1)
        if (-not $first) { return $null }
        return $first.Trim()
    } catch { return $null } finally { if ($pushed) { Pop-Location } }
}

function Get-GitInfo {
    param([string]$RepoRoot, [string]$CommitOverride)
    $head = $null; $dirty = $null
    $git = Get-Command git -ErrorAction SilentlyContinue
    if ($git -and $git.Source) {
        try {
            $lines = & $git.Source -C $RepoRoot rev-parse --verify HEAD 2>$null
            if ($LASTEXITCODE -eq 0 -and $lines) { $head = ([string]($lines | Select-Object -First 1)).Trim() }
            $status = & $git.Source -C $RepoRoot status --porcelain 2>$null
            if ($LASTEXITCODE -eq 0) { $dirty = (@($status | Where-Object { ([string]$_) -match '\S' }).Count -gt 0) }
        } catch { }
    }
    $chosen = $CommitOverride
    if (-not $chosen) { $chosen = $head }
    if (-not $chosen) { $chosen = [Environment]::GetEnvironmentVariable('TSUBASA_COMMIT') }
    if (-not $chosen) { $chosen = 'unknown' }
    return [ordered]@{ commit = [string]$chosen; head = $head; dirty = $dirty }
}

function Get-HostInfo {
    $osCaption = 'unknown'; $osVersion = 'unknown'; $osBuild = 'unknown'
    try {
        $os = Get-CimInstance -ClassName Win32_OperatingSystem -ErrorAction Stop
        $osCaption = ([string]$os.Caption).Trim(); $osVersion = [string]$os.Version; $osBuild = [string]$os.BuildNumber
    } catch { }
    $cpuName = 'unknown'; $physical = 0; $logical = 0
    try {
        $cpus = @(Get-CimInstance -ClassName Win32_Processor -ErrorAction Stop)
        $names = @($cpus | ForEach-Object { ([string]$_.Name).Trim() } | Where-Object { $_ } | Select-Object -Unique)
        if ($names.Count -gt 0) { $cpuName = $names -join ' + ' }
        $physical = [int](($cpus | Measure-Object -Property NumberOfCores -Sum).Sum)
        $logical = [int](($cpus | Measure-Object -Property NumberOfLogicalProcessors -Sum).Sum)
    } catch { }
    if ($cpuName -eq 'unknown') {
        try { $cpuName = ([string](Get-ItemProperty -LiteralPath 'HKLM:\HARDWARE\DESCRIPTION\System\CentralProcessor\0' -Name ProcessorNameString -ErrorAction Stop).ProcessorNameString).Trim() } catch { }
    }
    if ($logical -le 0) { $logical = [Environment]::ProcessorCount }
    if ($physical -le 0) { $physical = $logical }
    return [ordered]@{
        machineName = [Environment]::MachineName
        cpuModel = $cpuName
        physicalCores = $physical
        logicalProcessors = $logical
        processorCount = [Environment]::ProcessorCount
        os = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
        osCaption = $osCaption
        osVersion = $osVersion
        osBuild = $osBuild
        osArchitecture = [string][System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture
        processArchitecture = [string][System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture
        powerShell = $PSVersionTable.PSVersion.ToString()
    }
}

function Read-BenchmarkJson {
    param([string]$Path, [string]$ExpectedKind)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw ("基准进程未生成 JSON: {0}" -f $Path) }
    try { $json = Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json -Depth 32 }
    catch { throw ("无法解析基准 JSON {0}: {1}" -f $Path, $_.Exception.Message) }
    if ([string]$json.kind -ne $ExpectedKind) { throw ("JSON kind 不匹配（期望 {0}，实际 {1}）: {2}" -f $ExpectedKind, [string]$json.kind, $Path) }
    if ([string]$json.mode -ne 'hotloop') { throw ("JSON mode 不是 hotloop: {0}" -f $Path) }
    foreach ($name in @('samples','digest','commit','medianLogicalGBps','minLogicalGBps','maxLogicalGBps','medianSealedGBps','medianNsPerIteration','workload')) {
        if ($null -eq $json.PSObject.Properties[$name]) { throw ("JSON 缺少字段 {0}: {1}" -f $name, $Path) }
    }
    if (@($json.samples).Count -lt 1) { throw ("JSON samples 为空: {0}" -f $Path) }
    return $json
}
function Get-OrderLabel {
    param([string[]]$Order)
    $parts = @($Order | ForEach-Object { if ($_ -eq 'csharp') { 'C#' } else { 'Go' } })
    return ($parts -join ' -> ')
}

function Get-SideAggregate {
    param([object[]]$Rounds, [string]$Side)
    $logical = [double[]]@($Rounds | ForEach-Object { [double]$_[$Side]['medianLogicalGBps'] })
    $sealed = [double[]]@($Rounds | ForEach-Object { [double]$_[$Side]['medianSealedGBps'] })
    $ns = [double[]]@($Rounds | ForEach-Object { [double]$_[$Side]['medianNsPerIteration'] })
    return [ordered]@{
        medianLogicalGBps = Get-Median -Values $logical
        minRoundMedianLogicalGBps = [double](($logical | Measure-Object -Minimum).Minimum)
        maxRoundMedianLogicalGBps = [double](($logical | Measure-Object -Maximum).Maximum)
        medianSealedGBps = Get-Median -Values $sealed
        medianNsPerIteration = Get-Median -Values $ns
        perRoundMedianLogicalGBps = $logical
        perRoundMedianSealedGBps = $sealed
        perRoundMedianNsPerIteration = $ns
    }
}

$stageRoot = $null
$startedAt = [DateTimeOffset]::Now
try {
    # ---- 参数校验 ----
    if (-not $IsWindows) { throw '此脚本依赖 Windows 的 ProcessorAffinity，只能在 Windows + PowerShell 7 上运行。' }
    if ($Runs -lt 1 -or $Runs -gt 99) { throw ("-Runs 必须在 1..99 之间（收到 {0}）。" -f $Runs) }
    if ($Sources -lt 1) { throw ("-Sources 必须 >= 1（收到 {0}）。" -f $Sources) }
    if ($Repairs -lt 0) { throw ("-Repairs 必须 >= 0（收到 {0}）。" -f $Repairs) }
    if ($Payload -lt 0 -or ($Payload + 16) -gt 65533) { throw ("-Payload 必须在 0..65517 之间（封包含 16 字节标签；收到 {0}）。" -f $Payload) }
    if ($WarmupMs -lt 0) { throw ("-WarmupMs 必须 >= 0（收到 {0}）。" -f $WarmupMs) }
    if ($MeasureMs -lt 1) { throw ("-MeasureMs 必须 >= 1（收到 {0}）。" -f $MeasureMs) }
    if ($Samples -lt 1) { throw ("-Samples 必须 >= 1（收到 {0}）。" -f $Samples) }
    if ($Cpu -lt 0 -or $Cpu -ge 63) { throw ("-Cpu 必须在当前处理器组的 0..62 之间（收到 {0}）；Windows ProcessorAffinity 一次只覆盖一个处理器组。" -f $Cpu) }
    if ($Cpu -ge [Environment]::ProcessorCount) { throw ("-Cpu {0} 超出 Environment.ProcessorCount={1}。" -f $Cpu, [Environment]::ProcessorCount) }
    $currentMask = [int64](Get-Process -Id $PID).ProcessorAffinity
    $mask = [int64]([int64]1 -shl $Cpu)
    if (($currentMask -band $mask) -eq 0) {
        $allowed = @(0..62 | Where-Object { ($currentMask -band ([int64]1 -shl $_)) -ne 0 })
        throw ("CPU {0} 不在当前进程允许的亲和性掩码 0x{1} 中；可选 CPU: {2}" -f $Cpu, $currentMask.ToString('X'), ($allowed -join ', '))
    }
    $affinityHex = '0x' + $mask.ToString('X')

    # ---- 仓库与路径 ----
    $repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
    if ([System.IO.Path]::IsPathRooted($OutDir)) { $outDirFull = [System.IO.Path]::GetFullPath($OutDir) }
    else { $outDirFull = [System.IO.Path]::GetFullPath((Join-Path $repoRoot $OutDir)) }
    if (Test-Path -LiteralPath $outDirFull -PathType Leaf) { throw ("-OutDir 指向的是文件，不是目录: {0}" -f $outDirFull) }
    $rawDir = Join-Path $outDirFull 'raw'
    $benchDir = Join-Path $repoRoot 'src/TsubasaSharp.Benchmarks'
    $benchProject = Join-Path $benchDir 'TsubasaSharp.Benchmarks.csproj'
    if (-not (Test-Path -LiteralPath $benchProject -PathType Leaf)) { throw ("找不到 C# 基准工程: {0}" -f $benchProject) }
    $dotnetExe = Resolve-Dotnet -Requested $Dotnet

    # ---- Go oracle 输入：-GoOracleExe 或 -GoSourceDir ----
    if ($GoOracleExe -and $GoSourceDir) { throw '请只提供 -GoOracleExe 或 -GoSourceDir 之一，不要同时提供。' }
    $oracleSource = $null
    $goExePath = $null
    $goSourceFull = $null
    $goCompiler = $null
    $templateMain = Join-Path $repoRoot 'benchmarks/oracle-upstream/hotloop/main.go'
    $templateWidth = Join-Path $repoRoot 'benchmarks/oracle-upstream/vaes_width.go'
    if ($GoOracleExe) {
        if ([System.IO.Path]::IsPathRooted($GoOracleExe)) { $candidate = [System.IO.Path]::GetFullPath($GoOracleExe) }
        else { $candidate = [System.IO.Path]::GetFullPath((Join-Path $repoRoot $GoOracleExe)) }
        if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) { throw ("找不到 -GoOracleExe 指定的文件: {0}（相对路径按仓库根目录解析）。" -f $candidate) }
        $goExePath = $candidate
        $oracleSource = 'provided'
    } elseif ($GoSourceDir) {
        if ([System.IO.Path]::IsPathRooted($GoSourceDir)) { $dirCandidate = [System.IO.Path]::GetFullPath($GoSourceDir) }
        else { $dirCandidate = [System.IO.Path]::GetFullPath((Join-Path $repoRoot $GoSourceDir)) }
        if (-not (Test-Path -LiteralPath $dirCandidate -PathType Container)) { throw ("找不到 -GoSourceDir 指定的目录: {0}（相对路径按仓库根目录解析）。" -f $dirCandidate) }
        $goSourceFull = $dirCandidate
        foreach ($required in @('go.mod', 'internal/vaes', 'internal/fec')) {
            $reqPath = Join-Path $goSourceFull $required
            if (-not (Test-Path -LiteralPath $reqPath)) { throw ("-GoSourceDir 不像上游 tsubasa 源码副本：缺少 {0}（{1}）。" -f $required, $goSourceFull) }
        }
        foreach ($template in @($templateMain, $templateWidth)) {
            if (-not (Test-Path -LiteralPath $template -PathType Leaf)) { throw ("找不到 oracle 模板文件: {0}" -f $template) }
        }
        $goCompiler = Find-Go -Requested $Go
        if (-not $goCompiler) { throw ("-GoSourceDir 需要 go 编译器来执行 go build，但找不到 '{0}'。请安装 Go（上游 go.mod 要求 go 1.27.3）或用 -Go 指定 go.exe 的路径。" -f $Go) }
        $oracleSource = 'built'
    } else {
        $hint = ''
        $localCandidate = Join-Path $repoRoot 'artifacts/bench/go-hotloop.exe'
        if (Test-Path -LiteralPath $localCandidate -PathType Leaf) { $hint = "本机已有可执行文件，可尝试: -GoOracleExe artifacts/bench/go-hotloop.exe`n" }
        $msg = "未指定 Go oracle，无法进行同机对比。`n" + $hint + "请任选其一：`n  -GoOracleExe <path>  已有 Go 上游 oracle 可执行文件（可用 --help 验证；脚本会记录 SHA-256）。`n  -GoSourceDir <dir>   上游 tsubasa 源码副本（含 go.mod 与 internal/）；脚本在临时目录复制源码，写入 cmd/hotloop/main.go 与 internal/vaes/vaes_width.go 后执行 go build ./cmd/hotloop。`n复现示例：`n  pwsh -File scripts/bench/run-bench.ps1 -OutDir artifacts/benchmarks -GoOracleExe artifacts/bench/go-hotloop.exe`n  pwsh -File scripts/bench/run-bench.ps1 -OutDir artifacts/benchmarks -GoSourceDir C:/CaChe/tsubasa-ref`n（Go oracle 不接受 C# 专用的 --runtime-kind，脚本只把它传给 C#。）"
        throw $msg
    }

    # ---- 元信息 ----
    $gitInfo = Get-GitInfo -RepoRoot $repoRoot -CommitOverride $Commit
    $commit = [string]$gitInfo.commit
    $hostInfo = Get-HostInfo

    # ---- 输出目录保护 ----
    $existing = [System.Collections.Generic.List[string]]::new()
    foreach ($name in @('summary.json', 'summary.md')) {
        $p = Join-Path $outDirFull $name
        if (Test-Path -LiteralPath $p -PathType Leaf) { $existing.Add($p) }
    }
    if (Test-Path -LiteralPath $rawDir -PathType Container) {
        foreach ($f in @(Get-ChildItem -LiteralPath $rawDir -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -match $script:AllResultsRegex })) { $existing.Add($f.FullName) }
    }
    if ($existing.Count -gt 0) {
        if (-not $Force) {
            throw ("输出目录已有本脚本的结果（{0} 个文件，例如 {1}）。为避免覆盖正式 raw 结果，脚本拒绝继续；请改用新的 -OutDir，或显式加 -Force 覆盖。" -f $existing.Count, $existing[0])
        }
        foreach ($p in $existing) { Remove-Item -LiteralPath $p -Force }
        Write-Step ("-Force: 已清理 {0} 个旧输出文件（仅脚本已知的生成文件名）" -f $existing.Count)
    }
    [void][System.IO.Directory]::CreateDirectory($outDirFull)
    [void][System.IO.Directory]::CreateDirectory($rawDir)

    # ---- 版本与 Release 构建 ----
    $infoOut = Join-Path $rawDir 'dotnet-info.log'
    $infoErr = Join-Path $rawDir 'dotnet-info.stderr.log'
    $infoExit = Invoke-LoggedProcess -FilePath $dotnetExe -Arguments @('--info') -StdoutPath $infoOut -StderrPath $infoErr
    if ($infoExit -ne 0) { Write-Warning ("dotnet --info 退出码 {0}；日志: {1}" -f $infoExit, $infoOut) }
    $dotnetVersionRaw = & $dotnetExe --version
    if ($LASTEXITCODE -ne 0) { throw ("dotnet --version 失败（退出码 {0}）。" -f $LASTEXITCODE) }
    $dotnetSdk = ([string]($dotnetVersionRaw | Select-Object -First 1)).Trim()
    if (-not $dotnetSdk) { throw 'dotnet --version 没有返回版本。' }
    if ($gitInfo.dirty -eq $true) { $dirtyMarker = ' (dirty)' } else { $dirtyMarker = '' }
    Write-Step ("dotnet SDK {0}；仓库 {1}；commit {2}{3}" -f $dotnetSdk, $repoRoot, $commit, $dirtyMarker)

    $buildArgs = @('build', $benchProject, '-c', 'Release', '--nologo', '-v', 'minimal')
    $buildOut = Join-Path $rawDir 'build-csharp.stdout.log'
    $buildErr = Join-Path $rawDir 'build-csharp.stderr.log'
    if (-not $SkipBuild) {
        Write-Step '正在 Release 构建 src/TsubasaSharp.Benchmarks ...'
        $buildExit = Invoke-LoggedProcess -FilePath $dotnetExe -Arguments $buildArgs -StdoutPath $buildOut -StderrPath $buildErr
        if ($buildExit -ne 0) {
            $tail = @(Get-LogTail $buildOut 15) + @(Get-LogTail $buildErr 15)
            throw ("C# Release 构建失败（退出码 {0}）。日志: {1} / {2}{3}{4}" -f $buildExit, $buildOut, $buildErr, [Environment]::NewLine, ($tail -join [Environment]::NewLine))
        }
        Write-Step 'C# Release 构建完成'
    } else {
        Write-Step '跳过 C# Release 构建（-SkipBuild）'
    }
    $releaseDir = Join-Path $benchDir 'bin/Release'
    $dllCandidates = @()
    if (Test-Path -LiteralPath $releaseDir -PathType Container) {
        $dllCandidates = @(Get-ChildItem -LiteralPath $releaseDir -Recurse -File -Filter 'TsubasaSharp.Benchmarks.dll' -ErrorAction SilentlyContinue | Sort-Object LastWriteTimeUtc -Descending)
    }
    if ($dllCandidates.Count -eq 0) { throw ("找不到 Release 构建产物 TsubasaSharp.Benchmarks.dll（目录: {0}）。请先执行 dotnet build src/TsubasaSharp.Benchmarks/TsubasaSharp.Benchmarks.csproj -c Release，或不要使用 -SkipBuild。" -f $releaseDir) }
    $benchDll = $dllCandidates[0].FullName

    # ---- Go oracle 构建（仅 -GoSourceDir 时）----
    $goBuildArgs = $null
    $goBuildActual = $null
    $goBuildTemplate = $null
    $goCliVersion = $null
    if ($oracleSource -eq 'built') {
        $stageRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('tsubasa-bench-' + [Guid]::NewGuid().ToString('N'))
        $stageSrc = Join-Path $stageRoot 'upstream'
        [void][System.IO.Directory]::CreateDirectory($stageSrc)
        Write-Step '-GoSourceDir: 复制上游副本到临时目录，写入 hotloop 模板并构建 Go oracle ...'
        Get-ChildItem -LiteralPath $goSourceFull -Force | Where-Object { $_.Name -ne '.git' } | ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination $stageSrc -Recurse -Force
        }
        $stageMainDir = Join-Path $stageSrc 'cmd/hotloop'
        [void][System.IO.Directory]::CreateDirectory($stageMainDir)
        $stageMain = Join-Path $stageMainDir 'main.go'
        $stageWidth = Join-Path $stageSrc 'internal/vaes/vaes_width.go'
        foreach ($pair in @(@($templateMain, $stageMain), @($templateWidth, $stageWidth))) {
            if (Test-Path -LiteralPath $pair[1]) { Set-ItemProperty -LiteralPath $pair[1] -Name IsReadOnly -Value $false }
            Copy-Item -LiteralPath $pair[0] -Destination $pair[1] -Force
        }
        $builtGoExe = Join-Path $stageRoot 'go-hotloop.exe'
        $goBuildArgs = @('build', '-o', $builtGoExe, './cmd/hotloop')
        $goBuildActual = @($goCompiler) + $goBuildArgs
        $goBuildTemplate = @($goCompiler, 'build', '-o', '<stage>/go-hotloop.exe', './cmd/hotloop')
        $goBuildOut = Join-Path $rawDir 'go-build.stdout.log'
        $goBuildErr = Join-Path $rawDir 'go-build.stderr.log'
        $goBuildExit = Invoke-LoggedProcess -FilePath $goCompiler -Arguments $goBuildArgs -WorkingDirectory $stageSrc -StdoutPath $goBuildOut -StderrPath $goBuildErr
        if ($goBuildExit -ne 0) {
            $tail = @(Get-LogTail $goBuildOut 15) + @(Get-LogTail $goBuildErr 15)
            throw ("Go oracle 构建失败（退出码 {0}）。日志: {1} / {2}{3}{4}" -f $goBuildExit, $goBuildOut, $goBuildErr, [Environment]::NewLine, ($tail -join [Environment]::NewLine))
        }
        if (-not (Test-Path -LiteralPath $builtGoExe -PathType Leaf)) { throw ("go build 返回 0 但未找到产物: {0}" -f $builtGoExe) }
        $goExePath = $builtGoExe
        $goCliVersion = Get-GoVersionText -GoCompiler $goCompiler -Directory $stageSrc
        Write-Step 'Go oracle 构建完成'
    } else {
        $goCompiler = Find-Go -Requested $Go
        $goCliVersion = Get-GoVersionText -GoCompiler $goCompiler
    }
    $oracleSha256 = Get-Sha256 -Path $goExePath
    $oracleSizeBytes = [int64](Get-Item -LiteralPath $goExePath).Length
    Write-Step ("Go oracle: {0}（{1} 字节，SHA-256 {2}）" -f $goExePath, $oracleSizeBytes, $oracleSha256)

    # ---- 逐轮运行：同一逻辑 CPU、顺序交替 ----
    $commonArgs = @('--mode', 'hotloop', '--sources', [string]$Sources, '--repairs', [string]$Repairs, '--payload', [string]$Payload, '--warmup-ms', [string]$WarmupMs, '--measure-ms', [string]$MeasureMs, '--samples', [string]$Samples)
    $rounds = [System.Collections.Generic.List[object]]::new()
    for ($round = 1; $round -le $Runs; $round++) {
        if (($round % 2) -eq 1) { $order = @('csharp', 'go') } else { $order = @('go', 'csharp') }
        Write-Step ("第 {0}/{1} 轮，顺序: {2}（绑定 CPU #{3}，掩码 {4}）" -f $round, $Runs, (Get-OrderLabel -Order $order), $Cpu, $affinityHex)
        $roundRecord = [ordered]@{ round = $round; order = @($order); csharp = $null; go = $null }
        foreach ($side in $order) {
            $prefix = 'round-{0:D2}-{1}' -f $round, $side
            $jsonPath = Join-Path $rawDir ($prefix + '.json')
            $stdoutPath = Join-Path $rawDir ($prefix + '.stdout.log')
            $stderrPath = Join-Path $rawDir ($prefix + '.stderr.log')
            if ($side -eq 'csharp') {
                $runExe = $dotnetExe
                $runArgs = @($benchDll) + $commonArgs + @('--json', $jsonPath, '--commit', $commit, '--runtime-kind', 'coreclr')
                $label = "C# (round $round)"
                $expectedKind = 'csharp-benchtool'
            } else {
                $runExe = $goExePath
                $runArgs = $commonArgs + @('--json', $jsonPath, '--commit', $commit)
                $label = "Go (round $round)"
                $expectedKind = 'go-upstream-oracle'
            }
            $runExit = Invoke-LoggedProcess -FilePath $runExe -Arguments $runArgs -StdoutPath $stdoutPath -StderrPath $stderrPath -AffinityMask $mask
            if ($runExit -ne 0) {
                $tail = @(Get-LogTail $stdoutPath 10) + @(Get-LogTail $stderrPath 20)
                throw ("{0} 基准进程失败（退出码 {1}）。日志: {2} / {3}{4}{5}" -f $label, $runExit, $stdoutPath, $stderrPath, [Environment]::NewLine, ($tail -join [Environment]::NewLine))
            }
            $raw = Read-BenchmarkJson -Path $jsonPath -ExpectedKind $expectedKind
            if ([string]$raw.commit -ne $commit) { throw ("{0} JSON commit 为 '{1}'，期望 '{2}'。" -f $label, [string]$raw.commit, $commit) }
            $w = $raw.workload
            if ([int]$w.sources -ne $Sources -or [int]$w.repairs -ne $Repairs -or [int]$w.payloadBytes -ne $Payload -or [int]$w.warmupMs -ne $WarmupMs -or [int]$w.measureMs -ne $MeasureMs) {
                throw ("{0} 的 workload 与参数不一致: sources={1}, repairs={2}, payloadBytes={3}, warmupMs={4}, measureMs={5}（期望 {6}/{7}/{8}/{9}/{10}）: {11}" -f $label, $w.sources, $w.repairs, $w.payloadBytes, $w.warmupMs, $w.measureMs, $Sources, $Repairs, $Payload, $WarmupMs, $MeasureMs, $jsonPath)
            }
            if (@($raw.samples).Count -ne $Samples) { throw ("{0} samples 数量为 {1}，期望 {2}: {3}" -f $label, @($raw.samples).Count, $Samples, $jsonPath) }
            $samplesOut = @($raw.samples | ForEach-Object { [ordered]@{ index = [int]$_.index; seconds = [double]$_.seconds; iterations = [int64]$_.iterations; logicalGBps = [double]$_.logicalGBps; sealedGBps = [double]$_.sealedGBps; nsPerIteration = [double]$_.nsPerIteration } })
            $entry = [ordered]@{
                rawJson = ('raw/' + $prefix + '.json')
                stdoutLog = ('raw/' + $prefix + '.stdout.log')
                stderrLog = ('raw/' + $prefix + '.stderr.log')
                exitCode = $runExit
                command = @($runExe) + $runArgs
                affinityMask = $affinityHex
                medianLogicalGBps = [double]$raw.medianLogicalGBps
                minLogicalGBps = [double]$raw.minLogicalGBps
                maxLogicalGBps = [double]$raw.maxLogicalGBps
                medianSealedGBps = [double]$raw.medianSealedGBps
                medianNsPerIteration = [double]$raw.medianNsPerIteration
                digest = [string]$raw.digest
                sampleCount = $samplesOut.Count
                samples = $samplesOut
            }
            if ($side -eq 'csharp') {
                $reportedAff = ([string]$raw.processAffinity).Trim()
                if ([string]$raw.runtimeKind -ne 'coreclr') { throw ("C# JSON runtimeKind 为 '{0}'，期望 coreclr: {1}" -f [string]$raw.runtimeKind, $jsonPath) }
                if ($reportedAff -ine $affinityHex) { throw ("C# 报告的 processAffinity={0}，与脚本设置的 {1} 不一致: {2}" -f $reportedAff, $affinityHex, $jsonPath) }
                $entry['reportedProcessAffinity'] = $reportedAff
                $entry['runtimeKind'] = [string]$raw.runtimeKind
                $entry['runtimeVersion'] = [string]$raw.runtimeVersion
                $entry['framework'] = [string]$raw.framework
                $entry['tieredCompilation'] = [bool]$raw.tieredCompilation
                $entry['gcMode'] = [string]$raw.gcMode
                $entry['aead'] = [string]$raw.aead
                $entry['aeadStatus'] = [string]$raw.aeadStatus
                $entry['fecPath'] = [string]$raw.fecPath
                $entry['cpuFeatures'] = $raw.cpuFeatures
                $roundRecord['csharp'] = $entry
            } else {
                $entry['gomaxprocs'] = [int]$raw.gomaxprocs
                $entry['vaesWidth'] = [int]$raw.vaesWidth
                $entry['fecKernel'] = [string]$raw.fecKernel
                $entry['goVersion'] = [string]$raw.goVersion
                $entry['os'] = [string]$raw.os
                $entry['arch'] = [string]$raw.arch
                $roundRecord['go'] = $entry
            }
        }
        if ((($roundRecord['csharp']['digest']) -ne ($roundRecord['go']['digest']))) {
            throw ("第 {0} 轮 digest 不一致: C#={1}, Go={2}；工作负载输出不同，停止汇总。" -f $round, $roundRecord['csharp']['digest'], $roundRecord['go']['digest'])
        }
        $rounds.Add($roundRecord)
        Write-Step ("第 {0} 轮完成: C# {1} GB/s, Go {2} GB/s" -f $round, (Format-Number ([double]$roundRecord['csharp']['medianLogicalGBps']) 3), (Format-Number ([double]$roundRecord['go']['medianLogicalGBps']) 3))
    }

    # ---- 汇总与输出 ----
    $roundArray = @($rounds)
    $aggCsharp = Get-SideAggregate -Rounds $roundArray -Side 'csharp'
    $aggGo = Get-SideAggregate -Rounds $roundArray -Side 'go'
    if ([double]$aggGo['medianLogicalGBps'] -le 0 -or [double]$aggGo['medianSealedGBps'] -le 0) { throw 'Go 吞吐中位数非正，无法计算 C#/Go 比值。' }
    $ratioLogical = [double]$aggCsharp['medianLogicalGBps'] / [double]$aggGo['medianLogicalGBps']
    $ratioSealed = [double]$aggCsharp['medianSealedGBps'] / [double]$aggGo['medianSealedGBps']
    $ratioNs = [double]$aggCsharp['medianNsPerIteration'] / [double]$aggGo['medianNsPerIteration']
    $agg = [ordered]@{
        csharp = $aggCsharp
        go = $aggGo
        ratio = [ordered]@{
            logicalGBps = $ratioLogical
            percentOfGoLogicalGBps = $ratioLogical * 100.0
            sealedGBps = $ratioSealed
            percentOfGoSealedGBps = $ratioSealed * 100.0
            nsPerIteration = $ratioNs
        }
        digestsMatch = $true
        digest = [string]$roundArray[0]['csharp']['digest']
    }
    $firstCsharp = $roundArray[0]['csharp']
    $firstGo = $roundArray[0]['go']
    $versions = [ordered]@{
        dotnetSdk = $dotnetSdk
        dotnetRuntime = [string]$firstCsharp['runtimeVersion']
        dotnetFramework = [string]$firstCsharp['framework']
        goOracleReported = [string]$firstGo['goVersion']
        goCli = $goCliVersion
    }
    $csharpBuildCommand = @($dotnetExe) + $buildArgs
    $csharpRunTemplate = @($dotnetExe, $benchDll) + $commonArgs + @('--json', '<json>', '--commit', $commit, '--runtime-kind', 'coreclr')
    if ($oracleSource -eq 'built') {
        $goRunTemplate = @('<go-oracle>') + $commonArgs + @('--json', '<json>', '--commit', $commit)
        $oracleExeDisplay = '<临时构建产物（运行后已清理）>'
    } else {
        $goRunTemplate = @($goExePath) + $commonArgs + @('--json', '<json>', '--commit', $commit)
        $oracleExeDisplay = $goExePath
    }
    $csharpBuildLogs = $null
    if (-not $SkipBuild) { $csharpBuildLogs = @('raw/build-csharp.stdout.log', 'raw/build-csharp.stderr.log') }
    $goBuildLogs = $null
    if ($oracleSource -eq 'built') { $goBuildLogs = @('raw/go-build.stdout.log', 'raw/go-build.stderr.log') }
    $reproParts = [System.Collections.Generic.List[string]]::new()
    $reproParts.Add('pwsh -NoProfile -File scripts/bench/run-bench.ps1')
    $reproParts.Add(("-OutDir '{0}'" -f ($outDirFull -replace "'", "''")))
    $reproParts.Add("-Runs $Runs")
    $reproParts.Add("-Cpu $Cpu")
    if ($CpuNote) { $reproParts.Add(("-CpuNote '{0}'" -f ($CpuNote -replace "'", "''"))) }
    $reproParts.Add("-Sources $Sources")
    $reproParts.Add("-Repairs $Repairs")
    $reproParts.Add("-Payload $Payload")
    $reproParts.Add("-WarmupMs $WarmupMs")
    $reproParts.Add("-MeasureMs $MeasureMs")
    $reproParts.Add("-Samples $Samples")
    if ($oracleSource -eq 'provided') {
        $reproParts.Add(("-GoOracleExe '{0}'" -f ($goExePath -replace "'", "''")))
    } else {
        $reproParts.Add(("-GoSourceDir '{0}'" -f ($goSourceFull -replace "'", "''")))
        if ($Go -ne 'go') { $reproParts.Add(("-Go '{0}'" -f ($Go -replace "'", "''"))) }
    }
    if ($Commit) { $reproParts.Add(("-Commit '{0}'" -f ($Commit -replace "'", "''"))) }
    if ($Dotnet) { $reproParts.Add(("-Dotnet '{0}'" -f ($Dotnet -replace "'", "''"))) }
    if ($SkipBuild) { $reproParts.Add('-SkipBuild') }
    # The printed command must also work when the OutDir already contains a
    # previous result; the runner otherwise refuses to overwrite it.
    $reproParts.Add('-Force')
    $reproduce = $reproParts -join ' '
    $finishedAt = [DateTimeOffset]::Now
    $durationSeconds = [Math]::Round(($finishedAt - $startedAt).TotalSeconds, 3)
    $doc = [ordered]@{
        schemaVersion = 1
        generatedAt = $finishedAt.ToString('o')
        startedAt = $startedAt.ToString('o')
        durationSeconds = $durationSeconds
        commit = $commit
        gitDirty = $gitInfo.dirty
        host = $hostInfo
        versions = $versions
        workload = [ordered]@{ mode = 'hotloop'; sources = $Sources; repairs = $Repairs; payloadBytes = $Payload; sealedBytes = $Payload + 16; aadBytes = 16; nonceBytes = 12; symbolBytes = $Payload + 18; warmupMs = $WarmupMs; measureMs = $MeasureMs; samples = $Samples; runs = $Runs }
        pinning = [ordered]@{ cpu = $Cpu; affinityMask = $affinityHex; allowedMask = ('0x' + $currentMask.ToString('X')); processorCount = [Environment]::ProcessorCount; note = $CpuNote }
        csharp = [ordered]@{ project = 'src/TsubasaSharp.Benchmarks/TsubasaSharp.Benchmarks.csproj'; dll = $benchDll; buildSkipped = [bool]$SkipBuild; buildCommand = $csharpBuildCommand; buildLogs = $csharpBuildLogs }
        oracle = [ordered]@{ source = $oracleSource; executable = $goExePath; sha256 = $oracleSha256; sizeBytes = $oracleSizeBytes; sourceDir = $goSourceFull; templateMain = $templateMain; templateVaesWidth = $templateWidth; buildCommand = $goBuildActual; buildLogs = $goBuildLogs }
        commands = [ordered]@{ csharpBuild = $csharpBuildCommand; csharpRunTemplate = $csharpRunTemplate; goRunTemplate = $goRunTemplate; goBuildTemplate = $goBuildTemplate; goBuildActual = $goBuildActual; reproduce = $reproduce }
        rounds = $roundArray
        summary = $agg
    }
    $summaryJsonPath = Join-Path $outDirFull 'summary.json'
    $summaryMdPath = Join-Path $outDirFull 'summary.md'
    $jsonText = ($doc | ConvertTo-Json -Depth 24)
    Write-Utf8File -Path $summaryJsonPath -Text ($jsonText + [Environment]::NewLine)

    # ---- 中文 Markdown 报告 ----
    $dirtyDisplay = '未知'
    if ($gitInfo.dirty -eq $true) { $dirtyDisplay = 'dirty（工作区有未提交改动）' } elseif ($gitInfo.dirty -eq $false) { $dirtyDisplay = 'clean' }
    $headDisplay = 'unknown'
    if ($gitInfo.head) { $headDisplay = [string]$gitInfo.head }
    if ($goCliVersion) { $goCliDisplay = [string]$goCliVersion } else { $goCliDisplay = '未找到 go 命令（使用 -GoOracleExe 时非必需）' }
    if ($oracleSource -eq 'built') { $oracleSourceDisplay = 'built（-GoSourceDir + go build）' } else { $oracleSourceDisplay = 'provided（-GoOracleExe）' }
    $goBuildTemplateDisplay = ''
    if ($goBuildTemplate) { $goBuildTemplateDisplay = Format-CommandLine -Arguments $goBuildTemplate }
    $md = [System.Collections.Generic.List[string]]::new()
    $md.Add('# 同机基准：C# 与 Go 上游 oracle')
    $md.Add('')
    $md.Add(('自动生成于 {0}；生成脚本 `scripts/bench/run-bench.ps1`。原始 JSON 与日志在 `raw/`，机读汇总在 `summary.json`。' -f $finishedAt.ToString('o')))
    $md.Add('')
    $md.Add('## 结论')
    $md.Add('')
    $md.Add(('- C# 逻辑吞吐中位数 **{0} GB/s**，Go 上游 oracle **{1} GB/s**；**C#/Go = {2}×（{3}%）**。比值大于 1 表示 C# 更快；比值按各轮中位数的中位数计算。' -f (Format-Number ([double]$aggCsharp['medianLogicalGBps']) 3), (Format-Number ([double]$aggGo['medianLogicalGBps']) 3), (Format-Number $ratioLogical 4), (Format-Number ($ratioLogical * 100.0) 2)))
    $md.Add(('- 封包吞吐（含 16 字节 GCM tag）：C# {0} GB/s，Go {1} GB/s，C#/Go = {2}×。' -f (Format-Number ([double]$aggCsharp['medianSealedGBps']) 3), (Format-Number ([double]$aggGo['medianSealedGBps']) 3), (Format-Number $ratioSealed 4)))
    $md.Add(('- 工作负载：`hotloop`，每代 {0} 个源包、{1} 个修复符号、载荷 {2} 字节（AES-256-GCM 16 字节 AAD，封包 {3} 字节）；每轮 warmup {4} ms、measure {5} ms、{6} 个样本；共 {7} 轮。' -f $Sources, $Repairs, $Payload, ($Payload + 16), $WarmupMs, $MeasureMs, $Samples, $Runs))
    $md.Add(('- 校验：C# 与 Go 每轮 digest 一致（`{0}`），输出相同；每个进程均绑定到同一逻辑 CPU #{1}（affinity `{2}`），逐轮交替先后、串行执行。' -f $agg['digest'], $Cpu, $affinityHex))
    $md.Add('')
    $md.Add('## 硬件与软件')
    $md.Add('')
    $md.Add('| 项目 | 值 |')
    $md.Add('| --- | --- |')
    $md.Add(('| CPU | {0} |' -f (ConvertTo-MdCell ([string]$hostInfo.cpuModel))))
    $md.Add(('| 物理核 / 逻辑处理器 | {0} / {1}（Environment.ProcessorCount = {2}） |' -f $hostInfo.physicalCores, $hostInfo.logicalProcessors, $hostInfo.processorCount))
    $md.Add(('| 绑定逻辑 CPU | #{0}（affinity `{1}`；当前进程允许掩码 `0x{2}`） |' -f $Cpu, $affinityHex, $currentMask.ToString('X')))
    if ($CpuNote) { $md.Add(('| 选定 CPU 的原因 | {0} |' -f (ConvertTo-MdCell $CpuNote))) }
    $md.Add(('| 操作系统 | {0}；{1}（{2}，build {3}） |' -f (ConvertTo-MdCell ([string]$hostInfo.osCaption)), $hostInfo.osVersion, $hostInfo.osArchitecture, $hostInfo.osBuild))
    $md.Add(('| 架构 | OS {0} / 进程 {1} |' -f $hostInfo.osArchitecture, $hostInfo.processArchitecture))
    $md.Add(('| .NET SDK | {0}（`{1}`） |' -f $dotnetSdk, $dotnetExe))
    $md.Add(('| .NET 运行时 | {0}；{1} |' -f $versions['dotnetFramework'], $versions['dotnetRuntime']))
    $md.Add(('| Go | oracle 自报 {0}；CLI {1} |' -f $versions['goOracleReported'], (ConvertTo-MdCell ([string]$goCliDisplay))))
    $md.Add(('| Git commit | `{0}`（{1}；HEAD `{2}`） |' -f $commit, $dirtyDisplay, $headDisplay))
    $md.Add(('| 时间 | 开始 {0}；结束 {1}；耗时 {2} s |' -f $startedAt.ToString('o'), $finishedAt.ToString('o'), $durationSeconds))
    $md.Add(('| 机器 / PowerShell | {0} / {1} |' -f (ConvertTo-MdCell ([string]$hostInfo.machineName)), $hostInfo.powerShell))
    $md.Add(('| Go oracle | {0}；`{1}`；SHA-256 `{2}`；{3} 字节 |' -f $oracleSourceDisplay, $oracleExeDisplay, $oracleSha256, $oracleSizeBytes))
    $md.Add('')
    $md.Add('## 后端与校验')
    $md.Add('')
    $md.Add(('- C#：AEAD `{0}`，FEC `{1}`，runtimeKind `{2}`，GC `{3}`，tieredCompilation={4}；自报 processAffinity `{5}`（与脚本设置一致）。' -f $firstCsharp['aead'], $firstCsharp['fecPath'], $firstCsharp['runtimeKind'], $firstCsharp['gcMode'], $firstCsharp['tieredCompilation'], $firstCsharp['reportedProcessAffinity']))
    $md.Add(('- C# AEAD 后端状态（aeadStatus）：{0}' -f (ConvertTo-MdCell ([string]$firstCsharp['aeadStatus']))))
    $md.Add(('- Go：VAES width `{0}`，FEC `{1}`，GOMAXPROCS `{2}`，Go `{3}`，OS/Arch `{4}/{5}`；进程 affinity 由脚本设置为 `{6}`（Go JSON 不记录 affinity）。' -f $firstGo['vaesWidth'], $firstGo['fecKernel'], $firstGo['gomaxprocs'], $firstGo['goVersion'], $firstGo['os'], $firstGo['arch'], $affinityHex))
    $md.Add('')
    $md.Add('## 各轮结果')
    $md.Add('')
    $md.Add('### 逻辑吞吐（GB/s，轮内中位数）')
    $md.Add('')
    $md.Add('| 轮次 | 顺序 | C# 逻辑 GB/s | Go 逻辑 GB/s | C#/Go | 原始 JSON |')
    $md.Add('| ---: | --- | ---: | ---: | ---: | --- |')
    foreach ($r in $roundArray) {
        $rC = $r['csharp']; $rG = $r['go']
        $roundRatio = [double]$rC['medianLogicalGBps'] / [double]$rG['medianLogicalGBps']
        $md.Add(('| {0} | {1} | {2} | {3} | {4}× | [C#]({5}) / [Go]({6}) |' -f $r['round'], (Get-OrderLabel -Order $r['order']), (Format-Number ([double]$rC['medianLogicalGBps']) 3), (Format-Number ([double]$rG['medianLogicalGBps']) 3), (Format-Number $roundRatio 4), $rC['rawJson'], $rG['rawJson']))
    }
    $md.Add(('| **中位数** | — | **{0}** | **{1}** | **{2}×** | 跨轮中位数 |' -f (Format-Number ([double]$aggCsharp['medianLogicalGBps']) 3), (Format-Number ([double]$aggGo['medianLogicalGBps']) 3), (Format-Number $ratioLogical 4)))
    $md.Add('')
    $md.Add('### 封包吞吐与每次迭代耗时（轮内中位数）')
    $md.Add('')
    $md.Add('| 轮次 | C# 封包 GB/s | Go 封包 GB/s | C# ns/迭代 | Go ns/迭代 |')
    $md.Add('| ---: | ---: | ---: | ---: | ---: |')
    foreach ($r in $roundArray) {
        $rC = $r['csharp']; $rG = $r['go']
        $md.Add(('| {0} | {1} | {2} | {3} | {4} |' -f $r['round'], (Format-Number ([double]$rC['medianSealedGBps']) 3), (Format-Number ([double]$rG['medianSealedGBps']) 3), (Format-Number ([double]$rC['medianNsPerIteration']) 1), (Format-Number ([double]$rG['medianNsPerIteration']) 1)))
    }
    $md.Add(('| **中位数** | **{0}** | **{1}** | **{2}** | **{3}** |' -f (Format-Number ([double]$aggCsharp['medianSealedGBps']) 3), (Format-Number ([double]$aggGo['medianSealedGBps']) 3), (Format-Number ([double]$aggCsharp['medianNsPerIteration']) 1), (Format-Number ([double]$aggGo['medianNsPerIteration']) 1)))
    $md.Add('')
    $md.Add('说明：上表为每个进程每轮的 `median*` 字段；中位数行是对各轮中位数再取中位数。每个样本的原始值见 `raw/round-NN-{csharp,go}.json` 的 `samples`，以及 `summary.json` 的 `rounds`。')
    $md.Add('')
    $md.Add('## 命令')
    $md.Add('')
    $md.Add(('工作目录：`{0}`。所有命令均为非交互式；运行时设置 `DOTNET_CLI_TELEMETRY_OPTOUT=1`、`DOTNET_NOLOGO=1`。' -f $repoRoot))
    $md.Add('')
    if ($SkipBuild) { $md.Add('C# Release 构建（本次使用 `-SkipBuild` 跳过，仅有已存在的构建产物）：') } else { $md.Add('C# Release 构建：') }
    $md.Add('')
    $md.Add('```powershell')
    $md.Add((Format-CommandLine -Arguments $csharpBuildCommand))
    $md.Add('```')
    $md.Add('')
    $md.Add('C# 基准（每轮一次；`<json>` 替换为 `raw/round-NN-csharp.json`，完整逐轮命令也在 `summary.json` 的 `rounds[].csharp.command`）：')
    $md.Add('')
    $md.Add('```powershell')
    $md.Add((Format-CommandLine -Arguments $csharpRunTemplate))
    $md.Add('```')
    $md.Add('')
    $md.Add('Go oracle（每轮一次；`<json>` 替换为 `raw/round-NN-go.json`）：')
    $md.Add('')
    $md.Add('```powershell')
    $md.Add((Format-CommandLine -Arguments $goRunTemplate))
    $md.Add('```')
    $md.Add('')
    $md.Add('说明：`--runtime-kind coreclr` 是 C# 基准专用参数，Go oracle 的 flag 集不含它，脚本不会传给 Go；其余参数同名同值。')
    if ($oracleSource -eq 'built') {
        $md.Add('')
        $md.Add('`<go-oracle>` 是 `-GoSourceDir` 模式下脚本临时构建的 `go-hotloop.exe`（位于临时目录，运行结束后已清理；逐轮实际路径见 `summary.json` 的 `rounds[].go.command`）。重新运行时脚本会再次构建；完整命令见下方。')
        $md.Add('')
        $md.Add(('Go oracle 构建（`-GoSourceDir`）：脚本把上游副本（`{0}`）复制到临时目录（不改原目录），写入 `cmd/hotloop/main.go` 与 `internal/vaes/vaes_width.go`（来自 `benchmarks/oracle-upstream/`），然后在临时目录执行：' -f $goSourceFull))
        $md.Add('')
        $md.Add('```powershell')
        $md.Add($goBuildTemplateDisplay)
        $md.Add('```')
    }
    $md.Add('')
    $md.Add('完整复现（从仓库根目录）：')
    $md.Add('')
    $md.Add('```powershell')
    $md.Add($reproduce)
    $md.Add('```')
    $md.Add('')
    $md.Add('## 输出文件')
    $md.Add('')
    $md.Add('- `summary.json`：机读汇总（参数、硬件、命令、各轮数值与样本、中位数与比值）。')
    $md.Add('- `summary.md`：本文件。')
    $md.Add('- `raw/round-NN-csharp.json`、`raw/round-NN-go.json`：每个进程每轮原始 JSON。')
    if ($oracleSource -eq 'built') {
        $md.Add('- `raw/round-NN-*.stdout.log`、`raw/round-NN-*.stderr.log`、`raw/build-csharp.*.log`、`raw/dotnet-info*.log`、`raw/go-build.*.log`：原始日志。')
    } else {
        $md.Add('- `raw/round-NN-*.stdout.log`、`raw/round-NN-*.stderr.log`、`raw/build-csharp.*.log`、`raw/dotnet-info*.log`：原始日志（本次 `-GoOracleExe` 模式未生成 `go-build.*.log`）。')
    }
    Write-Utf8File -Path $summaryMdPath -Text (($md -join [string][char]10) + [string][char]10)

    Write-Step ("完成: {0} 轮；C# 中位 {1} GB/s，Go 中位 {2} GB/s，C#/Go={3}×" -f $Runs, (Format-Number ([double]$aggCsharp['medianLogicalGBps']) 3), (Format-Number ([double]$aggGo['medianLogicalGBps']) 3), (Format-Number $ratioLogical 4))
    Write-Step ("输出: " + $summaryJsonPath)
    Write-Step ("      " + $summaryMdPath)
} catch {
    [Console]::Error.WriteLine($script:StepTag + ' 失败: ' + $_.Exception.Message)
    if ($_.ScriptStackTrace) { [Console]::Error.WriteLine($_.ScriptStackTrace) }
    exit 1
} finally {
    if ($stageRoot -and (Test-Path -LiteralPath $stageRoot)) {
        try {
            $resolvedStage = [System.IO.Path]::GetFullPath($stageRoot)
            $tempRootFull = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath())
            $leaf = Split-Path -Leaf $resolvedStage
            if ($resolvedStage.StartsWith($tempRootFull, [System.StringComparison]::OrdinalIgnoreCase) -and $leaf.StartsWith('tsubasa-bench-')) {
                Remove-Item -LiteralPath $resolvedStage -Recurse -Force -ErrorAction Stop
            } else {
                Write-Warning ("跳过清理非预期临时目录: {0}" -f $resolvedStage)
            }
        } catch { Write-Warning ("清理临时目录失败: {0}" -f $_.Exception.Message) }
    }
}
