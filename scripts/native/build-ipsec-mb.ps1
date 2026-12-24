#Requires -Version 7.0
<#
.SYNOPSIS
    Rebuild the checked-in Windows x64 Intel IPsec MB DLL used by the M0 AEAD backend.
.DESCRIPTION
    Clones (if absent) and pins intel/intel-ipsec-mb to the M0 commit, builds only the
    shared library with MinGW GCC + NASM + Ninja + CMake, then copies libIPSec_MB.dll
    and its two license texts into native/win-x64. This is a maintainer tool, not part
    of the normal dotnet build (the DLL is checked in; .NET falls back to BCL AesGcm
    when it is absent). See docs/dev/adr/crypto-libraries.md for versions and evidence.
.EXAMPLE
    pwsh -File scripts/native/build-ipsec-mb.ps1
.EXAMPLE
    pwsh -File scripts/native/build-ipsec-mb.ps1 -SkipBuild  # only copy/verify existing output
#>
[CmdletBinding()]
param(
    [string]$Ref = '9a691004278e34c85df42fe8902dbaf6564b2214',
    [string]$SourceDir = 'benchmarks/tmp/intel-ipsec-mb',
    [string]$BuildDir = '',
    [string]$OutDir = 'native/win-x64',
    [string]$CMake = '',
    [string]$Gcc = '',
    [string]$Ninja = '',
    [string]$Nasm = '',
    [string]$Perl = '',
    [switch]$SkipBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..' '..')).Path
function Resolve-RepoPath([string]$Path) {
    if ([System.IO.Path]::IsPathRooted($Path)) { return $Path }
    return (Join-Path $repoRoot $Path)
}
function Resolve-Tool([string]$Name, [string[]]$Candidates) {
    if ($Name) {
        $cmd = Get-Command $Name -ErrorAction SilentlyContinue
        if ($cmd) { return $cmd.Source }
        if (Test-Path -LiteralPath $Name) { return (Resolve-Path -LiteralPath $Name).Path }
        throw "Required tool not found: $Name"
    }
    $cmd = Get-Command $Candidates[0] -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    foreach ($candidate in $Candidates[1..($Candidates.Length - 1)]) {
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }
    throw "Required tool '$($Candidates[0])' was not found. Install it or pass its path explicitly."
}

$source = Resolve-RepoPath $SourceDir
$build = if ($BuildDir) { Resolve-RepoPath $BuildDir } else { Join-Path $source 'build-mingw2' }
$out = Resolve-RepoPath $OutDir
$cmakeExe = Resolve-Tool $CMake @('cmake', (Join-Path $env:USERPROFILE 'scoop/apps/cmake/current/bin/cmake.exe'))
$gccExe = Resolve-Tool $Gcc @('gcc', (Join-Path $env:USERPROFILE 'scoop/apps/mingw/current/bin/gcc.exe'))
$ninjaExe = Resolve-Tool $Ninja @('ninja', (Join-Path $env:USERPROFILE 'scoop/shims/ninja.exe'))
$perlExe = Resolve-Tool $Perl @('perl', (Join-Path $env:USERPROFILE 'scoop/apps/git/current/usr/bin/perl.exe'))
# Prefer the pinned NASM 2.16.03; scoop's NASM 3.02 was observed to crash on this source tree.
$localNasm = Join-Path $repoRoot 'benchmarks/tmp/nasm-2.16.03/nasm.exe'
$nasmExe = if ($Nasm) { Resolve-Tool $Nasm @() } elseif (Test-Path -LiteralPath $localNasm) { $localNasm } else { Resolve-Tool '' @('nasm') }

# MinGW's internal cc1/as/ld are resolved relative to gcc, but putting its bin first
# on PATH also lets Ninja/CMake invoke the matching compiler helpers.
$env:PATH = (Split-Path $gccExe) + ';' + $env:PATH

if (-not (Test-Path -LiteralPath (Join-Path $source '.git'))) {
    Write-Host "Cloning intel-ipsec-mb into $source"
    & git clone https://github.com/intel/intel-ipsec-mb.git $source
    if ($LASTEXITCODE -ne 0) { throw 'git clone failed' }
}
$head = (& git -C $source rev-parse HEAD 2>$null | Select-Object -First 1)
if ($head -ne $Ref) {
    & git -C $source fetch --depth 1 origin $Ref
    if ($LASTEXITCODE -ne 0) { throw "git fetch of $Ref failed" }
    & git -C $source checkout --detach $Ref
    if ($LASTEXITCODE -ne 0) { throw "git checkout of $Ref failed" }
    $head = (& git -C $source rev-parse HEAD).Trim()
    if ($head -ne $Ref) { throw "expected $Ref but checkout is $head" }
}

if (-not $SkipBuild) {
    Write-Host "Configuring with $cmakeExe / $gccExe / $nasmExe"
    & $cmakeExe -S $source -B $build -G Ninja `
        -DCMAKE_BUILD_TYPE=Release -DBUILD_LIBRARY_ONLY=ON -DBUILD_SHARED_LIBS=ON `
        "-DCMAKE_C_COMPILER=$($gccExe.Replace('\','/'))" `
        "-DCMAKE_ASM_NASM_COMPILER=$($nasmExe.Replace('\','/'))" `
        "-DPERL_EXECUTABLE=$($perlExe.Replace('\','/'))" `
        "-DCMAKE_MAKE_PROGRAM=$($ninjaExe.Replace('\','/'))"
    if ($LASTEXITCODE -ne 0) { throw 'CMake configure failed' }
    & $cmakeExe --build $build --parallel
    if ($LASTEXITCODE -ne 0) { throw 'CMake build failed' }
}

$dll = Get-ChildItem -LiteralPath $build -Recurse -Filter 'libIPSec_MB.dll' -File -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $dll) { throw "libIPSec_MB.dll not found under $build" }
New-Item -ItemType Directory -Force -Path $out | Out-Null
Copy-Item -LiteralPath $dll.FullName -Destination (Join-Path $out 'libIPSec_MB.dll') -Force
Copy-Item -LiteralPath (Join-Path $source 'LICENSE') -Destination (Join-Path $out 'LICENSE.intel-ipsec-mb') -Force
Copy-Item -LiteralPath (Join-Path $source 'LICENSE.OpenSSL') -Destination (Join-Path $out 'LICENSE.OpenSSL') -Force
$hash = (Get-FileHash -LiteralPath (Join-Path $out 'libIPSec_MB.dll') -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "source commit: $head"
Write-Host "copied: $($dll.FullName) -> $(Join-Path $out 'libIPSec_MB.dll')"
Write-Host "sha256: $hash"
