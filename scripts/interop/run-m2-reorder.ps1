[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [ValidateRange(1, 120)][int]$Timeout = 15
)
$ErrorActionPreference = 'Stop'
$python = (Get-Command python -ErrorAction Stop).Source
$argsList = @((Join-Path $PSScriptRoot 'm2-reorder-run.py'), '--timeout', [string]$Timeout)
if ($SkipBuild) { $argsList += '--skip-build' }
& $python @argsList
exit $LASTEXITCODE