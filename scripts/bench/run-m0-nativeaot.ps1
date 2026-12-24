#Requires -Version 7.0
<#
.SYNOPSIS
    M0 hotloop on Windows x64: publish the same TsubasaSharp.Benchmarks code as NativeAOT and CoreCLR, run both, validate JSON, and write a comparison summary.

.DESCRIPTION
    Called by .github/workflows/m0-nativeaot.yml; can also be run by hand on Windows x64 with the NativeAOT C++ toolchain (MSVC + Windows SDK).
    Steps:
      1. Capture environment (runner, CPU/OS, dotnet --info, vswhere/MSVC/Windows SDK probe) into environment.txt and logs/.
      2. Publish the benchmark project as framework-dependent CoreCLR Release (win-x64), then as NativeAOT Release (win-x64, PublishAot=true, SelfContained=true, IlcInstructionSet=native). CoreCLR is published first because both configurations share obj/; NativeAOT leaves native intermediates behind.
         IlcInstructionSet=native is required for the FEC SIMD paths: a baseline NativeAOT image reports Avx2/Avx512F/Gfni.V512.IsSupported as false and silently selects the scalar fallback, which is not comparable with CoreCLR on the same host. The resulting AOT executable targets the build host's CPU features and is not a portable baseline binary.
      3. Verify libtsubasa_awslc.dll from the Crypto project's Content CopyToPublishDirectory lands next to both entry points and matches native/win-x64/libtsubasa_awslc.dll.
      4. Run the same fixed hotloop CLI with NativeAOT and CoreCLR, each writing raw/<runtime>-hotloop.json plus stdout/stderr logs.
      5. Validate runtimeKind/commit/workload/samples and compare the deterministic digest across runtimes; write summary.json and summary.txt.

    The JSON's aead and aeadStatus fields record whether the AWS-LC library loaded (with its path) or the .NET built-in AesGcm fallback was used.

.PARAMETER OutDir
    Output directory relative to the repo root (or absolute). Default: artifacts/m0-nativeaot. Contains raw/, logs/, publish/{coreclr,aot}/, environment.txt, files-*.txt, summary.json, summary.txt.

.PARAMETER Commit
    Commit SHA recorded via --commit in both benchmark JSON files. Default: GITHUB_SHA, then git HEAD, then 'unknown'.

.PARAMETER Dotnet
    dotnet executable name or path. Default: dotnet from PATH.

.PARAMETER CoreClrOnly
    Local smoke only: skip the NativeAOT publish and run (for machines without MSVC). CI never sets this.

.EXAMPLE
    pwsh -File scripts/bench/run-m0-nativeaot.ps1 -Commit (git rev-parse HEAD)

.EXAMPLE
    pwsh -File scripts/bench/run-m0-nativeaot.ps1 -OutDir artifacts/m0-nativeaot-smoke -CoreClrOnly
