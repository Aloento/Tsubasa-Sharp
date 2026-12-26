#Requires -Version 5.1
<#
.SYNOPSIS
  One-click Tsubasa-Sharp server installer for Windows (English).
.DESCRIPTION
  Works online (downloads the matching NativeAOT server archive and
  SHA256SUMS from GitHub Releases) or offline (put SHA256SUMS and
  tsubasa-sharp-<version>-win-<arch>.zip next to this script, or pass
  -ArchivePath). After SHA-256 verification it extracts the archive and runs
  its install-server.ps1, which copies the payload to ProgramData, creates the
  server config if missing and registers the auto-start Windows service
  "TsubasaSharpServer" (display name "Tsubasa-Sharp Server"). Installation
  requires an elevated prompt unless -NoService is passed.
.PARAMETER Version
  Release version without the leading v (default: latest GitHub release).
.PARAMETER Rid
  win-x64 or win-arm64 (default: detected from the current process architecture).
.PARAMETER ArchivePath
  Use this local server archive instead of downloading.
.PARAMETER InstallDir
  Passed to the bundled installer.
.PARAMETER Port
  UDP listen port for a new server config (default: 443). Passed to the bundled installer.
.PARAMETER Listen
  Listen address for a new server config, for example 0.0.0.0:443.
.PARAMETER HostName
  Advertised host in the share URI for a new server config.
.PARAMETER NoService
  Install files and config only; do not register a Windows service or Scheduled Task.
  -NoTask is accepted as a compatibility alias.
.PARAMETER NoStart
  Register the Windows service but do not start it.
.PARAMETER SkipVerify
  Skip SHA-256 verification (local development only).
#>
[CmdletBinding()]
param(
    [string]$Version = 'latest',
    [string]$Rid = '',
    [string]$ArchivePath = '',
    [string]$InstallDir = '',
    [int]$Port = 443,
    [string]$Listen = '',
    [string]$HostName = '',
    [Alias('NoTask')]
    [switch]$NoService,
    [switch]$NoStart,
    [switch]$SkipVerify
)

