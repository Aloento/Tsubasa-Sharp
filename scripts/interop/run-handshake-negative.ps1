[CmdletBinding()]
param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path,
    [string]$Password = $env:TSUBASA_TEST_PASSWORD,
    [string]$WrongPassword = $env:TSUBASA_TEST_WRONG_PASSWORD,
    [int]$TimeoutSeconds = 10,
    [string]$LogDirectory = '',
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ([string]::IsNullOrWhiteSpace($Password)) { $Password = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N') }
if ([string]::IsNullOrWhiteSpace($WrongPassword)) { $WrongPassword = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N') }
if ($WrongPassword -eq $Password) { throw '-WrongPassword must differ from -Password' }
$repo = (Resolve-Path -LiteralPath $RepoRoot).Path
$scriptDir = $PSScriptRoot
$artifacts = Join-Path $repo 'artifacts/handshake'
$cliDir = Join-Path $artifacts 'cli'
$upstreamDir = Join-Path $artifacts 'upstream'
$oracleDir = Join-Path $repo 'benchmarks/tmp/tsubasa-oracle'
if ([string]::IsNullOrWhiteSpace($LogDirectory)) { $LogDirectory = Join-Path $repo 'artifacts/evidence' }
elseif (-not [System.IO.Path]::IsPathRooted($LogDirectory)) { $LogDirectory = Join-Path $repo $LogDirectory }
New-Item -ItemType Directory -Force -Path $artifacts, $cliDir, $upstreamDir, $LogDirectory | Out-Null
$script:LogDirectory = (Resolve-Path -LiteralPath $LogDirectory).Path
$script:CliDll = Join-Path $cliDir 'TsubasaSharp.Cli.dll'
$script:UpstreamClient = Join-Path $upstreamDir 'tsubasa-client.exe'
$script:UpstreamServer = Join-Path $upstreamDir 'tsubasa-server.exe'
$script:PwshExe = (Get-Process -Id $PID).Path
$script:DotnetExe = if ($env:DOTNET_EXE) { $env:DOTNET_EXE } else { (Join-Path $env:USERPROFILE '.dotnet/dotnet.exe') }
if (-not (Test-Path -LiteralPath $script:DotnetExe)) {
    $dotnetCommand = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($null -eq $dotnetCommand) { throw 'dotnet not found; set DOTNET_EXE' }
    $script:DotnetExe = $dotnetCommand.Source
}
$script:Tracked = [System.Collections.Generic.List[object]]::new()
$script:UsedPorts = [System.Collections.Generic.List[int]]::new()
$script:Checks = [System.Collections.Generic.List[object]]::new()
$script:CleanupFailures = 0

function Get-FreeUdpPort {
    for ($attempt = 0; $attempt -lt 200; $attempt++) {
        $probe = [System.Net.Sockets.UdpClient]::new([System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, 0))
        try { $port = ([System.Net.IPEndPoint]$probe.Client.LocalEndPoint).Port } finally { $probe.Dispose() }
        if (-not $script:UsedPorts.Contains($port)) { $script:UsedPorts.Add($port); return $port }
    }
    throw 'could not allocate a distinct free UDP port'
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
    return ($parts -join [Environment]::NewLine)
}

function Start-Logged {
    param([string]$Name, [string]$FilePath, [string[]]$Arguments, [string]$WorkDir = $repo)
    $out = Join-Path $script:LogDirectory "handshake-negative-$Name.out.log"
    $err = Join-Path $script:LogDirectory "handshake-negative-$Name.err.log"
    Remove-Item -LiteralPath $out, $err -ErrorAction SilentlyContinue
    $proc = Start-Process -FilePath $FilePath -ArgumentList $Arguments -WorkingDirectory $WorkDir -PassThru -NoNewWindow -RedirectStandardOutput $out -RedirectStandardError $err
    $entry = [pscustomobject]@{ Name = $Name; Process = $proc; Out = $out; Err = $err }
    $script:Tracked.Add($entry)
    Start-Sleep -Milliseconds 80
    if ($proc.HasExited) {
        throw "$Name exited immediately with code $($proc.ExitCode): " + (Read-LogText $entry)
    }
    return $entry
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
            throw "$($Entry.Name) exited with code $($Entry.Process.ExitCode) before matching /$Pattern/: " + (Read-LogText $Entry)
        }
        Start-Sleep -Milliseconds 40
    }
    throw "$($Entry.Name) did not log /$Pattern/ within $($TimeoutMs)ms: " + (Read-LogText $Entry)
}

