#Requires -Version 5.1
<#
.SYNOPSIS
  Removes the per-user Tsubasa-Sharp server installed by install-server.ps1.
.DESCRIPTION
  Stops and removes the Scheduled Task "Tsubasa-Sharp Server", deletes the
  installed payload and state files, and keeps the server config unless
  -PurgeConfig is passed. Only directories with the Tsubasa-Sharp server marker
  are touched.
.PARAMETER InstallDir
  Install directory. Defaults to the directory that contains the marker next to
  this script or its parent, else %LOCALAPPDATA%\Programs\Tsubasa-Sharp\server.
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
$TaskName = 'Tsubasa-Sharp Server'
$MarkerName = '.tsubasa-server-marker'

if (-not $InstallDir) {
    foreach ($candidate in @($PSScriptRoot, (Split-Path -Path $PSScriptRoot -Parent))) {
        if ($candidate -and (Test-Path -LiteralPath (Join-Path $candidate $MarkerName) -PathType Leaf)) { $InstallDir = $candidate; break }
    }
    if (-not $InstallDir) { $InstallDir = Join-Path $env:LOCALAPPDATA 'Programs\Tsubasa-Sharp\server' }
}
$InstallDir = [IO.Path]::GetFullPath($InstallDir)
if ($InstallDir -eq [IO.Path]::GetPathRoot($InstallDir)) { throw 'Refusing to uninstall a filesystem root' }
if (-not (Test-Path -LiteralPath (Join-Path $InstallDir $MarkerName) -PathType Leaf)) {
    throw "Refusing to uninstall: $InstallDir has no Tsubasa-Sharp server marker ($MarkerName)"
}

$task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
if ($null -ne $task) {
    try { Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue } catch { }
    Start-Sleep -Milliseconds 800
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
    Write-Host "Removed Scheduled Task: $TaskName"
} else {
    Write-Host "Scheduled Task not present: $TaskName"
}

foreach ($sub in @('current', 'state')) {
    $path = Join-Path $InstallDir $sub
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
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
