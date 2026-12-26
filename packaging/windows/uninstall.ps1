#Requires -Version 5.1
<#
.SYNOPSIS
  Uninstalls a per-user Tsubasa-Sharp installation created by install.ps1.
.DESCRIPTION
  Removes the owned cli/app directories, shortcuts, HKCU uninstall entry and the
  cli entry in the user PATH. Refuses to delete a directory without the install
  marker unless -Force is passed. Only known owned paths are removed (with or
  without the marker); unrelated files in the install directory are preserved
  and the directory itself is removed only when empty.
  -NoShortcuts, -NoRegistry and -NoPath skip those integration side effects
  while still removing the owned installation files (safe for tests/partial uninstall).
.PARAMETER InstallDir
  Install directory. Defaults to %LOCALAPPDATA%\Programs\Tsubasa-Sharp.
.PARAMETER Force
  Allow removal of known owned files even when the install marker is missing.
.PARAMETER NoShortcuts
  Do not remove Desktop or Start Menu shortcuts.
.PARAMETER NoRegistry
  Do not remove the current-user uninstall registry entry.
.PARAMETER NoPath
  Do not edit the current-user PATH.
#>
[CmdletBinding()]
param(
    [string]$InstallDir = '',
    [switch]$Force,
    [switch]$NoShortcuts,
    [switch]$NoRegistry,
    [switch]$NoPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$MarkerName = '.tsubasa-install-marker'
$ShortcutName = 'Tsubasa-Sharp.lnk'
$RegistryKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Tsubasa-Sharp'

if ($InstallDir.Length -eq 0) {
    if (-not $env:LOCALAPPDATA) { throw 'LOCALAPPDATA is not set; pass -InstallDir explicitly' }
    $InstallDir = Join-Path $env:LOCALAPPDATA 'Programs\Tsubasa-Sharp'
}
$target = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
if ($target.Length -eq 0 -or [IO.Path]::GetPathRoot($target).TrimEnd('\') -eq $target) { throw 'Refusing to uninstall a drive root' }

if (-not (Test-Path -LiteralPath $target)) {
    Write-Host "Tsubasa-Sharp is not installed at $target (nothing to remove)"
    exit 0
}
if (-not (Test-Path -LiteralPath $target -PathType Container)) { throw "InstallDir is not a directory: $target" }

$marker = Join-Path $target $MarkerName
$hasMarker = $false
if (Test-Path -LiteralPath $marker -PathType Leaf) {
    try { $hasMarker = ((Get-Content -LiteralPath $marker -Raw) -match 'tsubasa-sharp-install') } catch { $hasMarker = $false }
}
if (-not $hasMarker -and -not $Force) {
    throw "Refusing to remove $target because it has no Tsubasa-Sharp install marker. Pass -Force to remove only known owned files."
}

$cliDir = (Join-Path $target 'cli').TrimEnd('\')
$desktop = [Environment]::GetFolderPath('Desktop')
$programs = [Environment]::GetFolderPath('Programs')
if (-not $NoShortcuts) {
    foreach ($folder in @($desktop, $programs)) {
        if ($folder.Length -eq 0) { continue }
        $shortcutPath = Join-Path $folder $ShortcutName
        if (-not (Test-Path -LiteralPath $shortcutPath -PathType Leaf)) { continue }
        $remove = $hasMarker
        try {
            $shell = New-Object -ComObject WScript.Shell
            $shortcut = $shell.CreateShortcut($shortcutPath)
            if ($shortcut.TargetPath.StartsWith($target, [StringComparison]::OrdinalIgnoreCase)) { $remove = $true }
        } catch {
            $remove = $hasMarker
        }
        if ($remove) {
            Remove-Item -LiteralPath $shortcutPath -Force
            Write-Host "Removed shortcut $shortcutPath"
        }
    }
}

if (-not $NoRegistry -and (Test-Path -LiteralPath $RegistryKey)) {
    Remove-Item -LiteralPath $RegistryKey -Recurse -Force
    Write-Host "Removed current-user uninstall entry Tsubasa-Sharp"
}

if (-not $NoPath) {
    $current = [Environment]::GetEnvironmentVariable('Path', 'User')
    if ($null -ne $current -and $current.Length -gt 0) {
        $entries = @($current -split ';' | Where-Object { $_.Length -gt 0 })
        $kept = @($entries | Where-Object { -not $_.TrimEnd('\').Equals($cliDir, [StringComparison]::OrdinalIgnoreCase) })
        if ($kept.Count -ne $entries.Count) {
            [Environment]::SetEnvironmentVariable('Path', ($kept -join ';'), 'User')
            Write-Host "Removed $cliDir from the user PATH; open a new terminal to pick up the change"
        }
    }
}

foreach ($owned in @('cli', 'app', 'install.ps1', 'uninstall.ps1', 'VERSION', 'README.txt', 'BUILD-INFO.txt', 'SHA256SUMS', $MarkerName)) {
    $candidate = Join-Path $target $owned
    if (Test-Path -LiteralPath $candidate) { Remove-Item -LiteralPath $candidate -Recurse -Force }
}
if ((Test-Path -LiteralPath $target) -and @(Get-ChildItem -LiteralPath $target -Force).Count -eq 0) {
    Remove-Item -LiteralPath $target -Force
    Write-Host "Removed $target"
} else {
    Write-Host "Removed known Tsubasa-Sharp files from $target (other files were left untouched)"
}

Write-Host 'Tsubasa-Sharp uninstall complete. User configuration and downloaded release files were not touched.'