function Get-LogMatchCount {
    param([pscustomobject]$Entry, [string]$Pattern)
    $text = Read-LogText $Entry
    return [regex]::Matches($text, $Pattern, [System.Text.RegularExpressions.RegexOptions]::Multiline).Count
}

function Wait-ForLogCount {
    param([pscustomobject]$Entry, [string]$Pattern, [int]$Expected, [int]$TimeoutMs = 4000)
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ((Get-LogMatchCount $Entry $Pattern) -ge $Expected) { return }
        if ($Entry.Process.HasExited) {
            Start-Sleep -Milliseconds 100
            if ((Get-LogMatchCount $Entry $Pattern) -ge $Expected) { return }
            throw "$($Entry.Name) exited before log count $Expected for /$Pattern/: " + (Read-LogText $Entry)
        }
        Start-Sleep -Milliseconds 30
    }
    throw "$($Entry.Name) did not reach log count $Expected for /$Pattern/ within $($TimeoutMs)ms: " + (Read-LogText $Entry)
}

function Stop-Tracked {
    param([string]$NamePrefix = '')
    foreach ($entry in @($script:Tracked)) {
        if ($NamePrefix -and -not $entry.Name.StartsWith($NamePrefix)) { continue }
        try {
            if (-not $entry.Process.HasExited) {
                Stop-Process -Id $entry.Process.Id -Force -ErrorAction Stop
                [void]$entry.Process.WaitForExit(3000)
            }
            if (-not $entry.Process.HasExited) { throw "process $($entry.Process.Id) is still running" }
        } catch {
            $script:CleanupFailures++
            Write-Host "CLEANUP NOTE $($entry.Name): $($_.Exception.Message)"
        }
    }
}

function Assert-True {
    param([string]$Name, [bool]$Condition, [string]$Detail = '')
    if (-not $Condition) { throw "ASSERT FAILED [$Name] $Detail" }
    $script:Checks.Add([pscustomobject]@{ Name = $Name; Detail = $Detail })
    Write-Host "ASSERT PASS $Name $Detail"
}

function Start-Cli {
    param([string]$Name, [string[]]$CliArgs)
    $argsList = @($script:CliDll) + $CliArgs
    return Start-Logged -Name $Name -FilePath $script:DotnetExe -Arguments $argsList
}

function Start-Proxy {
    param([string]$Name, [int]$ListenPort, [int]$UpstreamPort, [int]$ControlPort, [switch]$DropFirstInit, [switch]$DropFirstResponse)
    $argsList = @('-NoProfile', '-File', (Join-Path $scriptDir 'handshake-fault-proxy.ps1'), '-Listen', "127.0.0.1:$ListenPort", '-Upstream', "127.0.0.1:$UpstreamPort", '-Control', "127.0.0.1:$ControlPort")
    if ($DropFirstInit) { $argsList += '-DropFirstInit' }
    if ($DropFirstResponse) { $argsList += '-DropFirstResponse' }
    $entry = Start-Logged -Name $Name -FilePath $script:PwshExe -Arguments $argsList
    Wait-ForLog -Entry $entry -Pattern 'proxy-ready' -TimeoutMs 12000
    return $entry
}

function Send-ProxyControl {
    param([int]$ControlPort, [string]$Command)
    $udp = [System.Net.Sockets.UdpClient]::new([System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, 0))
    try {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($Command)
        [void]$udp.Send($bytes, $bytes.Length, [System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, $ControlPort))
    } finally {
        $udp.Dispose()
    }
}

function Get-ProxyStats {
    param([pscustomobject]$Entry, [int]$ControlPort)
    $token = [Guid]::NewGuid().ToString('N')
    Send-ProxyControl -ControlPort $ControlPort -Command "state $token"
    Wait-ForLog -Entry $Entry -Pattern "STATS token=$token " -TimeoutMs 3000
    $line = ((Read-LogText $Entry) -split [Environment]::NewLine | Where-Object { $_.TrimStart().StartsWith("STATS token=$token ") } | Select-Object -Last 1)
    if ($null -eq $line) { throw 'proxy STATS line missing after state command' }
    $stats = @{}
    foreach ($field in ($line.Trim() -split ' ' | Select-Object -Skip 1)) {
        if ($field -match '^([^=]+)=(.*)$') { $stats[$Matches[1]] = $Matches[2] }
    }
    return $stats
}