#>
[CmdletBinding()]
param(
    [string]$OutDir = 'artifacts/m0-nativeaot',
    [string]$Commit = '',
    [string]$Dotnet = 'dotnet',
    [switch]$CoreClrOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_CLI_UI_LANGUAGE = 'en'

$script:Utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$script:StepTag = '[m0-nativeaot]'
$script:Invariant = [System.Globalization.CultureInfo]::InvariantCulture
$script:AotInstructionSet = 'native'

# Fixed workload for the G0 hotloop runs (identical CLI flags for NativeAOT and CoreCLR).
$script:Benchmark = [ordered]@{
    mode = 'hotloop'
    sources = 16
    repairs = 4
    payload = 1200
    warmupMs = 1500
    measureMs = 3000
    samples = 5
}

function Write-Step {
    param([string]$Message)
    Write-Host ($script:StepTag + ' ' + $Message)
}

function Write-Utf8File {
    param([Parameter(Mandatory = $true)][string]$Path, [AllowEmptyString()][string]$Text = '')
    $dir = Split-Path -Parent $Path
    if ($dir) { [void][System.IO.Directory]::CreateDirectory($dir) }
    [System.IO.File]::WriteAllText($Path, ($Text -replace "`r`n", "`n"), $script:Utf8NoBom)
}

function Format-Number {
    param([double]$Value, [int]$Digits = 3)
    return $Value.ToString('F' + $Digits, $script:Invariant)
}

function Format-Argument {
    param([AllowEmptyString()][string]$Value)
    if ($Value.Length -gt 0 -and $Value -notmatch '[\s"]') { return $Value }
    return '"' + ($Value -replace '"', '\"') + '"'
}

function Resolve-Dotnet {
    param([string]$Requested)
    if (Test-Path -LiteralPath $Requested -PathType Leaf) { return (Resolve-Path -LiteralPath $Requested).Path }
    $cmd = Get-Command $Requested -ErrorAction SilentlyContinue
    if ($cmd -and $cmd.Source) { return [string]$cmd.Source }
    throw ("dotnet executable not found: {0}. Pass -Dotnet <path> (for example %USERPROFILE%/.dotnet/dotnet.exe)." -f $Requested)
}

function Invoke-CapturedProcess {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$Label,
        [Parameter(Mandatory = $true)][string]$FilePath,
        [string[]]$Arguments = @(),
        [Parameter(Mandatory = $true)][string]$StdoutPath,
        [Parameter(Mandatory = $true)][string]$StderrPath,
        [string]$WorkingDirectory = '',
        [switch]$AllowFailure
    )
    foreach ($path in @($StdoutPath, $StderrPath)) {
        $dir = Split-Path -Parent $path
        if ($dir) { [void][System.IO.Directory]::CreateDirectory($dir) }
    }
    if (-not $WorkingDirectory) { $WorkingDirectory = (Get-Location).Path }
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $FilePath
    $psi.WorkingDirectory = $WorkingDirectory
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    foreach ($arg in $Arguments) { [void]$psi.ArgumentList.Add([string]$arg) }
    $proc = [System.Diagnostics.Process]::new()
    $proc.StartInfo = $psi
    $display = (@($Arguments | ForEach-Object { Format-Argument ([string]$_) })) -join ' '
    Write-Step ("run {0}: {1} {2}" -f $Label, $FilePath, $display)
    try {
        [void]$proc.Start()
        $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
        $stderrTask = $proc.StandardError.ReadToEndAsync()
        $proc.WaitForExit()
        $stdout = $stdoutTask.GetAwaiter().GetResult()
        $stderr = $stderrTask.GetAwaiter().GetResult()
        $code = $proc.ExitCode
    } finally {
        $proc.Dispose()
    }
    Write-Utf8File -Path $StdoutPath -Text $stdout
    Write-Utf8File -Path $StderrPath -Text $stderr
    if ($stdout.Length -gt 0) {
        Write-Host $stdout -NoNewline
        if (-not $stdout.EndsWith("`n")) { Write-Host '' }
    }
    if ($stderr.Length -gt 0) {
        Write-Host $stderr -NoNewline
        if (-not $stderr.EndsWith("`n")) { Write-Host '' }
    }
    if ($code -ne 0 -and -not $AllowFailure) {
        throw ("{0} failed with exit code {1}. stdout: {2}; stderr: {3}" -f $Label, $code, $StdoutPath, $StderrPath)
    }
    if ($code -ne 0) { Write-Step ("{0}: exit code {1} (allowed; see logs)" -f $Label, $code) }
    else { Write-Step ("{0}: exit code 0" -f $Label) }
}

function Get-PublishedFile {
    param(
        [Parameter(Mandatory = $true)][string]$Directory,
        [Parameter(Mandatory = $true)][string]$Filter,
        [Parameter(Mandatory = $true)][string]$What
    )
    if (-not (Test-Path -LiteralPath $Directory -PathType Container)) { throw ("Publish directory for {0} not found: {1}" -f $What, $Directory) }
    $files = @(Get-ChildItem -LiteralPath $Directory -Filter $Filter -File | Sort-Object Name)
    if ($files.Count -ne 1) { throw ("Expected exactly one {0} ({1}) in {2}, found {3}" -f $What, $Filter, $Directory, $files.Count) }
    return $files[0].FullName
}

