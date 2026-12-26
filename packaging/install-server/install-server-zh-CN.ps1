#Requires -Version 5.1
# Tsubasa-Sharp Windows 服务器一键安装脚本（简体中文）。
<#
.SYNOPSIS
  Tsubasa-Sharp Windows 服务器一键安装脚本（简体中文）。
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
    if (-not [Uri]::TryCreate($Value, [UriKind]::Absolute, [ref]$uri)) { throw "$Label 不是绝对 URL：$Value" }
    if ($uri.Scheme -ne 'https' -and -not ($uri.Scheme -eq 'http' -and $uri.IsLoopback)) {
        throw "$Label 必须使用 https（只有回环测试服务器允许明文 http）：$Value"
    }
}

function Assert-SemVer {
    param([string]$Value)
    if ($Value -notmatch $SemVerPattern) { throw "发布版本无效：$Value" }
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
        else { throw "无法解析最新发布 $Url：$($_.Exception.Message)" }
    }
    try {
        $status = [int]$response.StatusCode
        $location = [string]$response.Headers['Location']
    } finally {
        $response.Close()
    }
    if ($status -lt 300 -or $status -ge 400) { throw "期望 $Url 返回重定向，但得到 HTTP $status；请用 -Version 固定发布版本" }
    if (-not $location) { throw "$Url 没有返回重定向位置；请用 -Version 固定发布版本" }
    $locationUri = $null
    if (-not [Uri]::TryCreate($location, [UriKind]::Absolute, [ref]$locationUri)) {
        $baseUri = $null
        if (-not [Uri]::TryCreate($Url, [UriKind]::Absolute, [ref]$baseUri)) { throw "最新发布 URL 无效：$Url" }
        $locationUri = [Uri]::new($baseUri, $location)
    }
    $path = $locationUri.AbsolutePath.TrimEnd('/')
    $segments = $path.Split('/')
    $tag = [Uri]::UnescapeDataString($segments[$segments.Length - 1])
    if (-not $tag.StartsWith('v') -or $tag.Length -lt 2) { throw "$Url 返回了意外的发布标签（重定向到 $location）" }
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
            if ($attempt -ge 3) { throw "下载失败（已尝试 $attempt 次）：$Label ($Url)：$($_.Exception.Message)" }
            Start-Sleep -Seconds $attempt
        }
    }
}

if (-not $Rid) {
    $arch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
    if ($arch -eq 'Arm64') { $Rid = 'win-arm64' }
    elseif ($arch -eq 'X64') { $Rid = 'win-x64' }
    else { throw "不支持的 CPU 架构：$arch（请传 -Rid win-x64 或 win-arm64）" }
}
if ($Rid -notin @('win-x64', 'win-arm64')) { throw '-Rid 必须是 win-x64 或 win-arm64' }

$localArchive = $ArchivePath
if (-not $localArchive -and $HasScriptFile) {
    # 只有以脚本文件方式运行时才有脚本目录；通过管道执行时绝不从当前目录猜测本地压缩包。
    if ($Version -eq 'latest') {
        $candidates = @(Get-ChildItem -LiteralPath $ScriptDir -File -Filter 'tsubasa-sharp-*.zip' -ErrorAction SilentlyContinue | Where-Object {
            $_.Name -match '^tsubasa-sharp-[0-9][0-9A-Za-z.+-]*-win-(x64|arm64)\.zip$' -and $_.Name.EndsWith("-$Rid.zip")
        })
        if ($candidates.Count -gt 1) { throw "在 $ScriptDir 中找到多个本地服务器压缩包；请传 -ArchivePath 或 -Version" }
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
        if (-not (Test-Path -LiteralPath $localArchive -PathType Leaf)) { throw "找不到压缩包：$localArchive" }
        $localArchive = [IO.Path]::GetFullPath($localArchive)
        $baseName = [IO.Path]::GetFileName($localArchive)
        if ($Version -eq 'latest') {
            if ($baseName -notmatch '^tsubasa-sharp-[0-9][0-9A-Za-z.+-]*-win-(x64|arm64)\.zip$') { throw "无法从 $baseName 推断版本；请传 -Version" }
            $Version = $baseName -replace '^tsubasa-sharp-', '' -replace "-$Rid\.zip$", ''
        }
        if ($baseName -ne "tsubasa-sharp-$Version-$Rid.zip") { throw "压缩包名 $baseName 与版本 $Version 和 RID $Rid 不匹配" }
        Write-Host "使用本地压缩包：$localArchive"
    } else {
        if ($Version -eq 'latest') {
            Write-Host '正在解析最新 GitHub 发布...'
            $Version = Get-LatestVersion $LatestUrl
        }
        Assert-SemVer $Version
        $assetName = "tsubasa-sharp-$Version-$Rid.zip"
        $baseUrl = "$ReleaseBase/v$Version"
        Write-Host "正在从发布 v$Version 下载 $assetName..."
        Save-ReleaseFile "$baseUrl/$assetName" (Join-Path $work $assetName) $assetName
        Save-ReleaseFile "$baseUrl/SHA256SUMS" (Join-Path $work 'SHA256SUMS') 'SHA256SUMS'
        $localArchive = Join-Path $work $assetName
    }
    Assert-SemVer $Version

    $archiveLeaf = [IO.Path]::GetFileName($localArchive)
    if ($SkipVerify) {
        Write-Warning '跳过 SHA-256 校验（-SkipVerify）'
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
        if (-not $expected) { throw "在 SHA256SUMS 或 $archiveLeaf.sha256 中找不到 $archiveLeaf 的 SHA-256 记录；-SkipVerify 仅用于本地开发构建" }
        $actual = (Get-FileHash -LiteralPath $localArchive -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $expected) { throw "$archiveLeaf 的 SHA-256 不匹配" }
        Write-Host "SHA-256 校验通过：$archiveLeaf"
    }

    $stage = Join-Path $work 'payload'
    Expand-Archive -LiteralPath $localArchive -DestinationPath $stage -Force
    $installer = Join-Path $stage 'install-server.ps1'
    if (-not (Test-Path -LiteralPath $installer -PathType Leaf)) { throw "压缩包中没有 install-server.ps1：$archiveLeaf" }
    $versionFile = Join-Path $stage 'VERSION'
    if (-not (Test-Path -LiteralPath $versionFile -PathType Leaf)) { throw "压缩包中没有 VERSION：$archiveLeaf" }
    $archiveVersion = ([IO.File]::ReadAllText($versionFile)).Trim()
    Assert-SemVer $archiveVersion
    if ($archiveVersion -ne $Version) { throw "压缩包内 VERSION（$archiveVersion）与请求版本 $Version 不一致" }
    Write-Host "正在运行压缩包内的安装脚本（版本 $Version）..."
    $installArgs = @{ InstallDir = $InstallDir; Port = $Port; NoTask = $NoService; NoStart = $NoStart }
    if ($Listen) { $installArgs['Listen'] = $Listen }
    if ($HostName) { $installArgs['HostName'] = $HostName }
    if ($SkipVerify) { $installArgs['SkipVerify'] = $true }
    & $installer @installArgs
    if (-not $?) { throw '压缩包内的 install-server.ps1 报告失败' }
} finally {
    $ProgressPreference = $originalProgress
    if ($work -and (Test-Path -LiteralPath $work)) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
}

Write-Host "Tsubasa-Sharp 服务器 $Version 安装完成。"
}
