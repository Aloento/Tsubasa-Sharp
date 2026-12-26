#Requires -Version 5.1
<#
.SYNOPSIS
  One-click Tsubasa-Sharp desktop client installer for Windows.
.DESCRIPTION
  Downloads the matching desktop client archive and SHA256SUMS from GitHub
  Releases, verifies the archive, and runs its bundled install.ps1. The bundled
  installer owns the per-user layout and refuses to replace unrelated files.
  No administrator rights are required.
.PARAMETER Version
  Release version without the leading v (default: latest GitHub release).
.PARAMETER Rid
  win-x64 or win-arm64 (default: detected from the current process architecture).
.PARAMETER InstallDir
  Passed to the bundled installer.
.PARAMETER NoPath
  Passed to the bundled installer: do not update the user PATH.
.PARAMETER NoShortcuts
  Passed to the bundled installer: do not create shortcuts.
.PARAMETER NoRegistry
  Passed to the bundled installer: do not write the uninstall registry entry.
.PARAMETER SkipVerify
  Skip SHA-256 verification (local development only).
.PARAMETER Force
  Passed to the bundled installer when replacing a non-Tsubasa-Sharp directory.
#>
[CmdletBinding()]
param(
    [string]$Version = 'latest',
    [string]$Rid = '',
    [string]$InstallDir = '',
    [switch]$NoPath,
    [switch]$NoShortcuts,
    [switch]$NoRegistry,
    [switch]$SkipVerify,
    [switch]$Force
)