function Assert-NativeLibraryCopy {
    param([Parameter(Mandatory = $true)][string]$Directory, [Parameter(Mandatory = $true)][string]$RuntimeName)
    $dll = Join-Path $Directory 'libtsubasa_awslc.dll'
    if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) {
        throw ("libtsubasa_awslc.dll was not copied to the {0} publish directory: {1}" -f $RuntimeName, $dll)
    }
    $hash = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash.ToLowerInvariant()
    $source = (Get-FileHash -LiteralPath (Join-Path $repoRoot 'native/win-x64/libtsubasa_awslc.dll') -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($hash -ne $source) { throw ("libtsubasa_awslc.dll in {0} publish directory differs from native/win-x64/libtsubasa_awslc.dll (sha256 {1} vs {2})" -f $RuntimeName, $hash, $source) }
    Write-Step ("{0}: libtsubasa_awslc.dll present ({1} bytes, sha256={2})" -f $RuntimeName, (Get-Item -LiteralPath $dll).Length, $hash)
}

function Write-FileListing {
    param([Parameter(Mandatory = $true)][string]$Directory, [Parameter(Mandatory = $true)][string]$Path)
    $lines = @(Get-ChildItem -LiteralPath $Directory -Recurse -File | Sort-Object FullName | ForEach-Object {
        $rel = [System.IO.Path]::GetRelativePath($Directory, $_.FullName)
        '{0}	{1}	{2}' -f $rel, $_.Length, (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    })
    Write-Utf8File -Path $Path -Text ((@('path	size	sha256') + $lines) -join "`n")
    Write-Host ("--- files in {0} ---" -f $Directory)
    foreach ($line in $lines) { Write-Host $line }
}

function Get-BenchmarkArguments {
    param([Parameter(Mandatory = $true)][string]$RuntimeKind, [Parameter(Mandatory = $true)][string]$JsonPath)
    $b = $script:Benchmark
    return @(
        '--mode', [string]$b.mode,
        '--sources', [string]$b.sources,
        '--repairs', [string]$b.repairs,
        '--payload', [string]$b.payload,
        '--warmup-ms', [string]$b.warmupMs,
        '--measure-ms', [string]$b.measureMs,
        '--samples', [string]$b.samples,
        '--runtime-kind', $RuntimeKind,
        '--commit', $Commit,
        '--json', $JsonPath
    )
}

function Read-HotLoopResult {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$ExpectedRuntimeKind,
        [Parameter(Mandatory = $true)][string]$ExpectedCommit
    )
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw ("Benchmark JSON was not produced: {0}" -f $Path) }
    try { $json = Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json -Depth 32 }
    catch { throw ("Cannot parse benchmark JSON {0}: {1}" -f $Path, $_.Exception.Message) }
    if ([string]$json.kind -ne 'csharp-benchtool') { throw ("Unexpected kind in {0}: {1}" -f $Path, [string]$json.kind) }
    if ([string]$json.mode -ne 'hotloop') { throw ("Unexpected mode in {0}: {1}" -f $Path, [string]$json.mode) }
    if ([string]$json.runtimeKind -ne $ExpectedRuntimeKind) { throw ("runtimeKind mismatch in {0}: expected {1}, got {2}" -f $Path, $ExpectedRuntimeKind, [string]$json.runtimeKind) }
    if ([string]$json.commit -ne $ExpectedCommit) { throw ("commit mismatch in {0}: expected {1}, got {2}" -f $Path, $ExpectedCommit, [string]$json.commit) }
    $b = $script:Benchmark
    $samples = @($json.samples)
    if ($samples.Count -ne $b.samples) { throw ("Expected {0} samples in {1}, got {2}" -f $b.samples, $Path, $samples.Count) }
    $w = $json.workload
    if ([int]$w.sources -ne $b.sources -or [int]$w.repairs -ne $b.repairs -or [int]$w.payloadBytes -ne $b.payload -or [int]$w.warmupMs -ne $b.warmupMs -or [int]$w.measureMs -ne $b.measureMs) {
        throw ("Workload mismatch in {0}" -f $Path)
    }
    if ([double]$json.medianLogicalGBps -le 0 -or [double]$json.medianSealedGBps -le 0) { throw ("Non-positive throughput in {0}" -f $Path) }
    $expectedDynamic = ($ExpectedRuntimeKind -eq 'coreclr')
    if ([bool]$json.dynamicCodeSupported -ne $expectedDynamic) {
        throw ("dynamicCodeSupported={0} for runtimeKind={1} in {2} (expected {3})" -f [string]$json.dynamicCodeSupported, $ExpectedRuntimeKind, $Path, [string]$expectedDynamic)
    }
    foreach ($field in @('digest', 'aead', 'aeadStatus', 'fecPath', 'framework', 'rid', 'gcMode')) {
        $prop = $json.PSObject.Properties[$field]
        if ($null -eq $prop -or [string]::IsNullOrWhiteSpace([string]$prop.Value)) { throw ("Missing/empty field '{0}' in {1}" -f $field, $Path) }
    }
    $badSamples = @($samples | Where-Object { [double]$_.logicalGBps -le 0 -or [long]$_.iterations -le 0 })
    if ($badSamples.Count -gt 0) { throw ("Invalid sample values in {0}" -f $Path) }
    return $json
}

