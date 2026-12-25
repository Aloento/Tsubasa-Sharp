[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Listen,
    [Parameter(Mandatory = $true)][string]$Upstream,
    [string]$Control = '127.0.0.1:0',
    [switch]$DropFirstInit,
    [switch]$DropFirstResponse
)

$ErrorActionPreference = 'Stop'
Add-Type -Path (Join-Path $PSScriptRoot 'handshake-fault-proxy.cs')
$arguments = [System.Collections.Generic.List[string]]::new()
$arguments.Add("--listen=$Listen")
$arguments.Add("--upstream=$Upstream")
$arguments.Add("--control=$Control")
if ($DropFirstInit) { $arguments.Add('--drop-first-init') }
if ($DropFirstResponse) { $arguments.Add('--drop-first-response') }
$exitCode = [HandshakeFaultProxy]::Run($arguments.ToArray())
exit $exitCode