function New-EchoProbe {
    return [System.Net.Sockets.UdpClient]::new([System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, 0))
}

function Test-BytesEqual {
    param([byte[]]$Left, [byte[]]$Right)
    if ($Left.Length -ne $Right.Length) { return $false }
    for ($i = 0; $i -lt $Left.Length; $i++) { if ($Left[$i] -ne $Right[$i]) { return $false } }
    return $true
}

function Receive-ProbeOrNone {
    param([System.Net.Sockets.UdpClient]$Probe, [int]$TimeoutMs = 600)
    $Probe.Client.ReceiveTimeout = $TimeoutMs
    try {
        $remote = [System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, 0)
        $reply = $Probe.Receive([ref]$remote)
        return [pscustomobject]@{ Received = $true; Data = $reply }
    } catch [System.Net.Sockets.SocketException] {
        $code = $_.Exception.SocketErrorCode
        if ($code -eq [System.Net.Sockets.SocketError]::TimedOut -or $code -eq [System.Net.Sockets.SocketError]::ConnectionReset) {
            return [pscustomobject]@{ Received = $false; Data = $null }
        }
        throw
    }
}

function Send-AndWaitEcho {
    param([System.Net.Sockets.UdpClient]$Probe, [int]$Port, [string]$Payload, [int]$TimeoutMs = 10000)
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($Payload)
    $target = [System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, $Port)
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    [void]$Probe.Send($bytes, $bytes.Length, $target)
    $Probe.Client.ReceiveTimeout = 150
    while ($watch.ElapsedMilliseconds -lt $TimeoutMs) {
        try {
            $remote = [System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, 0)
            $reply = $Probe.Receive([ref]$remote)
            if (Test-BytesEqual $reply $bytes) { return $watch.ElapsedMilliseconds }
            throw "unexpected reply while waiting for '$Payload': $($reply.Length) bytes"
        } catch [System.Net.Sockets.SocketException] {
            $code = $_.Exception.SocketErrorCode
            if ($code -eq [System.Net.Sockets.SocketError]::TimedOut -or $code -eq [System.Net.Sockets.SocketError]::ConnectionReset) { continue }
            throw
        }
    }
    throw "no matching echo for '$Payload' within $($TimeoutMs)ms"
}

