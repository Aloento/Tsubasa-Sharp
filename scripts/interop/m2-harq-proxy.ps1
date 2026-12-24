[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Listen,
    [Parameter(Mandatory = $true)][string]$Upstream,
    [string]$Control = '127.0.0.1:0',
    [Parameter(Mandatory = $true)][ValidateSet('c2s', 's2c')][string]$DropDirection,
    [Parameter(Mandatory = $true)][ValidateRange(1, 65535)][int]$DropLength,
    [ValidateRange(1, 64)][int]$DropCount = 2,
    [switch]$ArmAfterHandshake
)
$ErrorActionPreference = 'Stop'
Add-Type -Path (Join-Path $PSScriptRoot 'm2-harq-proxy.cs')
$arguments = [System.Collections.Generic.List[string]]::new()
$arguments.Add("--listen=$Listen")
$arguments.Add("--upstream=$Upstream")
$arguments.Add("--control=$Control")
$arguments.Add("--drop-direction=$DropDirection")
$arguments.Add("--drop-length=$DropLength")
$arguments.Add("--drop-count=$DropCount")
if ($ArmAfterHandshake) { $arguments.Add('--arm-after-handshake') }
$exitCode = [M2HarqProxy]::Run($arguments.ToArray())
exit $exitCode
