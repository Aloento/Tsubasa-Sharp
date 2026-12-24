[CmdletBinding()]
param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path,
    [string]$Password = $env:TSUBASA_TEST_PASSWORD,
    [int]$TimeoutSeconds = 15,
    [int]$FecRepairs = 1,
    [int]$FecGeneration = 4,
    [int]$UpstreamFecGeneration = 4,
    [string]$EvidenceDir = '',
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ([string]::IsNullOrWhiteSpace($Password)) { $Password = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N') }
$repo = (Resolve-Path -LiteralPath $RepoRoot).Path
$scriptDir = $PSScriptRoot
$artifacts = Join-Path $repo 'artifacts/m2-fec-loss'
$cliDir = Join-Path $artifacts 'cli'
$logs = Join-Path $artifacts 'logs'
$upstreamDir = Join-Path $repo 'artifacts/m1/upstream'
$cliDll = Join-Path $cliDir 'TsubasaSharp.Cli.dll'
$upstreamClient = Join-Path $upstreamDir 'tsubasa-client.exe'
$upstreamServer = Join-Path $upstreamDir 'tsubasa-server.exe'
$proxyScript = Join-Path $scriptDir 'm2-fec-loss-proxy.ps1'
$echoScript = Join-Path $scriptDir 'udp-echo.ps1'
$evidenceRoot = if ($EvidenceDir) { [System.IO.Path]::GetFullPath($EvidenceDir) } else { Join-Path $repo 'docs/dev/evidence' }
$script:RunLogPath = Join-Path $evidenceRoot 'm2-fec-loss-run.log'
$script:SummaryPath = Join-Path $evidenceRoot 'm2-fec-loss-evidence.md'
$pwshExe = (Get-Process -Id $PID).Path
$waitMs = $TimeoutSeconds * 1000
$script:OurSourceDropLength = 1192
$script:UpstreamSourceDropLength = 1444
$script:OurFinalSourceDropLength = 616
$script:OurRepairLength = 1200
$script:UpstreamRepairLength = 1452
$script:ProbeBytes = 4000
$script:Tracked = [System.Collections.Generic.List[object]]::new()
$script:UsedPorts = [System.Collections.Generic.List[int]]::new()
$script:Checks = [System.Collections.Generic.List[object]]::new()
$script:ScenarioResults = [System.Collections.Generic.List[object]]::new()
$script:Transcript = [System.Collections.Generic.List[string]]::new()
$script:RawLogNames = [System.Collections.Generic.List[string]]::new()
$script:BinaryInfo = [System.Collections.Generic.List[object]]::new()
$script:CleanupFailures = 0
$script:ErrorText = $null
$script:RepoHead = 'unknown'

$dotnet = if ($env:DOTNET_EXE) { $env:DOTNET_EXE } else { (Join-Path $env:USERPROFILE '.dotnet/dotnet.exe') }
if (-not (Test-Path -LiteralPath $dotnet)) {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($null -eq $cmd) { throw 'dotnet not found; set DOTNET_EXE' }
    $dotnet = $cmd.Source
}

function Say {
    param([string]$Line)
    Write-Host $Line
    $script:Transcript.Add($Line)
}

function Get-FreeUdpPort {
    for ($attempt = 0; $attempt -lt 100; $attempt++) {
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
        $stream = $null; $reader = $null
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
        throw "$Name exited immediately with code $($proc.ExitCode):`n$(Read-LogText $entry)"
    }
    return $entry
}

function Wait-ForLog {
    param([pscustomobject]$Entry, [string]$Pattern, [int]$TimeoutMs = $waitMs)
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

function Get-LogMatchCount {
    param([pscustomobject]$Entry, [string]$Pattern)
    return [regex]::Matches((Read-LogText $Entry), $Pattern).Count
}

function Get-MatchingLineFromText {
    param([string]$Text, [string]$Pattern)
    foreach ($line in ($Text -split "`r?`n")) {
        if ($line -match $Pattern) { return $line.Trim() }
    }
    return ''
}

function Get-FirstMatchingLine {
    param([pscustomobject]$Entry, [string]$Pattern)
    return Get-MatchingLineFromText (Read-LogText $Entry) $Pattern
}

function Get-LastRecoverySymbols {
    param([pscustomobject]$Entry, [string]$Pattern = 'fec recovered symbols=(\d+)')
    $matches = [regex]::Matches((Read-LogText $Entry), $Pattern)
    if ($matches.Count -eq 0) { return -1 }
    return [int]$matches[$matches.Count - 1].Groups[1].Value
}

function Stop-Tracked {
    param([string]$NamePrefix = '')
    foreach ($entry in @($script:Tracked)) {
        if (-not $entry.Name.StartsWith($NamePrefix)) { continue }
        if ($entry.Process.HasExited) { continue }
        try {
            Stop-Process -Id $entry.Process.Id -Force -ErrorAction Stop
            if (-not $entry.Process.WaitForExit(3000)) {
                $script:CleanupFailures++
                Say "cleanup-failed name=$($entry.Name) pid=$($entry.Process.Id)"
            }
        } catch {
            if (-not $entry.Process.HasExited) {
                $script:CleanupFailures++
                Say "cleanup-failed name=$($entry.Name) error=$($_.Exception.Message)"
            }
        }
    }
}

function Assert-True {
    param([string]$Name, [bool]$Condition, [string]$Detail)
    if (-not $Condition) { throw "ASSERT FAIL $Name : $Detail" }
    Say "CHECK $Name PASS $Detail"
    $script:Checks.Add([pscustomobject]@{ Name = $Name; Detail = $Detail })
}

function Add-ScenarioResult {
    param([int]$Number, [string]$Name, [string]$Direction, [int]$DropLength, [string]$PassLine, [string[]]$EvidenceLines)
    $script:ScenarioResults.Add([pscustomobject]@{
        Number = $Number; Name = $Name; Direction = $Direction; DropLength = $DropLength;
        PassLine = $PassLine; EvidenceLines = $EvidenceLines
    })
}

function Send-ProxyControl {
    param([int]$ControlPort, [string]$Command)
    $udp = [System.Net.Sockets.UdpClient]::new([System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, 0))
    try {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($Command)
        [void]$udp.Send($bytes, $bytes.Length, [System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, $ControlPort))
    } finally { $udp.Dispose() }
}

function Get-ProxyStats {
    param([pscustomobject]$Entry, [int]$ControlPort, [string]$Token)
    Send-ProxyControl -ControlPort $ControlPort -Command "state $Token"
    $pattern = 'STATS token=' + [regex]::Escape($Token) + ' '
    Wait-ForLog $Entry $pattern 3000
    $text = Read-LogText $Entry
    $matches = [regex]::Matches($text, 'STATS token=' + [regex]::Escape($Token) + ' ([^\r\n]+)')
    if ($matches.Count -eq 0) { throw "proxy emitted no STATS line for token $Token" }
    $fields = @{}
    foreach ($token in ($matches[$matches.Count - 1].Groups[1].Value -split ' ')) {
        $pair = [regex]::Match($token, '^([^=]+)=(.*)$')
        if ($pair.Success) { $fields[$pair.Groups[1].Value] = $pair.Groups[2].Value }
    }
    return $fields
}

function New-EchoProbe {
    $probe = [System.Net.Sockets.UdpClient]::new([System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, 0))
    $probe.Client.ReceiveTimeout = 250
    return $probe
}

function New-EchoPayload {
    param([string]$Label, [int]$Length)
    $payload = [byte[]]::new($Length)
    $prefix = [System.Text.Encoding]::UTF8.GetBytes("m2-fec-loss|$Label|$Length|")
    $copy = [Math]::Min($prefix.Length, $Length)
    if ($copy -gt 0) { [Array]::Copy($prefix, 0, $payload, 0, $copy) }
    for ($i = $copy; $i -lt $Length; $i++) { $payload[$i] = [byte](($i * 31 + 17) % 251) }
    return ,$payload
}

function Get-PayloadSha256 {
    param([byte[]]$Payload)
    return ([System.Security.Cryptography.SHA256]::HashData($Payload) | ForEach-Object { $_.ToString('x2') }) -join ''
}

function Invoke-SingleEcho {
    param(
        [System.Net.Sockets.UdpClient]$Probe,
        [int]$Port,
        [string]$Label,
        [string]$Direction,
        [int]$DropLength,
        [pscustomobject]$Proxy,
        [int]$TimeoutMs
    )
    $payload = New-EchoPayload -Label $Label -Length $script:ProbeBytes
    $hash = Get-PayloadSha256 $payload
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    [void]$Probe.Send($payload, $payload.Length, [System.Net.IPEndPoint]::new([System.Net.IPAddress]::Loopback, $Port))
    $remaining = $TimeoutMs - [int]$watch.ElapsedMilliseconds
    if ($remaining -le 0) { throw "echo send consumed timeout budget ($Label)" }
    $dropWait = [Math]::Min(5000, $remaining)
    Wait-ForLog $Proxy "drop-hit direction=$Direction bytes=$DropLength" $dropWait
    $wrongBytes = 0
    while ($true) {
        $remaining = $TimeoutMs - [int]$watch.ElapsedMilliseconds
        if ($remaining -le 0) {
            throw "no matching $($payload.Length)-byte echo after ONE send ($Label); dropped exactly one $Direction datagram of $DropLength bytes; wrongBytesSeen=$wrongBytes; proxy log:`n$(Read-LogText $Proxy)"
        }
        $Probe.Client.ReceiveTimeout = [Math]::Max(1, [Math]::Min(250, $remaining))
        try {
            $remote = [System.Net.IPEndPoint]::new([System.Net.IPAddress]::Any, 0)
            $reply = $Probe.Receive([ref]$remote)
            if ($reply.Length -eq $payload.Length -and [System.Linq.Enumerable]::SequenceEqual($reply, $payload)) {
                return [pscustomobject]@{ Milliseconds = $watch.ElapsedMilliseconds; Bytes = $reply.Length; Sha256 = $hash }
            }
            $wrongBytes += $reply.Length
        } catch [System.Net.Sockets.SocketException] {
            $code = $_.Exception.SocketErrorCode
            if ($code -eq [System.Net.Sockets.SocketError]::TimedOut -or $code -eq [System.Net.Sockets.SocketError]::ConnectionReset) { continue }
            throw
        }
    }
}

function Get-MetricsSnapshot {
    param([int]$Port, [string]$OutPath)
    $response = Invoke-WebRequest -UseBasicParsing -Uri "http://127.0.0.1:$Port/metrics" -TimeoutSec 3
    $text = [string]$response.Content
    [System.IO.File]::WriteAllText($OutPath, $text, [System.Text.UTF8Encoding]::new($false))
    return $text
}

function Wait-ForRecoveredMetric {
    param([int]$Port, [string]$OutPath, [int]$TimeoutMs)
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    $lastText = ''
    $lastError = ''
    while ([DateTime]::UtcNow -lt $deadline) {
        try {
            $lastText = Get-MetricsSnapshot -Port $Port -OutPath $OutPath
            $m = [regex]::Match($lastText, '(?m)^tsubasa_recovered_total\s+(\d+)\s*$')
            if ($m.Success) {
                $value = [int]$m.Groups[1].Value
                if ($value -gt 0) { return $value }
            }
        } catch { $lastError = $_.Exception.Message }
        Start-Sleep -Milliseconds 100
    }
    throw "upstream client metric tsubasa_recovered_total did not become nonzero within ${TimeoutMs}ms; lastError=$lastError; lastSnapshot:`n$lastText"
}

function Invoke-Scenario1 {
    $prefix = 's1'
    $echoPort = Get-FreeUdpPort; $upstreamPort = Get-FreeUdpPort; $proxyPort = Get-FreeUdpPort; $controlPort = Get-FreeUdpPort; $appPort = Get-FreeUdpPort
    $probe = $null
    try {
        $echo = Start-Logged -Name "$prefix-echo" -FilePath $pwshExe -Arguments @('-NoProfile', '-File', $echoScript, '-Listen', "127.0.0.1:$echoPort")
        Wait-ForLog $echo 'echo-ready'
        $upServer = Start-Logged -Name "$prefix-upstream-server" -FilePath $upstreamServer -Arguments @('-listen', "127.0.0.1:$upstreamPort", '-upstream', "127.0.0.1:$echoPort", '-window', 'none', '-password', $Password, '-fec', '-fec-gen', "$UpstreamFecGeneration", '-fec-min', '1', '-harq=false', '-v')
        Wait-ForLog $upServer 'fec=true'
        $proxy = Start-Logged -Name "$prefix-proxy" -FilePath $pwshExe -Arguments @('-NoProfile', '-File', $proxyScript, '-Listen', "127.0.0.1:$proxyPort", '-Upstream', "127.0.0.1:$upstreamPort", '-Control', "127.0.0.1:$controlPort", '-DropDirection', 'c2s', '-DropLength', "$($script:OurSourceDropLength)", '-ArmAfterHandshake')
        Wait-ForLog $proxy 'proxy-ready'
        $client = Start-Logged -Name "$prefix-our-client" -FilePath $dotnet -Arguments @($cliDll, 'client', '--listen', "127.0.0.1:$appPort", '--server', "127.0.0.1:$proxyPort", '--password', $Password, '--fec-repairs', "$FecRepairs", '--fec-gen', "$FecGeneration")
        Wait-ForLog $client 'ready listen='
        Wait-ForLog $client 'fec=gen=4,repairs=1'
        $probe = New-EchoProbe
        $echoResult = Invoke-SingleEcho -Probe $probe -Port $appPort -Label 's1' -Direction 'c2s' -DropLength $script:OurSourceDropLength -Proxy $proxy -TimeoutMs $waitMs
        Wait-ForLog $client 'established' 5000
        Wait-ForLog $proxy "forward direction=c2s bytes=$($script:OurRepairLength)" 5000
        Wait-ForLog $echo 'echo 4000 bytes to ' 5000
        $stats = Get-ProxyStats -Entry $proxy -ControlPort $controlPort -Token 's1'
        $dropCount = Get-LogMatchCount $proxy 'drop-hit direction='
        $repairForwards = Get-LogMatchCount $proxy "forward direction=c2s bytes=$($script:OurRepairLength)"
        $echoLines = Get-LogMatchCount $echo 'echo 4000 bytes to '
        Assert-True 's1-proxy-drop' ($stats['established'] -eq 'true' -and $stats['armed'] -eq 'true' -and $stats['dropped'] -eq 'true' -and $dropCount -eq 1) "dropped=$($stats['dropped']) dropLines=$dropCount established=$($stats['established']) armed=$($stats['armed'])"
        Assert-True 's1-proxy-direction-length' ($stats['dropDirection'] -eq 'c2s' -and $stats['dropLength'] -eq "$($script:OurSourceDropLength)" -and [int]$stats['clientExactLength'] -ge 1) "direction=$($stats['dropDirection']) length=$($stats['dropLength']) exactSeen=$($stats['clientExactLength'])"
        Assert-True 's1-our-repair-forwarded' ($repairForwards -ge 1) "forward direction=c2s bytes=$($script:OurRepairLength) lines=$repairForwards"
        Assert-True 's1-one-echo-exactly' ($echoLines -eq 1 -and $echoResult.Bytes -eq 4000) "echo4000Lines=$echoLines replyBytes=$($echoResult.Bytes) replyMatch=true"
        Assert-True 's1-our-client-alive' (-not $client.Process.HasExited -and -not [regex]::IsMatch((Read-LogText $client), 'error:')) 'client alive and no error: log line'
        $pass = "PASS scenario=1-our-client-to-upstream-server direction=c2s dropBytes=$($script:OurSourceDropLength) drops=1 repairForwarded=$($script:OurRepairLength) echoBytes=4000 echo=exact-once recovery=upstream-echo-success"
        Add-ScenarioResult -Number 1 -Name 'our client -> upstream server' -Direction 'c2s' -DropLength $script:OurSourceDropLength -PassLine $pass -EvidenceLines @(
            (Get-FirstMatchingLine $proxy '^drop-hit '),
            (Get-FirstMatchingLine $proxy "^forward direction=c2s bytes=$($script:OurRepairLength)$"),
            (Get-FirstMatchingLine $echo '^echo 4000 bytes to '),
            (Get-FirstMatchingLine $client 'fec=gen=4,repairs=1')
        )
        Say $pass
    } finally {
        if ($null -ne $probe) { $probe.Dispose() }
        Stop-Tracked -NamePrefix "$prefix-"
    }
}

function Start-UpstreamClient {
    param([string]$Name, [int]$AppPort, [int]$ProxyPort, [int]$MetricsPort = 0)
    $arguments = [System.Collections.Generic.List[string]]::new()
    foreach ($arg in @('-listen', "127.0.0.1:$AppPort", '-server', "127.0.0.1:$ProxyPort", '-window', 'none', '-calibrate=false', '-pmtu=false', '-fec=true', '-fec-gen', "$UpstreamFecGeneration", '-fec-min', '1', '-harq=false', '-reorder=false', '-keepalive', '0', '-paths', '1', '-obfs=false', '-password', $Password)) { $arguments.Add([string]$arg) }
    if ($MetricsPort -gt 0) { $arguments.Add('-metrics'); $arguments.Add("127.0.0.1:$MetricsPort") }
    $arguments.Add('-v')
    return Start-Logged -Name $Name -FilePath $upstreamClient -Arguments $arguments.ToArray()
}

function Invoke-Scenario2 {
    $prefix = 's2'
    $echoPort = Get-FreeUdpPort; $upstreamPort = Get-FreeUdpPort; $proxyPort = Get-FreeUdpPort; $controlPort = Get-FreeUdpPort; $appPort = Get-FreeUdpPort
    $probe = $null
    try {
        $echo = Start-Logged -Name "$prefix-echo" -FilePath $pwshExe -Arguments @('-NoProfile', '-File', $echoScript, '-Listen', "127.0.0.1:$echoPort")
        Wait-ForLog $echo 'echo-ready'
        $upServer = Start-Logged -Name "$prefix-upstream-server" -FilePath $upstreamServer -Arguments @('-listen', "127.0.0.1:$upstreamPort", '-upstream', "127.0.0.1:$echoPort", '-window', 'none', '-password', $Password, '-fec', '-fec-gen', "$UpstreamFecGeneration", '-fec-min', '1', '-harq=false', '-v')
        Wait-ForLog $upServer 'fec=true'
        $proxy = Start-Logged -Name "$prefix-proxy" -FilePath $pwshExe -Arguments @('-NoProfile', '-File', $proxyScript, '-Listen', "127.0.0.1:$proxyPort", '-Upstream', "127.0.0.1:$upstreamPort", '-Control', "127.0.0.1:$controlPort", '-DropDirection', 's2c', '-DropLength', "$($script:UpstreamSourceDropLength)", '-ArmAfterHandshake')
        Wait-ForLog $proxy 'proxy-ready'
        $client = Start-Logged -Name "$prefix-our-client" -FilePath $dotnet -Arguments @($cliDll, 'client', '--listen', "127.0.0.1:$appPort", '--server', "127.0.0.1:$proxyPort", '--password', $Password, '--fec-repairs', "$FecRepairs", '--fec-gen', "$FecGeneration")
        Wait-ForLog $client 'ready listen='
        Wait-ForLog $client 'fec=gen=4,repairs=1'
        $probe = New-EchoProbe
        $echoResult = Invoke-SingleEcho -Probe $probe -Port $appPort -Label 's2' -Direction 's2c' -DropLength $script:UpstreamSourceDropLength -Proxy $proxy -TimeoutMs $waitMs
        Wait-ForLog $client 'fec recovered symbols=1' 5000
        Wait-ForLog $proxy "forward direction=s2c bytes=$($script:UpstreamRepairLength)" 5000
        Wait-ForLog $echo 'echo 4000 bytes to ' 5000
        $stats = Get-ProxyStats -Entry $proxy -ControlPort $controlPort -Token 's2'
        $dropCount = Get-LogMatchCount $proxy 'drop-hit direction='
        $repairForwards = Get-LogMatchCount $proxy "forward direction=s2c bytes=$($script:UpstreamRepairLength)"
        $echoLines = Get-LogMatchCount $echo 'echo 4000 bytes to '
        $recoverySymbols = Get-LastRecoverySymbols -Entry $client
        $recoveryLines = Get-LogMatchCount $client 'fec recovered symbols=1'
        Assert-True 's2-proxy-drop' ($stats['established'] -eq 'true' -and $stats['armed'] -eq 'true' -and $stats['dropped'] -eq 'true' -and $dropCount -eq 1) "dropped=$($stats['dropped']) dropLines=$dropCount established=$($stats['established']) armed=$($stats['armed'])"
        Assert-True 's2-proxy-direction-length' ($stats['dropDirection'] -eq 's2c' -and $stats['dropLength'] -eq "$($script:UpstreamSourceDropLength)" -and [int]$stats['serverExactLength'] -ge 1) "direction=$($stats['dropDirection']) length=$($stats['dropLength']) exactSeen=$($stats['serverExactLength'])"
        Assert-True 's2-upstream-repair-forwarded' ($repairForwards -ge 1) "forward direction=s2c bytes=$($script:UpstreamRepairLength) lines=$repairForwards"
        Assert-True 's2-our-client-recovery-log' ($recoveryLines -ge 1 -and $recoverySymbols -eq 1) "clientRecoveryLines=$recoveryLines lastRecoveredSymbols=$recoverySymbols"
        Assert-True 's2-one-echo-exactly' ($echoLines -eq 1 -and $echoResult.Bytes -eq 4000) "echo4000Lines=$echoLines replyBytes=$($echoResult.Bytes) replyMatch=true"
        Assert-True 's2-our-client-alive' (-not $client.Process.HasExited -and -not $upServer.Process.HasExited -and -not [regex]::IsMatch((Read-LogText $client), 'error:')) 'our client and upstream server alive; no client error: line'
        $pass = "PASS scenario=2-upstream-server-to-our-client direction=s2c dropBytes=$($script:UpstreamSourceDropLength) drops=1 repairForwarded=$($script:UpstreamRepairLength) echoBytes=4000 recovery=our-client-log-symbols-1"
        Add-ScenarioResult -Number 2 -Name 'upstream server -> our client' -Direction 's2c' -DropLength $script:UpstreamSourceDropLength -PassLine $pass -EvidenceLines @(
            (Get-FirstMatchingLine $proxy '^drop-hit '),
            (Get-FirstMatchingLine $proxy "^forward direction=s2c bytes=$($script:UpstreamRepairLength)$"),
            (Get-FirstMatchingLine $client 'fec recovered symbols=1'),
            (Get-FirstMatchingLine $echo '^echo 4000 bytes to ')
        )
        Say $pass
    } finally {
        if ($null -ne $probe) { $probe.Dispose() }
        Stop-Tracked -NamePrefix "$prefix-"
    }
}

function Invoke-Scenario3 {
    $prefix = 's3'
    $echoPort = Get-FreeUdpPort; $serverPort = Get-FreeUdpPort; $proxyPort = Get-FreeUdpPort; $controlPort = Get-FreeUdpPort; $appPort = Get-FreeUdpPort
    $probe = $null
    try {
        $echo = Start-Logged -Name "$prefix-echo" -FilePath $pwshExe -Arguments @('-NoProfile', '-File', $echoScript, '-Listen', "127.0.0.1:$echoPort")
        Wait-ForLog $echo 'echo-ready'
        $server = Start-Logged -Name "$prefix-our-server" -FilePath $dotnet -Arguments @($cliDll, 'server', '--listen', "127.0.0.1:$serverPort", '--upstream', "127.0.0.1:$echoPort", '--password', $Password, '--fec-repairs', "$FecRepairs", '--fec-gen', "$FecGeneration")
        Wait-ForLog $server 'ready listen='
        Wait-ForLog $server 'fec=gen=4,repairs=1'
        $proxy = Start-Logged -Name "$prefix-proxy" -FilePath $pwshExe -Arguments @('-NoProfile', '-File', $proxyScript, '-Listen', "127.0.0.1:$proxyPort", '-Upstream', "127.0.0.1:$serverPort", '-Control', "127.0.0.1:$controlPort", '-DropDirection', 'c2s', '-DropLength', "$($script:UpstreamSourceDropLength)", '-ArmAfterHandshake')
        Wait-ForLog $proxy 'proxy-ready'
        $upClient = Start-UpstreamClient -Name "$prefix-upstream-client" -AppPort $appPort -ProxyPort $proxyPort
        Wait-ForLog $upClient 'fec=true'
        Wait-ForLog $upClient 'tunnel up, session' 10000
        Wait-ForLog $proxy 'established' 5000
        Wait-ForLog $proxy "arm direction=c2s length=$($script:UpstreamSourceDropLength)" 5000
        Wait-ForLog $server 'session [0-9a-fA-F]{8} established peer=' 5000
        $probe = New-EchoProbe
        $echoResult = Invoke-SingleEcho -Probe $probe -Port $appPort -Label 's3' -Direction 'c2s' -DropLength $script:UpstreamSourceDropLength -Proxy $proxy -TimeoutMs $waitMs
        Wait-ForLog $server 'fec recovered symbols=1' 5000
        Wait-ForLog $proxy "forward direction=c2s bytes=$($script:UpstreamRepairLength)" 5000
        Wait-ForLog $echo 'echo 4000 bytes to ' 5000
        $stats = Get-ProxyStats -Entry $proxy -ControlPort $controlPort -Token 's3'
        $dropCount = Get-LogMatchCount $proxy 'drop-hit direction='
        $repairForwards = Get-LogMatchCount $proxy "forward direction=c2s bytes=$($script:UpstreamRepairLength)"
        $echoLines = Get-LogMatchCount $echo 'echo 4000 bytes to '
        $recoverySymbols = Get-LastRecoverySymbols -Entry $server
        $recoveryLines = Get-LogMatchCount $server 'fec recovered symbols=1'
        Assert-True 's3-proxy-drop' ($stats['established'] -eq 'true' -and $stats['armed'] -eq 'true' -and $stats['dropped'] -eq 'true' -and $dropCount -eq 1) "dropped=$($stats['dropped']) dropLines=$dropCount established=$($stats['established']) armed=$($stats['armed'])"
        Assert-True 's3-proxy-direction-length' ($stats['dropDirection'] -eq 'c2s' -and $stats['dropLength'] -eq "$($script:UpstreamSourceDropLength)" -and [int]$stats['clientExactLength'] -ge 1) "direction=$($stats['dropDirection']) length=$($stats['dropLength']) exactSeen=$($stats['clientExactLength'])"
        Assert-True 's3-upstream-repair-forwarded' ($repairForwards -ge 1) "forward direction=c2s bytes=$($script:UpstreamRepairLength) lines=$repairForwards"
        Assert-True 's3-our-server-recovery-log' ($recoveryLines -ge 1 -and $recoverySymbols -eq 1) "serverRecoveryLines=$recoveryLines lastRecoveredSymbols=$recoverySymbols"
        Assert-True 's3-one-echo-exactly' ($echoLines -eq 1 -and $echoResult.Bytes -eq 4000) "echo4000Lines=$echoLines replyBytes=$($echoResult.Bytes) replyMatch=true"
        Assert-True 's3-processes-alive' (-not $server.Process.HasExited -and -not $upClient.Process.HasExited) 'our server and upstream client alive'
        $pass = "PASS scenario=3-upstream-client-to-our-server direction=c2s dropBytes=$($script:UpstreamSourceDropLength) drops=1 repairForwarded=$($script:UpstreamRepairLength) echoBytes=4000 recovery=our-server-log-symbols-1"
        Add-ScenarioResult -Number 3 -Name 'upstream client -> our server' -Direction 'c2s' -DropLength $script:UpstreamSourceDropLength -PassLine $pass -EvidenceLines @(
            (Get-FirstMatchingLine $proxy '^drop-hit '),
            (Get-FirstMatchingLine $proxy "^forward direction=c2s bytes=$($script:UpstreamRepairLength)$"),
            (Get-FirstMatchingLine $server 'fec recovered symbols=1'),
            (Get-FirstMatchingLine $echo '^echo 4000 bytes to ')
        )
        Say $pass
    } finally {
        if ($null -ne $probe) { $probe.Dispose() }
        Stop-Tracked -NamePrefix "$prefix-"
    }
}

function Invoke-Scenario4 {
    $prefix = 's4'
    $echoPort = Get-FreeUdpPort; $serverPort = Get-FreeUdpPort; $proxyPort = Get-FreeUdpPort; $controlPort = Get-FreeUdpPort; $appPort = Get-FreeUdpPort; $metricsPort = Get-FreeUdpPort
    $probe = $null
    try {
        $echo = Start-Logged -Name "$prefix-echo" -FilePath $pwshExe -Arguments @('-NoProfile', '-File', $echoScript, '-Listen', "127.0.0.1:$echoPort")
        Wait-ForLog $echo 'echo-ready'
        $server = Start-Logged -Name "$prefix-our-server" -FilePath $dotnet -Arguments @($cliDll, 'server', '--listen', "127.0.0.1:$serverPort", '--upstream', "127.0.0.1:$echoPort", '--password', $Password, '--fec-repairs', "$FecRepairs", '--fec-gen', "$FecGeneration")
        Wait-ForLog $server 'ready listen='
        Wait-ForLog $server 'fec=gen=4,repairs=1'
        $proxy = Start-Logged -Name "$prefix-proxy" -FilePath $pwshExe -Arguments @('-NoProfile', '-File', $proxyScript, '-Listen', "127.0.0.1:$proxyPort", '-Upstream', "127.0.0.1:$serverPort", '-Control', "127.0.0.1:$controlPort", '-DropDirection', 's2c', '-DropLength', "$($script:OurFinalSourceDropLength)", '-ArmAfterHandshake')
        Wait-ForLog $proxy 'proxy-ready'
        $upClient = Start-UpstreamClient -Name "$prefix-upstream-client" -AppPort $appPort -ProxyPort $proxyPort -MetricsPort $metricsPort
        Wait-ForLog $upClient 'fec=true'
        Wait-ForLog $upClient 'tunnel up, session' 10000
        Wait-ForLog $proxy 'established' 5000
        Wait-ForLog $proxy "arm direction=s2c length=$($script:OurFinalSourceDropLength)" 5000
        Wait-ForLog $server 'session [0-9a-fA-F]{8} established peer=' 5000
        $probe = New-EchoProbe
        $echoResult = Invoke-SingleEcho -Probe $probe -Port $appPort -Label 's4' -Direction 's2c' -DropLength $script:OurFinalSourceDropLength -Proxy $proxy -TimeoutMs $waitMs
        $metricsPath = Join-Path $logs 's4-upstream-client.metrics.prom.log'
        $recovered = Wait-ForRecoveredMetric -Port $metricsPort -OutPath $metricsPath -TimeoutMs 5000
        $metricsText = Get-Content -LiteralPath $metricsPath -Raw
        Wait-ForLog $proxy "forward direction=s2c bytes=$($script:OurRepairLength)" 5000
        Wait-ForLog $echo 'echo 4000 bytes to ' 5000
        $stats = Get-ProxyStats -Entry $proxy -ControlPort $controlPort -Token 's4'
        $dropCount = Get-LogMatchCount $proxy 'drop-hit direction='
        $repairForwards = Get-LogMatchCount $proxy "forward direction=s2c bytes=$($script:OurRepairLength)"
        $echoLines = Get-LogMatchCount $echo 'echo 4000 bytes to '
        Assert-True 's4-proxy-drop' ($stats['established'] -eq 'true' -and $stats['armed'] -eq 'true' -and $stats['dropped'] -eq 'true' -and $dropCount -eq 1) "dropped=$($stats['dropped']) dropLines=$dropCount established=$($stats['established']) armed=$($stats['armed'])"
        Assert-True 's4-proxy-direction-length' ($stats['dropDirection'] -eq 's2c' -and $stats['dropLength'] -eq "$($script:OurFinalSourceDropLength)" -and [int]$stats['serverExactLength'] -ge 1) "direction=$($stats['dropDirection']) length=$($stats['dropLength']) exactSeen=$($stats['serverExactLength'])"
        Assert-True 's4-our-repair-forwarded' ($repairForwards -ge 1) "forward direction=s2c bytes=$($script:OurRepairLength) lines=$repairForwards"
        Assert-True 's4-upstream-client-recovered-metric' ($recovered -eq 1 -and [regex]::IsMatch($metricsText, '(?m)^tsubasa_recovered_total\s+1\s*$')) "tsubasa_recovered_total=$recovered"
        Assert-True 's4-one-echo-exactly' ($echoLines -eq 1 -and $echoResult.Bytes -eq 4000) "echo4000Lines=$echoLines replyBytes=$($echoResult.Bytes) replyMatch=true"
        Assert-True 's4-processes-alive' (-not $server.Process.HasExited -and -not $upClient.Process.HasExited) 'our server and upstream client alive'
        $pass = "PASS scenario=4-our-server-to-upstream-client direction=s2c dropBytes=$($script:OurFinalSourceDropLength) drops=1 repairForwarded=$($script:OurRepairLength) echoBytes=4000 recovery=upstream-client-metrics-1"
        Add-ScenarioResult -Number 4 -Name 'our server -> upstream client' -Direction 's2c' -DropLength $script:OurFinalSourceDropLength -PassLine $pass -EvidenceLines @(
            (Get-FirstMatchingLine $proxy '^drop-hit '),
            (Get-FirstMatchingLine $proxy "^forward direction=s2c bytes=$($script:OurRepairLength)$"),
            (Get-MatchingLineFromText $metricsText '^tsubasa_recovered_total\s+1\s*$'),
            (Get-FirstMatchingLine $echo '^echo 4000 bytes to ')
        )
        Say $pass
    } finally {
        if ($null -ne $probe) { $probe.Dispose() }
        Stop-Tracked -NamePrefix "$prefix-"
    }
}

function Copy-RawLogs {
    New-Item -ItemType Directory -Force -Path $evidenceRoot | Out-Null
    foreach ($file in @(Get-ChildItem -LiteralPath $logs -File -Filter '*.log' -ErrorAction SilentlyContinue | Sort-Object Name)) {
        $name = 'm2-fec-loss-' + $file.Name
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $evidenceRoot $name) -Force
        $script:RawLogNames.Add($name)
    }
}

function Write-EvidenceFiles {
    $encoding = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::WriteAllText($script:RunLogPath, (($script:Transcript -join "`n") + "`n"), $encoding)

    $md = [System.Collections.Generic.List[string]]::new()
    if ($exitCode -eq 0) { $md.Add('# M2 FEC loss-recovery interop evidence') } else { $md.Add('# M2 FEC loss-recovery interop evidence (FAIL)') }
    $md.Add('')
    $md.Add("Result: **$(if ($exitCode -eq 0) { 'PASS' } else { 'FAIL' })** — four independent loopback directions, one dropped source datagram per run.")
    $md.Add('')
    $md.Add("- Generated (UTC): $($script:RunUtc)")
    $md.Add("- Repository HEAD: ``$($script:RepoHead)``")
    $md.Add("- Command: ``pwsh -NoProfile -File scripts/interop/run-m2-fec-loss.ps1`` (or with ``-SkipBuild``)")
    $md.Add("- Configuration: 4000-byte echo; FEC generation=$FecGeneration (upstream=$UpstreamFecGeneration); repairs=$FecRepairs; HARQ disabled; upstream window=none; per-run timeout=${TimeoutSeconds}s.")
    $md.Add('')
    $md.Add('## Scenario results')
    $md.Add('')
    if ($script:ScenarioResults.Count -eq 0) {
        $md.Add('No scenario completed.')
    } else {
        $md.Add('| # | Path | Proxy drop | Independent recovery evidence | PASS line |')
        $md.Add('|---:|---|---|---|---|')
        foreach ($r in $script:ScenarioResults) {
            $path = if ($r.Direction -eq 'c2s') { 'client -> server (handshake initiator -> responder)' } else { 'server -> client (handshake responder -> initiator)' }
            $evidence = if ($r.Number -eq 1) { 'one-shot UDP echo success; proxy forwarded 1200-byte repair after dropping 1192-byte source' }
                        elseif ($r.Number -eq 2) { 'our client logged `fec recovered symbols=1` and exact echo' }
                        elseif ($r.Number -eq 3) { 'our server logged `fec recovered symbols=1` and exact echo' }
                        else { 'upstream client `tsubasa_recovered_total 1` and exact echo' }
            $md.Add("| $($r.Number) | $($r.Name); $path | direction=$($r.Direction), bytes=$($r.DropLength), count=1 | $evidence | ``$($r.PassLine)`` |")
        }
    }
    $md.Add('')
    if ($script:ScenarioResults.Count -gt 0) {
        $md.Add('## Observed witness lines')
        $md.Add('')
        foreach ($r in $script:ScenarioResults) {
            $md.Add("### Scenario $($r.Number): $($r.Name)")
            $md.Add('')
            $md.Add('```text')
            foreach ($line in $r.EvidenceLines) { if ($line) { $md.Add($line) } }
            $md.Add('```')
            $md.Add('')
        }
    }
    $md.Add('## How the loss is targeted')
    $md.Add('')
    $md.Add('`m2-fec-loss-proxy.ps1` forwards UDP between the two peers and does not decrypt traffic. It observes the handshake response, sets `established`, and with `-ArmAfterHandshake` arms before forwarding that response to the initiator. Only packets after the handshake take the drop path. It drops exactly one post-handshake packet matching the configured direction and exact wire length, then forwards every other packet. If no exact-length packet is seen or no exact echo returns, the runner throws with the observed logs rather than retrying.')
    $md.Add('')
    $md.Add('Wire lengths observed for the 4000-byte payload under `-fec-gen 4`: our sender emits sources 1192, 1192, 1192, 616 and repair 1200 bytes; upstream emits sources 1444, 1444, 1256 and repair 1452 bytes. Scenario 1 drops a 1192-byte source; scenarios 2 and 3 drop an upstream 1444-byte source; scenario 4 drops our 616-byte final source so upstream counts a delivered application datagram reconstructed from FEC (`tsubasa_recovered_total=1`).')
    $md.Add('')
    $md.Add('## Provenance and limitations')
    $md.Add('')
    foreach ($b in $script:BinaryInfo) { $md.Add("- Binary: ``$($b.Path)`` SHA-256 ``$($b.Sha256)``") }
    $md.Add('- Loopback-only, fresh processes and ports per scenario, one repair per generation, no HARQ. Each scenario injects exactly one loss; this does not exercise multi-loss recovery, loss after retransmission/NACK, or upstream server metric accounting.')
    $md.Add('- The upstream server in this checkout has no metrics endpoint. Scenario 1 therefore proves upstream recovery by dropping a required source and observing a successful exact echo from a single UDP datagram, plus the proxy forwarding the repair. Scenarios 2 and 3 use our explicit recovery counters; scenario 4 uses the upstream client Prometheus counter.')
    if ($script:ErrorText) {
        $md.Add('')
        $md.Add('## Failure')
        $md.Add('')
        $md.Add('```text')
        $md.Add($script:ErrorText)
        $md.Add('```')
    }
    $md.Add('')
    $md.Add('## Raw logs')
    $md.Add('')
    if ($script:RawLogNames.Count -eq 0) { $md.Add('No raw logs were produced.') }
    else { foreach ($name in ($script:RawLogNames | Sort-Object)) { $md.Add("- [$name]($name)") } }
    $md.Add('')
    $md.Add('The full runner transcript is in [m2-fec-loss-run.log](m2-fec-loss-run.log).')
    $md.Add('')
    [System.IO.File]::WriteAllText($script:SummaryPath, ($md -join "`n"), $encoding)
}

$clock = [System.Diagnostics.Stopwatch]::StartNew()
$script:RunUtc = [DateTime]::UtcNow.ToString('yyyy-MM-dd HH:mm:ss') + ' UTC'
$exitCode = 1
try {
    New-Item -ItemType Directory -Force -Path $artifacts, $logs, $evidenceRoot | Out-Null
    foreach ($old in @(Get-ChildItem -LiteralPath $logs -File -Filter '*.log' -ErrorAction SilentlyContinue)) { Remove-Item -LiteralPath $old.FullName -ErrorAction SilentlyContinue }
    $head = & git -C $repo rev-parse HEAD 2>$null
    if ($LASTEXITCODE -eq 0 -and $head) { $script:RepoHead = ([string]($head | Select-Object -First 1)).Trim() }
    Say "M2_FEC_LOSS_START utc=$($script:RunUtc) repo=$repo timeout_s=$TimeoutSeconds fec_gen=$FecGeneration upstream_fec_gen=$UpstreamFecGeneration repairs=$FecRepairs"
    if ($TimeoutSeconds -lt 1 -or $TimeoutSeconds -gt 120) { throw 'TimeoutSeconds must be between 1 and 120' }
    if ($FecGeneration -ne 4 -or $UpstreamFecGeneration -ne 4 -or $FecRepairs -ne 1) { throw 'this proof targets FEC generation 4 on both ends with exactly one repair; other values change the targeted wire lengths' }
    if (-not (Test-Path -LiteralPath $proxyScript)) { throw "missing $proxyScript" }
    if (-not (Test-Path -LiteralPath $echoScript)) { throw "missing $echoScript" }
    if (-not $SkipBuild) {
        Say 'building TsubasaSharp.Cli (Release) -> artifacts/m2-fec-loss/cli'
        & $dotnet build (Join-Path $repo 'src/TsubasaSharp.Cli/TsubasaSharp.Cli.csproj') -c Release -o $cliDir --nologo -v minimal
        if ($LASTEXITCODE -ne 0) { throw "TsubasaSharp.Cli build failed ($LASTEXITCODE)" }
    }
    if (-not (Test-Path -LiteralPath $cliDll)) { throw "missing $cliDll; run without -SkipBuild" }
    if (-not (Test-Path -LiteralPath $upstreamClient) -or -not (Test-Path -LiteralPath $upstreamServer)) {
        if ($SkipBuild) { throw 'missing upstream oracle binaries in artifacts/m1/upstream; rerun without -SkipBuild' }
        Say 'upstream oracle binaries missing; invoking run-m1-interop.ps1 to build them'
        & $pwshExe -NoProfile -File (Join-Path $scriptDir 'run-m1-interop.ps1') -RepoRoot $repo
        if ($LASTEXITCODE -ne 0) { throw "run-m1-interop.ps1 failed ($LASTEXITCODE) while building upstream binaries" }
        if (-not (Test-Path -LiteralPath $upstreamClient) -or -not (Test-Path -LiteralPath $upstreamServer)) { throw 'upstream binaries still missing after run-m1-interop.ps1' }
    }
    foreach ($binary in @($cliDll, $upstreamClient, $upstreamServer)) {
        $sha = (Get-FileHash -LiteralPath $binary -Algorithm SHA256).Hash.ToLowerInvariant()
        $script:BinaryInfo.Add([pscustomobject]@{ Path = $binary.Replace('\', '/'); Sha256 = $sha })
        Say "binary=$($binary.Replace('\', '/')) sha256=$sha"
    }
    Invoke-Scenario1
    Invoke-Scenario2
    Invoke-Scenario3
    Invoke-Scenario4
    $exitCode = 0
} catch {
    $script:ErrorText = $_.Exception.Message
    Say "M2_FEC_LOSS_FAIL $($_.Exception.Message)"
    if ($_.ScriptStackTrace) { Say ([string]$_.ScriptStackTrace) }
    foreach ($entry in @($script:Tracked)) {
        $text = Read-LogText $entry
        if ($text.Length -gt 4000) { $text = $text.Substring($text.Length - 4000) }
        Say "--- log tail: $($entry.Name) ---"
        Say $text
    }
    $exitCode = 1
} finally {
    Stop-Tracked
    if ($script:CleanupFailures -gt 0) {
        Say "M2_FEC_LOSS_CLEANUP_FAILED count=$($script:CleanupFailures)"
        $exitCode = 1
    } else {
        Say 'M2_FEC_LOSS_CLEANUP_OK all tracked processes exited'
    }
    Copy-RawLogs
}
if ($script:CleanupFailures -gt 0) { $exitCode = 1 }
$resultLine = if ($exitCode -eq 0) { "M2_FEC_LOSS_RESULT PASS scenarios=$($script:ScenarioResults.Count) checks=$($script:Checks.Count) elapsed_ms=$($clock.ElapsedMilliseconds)" } else { "M2_FEC_LOSS_RESULT FAIL scenarios=$($script:ScenarioResults.Count) checks=$($script:Checks.Count) elapsed_ms=$($clock.ElapsedMilliseconds)" }
Say $resultLine
Write-EvidenceFiles
exit $exitCode