function Invoke-LossClientScenario {
    $prefix = 'loss-client'
    $echoPort = Get-FreeUdpPort; $upstreamPort = Get-FreeUdpPort; $proxyPort = Get-FreeUdpPort; $controlPort = Get-FreeUdpPort; $appPort = Get-FreeUdpPort
    try {
        $echo = Start-Logged -Name "$prefix-echo" -FilePath $script:PwshExe -Arguments @('-NoProfile', '-File', (Join-Path $scriptDir 'udp-echo.ps1'), '-Listen', "127.0.0.1:$echoPort")
        Wait-ForLog $echo 'echo-ready'
        $upServer = Start-Logged -Name "$prefix-upstream-server" -FilePath $script:UpstreamServer -Arguments @('-listen', "127.0.0.1:$upstreamPort", '-upstream', "127.0.0.1:$echoPort", '-window', 'none', '-password', $Password, '-v')
        Wait-ForLog $upServer 'tsubasa-server.*window'
        $proxy = Start-Proxy -Name "$prefix-proxy" -ListenPort $proxyPort -UpstreamPort $upstreamPort -ControlPort $controlPort -DropFirstInit -DropFirstResponse
        $client = Start-Cli -Name "$prefix-client" -CliArgs @('client', '--basic', '--listen', "127.0.0.1:$appPort", '--server', "127.0.0.1:$proxyPort", '--password', $Password)
        Wait-ForLog $client 'ready listen='
        $probe = New-EchoProbe
        try {
            $payload1 = "handshake-negative|loss-client|first|$([Guid]::NewGuid().ToString('N'))"
            $ms1 = Send-AndWaitEcho -Probe $probe -Port $appPort -Payload $payload1 -TimeoutMs 10000
            Write-Host "ECHO $prefix first_ms=$ms1"
            Wait-ForLog $client 'established'
            Wait-ForLog $client 'handshake attempt 1 .*no usable response within 250 ms; retrying with a fresh init'
            $stats = Get-ProxyStats -Entry $proxy -ControlPort $controlPort
            $initDropped = [int]$stats['initDropped']; $responseDropped = [int]$stats['responseDropped']
            $forwardedInits = [int]$stats['forwardedInits']; $distinctInits = [int]$stats['distinctForwardedInits']
            $clientPackets = [int]$stats['clientPackets']; $serverPackets = [int]$stats['serverPackets']
            $clientDataLen = [int]$stats['clientDataLen']; $serverDataLen = [int]$stats['serverDataLen']
            $retryLines = Get-LogMatchCount $client 'handshake attempt \d+ .*no usable response'
            $establishedLines = Get-LogMatchCount $client 'client: established '
            Assert-True "$prefix.proxy-drop-init" ($initDropped -eq 1) "initDropped=$initDropped"
            Assert-True "$prefix.proxy-drop-response" ($responseDropped -eq 1) "responseDropped=$responseDropped"
            Assert-True "$prefix.proxy-fresh-retry-init" ($forwardedInits -ge 2 -and $distinctInits -ge 2) "forwardedInits=$forwardedInits distinctForwardedInits=$distinctInits"
            Assert-True "$prefix.client-retry-log" ($retryLines -ge 2) "retryLines=$retryLines"
            Assert-True "$prefix.client-established-log" ($establishedLines -eq 1) "establishedLines=$establishedLines"
            $payload1Wire = 28 + [System.Text.Encoding]::UTF8.GetByteCount($payload1)
            Assert-True "$prefix.proxy-captured-echo-data" ($clientDataLen -ge $payload1Wire -and $serverDataLen -ge $payload1Wire) "clientDataLen=$clientDataLen serverDataLen=$serverDataLen minEchoWire=$payload1Wire"
            Assert-True "$prefix.echo-at-upstream" ((Get-LogMatchCount $echo 'echo \d+ bytes to ') -eq 1) "echoLines=$(Get-LogMatchCount $echo 'echo \d+ bytes to ')"

            Send-ProxyControl -ControlPort $controlPort -Command 'replay-server'
            Wait-ForLog $proxy 'replay-server bytes='
            $stats = Get-ProxyStats -Entry $proxy -ControlPort $controlPort
            $replayServer = [int]$stats['replayServer']
            Assert-True "$prefix.replay-server-issued" ($replayServer -eq 1) "replayServer=$replayServer"
            $stray = Receive-ProbeOrNone -Probe $probe -TimeoutMs 700
            $replayDetail = if ($stray.Received) { "received=$($stray.Data.Length) bytes after replay" } else { 'no app datagram for 700 ms after replay' }
            Assert-True "$prefix.client-rejects-replayed-data" (-not $stray.Received) $replayDetail
            Assert-True "$prefix.client-alive-after-replay" (-not $client.Process.HasExited)
            $clientText = Read-LogText $client
            Assert-True "$prefix.client-no-error-log" (-not [regex]::IsMatch($clientText, 'error:')) 'no error: line in client log'
            Assert-True "$prefix.client-still-one-session" ((Get-LogMatchCount $client 'client: established ') -eq 1) "establishedLines=$(Get-LogMatchCount $client 'client: established ')"

            $payload2 = "handshake-negative|loss-client|after-replay|$([Guid]::NewGuid().ToString('N'))"
            $ms2 = Send-AndWaitEcho -Probe $probe -Port $appPort -Payload $payload2 -TimeoutMs 5000
            Write-Host "ECHO $prefix after_replay_ms=$ms2"
            Wait-ForLogCount $echo 'echo \d+ bytes to ' 2 3000
            $stats = Get-ProxyStats -Entry $proxy -ControlPort $controlPort
            $clientPackets = [int]$stats['clientPackets']; $serverPackets = [int]$stats['serverPackets']
            $replayClient = [int]$stats['replayClient']; $replayServer = [int]$stats['replayServer']
            Assert-True "$prefix.client-session-survives-replay" ($clientPackets -ge 2 -and $replayClient -eq 0 -and $replayServer -eq 1) "clientPackets=$clientPackets serverPackets=$serverPackets replayClient=$replayClient replayServer=$replayServer"
        } finally {
            $probe.Dispose()
        }
        Write-Host "PASS scenario=$prefix"
    } finally {
        Stop-Tracked -NamePrefix "$prefix-"
    }
}

