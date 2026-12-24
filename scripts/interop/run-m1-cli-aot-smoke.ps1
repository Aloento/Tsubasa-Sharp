#Requires -Version 7.0
<#
.SYNOPSIS
    Smoke-test the published NativeAOT TsubasaSharp.Cli binary on Windows or Linux x64.

.DESCRIPTION
    Called by .github/workflows/m1-cli-nativeaot.yml after `dotnet publish -p:PublishAot=true`.
    Verifies the publish folder is NativeAOT-only (no managed TsubasaSharp.Cli.dll or
    runtimeconfig.json), records the native binary size and SHA-256, checks `--help` exits 0,
    then runs the published binary as both the M1 client and server against a loopback UDP
    echo endpoint:
        app UDP socket -> native client -> native server -> UDP echo -> back to app socket
    Readiness comes from the CLI stderr logs (`ready listen=`). One payload is echoed
    byte-for-byte through the tunnel and the established session is confirmed in both logs.
    When -FecRepairs is greater than 0, a second stage repeats the echo with both the native
    client and server started with --fec-repairs N --fec-gen K. Both stages require the ready
    log to show capabilities=0x0 and the expected fec mode (baseline: fec=off; FEC stage:
    fec=gen=K,repairs=N). The baseline (non-FEC) stage always runs first. The workflow uses
    repairs=2, gen=4 and a 5120-byte FEC payload, which is 5 FEC source fragments per
    direction at the current 1144-byte FEC FRAG budget, so each direction spans two
    generations (one full, one flushed by the 20 ms timer).
    When -ProxySmoke is set, a third bounded stage invokes scripts/interop/m3-cli-aot-smoke.py
    (Python 3 standard library only) with the published binary. It starts a local IPv4 TCP
    echo target and the native CLI as `relay` and `socks5` (plain M3 first, then M4 with
    `--obfs --obfs-prefix tls` on both processes), sends payloads through SOCKS5 and checks
    byte-for-byte echo. The helper always terminates and reaps its child processes and writes
    m3m4-summary.json plus per-stage logs under logs/m3m4/.
    All child processes are always stopped in finally. summary.json and summary.md are
    written to -OutputDir, and PASS/FAIL is printed, on both success and failure.

.PARAMETER PublishDir
    Directory produced by dotnet publish (contains TsubasaSharp.Cli.exe or TsubasaSharp.Cli).

.PARAMETER Rid
    Target RID, e.g. win-x64 or linux-x64.

.PARAMETER OutputDir
    Directory for logs/, publish-files.txt, summary.json, and summary.md. Default: parent of PublishDir.

.PARAMETER FecRepairs
    Outer FEC repairs per generation (0..256). 0 (default) skips the FEC stage; >0 runs it.

.PARAMETER FecGeneration
    Outer FEC sources per generation for the FEC stage (1..256). Default: 4.

.PARAMETER FecPayloadBytes
    Payload size for the FEC stage in bytes (minimum 1024 when FEC is enabled). Default: 5120.

.PARAMETER ProxySmoke
    Also run the M3 relay+socks5 and M4 --obfs --obfs-prefix tls proxy smoke via m3-cli-aot-smoke.py.

.PARAMETER Python
    Python 3 executable for -ProxySmoke. Default: python on Windows, python3 on other OSes.

.PARAMETER ProxyStartupTimeoutSeconds
    Per-process readiness timeout for the M3/M4 proxy stage. Default: 20.

.PARAMETER ProxyIoTimeoutSeconds
    Per-connection SOCKS5 I/O timeout for the M3/M4 proxy stage. Default: 15.

.PARAMETER ProxyTotalTimeoutSeconds
    Overall deadline for the M3/M4 Python smoke helper. Default: 120.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$PublishDir,
    [Parameter(Mandatory = $true)][string]$Rid,
    [string]$OutputDir = '',
    [string]$Commit = '',
    [string]$Password = $env:TSUBASA_TEST_PASSWORD,
    [int]$PayloadBytes = 1024,
    [int]$TimeoutSeconds = 20,
    [int]$FecRepairs = 0,
    [int]$FecGeneration = 4,
    [int]$FecPayloadBytes = 5120,
    [string]$Dotnet = 'dotnet',
    [switch]$ProxySmoke,
    [string]$Python = '',
    [int]$ProxyStartupTimeoutSeconds = 20,
    [int]$ProxyIoTimeoutSeconds = 15,
    [int]$ProxyTotalTimeoutSeconds = 120
)