# Keep strict-mode and preference changes local when this script is piped into Invoke-Expression.
& {
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$Repo = 'Aloento/Tsubasa-Sharp'
$SemVerPattern = '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$'
if ($env:TSUBASA_VERSION -and $Version -eq 'latest') { $Version = [string]$env:TSUBASA_VERSION }
$Version = $Version.TrimStart('v')
$ReleaseBase = if ($env:TSUBASA_RELEASE_BASE_URL) { [string]$env:TSUBASA_RELEASE_BASE_URL } else { "https://github.com/$Repo/releases/download" }
$LatestUrl = if ($env:TSUBASA_LATEST_URL) { [string]$env:TSUBASA_LATEST_URL } else { "https://github.com/$Repo/releases/latest" }
$ReleaseBase = $ReleaseBase.TrimEnd('/')
$LatestUrl = $LatestUrl.TrimEnd('/')
$work = $null
$originalProgress = $ProgressPreference

function Assert-ReleaseUrl {
    param([string]$Value, [string]$Label)
    $uri = $null
    if (-not [Uri]::TryCreate($Value, [UriKind]::Absolute, [ref]$uri)) { throw "$Label is not an absolute URL: $Value" }
    if ($uri.Scheme -ne 'https' -and -not ($uri.Scheme -eq 'http' -and $uri.IsLoopback)) {
        throw "$Label must use https (plain http is allowed only for loopback test servers): $Value"
    }
}

function Assert-SemVer {
    param([string]$Value)
    if ($Value -notmatch $SemVerPattern) { throw "Invalid release version: $Value" }
}

function Get-LatestVersion {
    param([string]$Url)
    $request = [System.Net.HttpWebRequest]::Create($Url)
    $request.Method = 'GET'
    $request.AllowAutoRedirect = $false
    $request.UserAgent = 'tsubasa-sharp-bootstrap'
    $request.Timeout = 30000
    $response = $null
    try {
        $response = $request.GetResponse()
    } catch [System.Net.WebException] {
        if ($null -ne $_.Exception.Response) { $response = $_.Exception.Response }
        else { throw "Cannot resolve the latest release at $Url`: $($_.Exception.Message)" }
    }
    try {
        $status = [int]$response.StatusCode
        $location = [string]$response.Headers['Location']
    } finally {
        $response.Close()
    }
    if ($status -lt 300 -or $status -ge 400) { throw "Expected a redirect from $Url (HTTP $status); pass -Version to pin a release" }
    if (-not $location) { throw "No redirect location from $Url; pass -Version to pin a release" }
    $locationUri = $null
    if (-not [Uri]::TryCreate($location, [UriKind]::Absolute, [ref]$locationUri)) {
        $baseUri = $null
        if (-not [Uri]::TryCreate($Url, [UriKind]::Absolute, [ref]$baseUri)) { throw "Invalid latest URL: $Url" }
        $locationUri = [Uri]::new($baseUri, $location)
    }
    $path = $locationUri.AbsolutePath.TrimEnd('/')
    $segments = $path.Split('/')
    $tag = [Uri]::UnescapeDataString($segments[$segments.Length - 1])
    if (-not $tag.StartsWith('v') -or $tag.Length -lt 2) { throw "Unexpected release tag from $Url (redirected to $location)" }
    return $tag.Substring(1)
}

function Save-ReleaseFile {
    param([string]$Url, [string]$OutFile, [string]$Label)
    $attempt = 0
    while ($true) {
        $attempt++
        try {
            $current = $Url
            for ($hop = 0; $hop -le 6; $hop++) {
                $request = [System.Net.HttpWebRequest]::Create($current)
                $request.Method = 'GET'
                $request.AllowAutoRedirect = $false
                $request.UserAgent = 'tsubasa-sharp-installer'
                $request.Timeout = 30000
                $response = $null
                try {
                    $response = $request.GetResponse()
                } catch [System.Net.WebException] {
                    if ($null -ne $_.Exception.Response) { $response = $_.Exception.Response }
                    else { throw }
                }
                try {
                    $status = [int]$response.StatusCode
                    if ($status -ge 300 -and $status -lt 400) {
                        $location = [string]$response.Headers['Location']
                        if (-not $location) { throw "Redirect from $current has no Location header while downloading $Label" }
                        $next = [Uri]::new([Uri]::new($current), $location)
                        Assert-ReleaseUrl $next.AbsoluteUri "$Label redirect"
                        if ($hop -ge 6) { throw "Too many redirects while downloading $Label" }
                        $current = $next.AbsoluteUri
                        continue
                    }
                    if ($status -lt 200 -or $status -ge 300) { throw "Unexpected HTTP $status while downloading $Label" }
                    $body = $response.GetResponseStream()
                    try {
                        $file = [IO.File]::Create($OutFile)
                        try { $body.CopyTo($file) } finally { $file.Dispose() }
                    } finally { $body.Dispose() }
                    return
                } finally {
                    $response.Close()
                }
            }
        } catch {
            if ($attempt -ge 3) { throw "Download failed after $attempt attempts: $Label ($Url): $($_.Exception.Message)" }
            Start-Sleep -Seconds $attempt
        }
    }
}

try {
    try {
        [System.Net.ServicePointManager]::SecurityProtocol = [System.Net.ServicePointManager]::SecurityProtocol -bor [System.Net.SecurityProtocolType]::Tls12
    } catch { }
    $ProgressPreference = 'SilentlyContinue'
    Assert-ReleaseUrl $ReleaseBase 'TSUBASA_RELEASE_BASE_URL'
    Assert-ReleaseUrl $LatestUrl 'TSUBASA_LATEST_URL'
    if (-not $Rid) {
        $arch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
        if ($arch -eq 'Arm64') { $Rid = 'win-arm64' }
        elseif ($arch -eq 'X64') { $Rid = 'win-x64' }
        else { throw "Unsupported CPU architecture: $arch (pass -Rid win-x64 or win-arm64)" }
    }
    if ($Rid -notin @('win-x64', 'win-arm64')) { throw '-Rid must be win-x64 or win-arm64' }
    if ($Version -eq 'latest') {
        Write-Host 'Resolving the latest GitHub release...'
        $Version = Get-LatestVersion $LatestUrl
    }
    Assert-SemVer $Version
    $assetName = "tsubasa-sharp-client-$Version-$Rid.zip"
    $baseUrl = "$ReleaseBase/v$Version"
    $work = Join-Path ([IO.Path]::GetTempPath()) ("tsubasa-client-install-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $work -Force | Out-Null
    $archive = Join-Path $work $assetName
    $sums = Join-Path $work 'SHA256SUMS'
    Write-Host "Downloading $assetName from release v$Version..."
    Save-ReleaseFile "$baseUrl/$assetName" $archive $assetName
    Save-ReleaseFile "$baseUrl/SHA256SUMS" $sums 'SHA256SUMS'
    if ($SkipVerify) {
        Write-Warning 'Skipping SHA-256 verification (-SkipVerify)'
    } else {
        $expected = $null
        $entries = 0
        foreach ($line in [IO.File]::ReadAllLines($sums)) {
            $m = [regex]::Match($line, '^([0-9a-fA-F]{64})  (.+)$')
            if ($m.Success -and $m.Groups[2].Value -eq $assetName) {
                $entries++
                $expected = $m.Groups[1].Value.ToLowerInvariant()
            }
        }
        if ($entries -ne 1 -or -not $expected) { throw "SHA256SUMS must contain exactly one entry for $assetName" }
        $actual = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $expected) { throw "SHA-256 mismatch for $assetName" }
        Write-Host "SHA-256 verified: $assetName"
    }
    $stage = Join-Path $work 'payload'
    Expand-Archive -LiteralPath $archive -DestinationPath $stage -Force
    $installer = Join-Path $stage 'install.ps1'
    if (-not (Test-Path -LiteralPath $installer -PathType Leaf)) { throw "The archive does not contain install.ps1: $assetName" }
    $installArgs = @{ InstallDir = $InstallDir }
    if ($NoPath) { $installArgs['NoPath'] = $true }
    if ($NoShortcuts) { $installArgs['NoShortcuts'] = $true }
    if ($NoRegistry) { $installArgs['NoRegistry'] = $true }
    if ($SkipVerify) { $installArgs['SkipVerify'] = $true }
    if ($Force) { $installArgs['Force'] = $true }
    Write-Host "Running the bundled desktop installer for $Version..."
    & $installer @installArgs
    if (-not $?) { throw 'The bundled install.ps1 reported a failure' }
} finally {
    $ProgressPreference = $originalProgress
    if ($work -and (Test-Path -LiteralPath $work)) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
}

Write-Host "Tsubasa-Sharp desktop client $Version installation finished."
}