function Get-RunSummary {
    param([Parameter(Mandatory = $true)]$Json, [Parameter(Mandatory = $true)][string]$RelativeJsonPath)
    return [ordered]@{
        json = $RelativeJsonPath
        runtimeKind = [string]$Json.runtimeKind
        commit = [string]$Json.commit
        framework = [string]$Json.framework
        runtimeVersion = [string]$Json.runtimeVersion
        rid = [string]$Json.rid
        dynamicCodeSupported = [bool]$Json.dynamicCodeSupported
        processorCount = [int]$Json.processorCount
        processAffinity = [string]$Json.processAffinity
        gcMode = [string]$Json.gcMode
        aead = [string]$Json.aead
        aeadStatus = [string]$Json.aeadStatus
        fecPath = [string]$Json.fecPath
        digest = [string]$Json.digest
        medianLogicalGBps = [double]$Json.medianLogicalGBps
        minLogicalGBps = [double]$Json.minLogicalGBps
        maxLogicalGBps = [double]$Json.maxLogicalGBps
        medianSealedGBps = [double]$Json.medianSealedGBps
        medianNsPerIteration = [double]$Json.medianNsPerIteration
        samples = @($Json.samples | ForEach-Object {
            [ordered]@{
                index = [int]$_.index
                seconds = [double]$_.seconds
                iterations = [long]$_.iterations
                logicalGBps = [double]$_.logicalGBps
                sealedGBps = [double]$_.sealedGBps
                nsPerIteration = [double]$_.nsPerIteration
            }
        })
    }
}

# ---------------------------------------------------------------- paths/context
$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
if ([System.IO.Path]::IsPathRooted($OutDir)) { $outFull = [System.IO.Path]::GetFullPath($OutDir) }
else { $outFull = [System.IO.Path]::GetFullPath((Join-Path $repoRoot $OutDir)) }
$rawDir = Join-Path $outFull 'raw'
$logDir = Join-Path $outFull 'logs'
$publishRoot = Join-Path $outFull 'publish'
$aotDir = Join-Path $publishRoot 'aot'
$coreclrDir = Join-Path $publishRoot 'coreclr'
$benchProject = Join-Path $repoRoot 'src/TsubasaSharp.Benchmarks/TsubasaSharp.Benchmarks.csproj'
foreach ($dir in @($outFull, $rawDir, $logDir, $publishRoot)) { [void][System.IO.Directory]::CreateDirectory($dir) }
if (-not (Test-Path -LiteralPath $benchProject -PathType Leaf)) { throw ("Benchmark project not found: {0}" -f $benchProject) }

if (-not $Commit) { $Commit = [string][Environment]::GetEnvironmentVariable('GITHUB_SHA') }
if (-not $Commit) {
    $git = Get-Command git -ErrorAction SilentlyContinue
    if ($git -and $git.Source) {
        $gitHead = & $git.Source -C $repoRoot rev-parse --verify HEAD 2>$null
        if ($LASTEXITCODE -eq 0 -and $gitHead) { $Commit = ([string]($gitHead | Select-Object -First 1)).Trim() }
    }
}
if (-not $Commit) { $Commit = 'unknown' }
$Commit = $Commit.Trim()
$dotnetExe = Resolve-Dotnet -Requested $Dotnet
$startedAt = [DateTimeOffset]::UtcNow