function Invoke-LossServerScenario {
    $prefix = 'loss-server'
    $echoPort = Get-FreeUdpPort; $serverPort = Get-FreeUdpPort; $proxyPort = Get-FreeUdpPort; $controlPort = Get-FreeUdpPort; $appPort = Get-FreeUdpPort
    try {
        $echo = Start-Logged -Name "$prefix-echo" -FilePath $script:PwshExe -Arguments @('-NoProfile', '-File', (Join-Path $scriptDir 'udp-echo.ps1'), '-Listen', "127.0.0.1:$echoPort")
        Wait-ForLog $echo 'echo-ready'
        $server = Start-Cli -Name "$prefix-server" -CliArgs @('server', '--basic', '--listen', "127.0.0.1:$serverPort", '--upstream', "127.0.0.1:$echoPort", '--password', $Password)
        Wait-ForLog $server 'ready listen='
        $proxy = Start-Proxy -Name "$prefix-proxy" -ListenPort $proxyPort -UpstreamPort $serverPort -ControlPort $controlPort -DropFirstInit -DropFirstResponse
        $upClient = Start-Logged -Name "$prefix-upstream-client" -FilePath $script:UpstreamClient -Arguments @('-listen', "127.0.0.1:$appPort", '-server', "127.0.0.1:$proxyPort", '-window', 'none', '-calibrate=false', '-pmtu=false', '-fec=false', '-reorder=false', '-keepalive', '0', '-paths', '1', '-obfs=false', '-password', $Password, '-v')
        Wait-ForLog $upClient 'tsubasa-client: .*->'
        Wait-ForLog $upClient 'tunnel up, session' 10000
        Wait-ForLog $server 'session [0-9a-fA-F]{8} established peer='
        $stats = Get-ProxyStats -Entry $proxy -ControlPort $controlPort
        $initDropped = [int]$stats['initDropped']; $responseDropped = [int]$stats['responseDropped']
        $forwardedInits = [int]$stats['forwardedInits']; $distinctInits = [int]$stats['distinctForwardedInits']
        $serverEstablished = Get-LogMatchCount $server 'session [0-9a-fA-F]{8} established peer='
        $upClientEstablished = Get-LogMatchCount $upClient 'tunnel up, session'
        $serverSessionsBeforeReplay = $serverEstablished
        Assert-True "$prefix.proxy-drop-init" ($initDropped -eq 1) "initDropped=$initDropped"
        Assert-True "$prefix.proxy-drop-response" ($responseDropped -eq 1) "responseDropped=$responseDropped"
        Assert-True "$prefix.proxy-fresh-retry-init" ($forwardedInits -ge 2 -and $distinctInits -ge 2) "forwardedInits=$forwardedInits distinctForwardedInits=$distinctInits"
        Assert-True "$prefix.server-established-attempt-and-recovery" ($serverEstablished -ge 2) "serverEstablishedLines=$serverEstablished (orphan from dropped response + recovered session)"
        Assert-True "$prefix.upstream-client-established-log" ($upClientEstablished -eq 1) "upClientEstablishedLines=$upClientEstablished"
        $probe = New-EchoProbe
        try {
            $echoBefore = Get-LogMatchCount $echo 'echo \d+ bytes to '
            Assert-True "$prefix.echo-count-before" ($echoBefore -eq 0) "echoLines=$echoBefore"
            $payload1 = "handshake-negative|loss-server|first|$([Guid]::NewGuid().ToString('N'))"
            $ms1 = Send-AndWaitEcho -Probe $probe -Port $appPort -Payload $payload1 -TimeoutMs 10000
            Write-Host "ECHO $prefix first_ms=$ms1"
            Wait-ForLogCount $echo 'echo \d+ bytes to ' 1 3000
            $stats = Get-ProxyStats -Entry $proxy -ControlPort $controlPort
            $clientDataLen = [int]$stats['clientDataLen']; $serverDataLen = [int]$stats['serverDataLen']
            Assert-True "$prefix.proxy-captured-data" ($clientDataLen -ge 28 -and $serverDataLen -ge 28) "clientDataLen=$clientDataLen serverDataLen=$serverDataLen"
            Assert-True "$prefix.echo-count-after-first" ((Get-LogMatchCount $echo 'echo \d+ bytes to ') -eq 1) "echoLines=$(Get-LogMatchCount $echo 'echo \d+ bytes to ')"

            # The upstream Go client emits startup control DATA after install. Arm capture
            # now and send a second echo so the replayed packet is that echo's request.
            Send-ProxyControl -ControlPort $controlPort -Command 'capture-next-client'
            Wait-ForLog $proxy 'capture-next-client armed'
            $payload2 = "handshake-negative|loss-server|armed|$([Guid]::NewGuid().ToString('N'))"
            $ms2 = Send-AndWaitEcho -Probe $probe -Port $appPort -Payload $payload2 -TimeoutMs 5000
            Write-Host "ECHO $prefix armed_ms=$ms2"
            Wait-ForLogCount $echo 'echo \d+ bytes to ' 2 3000
            $stats = Get-ProxyStats -Entry $proxy -ControlPort $controlPort
            $clientDataLen = [int]$stats['clientDataLen']; $serverDataLen = [int]$stats['serverDataLen']
            $payload2Wire = 28 + [System.Text.Encoding]::UTF8.GetByteCount($payload2)
            Assert-True "$prefix.armed-capture-is-echo-request" ($clientDataLen -ge $payload2Wire) "clientDataLen=$clientDataLen minEchoWire=$payload2Wire"
            Assert-True "$prefix.echo-count-before-replay" ((Get-LogMatchCount $echo 'echo \d+ bytes to ') -eq 2) "echoLines=$(Get-LogMatchCount $echo 'echo \d+ bytes to ')"

            Send-ProxyControl -ControlPort $controlPort -Command 'replay-client'
            Wait-ForLog $proxy 'replay-client bytes='
            $stats = Get-ProxyStats -Entry $proxy -ControlPort $controlPort
            $replayClient = [int]$stats['replayClient']
            Assert-True "$prefix.replay-client-issued" ($replayClient -eq 1) "replayClient=$replayClient"
            $stray = Receive-ProbeOrNone -Probe $probe -TimeoutMs 700
            $echoAfterReplay = Get-LogMatchCount $echo 'echo \d+ bytes to '
            $replayDetail = "stray=$($stray.Received) echoLines=$echoAfterReplay (expected 2 unchanged after replaying echo request)"
            Assert-True "$prefix.server-rejects-replayed-data" (-not $stray.Received -and $echoAfterReplay -eq 2) $replayDetail
            Assert-True "$prefix.server-alive-after-replay" (-not $server.Process.HasExited)
            $serverText = Read-LogText $server
            Assert-True "$prefix.server-no-error-log" (-not [regex]::IsMatch($serverText, 'error:')) 'no error: line in server log'
            $serverSessionsAfterReplay = Get-LogMatchCount $server 'session [0-9a-fA-F]{8} established peer='
            Assert-True "$prefix.server-no-new-session-after-replay" ($serverSessionsAfterReplay -eq $serverSessionsBeforeReplay) "serverEstablishedLinesBefore=$serverSessionsBeforeReplay after=$serverSessionsAfterReplay"

            $payload3 = "handshake-negative|loss-server|after-replay|$([Guid]::NewGuid().ToString('N'))"
            $ms3 = Send-AndWaitEcho -Probe $probe -Port $appPort -Payload $payload3 -TimeoutMs 5000
            Write-Host "ECHO $prefix after_replay_ms=$ms3"
            Wait-ForLogCount $echo 'echo \d+ bytes to ' 3 3000
            $stats = Get-ProxyStats -Entry $proxy -ControlPort $controlPort
            $clientPackets = [int]$stats['clientPackets']; $serverPackets = [int]$stats['serverPackets']
            $replayClient = [int]$stats['replayClient']; $replayServer = [int]$stats['replayServer']
            Assert-True "$prefix.server-session-survives-replay" ($clientPackets -ge 3 -and $serverPackets -ge 3 -and $replayServer -eq 0 -and $replayClient -eq 1) "clientPackets=$clientPackets serverPackets=$serverPackets replayClient=$replayClient replayServer=$replayServer"
        } finally {
            $probe.Dispose()
        }
        Write-Host "PASS scenario=$prefix"
    } finally {
        Stop-Tracked -NamePrefix "$prefix-"
    }
}