Set-StrictMode -Version Latest
if ([string]::IsNullOrWhiteSpace($Password)) { $Password = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N') }
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$script:Utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$script:Children = [System.Collections.Generic.List[object]]::new()
$script:UsedPorts = [System.Collections.Generic.HashSet[int]]::new()
$startedUtc = [DateTime]::UtcNow

if ($PayloadBytes -lt 64) { throw "PayloadBytes must be at least 64 (got $PayloadBytes)." }
if ($TimeoutSeconds -lt 1) { throw "TimeoutSeconds must be positive (got $TimeoutSeconds)." }
$fecRequested = $FecRepairs -gt 0
if ($FecRepairs -lt 0 -or $FecRepairs -gt 256) { throw "FecRepairs must be in 0..256 (got $FecRepairs)." }
if ($FecGeneration -lt 1 -or $FecGeneration -gt 256) { throw "FecGeneration must be in 1..256 (got $FecGeneration)." }
if ($fecRequested -and $FecPayloadBytes -lt 1024) { throw "FecPayloadBytes must be at least 1024 when FEC is enabled (got $FecPayloadBytes)." }
$proxySmokeRequested = [bool]$ProxySmoke
if ($ProxyStartupTimeoutSeconds -lt 1) { throw "ProxyStartupTimeoutSeconds must be positive (got $ProxyStartupTimeoutSeconds)." }
if ($ProxyIoTimeoutSeconds -lt 1) { throw "ProxyIoTimeoutSeconds must be positive (got $ProxyIoTimeoutSeconds)." }
if ($ProxyTotalTimeoutSeconds -lt 1) { throw "ProxyTotalTimeoutSeconds must be positive (got $ProxyTotalTimeoutSeconds)." }
if ([string]::IsNullOrWhiteSpace($Commit)) {
    $Commit = if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_SHA)) { $env:GITHUB_SHA } else { 'unknown' }
}
$publishFull = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($PublishDir)
if ([string]::IsNullOrWhiteSpace($OutputDir)) { $OutputDir = Split-Path -Parent $publishFull }
$outFull = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
$logsDir = Join-Path $outFull 'logs'
[void][System.IO.Directory]::CreateDirectory($logsDir)

$osDescription = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
if ([string]::IsNullOrWhiteSpace($osDescription)) { $osDescription = [System.Environment]::OSVersion.VersionString }

$summary = [ordered]@{
    status = 'FAIL'
    stage = 'init'
    error = $null
    commit = $Commit
    os = $osDescription
    arch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
    rid = $Rid
    dotnetVersion = 'unavailable'
    publishDir = $publishFull
    outputDir = $outFull
    logsDir = $logsDir
    binary = $null
    binaryFormat = $null
    binaryBytes = $null
    binarySha256 = $null
    nativeOutput = $false
    help = [ordered]@{
        passed = $false
        exitCode = $null
        stdoutBytes = 0
        firstLine = $null
        fecOptionsPresent = $false
        proxyOptionsPresent = $false
    }
    smoke = [ordered]@{
        passed = $false
        payloadBytes = $PayloadBytes
        echoedBytes = 0
        echoMatched = $false
        clientEstablished = $false
        serverEstablished = $false
        sendAttempts = 0
        durationMs = $null
    }
    fec = [ordered]@{
        requested = $fecRequested
        passed = $false
        repairs = $FecRepairs
        generation = $FecGeneration
        payloadBytes = if ($fecRequested) { $FecPayloadBytes } else { 0 }
        echoedBytes = 0
        echoMatched = $false
        clientReadyFec = $false
        serverReadyFec = $false
        capabilitiesZero = $false
        clientEstablished = $false
        serverEstablished = $false
        sendAttempts = 0
        durationMs = $null
    }
    m3m4 = [ordered]@{
        requested = $proxySmokeRequested
        passed = $false
        passedStages = 0
        totalStages = 0
        passedChecks = 0
        totalChecks = 0
        totalSentBytes = 0
        cleanup = [ordered]@{ allStopped = $false }
        exitCode = $null
        summaryPath = $null
        stages = @()
        error = $null
    }
    durationSeconds = $null
    timestampUtc = $startedUtc.ToString('o')
}

function Write-Utf8File {
    param([Parameter(Mandatory = $true)][string]$Path, [AllowEmptyString()][string]$Text = '')
    $dir = Split-Path -Parent $Path
    if ($dir) { [void][System.IO.Directory]::CreateDirectory($dir) }
    [System.IO.File]::WriteAllText($Path, $Text, $script:Utf8NoBom)
}

function Read-LogFile {
    param([Parameter(Mandatory = $true)][string]$Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return '' }
    $stream = $null
    $reader = $null
    try {
        $stream = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, ([System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete))
        $reader = [System.IO.StreamReader]::new($stream)
        return $reader.ReadToEnd()
    }
    catch [System.IO.IOException] { return '' }
    finally {
        if ($null -ne $reader) { $reader.Dispose() } elseif ($null -ne $stream) { $stream.Dispose() }
    }
}

function Get-TailText {
    param([Parameter(Mandatory = $true)][string]$Path, [int]$MaxChars = 3000)
    $text = Read-LogFile -Path $Path
    if ($text.Length -gt $MaxChars) { return $text.Substring($text.Length - $MaxChars) }
    return $text
}

function Get-FreeUdpPort {
    for ($attempt = 0; $attempt -lt 100; $attempt++) {
        $probe = [System.Net.Sockets.UdpClient]::new([System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, 0))
        try { $port = ([System.Net.IPEndPoint]$probe.Client.LocalEndPoint).Port } finally { $probe.Dispose() }
        if ($script:UsedPorts.Add($port)) { return $port }
    }
    throw 'could not allocate a distinct free loopback UDP port'
}

