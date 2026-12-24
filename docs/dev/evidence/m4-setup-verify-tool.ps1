$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
$dotnet = '%USERPROFILE%/.dotnet/dotnet.exe'
$project = Join-Path $root 'src/TsubasaSharp.Config/tools/TsubasaSharp.Config.Tool/TsubasaSharp.Config.Tool.csproj'
$sample = Join-Path $root 'src/TsubasaSharp.Config/samples/china-default.json'
$evidence = $PSScriptRoot
$utf8 = [Text.UTF8Encoding]::new($false)

function Invoke-ConfigTool {
    param(
        [Parameter(Mandatory)] [string] $StdoutFile,
        [Parameter(Mandatory)] [string] $StderrFile,
        [Parameter(Mandatory)] [string[]] $ToolArgs,
        [string] $StdInText
    )
    $psi = [Diagnostics.ProcessStartInfo]::new($dotnet)
    $psi.WorkingDirectory = $root
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.RedirectStandardInput = $true
    foreach ($a in @('run', '--project', $project, '-c', 'Release', '--no-build', '--') + $ToolArgs) { [void]$psi.ArgumentList.Add($a) }
    $p = [Diagnostics.Process]::new()
    $p.StartInfo = $psi
    [void]$p.Start()
    $outTask = $p.StandardOutput.ReadToEndAsync()
    $errTask = $p.StandardError.ReadToEndAsync()
    if ($null -ne $StdInText) { $p.StandardInput.Write($StdInText) }
    $p.StandardInput.Close()
    $p.WaitForExit()
    [IO.File]::WriteAllText($StdoutFile, $outTask.Result, $utf8)
    [IO.File]::WriteAllText($StderrFile, $errTask.Result, $utf8)
    return $p.ExitCode
}

$results = [Collections.Generic.List[string]]::new()

$code = Invoke-ConfigTool -ToolArgs @('--help') -StdoutFile (Join-Path $evidence 'm4-setup-tool-help.stdout.log') -StderrFile (Join-Path $evidence 'm4-setup-tool-help.stderr.log')
$results.Add("help exit=$code")
if ($code -ne 0) { throw "help exit was $code" }

$code = Invoke-ConfigTool -ToolArgs @('sample') -StdoutFile (Join-Path $evidence 'm4-setup-tool-sample.json') -StderrFile (Join-Path $evidence 'm4-setup-tool-sample.stderr.log')
$results.Add("sample exit=$code")
if ($code -ne 0) { throw "sample exit was $code" }
$same = [Linq.Enumerable]::SequenceEqual([byte[]][IO.File]::ReadAllBytes($sample), [byte[]][IO.File]::ReadAllBytes((Join-Path $evidence 'm4-setup-tool-sample.json')))
$results.Add("sample equals checked-in sample bytes=$same")
if (-not $same) { throw 'sample stdout differs from checked-in sample' }

$code = Invoke-ConfigTool -ToolArgs @('validate', $sample) -StdoutFile (Join-Path $evidence 'm4-setup-tool-validate-valid.stdout.log') -StderrFile (Join-Path $evidence 'm4-setup-tool-validate-valid.stderr.log')
$results.Add("validate file exit=$code")
if ($code -ne 0) { throw "validate file exit was $code" }

$sampleText = [IO.File]::ReadAllText($sample, $utf8)
$code = Invoke-ConfigTool -ToolArgs @('validate', '-') -StdInText $sampleText -StdoutFile (Join-Path $evidence 'm4-setup-tool-validate-stdin.stdout.log') -StderrFile (Join-Path $evidence 'm4-setup-tool-validate-stdin.stderr.log')
$results.Add("validate stdin exit=$code")
if ($code -ne 0) { throw "validate stdin exit was $code" }

$invalid = $sampleText.Replace('"lookName": "look-site.example"', '"lookName": "other.example"').Replace('"telemetry": false', '"telemetry": true').Replace('"connectionWindowBytes": 33554432', '"connectionWindowBytes": 1024')
$invalidInput = Join-Path $evidence 'm4-setup-tool-invalid-input.json'
[IO.File]::WriteAllText($invalidInput, $invalid, $utf8)
$code = Invoke-ConfigTool -ToolArgs @('validate', $invalidInput) -StdoutFile (Join-Path $evidence 'm4-setup-tool-validate-invalid.stdout.log') -StderrFile (Join-Path $evidence 'm4-setup-tool-validate-invalid.stderr.log')
$results.Add("validate invalid exit=$code")
if ($code -ne 2) { throw "validate invalid exit was $code (expected 2)" }

$results.Add('sample_sha256=' + (Get-FileHash -LiteralPath $sample -Algorithm SHA256).Hash.ToLowerInvariant())
$results | ForEach-Object { Write-Output $_ }
$results | Set-Content -LiteralPath (Join-Path $evidence 'm4-setup-tool-run.log') -Encoding utf8
