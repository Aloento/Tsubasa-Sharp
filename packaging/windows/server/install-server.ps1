#Requires -Version 5.1
<#
.SYNOPSIS
  Per-user installer for the bundled Tsubasa-Sharp server CLI (Windows).
.DESCRIPTION
  Verifies SHA256SUMS, copies the payload under the current user profile,
  creates a server config when missing (or checks that an existing one is valid
  JSON), registers the per-user Scheduled Task "Tsubasa-Sharp Server" that runs
  `tsubasa-sharp serve` at logon (a background task, not a Windows SCM service),
  starts it and prints next steps. No administrator rights are required. The
  script never edits firewall rules and never writes credentials to disk itself.
.PARAMETER InstallDir
  Target directory. Defaults to %LOCALAPPDATA%\Programs\Tsubasa-Sharp\server.
.PARAMETER Port
  UDP listen port used when a new config is created (default: 443).
.PARAMETER Listen
  Listen address for a new config, for example 0.0.0.0:443.
.PARAMETER HostName
  Advertised host in the share URI for a new config.
.PARAMETER ConfigPath
  Server config path. Defaults to <InstallDir>\server.json.
.PARAMETER NoTask
  Skip Scheduled Task registration/start; print the command to run manually.
.PARAMETER NoStart
  Register the Scheduled Task but do not start it.
.PARAMETER SkipVerify
  Skip SHA256SUMS verification (not recommended).
.PARAMETER Force
  Replace an existing non-Tsubasa-Sharp directory at InstallDir.