function Quote-ProcessArgument {
    param([AllowEmptyString()][string]$Value)
    if ($Value.Length -gt 0 -and $Value -notmatch '[\s"]') { return $Value }
    return '"' + ($Value -replace '"', '\"') + '"'
}

function Start-LoggedChild {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$FilePath,
        [string[]]$Arguments = @()
    )
    $stdoutPath = Join-Path $logsDir "$Name.out.log"
    $stderrPath = Join-Path $logsDir "$Name.err.log"
    Remove-Item -LiteralPath $stdoutPath, $stderrPath -ErrorAction SilentlyContinue
    $quoted = @($Arguments | ForEach-Object { Quote-ProcessArgument ([string]$_) })
    $proc = Start-Process -FilePath $FilePath -ArgumentList $quoted -WorkingDirectory $outFull -PassThru -NoNewWindow -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath
    $entry = [pscustomobject]@{ Name = $Name; Process = $proc; StdOut = $stdoutPath; StdErr = $stderrPath }
    $script:Children.Add($entry)
    return $entry
}

function Wait-ForLog {
    param(
        [Parameter(Mandatory = $true)][pscustomobject]$Entry,
        [Parameter(Mandatory = $true)][string]$Pattern,
        [int]$TimeoutMs = 8000,
        [ValidateSet('StdOut', 'StdErr')][string]$Stream = 'StdErr'
    )
    $path = if ($Stream -eq 'StdOut') { $Entry.StdOut } else { $Entry.StdErr }
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    while ([DateTime]::UtcNow -lt $deadline) {
        $text = Read-LogFile -Path $path
        if ($text -match $Pattern) { return $text }
        if ($Entry.Process.HasExited) {
            Start-Sleep -Milliseconds 150
            $text = Read-LogFile -Path $path
            if ($text -match $Pattern) { return $text }
            throw "$($Entry.Name) exited with code $($Entry.Process.ExitCode) before logging /$Pattern/:`n$text"
        }
        Start-Sleep -Milliseconds 40
    }
    throw "$($Entry.Name) did not log /$Pattern/ on $Stream within ${TimeoutMs}ms:`n$(Read-LogFile -Path $path)"
}

function Stop-Children {
    for ($i = $script:Children.Count - 1; $i -ge 0; $i--) {
        $entry = $script:Children[$i]
        try {
            if (-not $entry.Process.HasExited) {
                Stop-Process -Id $entry.Process.Id -Force -ErrorAction Stop
                if (-not $entry.Process.WaitForExit(3000)) {
                    Write-Warning "cleanup: $($entry.Name) pid=$($entry.Process.Id) did not exit within 3s"
                }
            }
        }
        catch { Write-Warning "cleanup note $($entry.Name): $($_.Exception.Message)" }
        finally {
            try { $entry.Process.Dispose() } catch { }
        }
    }
    $script:Children.Clear()
}

function Invoke-HelpCheck {
    param([Parameter(Mandatory = $true)][string]$BinaryPath)
    $stdoutPath = Join-Path $logsDir 'help.stdout.log'
    $stderrPath = Join-Path $logsDir 'help.stderr.log'
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $BinaryPath
    $psi.WorkingDirectory = $outFull
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    [void]$psi.ArgumentList.Add('--help')
    $proc = [System.Diagnostics.Process]::new()
    $proc.StartInfo = $psi
    try {
        if (-not $proc.Start()) { throw 'failed to start --help process' }
        $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
        $stderrTask = $proc.StandardError.ReadToEndAsync()
        if (-not $proc.WaitForExit(15000)) {
            try { $proc.Kill($true) } catch { }
            throw '--help did not exit within 15000ms'
        }
        $stdout = $stdoutTask.GetAwaiter().GetResult()
        $stderr = $stderrTask.GetAwaiter().GetResult()
        $exitCode = $proc.ExitCode
    }
    finally { $proc.Dispose() }
    Write-Utf8File -Path $stdoutPath -Text $stdout
    Write-Utf8File -Path $stderrPath -Text $stderr
    $summary['help']['exitCode'] = $exitCode
    $summary['help']['stdoutBytes'] = [System.Text.Encoding]::UTF8.GetByteCount($stdout)
    $firstLine = ($stdout -split "`r?`n" | Select-Object -First 1)
    $summary['help']['firstLine'] = $firstLine
    if ($exitCode -ne 0) { throw "--help exited with code $exitCode; stderr: $stderr" }
    if ([string]::IsNullOrWhiteSpace($stdout)) { throw '--help produced no stdout' }
    foreach ($option in @('--fec-repairs', '--fec-gen')) {
        if (-not $stdout.Contains($option)) { throw "--help output is missing $option" }
    }
    $summary['help']['fecOptionsPresent'] = $true
    foreach ($option in @('relay', 'socks5', '--obfs', '--obfs-prefix', '--harq')) {
        if (-not $stdout.Contains($option)) { throw "--help output is missing $option" }
    }
    $summary['help']['proxyOptionsPresent'] = $true
    $summary['help']['passed'] = $true
}

