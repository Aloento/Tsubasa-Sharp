[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Listen,
    [Parameter(Mandatory = $true)][string]$Upstream,
    [string]$Control = '127.0.0.1:0',
    [ValidateSet('c2s', 's2c')][string]$Direction = 'c2s',
    [ValidateRange(2, 64)][int]$Batch = 3,
    [ValidateRange(1, 65535)][int]$MinBytes = 1,
    [switch]$ArmAfterHandshake
)
$ErrorActionPreference = 'Stop'
Add-Type -Path (Join-Path $PSScriptRoot 'm2-reorder-proxy.cs')
$arguments = [System.Collections.Generic.List[string]]::new()
$arguments.Add("--listen=$Listen")
$arguments.Add("--upstream=$Upstream")
$arguments.Add("--control=$Control")
$arguments.Add("--direction=$Direction")
$arguments.Add("--batch=$Batch")
$arguments.Add("--min-bytes=$MinBytes")
if ($ArmAfterHandshake) { $arguments.Add('--arm-after-handshake') }
$exitCode = [M2ReorderProxy]::Run($arguments.ToArray())
exit $exitCode