#Requires -Version 5.1
<#
.SYNOPSIS
  Removes Tsubasa-Sharp server installed by install-server.ps1.
.DESCRIPTION
  Stops and deletes the Windows service "TsubasaSharpServer" when present,
  removes the legacy Scheduled Task "Tsubasa-Sharp Server" when present,
  deletes the installed payload, state files and staging leftovers, and keeps
  the server config unless -PurgeConfig is passed. Only directories with the
  Tsubasa-Sharp server marker are touched. Removing a service install or any
  install while the Windows service exists requires an elevated prompt.
.PARAMETER InstallDir
  Install directory. Defaults to the directory that contains the marker next to
  this script or its parent, else an existing service install under ProgramData,
  else an existing legacy install under %LOCALAPPDATA%\Programs.
.PARAMETER PurgeConfig
  Also delete server.json (it contains the server password and share URI data).
#>
[CmdletBinding()]
param(
    [string]$InstallDir = '',
    [switch]$PurgeConfig
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ServiceName = 'TsubasaSharpServer'
$TaskName = 'Tsubasa-Sharp Server'
$MarkerName = '.tsubasa-server-marker'

function Test-IsAdministrator {
    $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object System.Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Wait-ServiceStatus {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$Expected,
        [int]$TimeoutSeconds = 30
    )
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ($true) {
        $svc = Get-Service -Name $Name -ErrorAction SilentlyContinue
        if ($null -eq $svc) { throw "Windows service '$Name' disappeared while waiting for $Expected" }
        if ([string]$svc.Status -eq $Expected) { return }
        if ((Get-Date) -ge $deadline) { throw "Windows service '$Name' did not reach $Expected within $TimeoutSeconds seconds (current: $([string]$svc.Status))" }
        Start-Sleep -Milliseconds 250
    }
}

function Wait-ServiceRemoved {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [int]$TimeoutSeconds = 15
    )
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ($true) {
        if ($null -eq (Get-Service -Name $Name -ErrorAction SilentlyContinue)) { return }
        if ((Get-Date) -ge $deadline) { throw "Windows service '$Name' was not removed within $TimeoutSeconds seconds" }
        Start-Sleep -Milliseconds 250
    }
}

function Remove-TsubasaService {
    $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($null -eq $svc) {
        Write-Host "Windows service not present: $ServiceName"
        return
    }
    $status = [string]$svc.Status
    if ($status -ne 'Stopped') {
        & sc.exe stop $ServiceName | Out-Null
        $stopExit = $LASTEXITCODE
        if ($stopExit -ne 0 -and $stopExit -ne 1060 -and $stopExit -ne 1062) {
            throw "sc.exe stop $ServiceName failed with exit code $stopExit"
        }
        Wait-ServiceStatus -Name $ServiceName -Expected 'Stopped' -TimeoutSeconds 30
    }
    if ($null -eq (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) {
        Write-Host "Removed Windows service: $ServiceName"
        return
    }
    & sc.exe delete $ServiceName | Out-Null
    $deleteExit = $LASTEXITCODE
    if ($deleteExit -ne 0 -and $deleteExit -ne 1060 -and $deleteExit -ne 1072) {
        throw "sc.exe delete $ServiceName failed with exit code $deleteExit"
    }
    Wait-ServiceRemoved -Name $ServiceName -TimeoutSeconds 15
    Write-Host "Removed Windows service: $ServiceName"
}

function Wait-ScheduledTaskStopped {
    param([int]$TimeoutSeconds = 10)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
        if ($null -eq $task -or [string]$task.State -ne 'Running') { return }
        Start-Sleep -Milliseconds 200
    }
    throw "Scheduled Task '$TaskName' did not stop within $TimeoutSeconds seconds"
}

function Remove-LegacyTask {
    $task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    if ($null -eq $task) {
        Write-Host "Scheduled Task not present: $TaskName"
        return
    }
    if ([string]$task.State -eq 'Running') {
        Stop-ScheduledTask -TaskName $TaskName -ErrorAction Stop
        Wait-ScheduledTaskStopped -TimeoutSeconds 10
    }
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction Stop
    Write-Host "Removed legacy Scheduled Task: $TaskName"
}