Write-Step ("repo: {0}" -f $repoRoot)
Write-Step ("outDir: {0}" -f $outFull)
Write-Step ("commit: {0}" -f $Commit)
Write-Step ("dotnet: {0}" -f $dotnetExe)
if ($CoreClrOnly) { Write-Step 'CoreClrOnly set: NativeAOT publish/run will be skipped (local smoke mode).' }

# ---------------------------------------------------------- environment capture
$envLines = [System.Collections.Generic.List[string]]::new()
$envLines.Add('M0 NativeAOT benchmark environment')
$envLines.Add(('capturedUtc: ' + [DateTime]::UtcNow.ToString('o')))
$envLines.Add(('repoRoot: ' + $repoRoot))
$envLines.Add(('outDir: ' + $outFull))
$envLines.Add(('commit: ' + $Commit))
$envLines.Add(('dotnet: ' + $dotnetExe))
$envLines.Add(('powershell: ' + $PSVersionTable.PSVersion.ToString()))
$envLines.Add(('coreClrOnly: ' + [string][bool]$CoreClrOnly))
$envLines.Add('')
$envLines.Add('--- runner environment ---')
foreach ($name in @('GITHUB_ACTIONS','GITHUB_SHA','GITHUB_REF','GITHUB_REF_NAME','GITHUB_WORKFLOW','GITHUB_WORKFLOW_REF','GITHUB_RUN_ID','GITHUB_RUN_ATTEMPT','GITHUB_REPOSITORY','GITHUB_SERVER_URL','RUNNER_NAME','RUNNER_OS','RUNNER_ARCH','RUNNER_ENVIRONMENT','RUNNER_TEMP','ImageOS','ImageVersion')) {
    $envLines.Add(('{0}={1}' -f $name, [Environment]::GetEnvironmentVariable($name)))
}
$envLines.Add(('processorCount=' + [Environment]::ProcessorCount))
try {
    $cpu = @(Get-CimInstance -ClassName Win32_Processor -ErrorAction Stop)
    $names = @($cpu | ForEach-Object { ([string]$_.Name).Trim() } | Where-Object { $_ } | Select-Object -Unique)
    $envLines.Add(('cpuName=' + ($names -join ' + ')))
    $envLines.Add(('physicalCores=' + [int](($cpu | Measure-Object -Property NumberOfCores -Sum).Sum)))
    $envLines.Add(('logicalProcessors=' + [int](($cpu | Measure-Object -Property NumberOfLogicalProcessors -Sum).Sum)))
} catch { $envLines.Add('cpuInfoError=' + $_.Exception.Message) }
try {
    $osInfo = Get-CimInstance -ClassName Win32_OperatingSystem -ErrorAction Stop
    $envLines.Add(('osCaption=' + ([string]$osInfo.Caption).Trim()))
    $envLines.Add(('osVersion=' + [string]$osInfo.Version + ' build ' + [string]$osInfo.BuildNumber))
} catch { $envLines.Add('osInfoError=' + $_.Exception.Message) }
try {
    $csInfo = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
    $envLines.Add(('totalPhysicalMemoryBytes=' + [string]$csInfo.TotalPhysicalMemory))
} catch { $envLines.Add('memoryInfoError=' + $_.Exception.Message) }

$pf86 = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFilesX86)
if (-not $pf86) { $pf86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)') }
$sdkInclude = Join-Path $pf86 'Windows Kits/10/Include'
if (Test-Path -LiteralPath $sdkInclude -PathType Container) {
    $sdkVersions = @(Get-ChildItem -LiteralPath $sdkInclude -Directory | Select-Object -ExpandProperty Name | Sort-Object)
    $envLines.Add(('windowsSdkVersions=' + ($sdkVersions -join ', ')))
} else {
    $envLines.Add('windowsSdkVersions=not found at ' + $sdkInclude)
}

