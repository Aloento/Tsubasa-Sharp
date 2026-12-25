#Requires -Version 5.1
<#
.SYNOPSIS
  Per-user installer for Tsubasa-Sharp for Windows (no administrator rights).
.DESCRIPTION
  Installs the bundled CLI and Avalonia desktop app under the current user profile,
  verifies SHA256SUMS, optionally adds the CLI to the user PATH and creates
  Start Menu / Desktop shortcuts. Installs from a per-user registry entry under HKCU.
.PARAMETER InstallDir
  Target directory. Defaults to %LOCALAPPDATA%\Programs\Tsubasa-Sharp.
.PARAMETER NoPath
  Do not add the bundled cli directory to the current user PATH.
.PARAMETER NoShortcuts
  Do not create Start Menu or Desktop shortcuts.
.PARAMETER NoRegistry
  Do not add the current-user Apps & Features uninstall entry.
.PARAMETER SkipVerify
  Skip SHA256SUMS verification (not recommended).
.PARAMETER Force
  Replace an existing non-Tsubasa-Sharp directory at InstallDir.
#>
[CmdletBinding()]
param(
    [string]$InstallDir = '',
    [switch]$NoPath,
    [switch]$NoShortcuts,
    [switch]$SkipVerify,
    [switch]$NoRegistry,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Bundle = [IO.Path]::GetFullPath($PSScriptRoot)
$MarkerName = '.tsubasa-install-marker'
$MarkerText = 'tsubasa-sharp-install v1'
$ShortcutName = 'Tsubasa-Sharp.lnk'
$RegistryKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Tsubasa-Sharp'

function Test-TsubasaInstallDirectory {
    param([string]$Directory)
    $marker = Join-Path $Directory $MarkerName
    if (-not (Test-Path -LiteralPath $marker -PathType Leaf)) { return $false }
    try {
        return ((Get-Content -LiteralPath $marker -Raw) -match 'tsubasa-sharp-install')
    } catch { return $false }
}

function Test-BundleChecksums {
    param([string]$Root)
    $sums = Join-Path $Root 'SHA256SUMS'
    if (-not (Test-Path -LiteralPath $sums -PathType Leaf)) { throw "SHA256SUMS is missing from the bundle: $sums" }
    $rootFull = [IO.Path]::GetFullPath($Root).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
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

function Add-UserPathEntry {
    param([string]$Directory)
    $current = [Environment]::GetEnvironmentVariable('Path', 'User')
    $entries = @()
    if ($null -ne $current -and $current.Length -gt 0) {
        $entries = @($current -split ';' | Where-Object { $_.Length -gt 0 })
    }
    $normalized = $Directory.TrimEnd('\')
    foreach ($entry in $entries) {
        if ($entry.TrimEnd('\').Equals($normalized, [StringComparison]::OrdinalIgnoreCase)) {
            Write-Host "User PATH already contains $Directory"
            return
        }
    }
    $next = (@($entries) + @($Directory)) -join ';'
    [Environment]::SetEnvironmentVariable('Path', $next, 'User')
    Write-Host "Added $Directory to the user PATH; open a new terminal to use tsubasa-sharp"
}

function New-TsubasaShortcut {
    param([string]$ShortcutPath, [string]$TargetPath, [string]$WorkingDirectory)
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($ShortcutPath)
    $shortcut.TargetPath = $TargetPath
    $shortcut.WorkingDirectory = $WorkingDirectory
    $shortcut.Description = 'Tsubasa-Sharp desktop app'
    $shortcut.IconLocation = "$TargetPath,0"
    $shortcut.Save()
    Write-Host "Created shortcut $ShortcutPath"
}

foreach ($required in @('cli', 'app', 'VERSION', 'uninstall.ps1', 'SHA256SUMS')) {
    $path = Join-Path $Bundle $required
    if (-not (Test-Path -LiteralPath $path)) { throw "Bundle is missing $required; extract the complete installer zip first" }
}
$cliExe = Join-Path $Bundle 'cli\tsubasa-sharp.exe'
$appExe = Join-Path $Bundle 'app\TsubasaSharp.App.Avalonia.exe'
foreach ($exe in @($cliExe, $appExe)) {
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Bundle is missing $exe" }
}
$version = ([IO.File]::ReadAllText((Join-Path $Bundle 'VERSION'))).Trim()
if ($version.Length -eq 0) { throw 'Bundle VERSION file is empty' }

if (-not $SkipVerify) { Test-BundleChecksums -Root $Bundle } else { Write-Warning 'Skipping SHA256SUMS verification (-SkipVerify)' }

if ($InstallDir.Length -eq 0) {
    if (-not $env:LOCALAPPDATA) { throw 'LOCALAPPDATA is not set; pass -InstallDir explicitly' }
    $InstallDir = Join-Path $env:LOCALAPPDATA 'Programs\Tsubasa-Sharp'
}
$target = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
if ($target.Length -eq 0 -or [IO.Path]::GetPathRoot($target).TrimEnd('\') -eq $target) { throw 'Refusing to install into a drive root' }
if ($target.Equals($Bundle, [StringComparison]::OrdinalIgnoreCase)) { throw 'InstallDir must differ from the extracted bundle directory' }

if (Test-Path -LiteralPath $target) {
    if (-not (Test-Path -LiteralPath $target -PathType Container)) { throw "InstallDir exists and is not a directory: $target" }
    $existing = Test-TsubasaInstallDirectory -Directory $target
    $hasEntries = @(Get-ChildItem -LiteralPath $target -Force).Count -gt 0
    if (-not $existing -and $hasEntries) {
        if (-not $Force) { throw "InstallDir is not empty and is not a Tsubasa-Sharp install: $target (use -InstallDir or -Force)" }
        foreach ($owned in @('cli', 'app', 'install.ps1', 'uninstall.ps1', 'VERSION', 'README.txt', 'BUILD-INFO.txt', 'SHA256SUMS', $MarkerName)) {
            $candidate = Join-Path $target $owned
            if (Test-Path -LiteralPath $candidate) { Remove-Item -LiteralPath $candidate -Recurse -Force }
        }
    }
} else {
    New-Item -ItemType Directory -Path $target -Force | Out-Null
}

foreach ($dirName in @('cli', 'app')) {
    $dest = Join-Path $target $dirName
    if (Test-Path -LiteralPath $dest) { Remove-Item -LiteralPath $dest -Recurse -Force }
    Copy-Item -LiteralPath (Join-Path $Bundle $dirName) -Destination $dest -Recurse -Force
}
foreach ($fileName in @('install.ps1', 'uninstall.ps1', 'VERSION', 'README.txt', 'BUILD-INFO.txt', 'SHA256SUMS')) {
    Copy-Item -LiteralPath (Join-Path $Bundle $fileName) -Destination (Join-Path $target $fileName) -Force
}
[IO.File]::WriteAllText((Join-Path $target $MarkerName), "$MarkerText`n", (New-Object System.Text.UTF8Encoding($false)))

$installedCli = Join-Path $target 'cli\tsubasa-sharp.exe'
$installedApp = Join-Path $target 'app\TsubasaSharp.App.Avalonia.exe'
if (-not (Test-Path -LiteralPath $installedCli -PathType Leaf)) { throw "Installation failed: $installedCli is missing" }
if (-not (Test-Path -LiteralPath $installedApp -PathType Leaf)) { throw "Installation failed: $installedApp is missing" }

if (-not $NoPath) { Add-UserPathEntry -Directory (Join-Path $target 'cli') }

if (-not $NoShortcuts) {
    $desktop = [Environment]::GetFolderPath('Desktop')
    $programs = [Environment]::GetFolderPath('Programs')
    if ($desktop.Length -gt 0 -and (Test-Path -LiteralPath $desktop -PathType Container)) {
        New-TsubasaShortcut -ShortcutPath (Join-Path $desktop $ShortcutName) -TargetPath $installedApp -WorkingDirectory (Join-Path $target 'app')
    }
    if ($programs.Length -gt 0 -and (Test-Path -LiteralPath $programs -PathType Container)) {
        New-TsubasaShortcut -ShortcutPath (Join-Path $programs $ShortcutName) -TargetPath $installedApp -WorkingDirectory (Join-Path $target 'app')
    }
}

if (-not $NoRegistry) {
    if (-not (Test-Path -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall')) {
        New-Item -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall' -Force | Out-Null
    }
    New-Item -Path $RegistryKey -Force | Out-Null
    $uninstall = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$(Join-Path $target 'uninstall.ps1')`""
    $properties = @{
        DisplayName = 'Tsubasa-Sharp';
        DisplayVersion = $version;
        Publisher = 'Tsubasa-Sharp';
        InstallLocation = $target;
        DisplayIcon = $installedApp;
        UninstallString = $uninstall;
        NoModify = 1;
        NoRepair = 1;
    }
    foreach ($propertyName in $properties.Keys) {
        New-ItemProperty -Path $RegistryKey -Name $propertyName -Value $properties[$propertyName] -PropertyType ($(if ($properties[$propertyName] -is [int]) { 'DWord' } else { 'String' })) -Force | Out-Null
    }
}

Write-Host ''
Write-Host "Installed Tsubasa-Sharp $version (per-user; no administrator rights required)"
Write-Host "  Directory: $target"
Write-Host "  CLI:       $installedCli"
Write-Host "  Desktop:   $installedApp"
Write-Host '  This build is not Authenticode-signed; Windows SmartScreen may show a warning.'
Write-Host '  Uninstall with the Apps & Features entry or: powershell -File "<directory>\uninstall.ps1"'