function Resolve-Python {
    $requested = @()
    if (-not [string]::IsNullOrWhiteSpace($Python)) {
        $requested += $Python
    } elseif ($IsWindows) {
        $requested = @('python', 'python3')
    } else {
        $requested = @('python3', 'python')
    }
    foreach ($candidate in $requested) {
        $exe = $null
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            $exe = (Resolve-Path -LiteralPath $candidate).Path
        } else {
            $command = Get-Command $candidate -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($null -ne $command) { $exe = $command.Source }
        }
        if ([string]::IsNullOrWhiteSpace($exe)) { continue }
        try {
            $versionText = (& $exe --version 2>&1 | Out-String).Trim()
            $versionExit = $LASTEXITCODE
        }
        catch { continue }
        if ($versionExit -eq 0 -and $versionText -match '^Python 3(\.|$)') { return $exe }
    }
    throw "Python 3 was not found (tried: $($requested -join ', ')); pass -Python <path>."
}

function Invoke-ProxySmoke {
    param([Parameter(Mandatory = $true)][string]$BinaryPath)
    $pythonExe = Resolve-Python
    $proxyScript = Join-Path $PSScriptRoot 'm3-cli-aot-smoke.py'
    if (-not (Test-Path -LiteralPath $proxyScript -PathType Leaf)) { throw "missing M3/M4 smoke script: $proxyScript" }
    $proxyLogDir = Join-Path $logsDir 'm3m4'
    [void][System.IO.Directory]::CreateDirectory($proxyLogDir)
    $proxySummaryPath = Join-Path $outFull 'm3m4-summary.json'
    Remove-Item -LiteralPath $proxySummaryPath -ErrorAction SilentlyContinue
    $proxyArguments = @(
        '-B'
        $proxyScript
        '--binary'
        $BinaryPath
        '--log-dir'
        $proxyLogDir
        '--output'
        $proxySummaryPath
        '--password'
        $Password
        '--startup-timeout'
        [string]$ProxyStartupTimeoutSeconds
        '--io-timeout'
        [string]$ProxyIoTimeoutSeconds
        '--total-timeout'
        [string]$ProxyTotalTimeoutSeconds
    )
    $entry = Start-LoggedChild -Name 'proxy-smoke' -FilePath $pythonExe -Arguments $proxyArguments
    $guardMs = [int](($ProxyTotalTimeoutSeconds + 30) * 1000)
    if (-not $entry.Process.WaitForExit($guardMs)) {
        try { $entry.Process.Kill($true) } catch { try { Stop-Process -Id $entry.Process.Id -Force -ErrorAction SilentlyContinue } catch { } }
        [void]$entry.Process.WaitForExit(3000)
        throw "M3/M4 proxy smoke did not exit within ${guardMs}ms; see $($entry.StdErr)"
    }
    $proxyExitCode = $entry.Process.ExitCode
    if (Test-Path -LiteralPath $proxySummaryPath -PathType Leaf) {
        try {
            $proxyData = Get-Content -LiteralPath $proxySummaryPath -Raw | ConvertFrom-Json -AsHashtable
            $proxyData['requested'] = $true
            $proxyData['exitCode'] = $proxyExitCode
            $proxyData['summaryPath'] = $proxySummaryPath
            $summary['m3m4'] = $proxyData
        }
        catch {
            $summary['m3m4']['error'] = "could not parse ${proxySummaryPath}: $($_.Exception.Message)"
        }
    }
    else {
        $summary['m3m4']['error'] = "missing ${proxySummaryPath} (exit $proxyExitCode)"
    }
    $proxyPassed = $false
    if ($summary['m3m4']['passed'] -is [bool]) { $proxyPassed = [bool]$summary['m3m4']['passed'] }
    if ($proxyExitCode -ne 0 -or -not $proxyPassed) {
        $reason = if ($summary['m3m4']['error']) { [string]$summary['m3m4']['error'] } else { "exit=$proxyExitCode, see $proxySummaryPath" }
        throw "M3/M4 proxy smoke failed: $reason"
    }
    $summary['m3m4']['passed'] = $true
    Write-Host "PASS M3/M4 proxy smoke: $(Join-Path $outFull 'm3m4-summary.json')"
}