function Invoke-WrongPasswordClientScenario {
    $prefix = 'wrong-password-client'
    $echoPort = Get-FreeUdpPort; $upstreamPort = Get-FreeUdpPort; $appPort = Get-FreeUdpPort
    try {
        $echo = Start-Logged -Name "$prefix-echo" -FilePath $script:PwshExe -Arguments @('-NoProfile', '-File', (Join-Path $scriptDir 'udp-echo.ps1'), '-Listen', "127.0.0.1:$echoPort")
        Wait-ForLog $echo 'echo-ready'
        $upServer = Start-Logged -Name "$prefix-upstream-server" -FilePath $script:UpstreamServer -Arguments @('-listen', "127.0.0.1:$upstreamPort", '-upstream', "127.0.0.1:$echoPort", '-window', 'none', '-password', $Password, '-v')
        Wait-ForLog $upServer 'tsubasa-server.*window'
        $client = Start-Cli -Name "$prefix-client" -CliArgs @('client', '--basic', '--listen', "127.0.0.1:$appPort", '--server', "127.0.0.1:$upstreamPort", '--password', $WrongPassword)
        Wait-ForLog $client 'ready listen='
        $probe = New-EchoProbe
        try {
            $payload = "handshake-negative|wrong-password-client|$([Guid]::NewGuid().ToString('N'))"
            $bytes = [System.Text.Encoding]::UTF8.GetBytes($payload)
            [void]$probe.Send($bytes, $bytes.Length, [System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, $appPort))
            Wait-ForLog $client 'handshake attempt 2 .*no usable response within 500 ms; retrying with a fresh init' 5000
            $stray = Receive-ProbeOrNone -Probe $probe -TimeoutMs 200
            $text = Read-LogText $client
            $echoLines = Get-LogMatchCount $echo 'echo \d+ bytes to '
            Assert-True "$prefix.client-retry-log" ([regex]::IsMatch($text, 'handshake attempt 2 .*no usable response within 500 ms; retrying with a fresh init')) 'attempt 2 retry logged'
            Assert-True "$prefix.no-established-session" (-not [regex]::IsMatch($text, 'established')) 'no established line in client log'
            Assert-True "$prefix.no-app-echo" (-not $stray.Received -and $echoLines -eq 0) "stray=$($stray.Received) echoLines=$echoLines"
            Assert-True "$prefix.client-no-error-log" (-not [regex]::IsMatch($text, 'error:')) 'no error: line in client log'
            Assert-True "$prefix.client-alive" (-not $client.Process.HasExited)
            Assert-True "$prefix.upstream-no-session" ((Get-LogMatchCount $upServer 'session \d+ up for ') -eq 0) "upstreamSessionLines=$(Get-LogMatchCount $upServer 'session \d+ up for ')"
        } finally {
            $probe.Dispose()
        }
        Write-Host "PASS scenario=$prefix"
    } finally {
        Stop-Tracked -NamePrefix "$prefix-"
    }
}