$dotnetInfoLog = Join-Path $logDir 'dotnet-info.log'
Invoke-CapturedProcess -Label 'dotnet --info' -FilePath $dotnetExe -Arguments @('--info') -StdoutPath $dotnetInfoLog -StderrPath (Join-Path $logDir 'dotnet-info.stderr.log') -WorkingDirectory $repoRoot
$envLines.Add('')
$envLines.Add('--- dotnet --info (also logs/dotnet-info.log) ---')
$dotnetInfoText = [string](Get-Content -LiteralPath $dotnetInfoLog -Raw -Encoding UTF8 -ErrorAction SilentlyContinue)
if ($dotnetInfoText) { $envLines.Add($dotnetInfoText.TrimEnd()) }

$envLines.Add('')
$envLines.Add('--- MSVC / Windows SDK toolchain probe (vswhere) ---')
$vswhere = Join-Path $pf86 'Microsoft Visual Studio/Installer/vswhere.exe'
if (Test-Path -LiteralPath $vswhere -PathType Leaf) {
    $envLines.Add('vswhere=' + $vswhere)
    # Same query ILCompiler uses (Microsoft.NETCore.Native.Windows.targets): -latest -prerelease -products * -requires VC.Tools.x86.x64.
    $probes = @(
        @{ Label = 'vswhere VC.Tools.x86.x64 install'; Args = @('-latest','-prerelease','-products','*','-requires','Microsoft.VisualStudio.Component.VC.Tools.x86.x64','-property','installationPath'); Base = 'vswhere-vc-install' },
        @{ Label = 'vswhere VC.Tools.x86.x64 version'; Args = @('-latest','-prerelease','-products','*','-requires','Microsoft.VisualStudio.Component.VC.Tools.x86.x64','-property','installationVersion'); Base = 'vswhere-vc-version' },
        @{ Label = 'vswhere cl.exe'; Args = @('-latest','-prerelease','-products','*','-requires','Microsoft.VisualStudio.Component.VC.Tools.x86.x64','-find','VC\Tools\MSVC\**\cl.exe'); Base = 'vswhere-cl' },
        @{ Label = 'vswhere all installs'; Args = @('-all','-prerelease','-products','*','-property','installationPath'); Base = 'vswhere-all' }
    )
    foreach ($probe in $probes) {
        $probeOut = Join-Path $logDir ($probe.Base + '.log')
        $probeErr = Join-Path $logDir ($probe.Base + '.stderr.log')
        Invoke-CapturedProcess -Label $probe.Label -FilePath $vswhere -Arguments $probe.Args -StdoutPath $probeOut -StderrPath $probeErr -AllowFailure
        $probeText = [string](Get-Content -LiteralPath $probeOut -Raw -Encoding UTF8 -ErrorAction SilentlyContinue)
        if (-not $probeText) { $probeText = '' }
        $envLines.Add(('{0}: {1}' -f $probe.Label, (($probeText.Trim()) -replace "`r?`n", ' | ')))
    }
} else {
    $envLines.Add('vswhere not found at ' + $vswhere)
}
$envLines.Add('')
$envLines.Add('--- PATH ---')
$envLines.Add([string]$env:PATH)
Write-Utf8File -Path (Join-Path $outFull 'environment.txt') -Text (($envLines -join "`n") + "`n")
Write-Step ("wrote {0}" -f (Join-Path $outFull 'environment.txt'))

# ------------------------------------------------------------------- publishing
# CoreCLR first: both publishes share obj/Release/net11.0/win-x64; NativeAOT leaves native intermediates behind.
Invoke-CapturedProcess -Label 'CoreCLR publish' -FilePath $dotnetExe -Arguments @('publish', $benchProject, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'false', '-p:PublishAot=false', '-o', $coreclrDir) -StdoutPath (Join-Path $logDir 'publish-coreclr.log') -StderrPath (Join-Path $logDir 'publish-coreclr.stderr.log') -WorkingDirectory $repoRoot

