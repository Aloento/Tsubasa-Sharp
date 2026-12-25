[CmdletBinding()]
param(
    [string]$WorkDir = "",
    [string]$OutFile = "",
    [string]$UpstreamRef = "C:/CaChe/tsubasa-ref",
    [switch]$Check,
    [switch]$KeepWorkDir
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
$upstreamCommit = '808c8d6b231d4e1fc29f75843717d72ce63227ff'
$tmpRoot = [System.IO.Path]::GetFullPath((Join-Path $repoRoot 'benchmarks/tmp'))

if ([string]::IsNullOrWhiteSpace($WorkDir)) {
    $temp = Join-Path $tmpRoot 'tsubasa-oracle-autowire'
} else {
    $temp = [System.IO.Path]::GetFullPath($WorkDir)
}
$tempPrefix = $tmpRoot.TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
if (-not $temp.StartsWith($tempPrefix, [System.StringComparison]::OrdinalIgnoreCase) -or $temp -eq $tmpRoot) {
    throw "WorkDir must be beneath $tmpRoot so the script can safely recreate it."
}
if ([string]::IsNullOrWhiteSpace($OutFile)) {
    $outPath = Join-Path $repoRoot 'tests/TsubasaSharp.Carrier.Tests/Vectors/autowire-upstream-vectors.json'
} elseif ([System.IO.Path]::IsPathRooted($OutFile)) {
    $outPath = [System.IO.Path]::GetFullPath($OutFile)
} else {
    $outPath = [System.IO.Path]::GetFullPath((Join-Path $repoRoot $OutFile))
}

if (-not (Test-Path -LiteralPath $UpstreamRef)) {
    throw "Upstream git directory not found: $UpstreamRef"
}
& git -C $UpstreamRef cat-file -e "$upstreamCommit^{commit}"
if ($LASTEXITCODE -ne 0) {
    throw "Pinned upstream commit not found: $upstreamCommit"
}

if (Test-Path -LiteralPath $temp) {
    Remove-Item -LiteralPath $temp -Recurse -Force
}
New-Item -ItemType Directory -Path $temp -Force | Out-Null
$zip = Join-Path $tmpRoot ("tsubasa-oracle-autowire-" + [System.Guid]::NewGuid().ToString("N") + ".zip")
$generated = Join-Path $temp 'autowire-upstream-vectors.json'
$completed = $false
try {
    & git -C $UpstreamRef archive --format=zip "--output=$zip" $upstreamCommit
    if ($LASTEXITCODE -ne 0) {
        throw "git archive failed with exit code $LASTEXITCODE"
    }
    Expand-Archive -LiteralPath $zip -DestinationPath $temp -Force
    Remove-Item -LiteralPath $zip -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "autowire_oracle_test.go") -Destination (Join-Path $temp "relay/autowire_oracle_test.go") -Force

    Push-Location $temp
    try {
        $env:GOTOOLCHAIN = 'local'
        $goVersionOutput = (& go version).Trim()
        if ($LASTEXITCODE -ne 0) {
            throw "go version failed with exit code $LASTEXITCODE"
        }
        if ($goVersionOutput -notmatch 'go(\d+\.\d+(?:\.\d+)?)') {
            throw "Could not parse local Go version from: $goVersionOutput"
        }
        $localGo = $Matches[1]
        & go mod edit -go $localGo
        if ($LASTEXITCODE -ne 0) {
            throw "go mod edit failed with exit code $LASTEXITCODE"
        }
        Write-Output "Temporary upstream go.mod set to local $localGo; pinned upstream source untouched."
        $env:AUTOWIRE_VECTORS_OUT = $generated
        & go test ./relay -run TestGenerateM5AutoVectors -count=1 -v
        if ($LASTEXITCODE -ne 0) {
            throw "go test ./relay failed with exit code $LASTEXITCODE"
        }
    } finally {
        Pop-Location
    }

    if (-not (Test-Path -LiteralPath $generated)) {
        throw "Oracle did not write $generated"
    }
    $generatedHash = (Get-FileHash -LiteralPath $generated -Algorithm SHA256).Hash
    Write-Output "Generated vectors SHA256: $generatedHash"
    if (Test-Path -LiteralPath $outPath) {
        $existingHash = (Get-FileHash -LiteralPath $outPath -Algorithm SHA256).Hash
        Write-Output "Existing vectors SHA256:  $existingHash"
        if ($Check -and $existingHash -ne $generatedHash) {
            throw "Vector drift: regenerated hash $generatedHash differs from $outPath ($existingHash)."
        }
        if ($existingHash -eq $generatedHash) {
            Write-Output "Vector match: identical."
        } else {
            Write-Output "Vector match: differs; regenerated copy will replace the default vector."
        }
    } elseif ($Check) {
        throw "Vector file does not exist for -Check: $outPath"
    }
    if (-not $Check) {
        New-Item -ItemType Directory -Path (Split-Path -Parent $outPath) -Force | Out-Null
        Copy-Item -LiteralPath $generated -Destination $outPath -Force
        Write-Output "Wrote $outPath"
    }
    $completed = $true
} finally {
    if (Test-Path -LiteralPath $zip) {
        Remove-Item -LiteralPath $zip -Force
    }
    if ($completed -and -not $KeepWorkDir -and (Test-Path -LiteralPath $temp)) {
        Remove-Item -LiteralPath $temp -Recurse -Force
    }
}