function Invoke-WrongPasswordServerScenario {
    $prefix = 'wrong-password-server'
    $echoPort = Get-FreeUdpPort; $serverPort = Get-FreeUdpPort; $appPort = Get-FreeUdpPort
    try {
        $echo = Start-Logged -Name "$prefix-echo" -FilePath $script:PwshExe -Arguments @('-NoProfile', '-File', (Join-Path $scriptDir 'udp-echo.ps1'), '-Listen', "127.0.0.1:$echoPort")
        Wait-ForLog $echo 'echo-ready'
        $server = Start-Cli -Name "$prefix-server" -CliArgs @('server', '--basic', '--listen', "127.0.0.1:$serverPort", '--upstream', "127.0.0.1:$echoPort", '--password', $WrongPassword)
        Wait-ForLog $server 'ready listen='
        $upClient = Start-Logged -Name "$prefix-upstream-client" -FilePath $script:UpstreamClient -Arguments @('-listen', "127.0.0.1:$appPort", '-server', "127.0.0.1:$serverPort", '-window', 'none', '-calibrate=false', '-pmtu=false', '-fec=false', '-reorder=false', '-keepalive', '0', '-paths', '1', '-obfs=false', '-password', $Password, '-v')
        Wait-ForLog $upClient 'tsubasa-client: .*->'
        $probe = New-EchoProbe
        try {
            $payload = "handshake-negative|wrong-password-server|$([Guid]::NewGuid().ToString('N'))"
            $bytes = [System.Text.Encoding]::UTF8.GetBytes($payload)
            [void]$probe.Send($bytes, $bytes.Length, [System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, $appPort))
            Start-Sleep -Milliseconds 1600
            $stray = Receive-ProbeOrNone -Probe $probe -TimeoutMs 200
            $serverText = Read-LogText $server
            $clientText = Read-LogText $upClient
            $echoLines = Get-LogMatchCount $echo 'echo \d+ bytes to '
            Assert-True "$prefix.server-ready" ([regex]::IsMatch($serverText, 'ready listen=')) 'server readiness logged'
            Assert-True "$prefix.no-server-session" (-not [regex]::IsMatch($serverText, 'session [0-9a-fA-F]{8} established')) 'no session established line in server log'
            Assert-True "$prefix.no-upstream-tunnel" (-not [regex]::IsMatch($clientText, 'tunnel up, session')) 'no tunnel up line in upstream client log'
            Assert-True "$prefix.no-app-echo" (-not $stray.Received -and $echoLines -eq 0) "stray=$($stray.Received) echoLines=$echoLines"
            Assert-True "$prefix.server-no-error-log" (-not [regex]::IsMatch($serverText, 'error:')) 'no error: line in server log'
            Assert-True "$prefix.processes-alive" (-not $server.Process.HasExited -and -not $upClient.Process.HasExited) 'server and upstream client still running'
        } finally {
            $probe.Dispose()
        }
        Write-Host "PASS scenario=$prefix"
    } finally {
        Stop-Tracked -NamePrefix "$prefix-"
    }
}