# Keep strict-mode and preference changes local when this script is piped into Invoke-Expression.
& {
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$Repo = 'Aloento/Tsubasa-Sharp'
$HasScriptFile = [bool]$PSScriptRoot
$ScriptDir = if ($HasScriptFile) { [IO.Path]::GetFullPath($PSScriptRoot) } else { [IO.Path]::GetFullPath((Get-Location).Path) }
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
    $request.UserAgent = 'tsubasa-sharp-installer'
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

if (-not $Rid) {
    $arch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
    if ($arch -eq 'Arm64') { $Rid = 'win-arm64' }
    elseif ($arch -eq 'X64') { $Rid = 'win-x64' }
    else { throw "Unsupported CPU architecture: $arch (pass -Rid win-x64 or win-arm64)" }
}
if ($Rid -notin @('win-x64', 'win-arm64')) { throw '-Rid must be win-x64 or win-arm64' }

$localArchive = $ArchivePath
if (-not $localArchive -and $HasScriptFile) {
    # Only a script file has a bundle directory; piped execution never guesses local archives from the current directory.
    if ($Version -eq 'latest') {
        $candidates = @(Get-ChildItem -LiteralPath $ScriptDir -File -Filter 'tsubasa-sharp-*.zip' -ErrorAction SilentlyContinue | Where-Object {
            $_.Name -match '^tsubasa-sharp-[0-9][0-9A-Za-z.+-]*-win-(x64|arm64)\.zip$' -and $_.Name.EndsWith("-$Rid.zip")
        })
        if ($candidates.Count -gt 1) { throw "Multiple local server archives found in $ScriptDir; pass -ArchivePath or -Version" }
        if ($candidates.Count -eq 1) { $localArchive = $candidates[0].FullName }
    } else {
        $candidate = Join-Path $ScriptDir "tsubasa-sharp-$Version-$Rid.zip"
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { $localArchive = $candidate }
    }
}

$work = Join-Path ([IO.Path]::GetTempPath()) ("tsubasa-server-install-" + [Guid]::NewGuid().ToString('N'))
try {
    try {
        [System.Net.ServicePointManager]::SecurityProtocol = [System.Net.ServicePointManager]::SecurityProtocol -bor [System.Net.SecurityProtocolType]::Tls12
    } catch { }
    $ProgressPreference = 'SilentlyContinue'
    Assert-ReleaseUrl $ReleaseBase 'TSUBASA_RELEASE_BASE_URL'
    Assert-ReleaseUrl $LatestUrl 'TSUBASA_LATEST_URL'
    New-Item -ItemType Directory -Path $work -Force | Out-Null
    if ($localArchive) {
        if (-not (Test-Path -LiteralPath $localArchive -PathType Leaf)) { throw "Archive not found: $localArchive" }
        $localArchive = [IO.Path]::GetFullPath($localArchive)
        $baseName = [IO.Path]::GetFileName($localArchive)
        if ($Version -eq 'latest') {
            if ($baseName -notmatch '^tsubasa-sharp-[0-9][0-9A-Za-z.+-]*-win-(x64|arm64)\.zip$') { throw "Cannot infer the version from $baseName; pass -Version" }
            $Version = $baseName -replace '^tsubasa-sharp-', '' -replace "-$Rid\.zip$", ''
        }
        if ($baseName -ne "tsubasa-sharp-$Version-$Rid.zip") { throw "Archive name $baseName does not match version $Version and RID $Rid" }
        Write-Host "Using local archive: $localArchive"
    } else {
        if ($Version -eq 'latest') {
            Write-Host 'Resolving the latest GitHub release...'
            $Version = Get-LatestVersion $LatestUrl
        }
        Assert-SemVer $Version
        $assetName = "tsubasa-sharp-$Version-$Rid.zip"
        $baseUrl = "$ReleaseBase/v$Version"
        Write-Host "Downloading $assetName from release v$Version..."
        Save-ReleaseFile "$baseUrl/$assetName" (Join-Path $work $assetName) $assetName
        Save-ReleaseFile "$baseUrl/SHA256SUMS" (Join-Path $work 'SHA256SUMS') 'SHA256SUMS'
        $localArchive = Join-Path $work $assetName
    }
    Assert-SemVer $Version

    $archiveLeaf = [IO.Path]::GetFileName($localArchive)
    if ($SkipVerify) {
        Write-Warning 'Skipping SHA-256 verification (-SkipVerify)'
    } else {
        $expected = $null
        $archiveDir = Split-Path -Path $localArchive -Parent
        foreach ($candidateSums in @((Join-Path $archiveDir 'SHA256SUMS'), (Join-Path $ScriptDir 'SHA256SUMS'))) {
            if (-not (Test-Path -LiteralPath $candidateSums -PathType Leaf)) { continue }
            foreach ($line in [IO.File]::ReadAllLines($candidateSums)) {
                $m = [regex]::Match($line, '^([0-9a-f]{64})  (.+)$')
                if ($m.Success -and $m.Groups[2].Value -eq $archiveLeaf) { $expected = $m.Groups[1].Value; break }
            }
            if ($expected) { break }
        }
        if (-not $expected) {
            $sidecar = "$localArchive.sha256"
            if (Test-Path -LiteralPath $sidecar -PathType Leaf) {
                $sideMatch = [regex]::Match([IO.File]::ReadAllText($sidecar), '^([0-9a-f]{64})  ')
                if ($sideMatch.Success) { $expected = $sideMatch.Groups[1].Value }
            }
        }
        if (-not $expected) { throw "No SHA-256 entry found for $archiveLeaf (SHA256SUMS or $archiveLeaf.sha256); pass -SkipVerify only for local development builds" }
        $actual = (Get-FileHash -LiteralPath $localArchive -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $expected) { throw "SHA-256 mismatch for $archiveLeaf" }
        Write-Host "SHA-256 verified: $archiveLeaf"
    }

    $stage = Join-Path $work 'payload'
    Expand-Archive -LiteralPath $localArchive -DestinationPath $stage -Force
    $installer = Join-Path $stage 'install-server.ps1'
    if (-not (Test-Path -LiteralPath $installer -PathType Leaf)) { throw "The archive does not contain install-server.ps1: $archiveLeaf" }
    $versionFile = Join-Path $stage 'VERSION'
    if (-not (Test-Path -LiteralPath $versionFile -PathType Leaf)) { throw "The archive does not contain VERSION: $archiveLeaf" }
    $archiveVersion = ([IO.File]::ReadAllText($versionFile)).Trim()
    Assert-SemVer $archiveVersion
    if ($archiveVersion -ne $Version) { throw "Archive VERSION ($archiveVersion) does not match requested version $Version" }
    Write-Host "Running the bundled installer for $Version ..."
    $installArgs = @{ InstallDir = $InstallDir; Port = $Port; NoTask = $NoService; NoStart = $NoStart }
    if ($Listen) { $installArgs['Listen'] = $Listen }
    if ($HostName) { $installArgs['HostName'] = $HostName }
    if ($SkipVerify) { $installArgs['SkipVerify'] = $true }
    & $installer @installArgs
    if (-not $?) { throw 'The bundled install-server.ps1 reported a failure' }
} finally {
    $ProgressPreference = $originalProgress
    if ($work -and (Test-Path -LiteralPath $work)) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
}

Write-Host "Tsubasa-Sharp server $Version installation finished."
}