$aotExe = $null
if (-not $CoreClrOnly) {
    Invoke-CapturedProcess -Label 'NativeAOT publish' -FilePath $dotnetExe -Arguments @('publish', $benchProject, '-c', 'Release', '-r', 'win-x64', '-p:PublishAot=true', '-p:SelfContained=true', ('-p:IlcInstructionSet=' + $script:AotInstructionSet), '-o', $aotDir) -StdoutPath (Join-Path $logDir 'publish-nativeaot.log') -StderrPath (Join-Path $logDir 'publish-nativeaot.stderr.log') -WorkingDirectory $repoRoot
    $aotExe = Get-PublishedFile -Directory $aotDir -Filter '*.exe' -What 'NativeAOT executable'
}

$runtimeConfig = Get-PublishedFile -Directory $coreclrDir -Filter '*.runtimeconfig.json' -What 'CoreCLR runtimeconfig'
$coreclrDll = Join-Path $coreclrDir (([System.IO.Path]::GetFileName($runtimeConfig) -replace '\.runtimeconfig\.json$', '.dll'))
if (-not (Test-Path -LiteralPath $coreclrDll -PathType Leaf)) { throw ("CoreCLR benchmark assembly not found next to its runtimeconfig: {0}" -f $coreclrDll) }
Write-Step ("CoreCLR entry point: {0}" -f $coreclrDll)
if ($aotExe) { Write-Step ("NativeAOT entry point: {0}" -f $aotExe) }

Assert-NativeLibraryCopy -Directory $coreclrDir -RuntimeName 'CoreCLR'
if (-not $CoreClrOnly) { Assert-NativeLibraryCopy -Directory $aotDir -RuntimeName 'NativeAOT' }

Write-FileListing -Directory $coreclrDir -Path (Join-Path $outFull 'files-coreclr.txt')
if (-not $CoreClrOnly) { Write-FileListing -Directory $aotDir -Path (Join-Path $outFull 'files-aot.txt') }

# ------------------------------------------------------------------ benchmark runs
$aotJsonPath = Join-Path $rawDir 'nativeaot-hotloop.json'
$coreclrJsonPath = Join-Path $rawDir 'coreclr-hotloop.json'
$aotResult = $null
$coreclrResult = $null

if (-not $CoreClrOnly) {
    Invoke-CapturedProcess -Label 'NativeAOT hotloop' -FilePath $aotExe -Arguments (Get-BenchmarkArguments -RuntimeKind 'nativeaot' -JsonPath $aotJsonPath) -StdoutPath (Join-Path $logDir 'nativeaot-hotloop.stdout.log') -StderrPath (Join-Path $logDir 'nativeaot-hotloop.stderr.log') -WorkingDirectory $repoRoot
    $aotResult = Read-HotLoopResult -Path $aotJsonPath -ExpectedRuntimeKind 'nativeaot' -ExpectedCommit $Commit
}
Invoke-CapturedProcess -Label 'CoreCLR hotloop' -FilePath $dotnetExe -Arguments (@($coreclrDll) + @(Get-BenchmarkArguments -RuntimeKind 'coreclr' -JsonPath $coreclrJsonPath)) -StdoutPath (Join-Path $logDir 'coreclr-hotloop.stdout.log') -StderrPath (Join-Path $logDir 'coreclr-hotloop.stderr.log') -WorkingDirectory $repoRoot
$coreclrResult = Read-HotLoopResult -Path $coreclrJsonPath -ExpectedRuntimeKind 'coreclr' -ExpectedCommit $Commit

if ($null -ne $aotResult -and [bool]$coreclrResult.cpuFeatures.gfni512 -and [string]$aotResult.fecPath -ne 'gfni512') {
    throw ("NativeAOT publish used IlcInstructionSet={0}, but its FEC path is '{1}' while CoreCLR reports GFNI512 capability on this host. A NativeAOT image built for the baseline instruction set is not performance-comparable; check that IlcInstructionSet=native is honored and the runner CPU supports AVX-512F+GFNI." -f $script:AotInstructionSet, [string]$aotResult.fecPath)
}