function Find-NativeBinary {
    param([Parameter(Mandatory = $true)][string]$Directory, [Parameter(Mandatory = $true)][string]$RuntimeId)
    $candidates = @(
        (Join-Path $Directory 'TsubasaSharp.Cli.exe'),
        (Join-Path $Directory 'TsubasaSharp.Cli')
    )
    $found = @($candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
    if ($found.Count -ne 1) {
        throw "expected exactly one executable (TsubasaSharp.Cli.exe or TsubasaSharp.Cli) in $Directory, found $($found.Count)"
    }
    if ($RuntimeId -like 'win-*' -and [System.IO.Path]::GetExtension($found[0]) -ne '.exe') {
        throw "RID $RuntimeId requires TsubasaSharp.Cli.exe, found $($found[0])"
    }
    if ($RuntimeId -notlike 'win-*' -and [System.IO.Path]::GetExtension($found[0]) -eq '.exe') {
        throw "RID $RuntimeId must not use a .exe binary, found $($found[0])"
    }
    foreach ($managed in @('TsubasaSharp.Cli.dll', 'TsubasaSharp.Cli.runtimeconfig.json')) {
        if (Test-Path -LiteralPath (Join-Path $Directory $managed)) {
            throw "publish output is not NativeAOT-only: found $managed in $Directory"
        }
    }
    return $found[0]
}

function Get-BinaryFormat {
    param([Parameter(Mandatory = $true)][string]$BinaryPath)
    $stream = [System.IO.File]::Open($BinaryPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read)
    try {
        $magic = [byte[]]::new(4)
        $read = $stream.Read($magic, 0, 4)
    }
    finally { $stream.Dispose() }
    if ($read -ge 2 -and $magic[0] -eq 0x4D -and $magic[1] -eq 0x5A) { return 'PE' }
    if ($read -ge 4 -and $magic[0] -eq 0x7F -and $magic[1] -eq 0x45 -and $magic[2] -eq 0x4C -and $magic[3] -eq 0x46) { return 'ELF' }
    return 'unknown'
}

function Invoke-TunnelEchoStage {
    param(
        [Parameter(Mandatory = $true)][string]$Label,
        [AllowEmptyString()][string]$Prefix = '',
        [Parameter(Mandatory = $true)][int]$PayloadSize,
        [Parameter(Mandatory = $true)][string]$PayloadTag,
        [Parameter(Mandatory = $true)][System.Collections.IDictionary]$Result,
        [int]$StageFecRepairs = 0,
        [int]$StageFecGeneration = 4
    )
    $stageStartedUtc = [DateTime]::UtcNow
    $echoPort = Get-FreeUdpPort
    $serverPort = Get-FreeUdpPort
    $clientPort = Get-FreeUdpPort
    $pwshExe = $null
    try { $pwshExe = [System.Environment]::ProcessPath } catch { $pwshExe = $null }
    if ([string]::IsNullOrWhiteSpace($pwshExe)) { $pwshExe = (Get-Process -Id $PID).Path }
    $echoScript = Join-Path $PSScriptRoot 'udp-echo.ps1'
    if (-not (Test-Path -LiteralPath $echoScript -PathType Leaf)) { throw "missing UDP echo script: $echoScript" }

    $prefixText = if ([string]::IsNullOrWhiteSpace($Prefix)) { '' } else { "$Prefix-" }
    $echoName = "${prefixText}echo"
    $serverName = "${prefixText}server"
    $clientName = "${prefixText}client"
    $stageFec = $StageFecRepairs -gt 0

    $summary['stage'] = "${prefixText}start-echo"
    $echoEntry = Start-LoggedChild -Name $echoName -FilePath $pwshExe -Arguments @('-NoProfile', '-NonInteractive', '-File', $echoScript, '-Listen', "127.0.0.1:$echoPort")
    [void](Wait-ForLog -Entry $echoEntry -Pattern 'echo-ready' -TimeoutMs 10000 -Stream 'StdOut')

    $serverArguments = @('server', '--listen', "127.0.0.1:$serverPort", '--upstream', "127.0.0.1:$echoPort", '--password', $Password)
    $clientArguments = @('client', '--listen', "127.0.0.1:$clientPort", '--server', "127.0.0.1:$serverPort", '--password', $Password)
    $serverReadyPattern = 'ready listen=.*upstream=.*capabilities=0x0 fec=off'
    $clientReadyPattern = 'ready listen=.*server=.*capabilities=0x0 fec=off'
    if ($stageFec) {
        $serverArguments += @('--fec-repairs', [string]$StageFecRepairs, '--fec-gen', [string]$StageFecGeneration)
        $clientArguments += @('--fec-repairs', [string]$StageFecRepairs, '--fec-gen', [string]$StageFecGeneration)
        $fecReady = [regex]::Escape("capabilities=0x0 fec=gen=$StageFecGeneration,repairs=$StageFecRepairs")
        $serverReadyPattern = "ready listen=.*upstream=.*$fecReady"
        $clientReadyPattern = "ready listen=.*server=.*$fecReady"
    }

    $summary['stage'] = "${prefixText}start-server"
    $serverEntry = Start-LoggedChild -Name $serverName -FilePath $binary -Arguments $serverArguments
    [void](Wait-ForLog -Entry $serverEntry -Pattern $serverReadyPattern -TimeoutMs ($TimeoutSeconds * 1000))
    if ($stageFec) { $Result['serverReadyFec'] = $true }

    $summary['stage'] = "${prefixText}start-client"
    $clientEntry = Start-LoggedChild -Name $clientName -FilePath $binary -Arguments $clientArguments
    [void](Wait-ForLog -Entry $clientEntry -Pattern $clientReadyPattern -TimeoutMs ($TimeoutSeconds * 1000))
    if ($stageFec) { $Result['clientReadyFec'] = $true }
    $fecSuffix = if ($stageFec) { " fec=gen=$StageFecGeneration,repairs=$StageFecRepairs" } else { '' }
    Write-Host "ready ($Label): echo=127.0.0.1:$echoPort server=127.0.0.1:$serverPort client=127.0.0.1:$clientPort$fecSuffix"

    $summary['stage'] = "${prefixText}echo"
    $payload = [byte[]]::new($PayloadSize)
    $nonce = [Guid]::NewGuid().ToString('N')
    $header = [System.Text.Encoding]::UTF8.GetBytes("$PayloadTag|$Rid|$nonce|")
    if ($header.Length -gt $PayloadSize) { throw "payload size $PayloadSize is too small for payload header ($($header.Length) bytes)" }
    [Array]::Copy($header, 0, $payload, 0, $header.Length)
    for ($i = $header.Length; $i -lt $PayloadSize; $i++) { $payload[$i] = [byte](($i * 31 + 17) % 251) }
    $expectedBase64 = [System.Convert]::ToBase64String($payload)
    $app = [System.Net.Sockets.UdpClient]::new([System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, 0))
    try {
        $app.Client.ReceiveTimeout = 250
        $target = [System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, $clientPort)
        $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
        $reply = $null
        $sends = 0
        while ([DateTime]::UtcNow -lt $deadline -and $null -eq $reply) {
            foreach ($child in @($clientEntry, $serverEntry)) {
                if ($child.Process.HasExited) {
                    Start-Sleep -Milliseconds 120
                    throw "$($child.Name) exited with code $($child.Process.ExitCode) before echoing the payload ($Label); client stderr: $(Get-TailText -Path $clientEntry.StdErr); server stderr: $(Get-TailText -Path $serverEntry.StdErr)"
                }
            }
            $sends++
            [void]$app.Send($payload, $payload.Length, $target)
            $receiveUntil = [DateTime]::UtcNow.AddMilliseconds(300)
            while ([DateTime]::UtcNow -lt $receiveUntil -and $null -eq $reply) {
                try {
                    $remote = [System.Net.IPEndPoint]::new([System.Net.IPAddress]::Any, 0)
                    $received = $app.Receive([ref]$remote)
                    if ($received.Length -eq $payload.Length -and [System.Convert]::ToBase64String($received) -eq $expectedBase64) {
                        $reply = $received
                        break
                    }
                }
                catch [System.Net.Sockets.SocketException] {
                    $code = $_.Exception.SocketErrorCode
                    if ($code -eq [System.Net.Sockets.SocketError]::TimedOut) { break }
                    if ($code -eq [System.Net.Sockets.SocketError]::ConnectionReset) { continue }
                    throw
                }
            }
        }
    }
    finally { $app.Dispose() }
    if ($null -eq $reply) {
        throw "no matching echo within ${TimeoutSeconds}s after $sends sends ($Label); client stderr: $(Get-TailText -Path $clientEntry.StdErr); server stderr: $(Get-TailText -Path $serverEntry.StdErr)"
    }
    $Result['echoMatched'] = $true
    $Result['echoedBytes'] = $reply.Length
    $Result['sendAttempts'] = $sends
    Write-Host "PASS echo ($Label): $($reply.Length)/$($payload.Length) bytes matched byte-for-byte after $sends send(s)"

    $summary['stage'] = "${prefixText}established-logs"
    [void](Wait-ForLog -Entry $clientEntry -Pattern 'established' -TimeoutMs 5000)
    [void](Wait-ForLog -Entry $serverEntry -Pattern 'established' -TimeoutMs 5000)
    if ($stageFec) {
        [void](Wait-ForLog -Entry $clientEntry -Pattern 'established .*caps=0x0' -TimeoutMs 5000)
        $Result['capabilitiesZero'] = $true
    }
    $Result['clientEstablished'] = $true
    $Result['serverEstablished'] = $true
    $Result['durationMs'] = [int][Math]::Round(((Get-Date).ToUniversalTime() - $stageStartedUtc).TotalMilliseconds)
    $Result['passed'] = $true
}

function Format-SummaryMarkdown {
    $help = $summary['help']
    $smoke = $summary['smoke']
    $lines = @(
        '## M1 CLI NativeAOT smoke',
        '',
        '| Field | Value |',
        '|---|---|',
        "| Result | **$($summary['status'])** |",
        "| Commit | ``$($summary['commit'])`` |",
        "| OS / RID | $($summary['os']) / ``$($summary['rid'])`` |",
        "| .NET SDK | ``$($summary['dotnetVersion'])`` |"
    )
    if ($null -ne $summary['binary']) {
        $lines += "| Native binary | ``$($summary['binary'])`` ($($summary['binaryFormat'])) — $($summary['binaryBytes']) bytes, SHA-256 ``$($summary['binarySha256'])`` |"
    } else {
        $lines += '| Native binary | not found |'
    }
    $helpText = if ($help['passed']) { "PASS (exit 0, $($help['stdoutBytes']) stdout bytes, FEC options present: $($help['fecOptionsPresent']), M3/M4 options present: $($help['proxyOptionsPresent']))" } else { "FAIL (exit $($help['exitCode']))" }
    $lines += "| ``--help`` | $helpText |"
    $smokeText = if ($smoke['passed']) { "PASS — echoed $($smoke['echoedBytes'])/$($smoke['payloadBytes']) bytes byte-for-byte; client and server tunnel established; baseline fec=off" } else { "FAIL — echoed $($smoke['echoedBytes'])/$($smoke['payloadBytes']) bytes" }
    $lines += "| Loopback UDP smoke | $smokeText |"
    $fec = $summary['fec']
    if ($fec['requested']) {
        $fecText = if ($fec['passed']) {
            "PASS — outer FEC repairs=$($fec['repairs']), gen=$($fec['generation']); echoed $($fec['echoedBytes'])/$($fec['payloadBytes']) bytes byte-for-byte; both ready logs show capabilities=0x0 fec=gen=$($fec['generation']),repairs=$($fec['repairs'])"
        } else {
            "FAIL — outer FEC repairs=$($fec['repairs']), gen=$($fec['generation']); echoed $($fec['echoedBytes'])/$($fec['payloadBytes']) bytes"
        }
        $lines += "| Loopback UDP FEC smoke | $fecText |"
    }
    $m3m4 = $summary['m3m4']
    if ($m3m4['requested']) {
        foreach ($stage in @($m3m4['stages'])) {
            if ($null -eq $stage) { continue }
            $label = [string]$stage['label']
            if ([string]::IsNullOrWhiteSpace($label)) { $label = [string]$stage['name'] }
            $payloads = @($stage['payloadBytes']) -join '/'
            if ($stage['passed']) {
                $stageText = "PASS — relay+socks5 ready (obfs=$($stage['obfs']['enabled'])); $($stage['checksPassed'])/$($stage['checksTotal']) SOCKS5 echoes byte-for-byte ($payloads bytes, $($stage['totalSentBytes']) bytes total); cleanup=$($stage['cleanup']['allStopped'])"
            } else {
                $reason = if ($stage['error']) { [string]$stage['error'] } else { "checks $($stage['checksPassed'])/$($stage['checksTotal'])" }
                $reason = ($reason -replace "`r?`n", ' ' -replace '\|', '\|')
                if ($reason.Length -gt 220) { $reason = $reason.Substring(0, 217) + '...' }
                $stageText = "FAIL — $reason"
            }
            $lines += "| $label | $stageText |"
        }
        if ($m3m4['passed']) {
            $m3m4Text = "PASS — $($m3m4['passedStages'])/$($m3m4['totalStages']) stages, $($m3m4['passedChecks'])/$($m3m4['totalChecks']) echoes, $($m3m4['totalSentBytes']) bytes; cleanup=$($m3m4['cleanup']['allStopped'])"
        } else {
            $m3m4Reason = ([string]$m3m4['error'] -replace "`r?`n", ' ' -replace '\|', '\|')
            if ($m3m4Reason.Length -gt 220) { $m3m4Reason = $m3m4Reason.Substring(0, 217) + '...' }
            $m3m4Text = "FAIL — $m3m4Reason"
        }
        $lines += "| M3/M4 proxy smoke | $m3m4Text; summary: ``$($m3m4['summaryPath'])`` |"
    }
    if ($summary['error']) {
        $err = ([string]$summary['error'] -replace "`r?`n", ' ' -replace '\|', '\|')
        if ($err.Length -gt 300) { $err = $err.Substring(0, 297) + '...' }
        $lines += "| Error ($($summary['stage'])) | $err |"
    }
    $lines += "| Logs | ``$($summary['logsDir'])`` |"
    return (($lines -join "`n") + "`n")
}

$exitCode = 1
try {
    $summary['stage'] = 'dotnet-version'
    if (-not [string]::IsNullOrWhiteSpace($Dotnet)) {
        try {
            $versionOutput = (& $Dotnet --version 2>$null | Out-String).Trim()
            if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($versionOutput)) {
                $summary['dotnetVersion'] = ($versionOutput -split "`r?`n")[0].Trim()
            }
        }
        catch { $summary['dotnetVersion'] = 'unavailable' }
    }

    $summary['stage'] = 'inspect-publish'
    if (-not (Test-Path -LiteralPath $publishFull -PathType Container)) { throw "PublishDir not found: $publishFull" }
    $binary = Find-NativeBinary -Directory $publishFull -RuntimeId $Rid
    $binaryItem = Get-Item -LiteralPath $binary
    $binaryFormat = Get-BinaryFormat -BinaryPath $binary
    if ($Rid -like 'win-*' -and $binaryFormat -ne 'PE') { throw "RID $Rid binary is not a PE executable (format=$binaryFormat): $binary" }
    if ($Rid -like 'linux-*' -and $binaryFormat -ne 'ELF') { throw "RID $Rid binary is not an ELF executable (format=$binaryFormat): $binary" }
    $summary['nativeOutput'] = $true
    $summary['binary'] = $binaryItem.Name
    $summary['binaryFormat'] = $binaryFormat
    $summary['binaryBytes'] = [int64]$binaryItem.Length
    $summary['binarySha256'] = (Get-FileHash -LiteralPath $binary -Algorithm SHA256).Hash.ToLowerInvariant()
    $fileLines = @('path	size	sha256')
    foreach ($file in @(Get-ChildItem -LiteralPath $publishFull -Recurse -File | Sort-Object FullName)) {
        $rel = [System.IO.Path]::GetRelativePath($publishFull, $file.FullName)
        $fileLines += ('{0}	{1}	{2}' -f $rel, $file.Length, (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant())
    }
    Write-Utf8File -Path (Join-Path $outFull 'publish-files.txt') -Text (($fileLines -join "`n") + "`n")
    Write-Host "native binary: $binary ($($summary['binaryBytes']) bytes, $binaryFormat, sha256=$($summary['binarySha256']))"
    if (-not $IsWindows) {
        & chmod +x $binary
        if ($LASTEXITCODE -ne 0) { throw "chmod +x failed for $binary (exit $LASTEXITCODE)" }
    }

    $summary['stage'] = 'help'
    Invoke-HelpCheck -BinaryPath $binary
    Write-Host "PASS --help exit=0 stdout=$($summary['help']['stdoutBytes']) bytes"

    $summary['stage'] = 'smoke'
    Invoke-TunnelEchoStage -Label 'baseline' -Prefix '' -PayloadSize $PayloadBytes -PayloadTag 'm1-cli-aot' -Result $summary['smoke']
    Stop-Children

    if ($fecRequested) {
        $summary['stage'] = 'fec-smoke'
        Invoke-TunnelEchoStage -Label 'outer-fec' -Prefix 'fec' -PayloadSize $FecPayloadBytes -PayloadTag 'm2-cli-aot-fec' -Result $summary['fec'] -StageFecRepairs $FecRepairs -StageFecGeneration $FecGeneration
        Stop-Children
    }

    if ($proxySmokeRequested) {
        $summary['stage'] = 'm3m4-smoke'
        Invoke-ProxySmoke -BinaryPath $binary
        Stop-Children
    }

    $summary['stage'] = 'complete'
    $summary['status'] = 'PASS'
    $exitCode = 0
}
catch {
    $summary['status'] = 'FAIL'
    $summary['error'] = $_.Exception.Message
    Write-Host "FAIL: $($_.Exception.Message)"
}
finally {
    Stop-Children
    $summary['durationSeconds'] = [Math]::Round(((Get-Date).ToUniversalTime() - $startedUtc).TotalSeconds, 2)
    if ($summary['status'] -ne 'PASS') {
        Start-Sleep -Milliseconds 100
        foreach ($name in @('echo.out.log', 'echo.err.log', 'server.out.log', 'server.err.log', 'client.out.log', 'client.err.log', 'fec-echo.out.log', 'fec-echo.err.log', 'fec-server.out.log', 'fec-server.err.log', 'fec-client.out.log', 'fec-client.err.log', 'proxy-smoke.out.log', 'proxy-smoke.err.log', 'help.stdout.log', 'help.stderr.log')) {
            $path = Join-Path $logsDir $name
            $tail = Get-TailText -Path $path
            if ($tail.Length -gt 0) {
                Write-Host "--- $name (tail) ---"
                Write-Host $tail
            }
        }
    }
    try {
        $summaryMarkdown = Format-SummaryMarkdown
        Write-Utf8File -Path (Join-Path $outFull 'summary.json') -Text (($summary | ConvertTo-Json -Depth 12) + "`n")
        Write-Utf8File -Path (Join-Path $outFull 'summary.md') -Text $summaryMarkdown
    }
    catch {
        Write-Warning "could not write summary: $($_.Exception.Message)"
        $exitCode = 1
        if ($summary['status'] -eq 'PASS') { $summary['status'] = 'FAIL' }
    }
    $fecResult = if ($summary['fec']['requested']) { "fec=$($summary['fec']['passed'])" } else { 'fec=not-requested' }
    $m3m4Result = if ($summary['m3m4']['requested']) { "m3m4=$($summary['m3m4']['passed'])" } else { 'm3m4=not-requested' }
    Write-Host ("{0}: M1 CLI NativeAOT smoke rid={1} os={2} binary={3} help={4} echoed={5}/{6} bytes {7} m3m4={8} summary={9}" -f $summary['status'], $Rid, $summary['os'], $summary['binary'], $summary['help']['passed'], $summary['smoke']['echoedBytes'], $summary['smoke']['payloadBytes'], $fecResult, $m3m4Result, (Join-Path $outFull 'summary.md'))
}
exit $exitCode