$clock = [System.Diagnostics.Stopwatch]::StartNew()
$exitCode = 1
try {
    if (-not $SkipBuild) {
        Write-Host 'building TsubasaSharp.Cli (Release) -> artifacts/handshake/cli'
        & $script:DotnetExe build (Join-Path $repo 'src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj') -c Release -o $cliDir --nologo -v minimal
        if ($LASTEXITCODE -ne 0) { throw "TsubasaSharp.Cli build failed ($LASTEXITCODE)" }
        if (-not (Test-Path -LiteralPath $script:UpstreamClient) -or -not (Test-Path -LiteralPath $script:UpstreamServer)) {
            if (-not (Test-Path -LiteralPath (Join-Path $oracleDir 'go.mod'))) { throw 'upstream oracle copy missing; cannot build oracle binaries' }
            Write-Host 'building upstream Go oracle binaries -> artifacts/handshake/upstream'
            Push-Location $oracleDir
            try {
                & go build -o $script:UpstreamClient ./cmd/tsubasa-client
                if ($LASTEXITCODE -ne 0) { throw "go build tsubasa-client failed ($LASTEXITCODE)" }
                & go build -o $script:UpstreamServer ./cmd/tsubasa-server
                if ($LASTEXITCODE -ne 0) { throw "go build tsubasa-server failed ($LASTEXITCODE)" }
            } finally { Pop-Location }
        }
    }
    if (-not (Test-Path -LiteralPath $script:CliDll)) { throw "missing $($script:CliDll); run without -SkipBuild" }
    if (-not (Test-Path -LiteralPath $script:UpstreamClient) -or -not (Test-Path -LiteralPath $script:UpstreamServer)) { throw 'missing upstream oracle binaries; run without -SkipBuild' }
    Write-Host "evidence logs -> $($script:LogDirectory)"

    Write-Host '=== Scenario A: client handshake loss/retry + our client rejects replayed DATA ==='
    Invoke-LossClientScenario
    Write-Host '=== Scenario B: server handshake loss/retry + our server rejects replayed DATA ==='
    Invoke-LossServerScenario
    Write-Host '=== Scenario C: wrong password, our client -> upstream server ==='
    Invoke-WrongPasswordClientScenario
    Write-Host '=== Scenario D: wrong password, upstream client -> our server ==='
    Invoke-WrongPasswordServerScenario
    $exitCode = 0
} catch {
    Write-Host "HANDSHAKE_NEGATIVE_FAIL $($_.Exception.Message)"
    Write-Host $_.ScriptStackTrace
    $exitCode = 1
} finally {
    Stop-Tracked
    if ($script:CleanupFailures -gt 0) {
        Write-Host "HANDSHAKE_NEGATIVE_CLEANUP_FAILED count=$($script:CleanupFailures)"
        $exitCode = 1
    } else {
        Write-Host 'HANDSHAKE_NEGATIVE_CLEANUP_OK all tracked processes exited'
    }
    Write-Host "elapsed_ms=$($clock.ElapsedMilliseconds)"
}
if ($exitCode -eq 0) {
    Write-Host "HANDSHAKE_NEGATIVE_RESULT PASS scenarios=4 checks=$($script:Checks.Count) elapsed_ms=$($clock.ElapsedMilliseconds)"
} else {
    Write-Host "HANDSHAKE_NEGATIVE_RESULT FAIL checks=$($script:Checks.Count) elapsed_ms=$($clock.ElapsedMilliseconds)"
}
exit $exitCode