# --------------------------------------------------------------------- summary
$coreclrSummary = Get-RunSummary -Json $coreclrResult -RelativeJsonPath 'raw/coreclr-hotloop.json'
$summary = [ordered]@{
    kind = 'm0-nativeaot-comparison'
    commit = $Commit
    aotInstructionSet = $script:AotInstructionSet
    startedUtc = $startedAt.ToString('o')
    finishedUtc = [DateTimeOffset]::UtcNow.ToString('o')
    workload = [ordered]@{
        mode = $script:Benchmark.mode
        sources = [int]$script:Benchmark.sources
        repairs = [int]$script:Benchmark.repairs
        payloadBytes = [int]$script:Benchmark.payload
        warmupMs = [int]$script:Benchmark.warmupMs
        measureMs = [int]$script:Benchmark.measureMs
        samples = [int]$script:Benchmark.samples
    }
    coreclr = $coreclrSummary
    nativeaot = $null
    digestsMatch = $null
    nativeAotToCoreClrMedianLogicalRatio = $null
    note = $null
}
if ($null -ne $aotResult) {
    $summary['nativeaot'] = Get-RunSummary -Json $aotResult -RelativeJsonPath 'raw/nativeaot-hotloop.json'
    $summary['digestsMatch'] = ([string]$aotResult.digest -eq [string]$coreclrResult.digest)
    $summary['nativeAotToCoreClrMedianLogicalRatio'] = [math]::Round(([double]$aotResult.medianLogicalGBps / [double]$coreclrResult.medianLogicalGBps), 4)
} else {
    $summary['note'] = 'CoreClrOnly smoke run: NativeAOT publish and benchmark were skipped.'
}

$summaryJsonText = ($summary | ConvertTo-Json -Depth 12)
Write-Utf8File -Path (Join-Path $outFull 'summary.json') -Text ($summaryJsonText + "`n")

$text = [System.Collections.Generic.List[string]]::new()
$text.Add('M0 NativeAOT vs CoreCLR hotloop')
$text.Add(('commit: ' + $Commit))
$text.Add(('nativeaot publish instruction set: {0} (build-host CPU features)' -f $script:AotInstructionSet))
$b = $script:Benchmark
$text.Add(('workload: mode={0} sources={1} repairs={2} payload={3} warmupMs={4} measureMs={5} samples={6}' -f $b.mode, $b.sources, $b.repairs, $b.payload, $b.warmupMs, $b.measureMs, $b.samples))
foreach ($entry in @(@{ Name = 'nativeaot'; Data = $aotResult }, @{ Name = 'coreclr'; Data = $coreclrResult })) {
    $d = $entry.Data
    if ($null -eq $d) { $text.Add(('{0}: skipped' -f $entry.Name)); continue }
    $text.Add(('{0}: medianLogicalGBps={1} medianSealedGBps={2} medianNsPerIteration={3} digest={4} aead={5}' -f $entry.Name, (Format-Number ([double]$d.medianLogicalGBps)), (Format-Number ([double]$d.medianSealedGBps)), (Format-Number ([double]$d.medianNsPerIteration) 1), [string]$d.digest, [string]$d.aead))
    $text.Add(('  aeadStatus: {0}' -f [string]$d.aeadStatus))
    $text.Add(('  fecPath: {0}; runtime={1}; dynamicCodeSupported={2}' -f [string]$d.fecPath, [string]$d.framework, [string][bool]$d.dynamicCodeSupported))
}
if ($null -ne $aotResult) {
    $text.Add(('digestsMatch: {0}' -f [string][bool]$summary['digestsMatch']))
    $text.Add(('nativeAotToCoreClrMedianLogicalRatio: {0}' -f (Format-Number ([double]$summary['nativeAotToCoreClrMedianLogicalRatio']) 4)))
} else {
    $text.Add([string]$summary['note'])
}
Write-Utf8File -Path (Join-Path $outFull 'summary.txt') -Text (($text -join "`n") + "`n")
Write-Host ''
Write-Host '===== summary ====='
foreach ($line in $text) { Write-Host $line }
Write-Host '==================='

if ($null -ne $aotResult -and -not [bool]$summary['digestsMatch']) {
    throw ("NativeAOT and CoreCLR digests differ ({0} vs {1}); the results are not functionally equivalent." -f [string]$aotResult.digest, [string]$coreclrResult.digest)
}
Write-Step ("done in {0:F1}s; results in {1}" -f ([DateTimeOffset]::UtcNow - $startedAt).TotalSeconds, $outFull)
