param(
  [Parameter(Mandatory=$true)][string]$Name,
  [Parameter(Mandatory=$true)][ValidateSet('components','alloc','soak','hotloop')][string]$Mode,
  [string]$OutDir = 'docs/dev/evidence/aws-lc-refresh-2026-12-25',
  [int]$Samples = 5,
  [int]$WarmupMs = 1500,
  [int]$MeasureMs = 3000,
  [int]$AllocationIterations = 2000,
  [int]$SoakSeconds = 300,
  [int]$SoakIntervalSeconds = 5,
  [int]$Cpu = 3,
  [string]$Commit = '',
  [string]$Backend = ''
)
$ErrorActionPreference = 'Stop'
$root = '<repo>'
Set-Location -LiteralPath $root
if (-not $Commit) { $Commit = (& git rev-parse HEAD).Trim() }
$dotnet = '<user-home>/.dotnet/dotnet.exe'
$dll = Join-Path $root 'src/TsubasaSharp.Benchmarks/bin/Release/net11.0/TsubasaSharp.Benchmarks.dll'
$outDirFull = if ([System.IO.Path]::IsPathRooted($OutDir)) { $OutDir } else { Join-Path $root $OutDir }
if (-not (Test-Path -LiteralPath $outDirFull)) { New-Item -ItemType Directory -Path $outDirFull | Out-Null }
$json = Join-Path $outDirFull ($Name + '.json')
$stdout = Join-Path $outDirFull ($Name + '.stdout.log')
$stderr = Join-Path $outDirFull ($Name + '.stderr.log')
$meta = Join-Path $outDirFull ($Name + '.meta.txt')
$arguments = @($dll, '--mode', $Mode, '--sources', '16', '--repairs', '4', '--payload', '1200', '--warmup-ms', [string]$WarmupMs, '--measure-ms', [string]$MeasureMs, '--samples', [string]$Samples, '--allocation-iterations', [string]$AllocationIterations, '--soak-seconds', [string]$SoakSeconds, '--soak-interval-seconds', [string]$SoakIntervalSeconds, '--json', $json, '--commit', $Commit, '--runtime-kind', 'coreclr')
$argLine = ($arguments | ForEach-Object { if ($_ -match '[\s"]') { '"' + ($_ -replace '"','\"') + '"' } else { $_ } }) -join ' '
$env:TSUBASA_AEAD_BACKEND = $Backend
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$start = Get-Date
Set-Content -LiteralPath $meta -Value @('start=' + $start.ToString('o'), 'head=' + $Commit, 'cpu=' + $Cpu, 'backendEnv=' + $Backend, 'command=' + $dotnet + ' ' + $argLine) -Encoding utf8
$proc = Start-Process -FilePath $dotnet -ArgumentList $argLine -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr -WindowStyle Hidden
try {
  $proc.ProcessorAffinity = [IntPtr]([int64](1 -shl $Cpu))
  $mask = [int64]$proc.ProcessorAffinity
  Add-Content -LiteralPath $meta -Value ('affinitySet=0x' + $mask.ToString('X')) -Encoding utf8
} catch {
  Add-Content -LiteralPath $meta -Value ('affinitySetError=' + $_.Exception.Message) -Encoding utf8
}
$proc.WaitForExit()
$code = $proc.ExitCode
$end = Get-Date
Add-Content -LiteralPath $meta -Value @('end=' + $end.ToString('o'), 'exitCode=' + $code, 'json=' + $json, 'stdout=' + $stdout, 'stderr=' + $stderr) -Encoding utf8
Write-Output ('[' + $Name + '] mode=' + $Mode + ' exit=' + $code + ' duration=' + [math]::Round(($end - $start).TotalSeconds, 1) + 's')
if (Test-Path -LiteralPath $json) {
  $j = Get-Content -LiteralPath $json -Raw | ConvertFrom-Json
  if ($j.medianLogicalGBps) { Write-Output ('  medianLogicalGBps=' + $j.medianLogicalGBps + ' aead=' + $j.aead + ' fec=' + $j.fecPath + ' affinity=' + $j.processAffinity) }
  if ($j.steadyStateZeroAllocation -ne $null) { Write-Output ('  allocatedBytesPerTrial=' + ($j.allocatedBytesPerTrial -join ',') + ' zero=' + $j.steadyStateZeroAllocation + ' aead=' + $j.aead) }
  if ($j.components) { foreach ($c in $j.components) { Write-Output ('  component=' + $c.name + ' medianLogicalGBps=' + $c.medianLogicalGBps + ' minNs=' + $c.minNsPerIteration + ' maxNs=' + $c.maxNsPerIteration) } }
  if ($j.elapsedSeconds) { Write-Output ('  elapsedSeconds=' + $j.elapsedSeconds + ' iterations=' + $j.iterations + ' wsStart=' + $j.workingSetStartBytes + ' wsEnd=' + $j.workingSetEndBytes + ' wsMax=' + $j.workingSetMaxBytes + ' gc=' + $j.gcGen0Collections + '/' + $j.gcGen1Collections + '/' + $j.gcGen2Collections + ' snapshots=' + $j.snapshots.Count) }
}