#>
[CmdletBinding()]
param(
    [string]$InstallDir = '',
    [int]$Port = 443,
    [string]$Listen = '',
    [string]$HostName = '',
    [string]$ConfigPath = '',
    [switch]$NoTask,
    [switch]$NoStart,
    [switch]$SkipVerify,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Bundle = [IO.Path]::GetFullPath($PSScriptRoot)
$TaskName = 'Tsubasa-Sharp Server'
$MarkerName = '.tsubasa-server-marker'
$MarkerText = 'tsubasa-sharp-server-install v1'

function Test-BundleChecksums {
    param([string]$Root)
    $sums = Join-Path $Root 'SHA256SUMS'
    if (-not (Test-Path -LiteralPath $sums -PathType Leaf)) { throw "SHA256SUMS is missing from the bundle: $sums" }
    $rootFull = [IO.Path]::GetFullPath($Root).TrimEnd('\') + '\'
    $count = 0
    foreach ($line in [IO.File]::ReadAllLines($sums)) {
        if ($line.Length -eq 0) { continue }
        $m = [regex]::Match($line, '^([0-9a-f]{64})  (.+)$')
        if (-not $m.Success) { throw "SHA256SUMS has an invalid line: $line" }
        $expected = $m.Groups[1].Value
        $rel = $m.Groups[2].Value
        if ($rel.StartsWith('/') -or $rel.StartsWith('\') -or $rel.Contains(':')) { throw "Unsafe path in SHA256SUMS: $rel" }
        $parts = @($rel -split '[\\/]')
        if ($parts -contains '..' -or $parts -contains '') { throw "Unsafe path in SHA256SUMS: $rel" }
        $full = [IO.Path]::GetFullPath((Join-Path $Root $rel))
        if (-not $full.StartsWith($rootFull, [StringComparison]::OrdinalIgnoreCase)) { throw "Path escapes the bundle: $rel" }
        if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { throw "File listed in SHA256SUMS is missing: $rel" }
        $actual = (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $expected) { throw "SHA-256 mismatch for $rel" }
        $count++
    }
    if ($count -lt 1) { throw 'SHA256SUMS contains no entries' }
    Write-Host "SHA256SUMS: verified $count files"
}

foreach ($required in @('tsubasa-sharp.exe', 'VERSION', 'SHA256SUMS', 'install-server.ps1', 'uninstall-server.ps1')) {
    if (-not (Test-Path -LiteralPath (Join-Path $Bundle $required) -PathType Leaf)) {
        throw "Bundle is missing $required; extract the complete server archive first"
    }
}
$version = ([IO.File]::ReadAllText((Join-Path $Bundle 'VERSION'))).Trim()
if ($version.Length -eq 0) { throw 'Bundle VERSION file is empty' }

if (-not $SkipVerify) { Test-BundleChecksums -Root $Bundle } else { Write-Warning 'Skipping SHA256SUMS verification (-SkipVerify)' }

if (-not $InstallDir) { $InstallDir = Join-Path $env:LOCALAPPDATA 'Programs\Tsubasa-Sharp\server' }
$InstallDir = [IO.Path]::GetFullPath($InstallDir)
if ($InstallDir -eq [IO.Path]::GetPathRoot($InstallDir)) { throw 'Refusing to install into a filesystem root' }
if (Test-Path -LiteralPath $InstallDir) {
    if (-not (Test-Path -LiteralPath $InstallDir -PathType Container)) { throw "InstallDir exists and is not a directory: $InstallDir" }
    $existing = @(Get-ChildItem -LiteralPath $InstallDir -Force)
    if ($existing.Count -gt 0 -and -not $Force -and -not (Test-Path -LiteralPath (Join-Path $InstallDir $MarkerName) -PathType Leaf)) {
        throw "InstallDir is not empty and is not a Tsubasa-Sharp server directory: $InstallDir (pass -Force to replace it)"
    }
}

$task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
if ($null -ne $task) {
    try { Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue } catch { }
    Start-Sleep -Milliseconds 800
}

$Current = Join-Path $InstallDir 'current'
New-Item -ItemType Directory -Force -Path $Current | Out-Null
foreach ($item in @(Get-ChildItem -LiteralPath $Bundle -File)) {
    Copy-Item -LiteralPath $item.FullName -Destination (Join-Path $Current $item.Name) -Force
}
# Keep the Wintun license and provenance beside the bundled DLL in Windows server installs.
$wintunDir = Join-Path $Bundle 'wintun'
if (Test-Path -LiteralPath $wintunDir -PathType Container) {
    $targetWintun = Join-Path $Current 'wintun'
    if (Test-Path -LiteralPath $targetWintun) { Remove-Item -LiteralPath $targetWintun -Recurse -Force }
    Copy-Item -LiteralPath $wintunDir -Destination $targetWintun -Recurse -Force
}
$exe = Join-Path $Current 'tsubasa-sharp.exe'
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Installed payload is missing tsubasa-sharp.exe: $exe" }
$stateDir = Join-Path $InstallDir 'state'
New-Item -ItemType Directory -Force -Path $stateDir | Out-Null
$stateFile = Join-Path $stateDir 'status.json'

if (-not $ConfigPath) { $ConfigPath = Join-Path $InstallDir 'server.json' }
$ConfigPath = [IO.Path]::GetFullPath($ConfigPath)
$newConfig = -not (Test-Path -LiteralPath $ConfigPath -PathType Leaf)
if ($newConfig) {
    $configDir = Split-Path -Path $ConfigPath -Parent
    if ($configDir) { New-Item -ItemType Directory -Force -Path $configDir | Out-Null }
    Write-Host "Creating server config $ConfigPath (the share URI printed below contains the server password; keep it private)"
    $setup = @('setup', 'server', '--port', "$Port", '--config', $ConfigPath)
    if ($Listen) { $setup += @('--listen', $Listen) }
    if ($HostName) { $setup += @('--host', $HostName) }
    & $exe @setup
    if ($LASTEXITCODE -ne 0) { throw "tsubasa-sharp setup server failed with exit code $LASTEXITCODE" }
    if (-not (Test-Path -LiteralPath $ConfigPath -PathType Leaf)) { throw "setup server did not create $ConfigPath" }
} else {
    try { $null = Get-Content -LiteralPath $ConfigPath -Raw | ConvertFrom-Json } catch { throw "Existing config is not valid JSON: $ConfigPath ($($_.Exception.Message))" }
    Write-Host "Existing config kept: $ConfigPath"
}

[IO.File]::WriteAllText((Join-Path $InstallDir $MarkerName), "$MarkerText`n")
Copy-Item -LiteralPath (Join-Path $Current 'uninstall-server.ps1') -Destination (Join-Path $InstallDir 'uninstall-server.ps1') -Force
Copy-Item -LiteralPath (Join-Path $Current 'install-server.ps1') -Destination (Join-Path $InstallDir 'install-server.ps1') -Force

$registered = $false
if ($NoTask) {
    Write-Host 'Scheduled Task not registered (-NoTask). Run the server manually:'
    Write-Host "  `"$exe`" serve --config `"$ConfigPath`" --state-file `"$stateFile`""
} else {
    $userId = "$env:USERDOMAIN\$env:USERNAME"
    $action = New-ScheduledTaskAction -Execute $exe -Argument "serve --config `"$ConfigPath`" --state-file `"$stateFile`"" -WorkingDirectory $Current
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $userId
    $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero)
    $principal = New-ScheduledTaskPrincipal -UserId $userId -LogonType Interactive -RunLevel Limited
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Description 'Tsubasa-Sharp server (per-user background task)' -Force | Out-Null
    $registered = $true
    if (-not $NoStart) {
        Start-ScheduledTask -TaskName $TaskName
        Start-Sleep -Seconds 2
        $task = Get-ScheduledTask -TaskName $TaskName
        Write-Host "Scheduled task state: $($task.State) (task name: $TaskName)"
    }
}

Write-Host "Installed Tsubasa-Sharp server $version"
Write-Host "  payload: $Current"
Write-Host "  config:  $ConfigPath"
Write-Host "  state:   $stateFile"
Write-Host 'Next steps:'
Write-Host '  1. Share the server URI printed by setup server only with people who should connect.'
Write-Host '  2. Check the task with: Get-ScheduledTask -TaskName "Tsubasa-Sharp Server"; Get-Content "<state file>"'
Write-Host "  3. If clients connect from other hosts, allow UDP port $Port in Windows Firewall yourself."
Write-Host '  4. Uninstall: powershell -ExecutionPolicy Bypass -File "<InstallDir>\uninstall-server.ps1"'
Write-Host 'Notes: this is a per-user Scheduled Task at logon, not a Windows SCM service; no firewall rules were changed.'
if ($registered) { Write-Host 'A console window for the background server may stay visible while it runs.' }
