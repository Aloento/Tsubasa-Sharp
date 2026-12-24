[CmdletBinding()]
param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path,
    [string]$Password = $env:TSUBASA_TEST_PASSWORD,
    [int]$TimeoutSeconds = 10,
    [int]$FecRepairs = 1,
    [int]$FecGeneration = 4,
    [int]$UpstreamFecGeneration = 16,
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ([string]::IsNullOrWhiteSpace($Password)) { $Password = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N') }
$repo = (Resolve-Path -LiteralPath $RepoRoot).Path
$scriptDir = $PSScriptRoot
$artifacts = Join-Path $repo 'artifacts/m2-fec'
$cliDir = Join-Path $artifacts 'cli'
$upstreamDir = Join-Path $artifacts 'upstream'
$logs = Join-Path $artifacts 'logs'
$oracleDir = Join-Path $repo 'benchmarks/tmp/tsubasa-oracle'
New-Item -ItemType Directory -Force -Path $artifacts, $logs, $cliDir, $upstreamDir | Out-Null
$cliDll = Join-Path $cliDir 'TsubasaSharp.Cli.dll'
$upstreamClient = Join-Path $upstreamDir 'tsubasa-client.exe'
$upstreamServer = Join-Path $upstreamDir 'tsubasa-server.exe'
$pwshExe = (Get-Process -Id $PID).Path
$dotnet = if ($env:DOTNET_EXE) { $env:DOTNET_EXE } else { (Join-Path $env:USERPROFILE '.dotnet/dotnet.exe') }
if (-not (Test-Path -LiteralPath $dotnet)) {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($null -eq $cmd) { throw 'dotnet not found; set DOTNET_EXE' }
    $dotnet = $cmd.Source
}
$script:Tracked = [System.Collections.Generic.List[object]]::new()
$script:UsedPorts = [System.Collections.Generic.List[int]]::new()

function Get-FreeUdpPort {
    for ($attempt = 0; $attempt -lt 100; $attempt++) {
        $probe = [System.Net.Sockets.UdpClient]::new([System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, 0))
        try { $port = ([System.Net.IPEndPoint]$probe.Client.LocalEndPoint).Port } finally { $probe.Dispose() }
        if (-not $script:UsedPorts.Contains($port)) { $script:UsedPorts.Add($port); return $port }
    }
    throw 'could not allocate a distinct free UDP port'
}

function Start-Logged {
    param([string]$Name, [string]$FilePath, [string[]]$Arguments, [string]$WorkDir = $repo)
    $out = Join-Path $logs "$Name.out.log"
    $err = Join-Path $logs "$Name.err.log"
    Remove-Item -LiteralPath $out, $err -ErrorAction SilentlyContinue
    $proc = Start-Process -FilePath $FilePath -ArgumentList $Arguments -WorkingDirectory $WorkDir -PassThru -NoNewWindow -RedirectStandardOutput $out -RedirectStandardError $err
    $entry = [pscustomobject]@{ Name = $Name; Process = $proc; Out = $out; Err = $err }
    $script:Tracked.Add($entry)
    Start-Sleep -Milliseconds 80
    if ($proc.HasExited) {
        $tail = (Read-LogText $entry)
        throw "$Name exited immediately with code $($proc.ExitCode):`n$tail"
    }
    return $entry
}

function Read-LogText {
    param([pscustomobject]$Entry)
    $parts = @()
    foreach ($path in @($Entry.Out, $Entry.Err)) {
        if (-not (Test-Path -LiteralPath $path)) { continue }
        $stream = $null
        $reader = $null
        try {
            $stream = [System.IO.File]::Open($path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, ([System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete))
            $reader = [System.IO.StreamReader]::new($stream)
            $parts += $reader.ReadToEnd()
        } catch [System.IO.IOException] {
            $parts += "<log read skipped: $($_.Exception.Message)>"
        } finally {
            if ($null -ne $reader) { $reader.Dispose() } elseif ($null -ne $stream) { $stream.Dispose() }
        }
    }
    return ($parts -join "`n")
}

function Wait-ForLog {
    param([pscustomobject]$Entry, [string]$Pattern, [int]$TimeoutMs = 8000)
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    while ([DateTime]::UtcNow -lt $deadline) {
        $text = Read-LogText $Entry
        if ([regex]::IsMatch($text, $Pattern)) { return }
        if ($Entry.Process.HasExited) {
            Start-Sleep -Milliseconds 120
            $text = Read-LogText $Entry
            if ([regex]::IsMatch($text, $Pattern)) { return }
            throw "$($Entry.Name) exited with code $($Entry.Process.ExitCode) before matching /$Pattern/:`n$text"
        }
        Start-Sleep -Milliseconds 50
    }
    throw "$($Entry.Name) did not log /$Pattern/ within ${TimeoutMs}ms:`n$(Read-LogText $Entry)"
}

function Stop-Tracked {
    param([string]$NamePrefix)
    foreach ($entry in @($script:Tracked)) {
        if (-not $entry.Name.StartsWith($NamePrefix)) { continue }
        try {
            if (-not $entry.Process.HasExited) {
                Stop-Process -Id $entry.Process.Id -Force -ErrorAction Stop
                [void]$entry.Process.WaitForExit(3000)
            }
        } catch { Write-Host "cleanup note $($entry.Name): $($_.Exception.Message)" }
    }
}

function Invoke-EchoChecks {
    param([string]$Label, [int]$Port, [int[]]$Sizes = @(1, 64, 1100, 1300, 3000, 9000))
    $udp = [System.Net.Sockets.UdpClient]::new([System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, 0))
    $target = [System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, $Port)
    $udp.Client.ReceiveTimeout = 250
    try {
        foreach ($size in $Sizes) {
            $id = [Guid]::NewGuid().ToString('N').Substring(0, 10)
            $payload = [byte[]]::new($size)
            $prefix = [System.Text.Encoding]::UTF8.GetBytes("m2-fec|$Label|$size|$id|")
            $copy = [Math]::Min($prefix.Length, $size)
            if ($copy -gt 0) { [Array]::Copy($prefix, 0, $payload, 0, $copy) }
            for ($i = $copy; $i -lt $size; $i++) { $payload[$i] = [byte](($i * 31 + $size + 17) % 251) }
            $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
            $matched = $false
            $attempts = 0
            while ([DateTime]::UtcNow -lt $deadline -and -not $matched) {
                $attempts++
                [void]$udp.Send($payload, $payload.Length, $target)
                $receiveUntil = [DateTime]::UtcNow.AddMilliseconds(300)
                while ([DateTime]::UtcNow -lt $receiveUntil -and -not $matched) {
                    try {
                        $remote = [System.Net.IPEndPoint]::new([System.Net.IPAddress]::Any, 0)
                        $reply = $udp.Receive([ref]$remote)
                        if ($reply.Length -eq $payload.Length) {
                            $equal = $true
                            for ($i = 0; $i -lt $payload.Length; $i++) {
                                if ($reply[$i] -ne $payload[$i]) { $equal = $false; break }
                            }
                            if ($equal) { $matched = $true; break }
                        }
                    } catch [System.Net.Sockets.SocketException] {
                        $code = $_.Exception.SocketErrorCode
                        if ($code -eq [System.Net.Sockets.SocketError]::TimedOut) { break }
                        if ($code -eq [System.Net.Sockets.SocketError]::ConnectionReset) { continue }
                        throw
                    }
                }
            }
            if (-not $matched) { throw "echo timeout ($Label): size=$size id=$id after $attempts sends / $TimeoutSeconds s" }
            Write-Host "PASS $Label size=$size id=$id attempts=$attempts"
        }
    } finally {
        $udp.Dispose()
    }
}

$exitCode = 1
try {
    if (-not $SkipBuild) {
        Write-Host 'building TsubasaSharp.Cli (Release) -> artifacts/m2-fec/cli'
        & $dotnet build (Join-Path $repo 'src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj') -c Release -o $cliDir --nologo -v minimal
        if ($LASTEXITCODE -ne 0) { throw "TsubasaSharp.Cli build failed ($LASTEXITCODE)" }
        if (-not (Test-Path -LiteralPath $upstreamClient) -or -not (Test-Path -LiteralPath $upstreamServer)) {
            if (-not (Test-Path -LiteralPath (Join-Path $oracleDir 'go.mod'))) { throw 'upstream oracle copy missing; cannot build oracle binaries' }
            Write-Host 'building upstream Go oracle binaries -> artifacts/m1/upstream'
            Push-Location $oracleDir
            try {
                & go build -o $upstreamClient ./cmd/tsubasa-client
                if ($LASTEXITCODE -ne 0) { throw "go build tsubasa-client failed ($LASTEXITCODE)" }
                & go build -o $upstreamServer ./cmd/tsubasa-server
                if ($LASTEXITCODE -ne 0) { throw "go build tsubasa-server failed ($LASTEXITCODE)" }
            } finally { Pop-Location }
        }
    }
    if (-not (Test-Path -LiteralPath $cliDll)) { throw "missing $cliDll; run without -SkipBuild" }
    if (-not (Test-Path -LiteralPath $upstreamClient) -or -not (Test-Path -LiteralPath $upstreamServer)) { throw 'missing upstream oracle binaries; run without -SkipBuild' }

    $ourFec = "fec=gen=$FecGeneration,repairs=$FecRepairs"
    Write-Host '=== Scenario A: TsubasaSharp client (--fec) <-> upstream Go server (-fec) -> UDP echo ==='
    $echoA = Get-FreeUdpPort; $wireA = Get-FreeUdpPort; $clientA = Get-FreeUdpPort
    $echoProcA = Start-Logged -Name 'a-echo' -FilePath $pwshExe -Arguments @('-NoProfile', '-File', (Join-Path $scriptDir 'udp-echo.ps1'), '-Listen', "127.0.0.1:$echoA")
    Wait-ForLog $echoProcA 'echo-ready'
    $upServerProc = Start-Logged -Name 'a-upstream-server' -FilePath $upstreamServer -Arguments @('-listen', "127.0.0.1:$wireA", '-upstream', "127.0.0.1:$echoA", '-window', 'none', '-password', $Password, '-fec', '-fec-gen', "$UpstreamFecGeneration", '-fec-min', '1', '-harq=false', '-v')
    Wait-ForLog $upServerProc 'tsubasa-server.*window' 10000
    Wait-ForLog $upServerProc 'fec=true' 8000
    $ourClientProc = Start-Logged -Name 'a-our-client' -FilePath $dotnet -Arguments @($cliDll, 'client', '--listen', "127.0.0.1:$clientA", '--server', "127.0.0.1:$wireA", '--password', $Password, '--fec-repairs', "$FecRepairs", '--fec-gen', "$FecGeneration")
    Wait-ForLog $ourClientProc 'ready listen=' 15000
    Wait-ForLog $ourClientProc $ourFec 5000
    Write-Host "ready: echo=$echoA upstream-server=$wireA our-client=$clientA our-$ourFec upstream-fec-gen=$UpstreamFecGeneration"
    Invoke-EchoChecks -Label 'A-ourclient-upstreamserver-fec' -Port $clientA
    Wait-ForLog $ourClientProc 'established' 5000
    Write-Host 'PASS Scenario A FEC-enabled handshake and all echo sizes'
    Stop-Tracked -NamePrefix 'a-'

    Write-Host '=== Scenario B: upstream Go client (-fec) <-> TsubasaSharp server (--fec) -> UDP echo ==='
    $echoB = Get-FreeUdpPort; $wireB = Get-FreeUdpPort; $upClientB = Get-FreeUdpPort
    $echoProcB = Start-Logged -Name 'b-echo' -FilePath $pwshExe -Arguments @('-NoProfile', '-File', (Join-Path $scriptDir 'udp-echo.ps1'), '-Listen', "127.0.0.1:$echoB")
    Wait-ForLog $echoProcB 'echo-ready'
    $ourServerProc = Start-Logged -Name 'b-our-server' -FilePath $dotnet -Arguments @($cliDll, 'server', '--listen', "127.0.0.1:$wireB", '--upstream', "127.0.0.1:$echoB", '--password', $Password, '--fec-repairs', "$FecRepairs", '--fec-gen', "$FecGeneration")
    Wait-ForLog $ourServerProc 'ready listen=' 15000
    Wait-ForLog $ourServerProc $ourFec 5000
    $upClientProc = Start-Logged -Name 'b-upstream-client' -FilePath $upstreamClient -Arguments @('-listen', "127.0.0.1:$upClientB", '-server', "127.0.0.1:$wireB", '-window', 'none', '-calibrate=false', '-pmtu=false', '-fec=true', '-fec-gen', "$UpstreamFecGeneration", '-fec-min', '1', '-harq=false', '-reorder=false', '-keepalive', '0', '-paths', '1', '-obfs=false', '-password', $Password, '-v')
    Wait-ForLog $upClientProc 'tsubasa-client: .*->' 8000
    Wait-ForLog $upClientProc 'fec=true' 8000
    Write-Host "ready: echo=$echoB our-server=$wireB upstream-client=$upClientB our-$ourFec upstream-fec-gen=$UpstreamFecGeneration"
    Invoke-EchoChecks -Label 'B-upstreamclient-ourserver-fec' -Port $upClientB
    Wait-ForLog $ourServerProc 'established' 5000
    Write-Host 'PASS Scenario B FEC-enabled handshake and all echo sizes'
    $exitCode = 0
} catch {
    Write-Host "INTEROP-FAIL: $($_.Exception.Message)"
    $exitCode = 1
} finally {
    Stop-Tracked -NamePrefix ''
    if ($exitCode -ne 0) {
        foreach ($entry in $script:Tracked) {
            Write-Host "--- log tail: $($entry.Name) ---"
            $text = Read-LogText $entry
            if ($text.Length -gt 4000) { $text = $text.Substring($text.Length - 4000) }
            Write-Host $text
        }
    }
    Write-Host "raw logs: $logs"
}
exit $exitCode