$localAppData = $env:LOCALAPPDATA
if (-not $localAppData) { $localAppData = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData) }
$programDataRoot = $env:ProgramData
if (-not $programDataRoot) { $programDataRoot = [Environment]::GetFolderPath([Environment+SpecialFolder]::CommonApplicationData) }
$legacyInstallDir = [IO.Path]::GetFullPath((Join-Path $localAppData 'Programs\Tsubasa-Sharp\server')).TrimEnd('\')
$serviceInstallDir = [IO.Path]::GetFullPath((Join-Path $programDataRoot 'Tsubasa-Sharp\server')).TrimEnd('\')

if (-not $InstallDir) {
    $scriptParent = Split-Path -Path $PSScriptRoot -Parent
    foreach ($candidate in @($PSScriptRoot, $scriptParent)) {
        if ($candidate -and (Test-Path -LiteralPath (Join-Path $candidate $MarkerName) -PathType Leaf)) { $InstallDir = $candidate; break }
    }
    if (-not $InstallDir) {
        foreach ($candidate in @($serviceInstallDir, $legacyInstallDir)) {
            if (Test-Path -LiteralPath (Join-Path $candidate $MarkerName) -PathType Leaf) { $InstallDir = $candidate; break }
        }
    }
    if (-not $InstallDir) { $InstallDir = $serviceInstallDir }
}
$InstallDir = [IO.Path]::GetFullPath($InstallDir)
if ($InstallDir.Equals([IO.Path]::GetPathRoot($InstallDir), [StringComparison]::OrdinalIgnoreCase)) { throw 'Refusing to uninstall a filesystem root' }
$InstallDir = $InstallDir.TrimEnd('\')
if (-not (Test-Path -LiteralPath (Join-Path $InstallDir $MarkerName) -PathType Leaf)) {
    throw "Refusing to uninstall: $InstallDir has no Tsubasa-Sharp server marker ($MarkerName). Checked the service install under $serviceInstallDir and legacy install under $legacyInstallDir."
}

$isServiceInstallDir = $InstallDir.Equals($serviceInstallDir, [StringComparison]::OrdinalIgnoreCase)
$existingService = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (($isServiceInstallDir -or $null -ne $existingService) -and -not (Test-IsAdministrator)) {
    throw 'Removing the Tsubasa-Sharp Windows service installation requires an elevated PowerShell prompt (Run as Administrator).'
}

Remove-TsubasaService
Remove-LegacyTask

foreach ($sub in @('current', 'state')) {
    $path = Join-Path $InstallDir $sub
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
}
if (Test-Path -LiteralPath $InstallDir -PathType Container) {
    foreach ($leftover in @(Get-ChildItem -LiteralPath $InstallDir -Force -Directory | Where-Object { $_.Name.StartsWith('.incoming-') -or $_.Name.StartsWith('.backup-') })) {
        Remove-Item -LiteralPath $leftover.FullName -Recurse -Force
    }
}
foreach ($name in @('uninstall-server.ps1', 'install-server.ps1', 'README.txt', 'BUILD-INFO.txt', 'VERSION', 'SHA256SUMS', $MarkerName)) {
    $path = Join-Path $InstallDir $name
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
}
$config = Join-Path $InstallDir 'server.json'
if ($PurgeConfig) {
    if (Test-Path -LiteralPath $config) { Remove-Item -LiteralPath $config -Force; Write-Host "Removed config: $config" }
} elseif (Test-Path -LiteralPath $config) {
    Write-Host "Config kept (pass -PurgeConfig to remove it): $config"
}
if ((Test-Path -LiteralPath $InstallDir) -and -not @(Get-ChildItem -LiteralPath $InstallDir -Force)) {
    Remove-Item -LiteralPath $InstallDir -Force
}
Write-Host "Uninstalled Tsubasa-Sharp server from $InstallDir"
