$ErrorActionPreference = 'Continue'
$root = '<repo>'
Set-Location -LiteralPath $root
$log = Join-Path $root 'docs/dev/evidence/aws-lc-refresh-2026-12-25/environment.log'
function Add-Log([string]$text) { Add-Content -LiteralPath $log -Value $text -Encoding utf8 }
if (Test-Path -LiteralPath $log) { Remove-Item -LiteralPath $log }
Add-Log ('capturedAtLocal=' + (Get-Date -Format o))
Add-Log ('capturedAtUtc=' + (Get-Date).ToUniversalTime().ToString('o'))
Add-Log '--- OS ---'
Get-CimInstance Win32_OperatingSystem | Select-Object Caption,Version,BuildNumber,OSArchitecture,TotalVisibleMemorySize,FreePhysicalMemory | Format-List | Out-String | ForEach-Object { Add-Log $_ }
Add-Log '--- Computer ---'
Get-CimInstance Win32_ComputerSystem | Select-Object Manufacturer,Model,NumberOfLogicalProcessors | Format-List | Out-String | ForEach-Object { Add-Log $_ }
Add-Log '--- CPU ---'
Get-CimInstance Win32_Processor | Select-Object Name,NumberOfCores,NumberOfLogicalProcessors,MaxClockSpeed | Format-List | Out-String | ForEach-Object { Add-Log $_ }
Add-Log '--- Shell process affinity ---'
Add-Log ((Get-Process -Id $PID).ProcessorAffinity.ToString('X'))
Add-Log '--- PowerShell ---'
Add-Log $PSVersionTable.PSVersion.ToString()
Add-Log '--- dotnet --version ---'
& '<user-home>/.dotnet/dotnet.exe' --version 2>&1 | ForEach-Object { Add-Log $_ }
Add-Log '--- dotnet --list-sdks ---'
& '<user-home>/.dotnet/dotnet.exe' --list-sdks 2>&1 | ForEach-Object { Add-Log $_ }
Add-Log '--- dotnet --list-runtimes ---'
& '<user-home>/.dotnet/dotnet.exe' --list-runtimes 2>&1 | ForEach-Object { Add-Log $_ }
Add-Log '--- git HEAD ---'
git rev-parse HEAD 2>&1 | ForEach-Object { Add-Log $_ }
git log -1 --format='%H %ci %s' 2>&1 | ForEach-Object { Add-Log $_ }
Add-Log '--- git status --short (snapshot) ---'
git status --short 2>&1 | ForEach-Object { Add-Log $_ }
Add-Log '--- go ---'
& '<user-home>/scoop/shims/go.exe' version 2>&1 | ForEach-Object { Add-Log $_ }
Add-Log '--- upstream oracle source ---'
git -C <upstream-checkout> rev-parse HEAD 2>&1 | ForEach-Object { Add-Log $_ }
git -C <upstream-checkout> status --short 2>&1 | ForEach-Object { Add-Log $_ }
Add-Log '--- native library ---'
Get-Item 'native/win-x64/libtsubasa_awslc.dll' | Select-Object Name,Length,LastWriteTime | Format-List | Out-String | ForEach-Object { Add-Log $_ }
Get-FileHash 'native/win-x64/libtsubasa_awslc.dll' -Algorithm SHA256 | Format-List | Out-String | ForEach-Object { Add-Log $_ }
Add-Log '--- source hashes (input state before runs) ---'
Get-FileHash src/TsubasaSharp.Benchmarks/Program.cs,src/TsubasaSharp.Benchmarks/TsubasaSharp.Benchmarks.csproj,src/TsubasaSharp.Crypto/AesGcmAwsLc.cs,src/TsubasaSharp.Crypto/Aes256GcmKey.cs,src/TsubasaSharp.Crypto/Fec/FecStripeEncoder.cs -Algorithm SHA256 -ErrorAction Continue | Format-Table -AutoSize | Out-String | ForEach-Object { Add-Log $_ }
Add-Log '--- env TSUBASA_* ---'
Get-ChildItem Env: | Where-Object { $_.Name -like 'TSUBASA*' } | ForEach-Object { Add-Log $_.Name }
Add-Log '--- GO version in upstream dir (GOTOOLCHAIN auto) ---'
Push-Location <upstream-checkout>
$env:GOTOOLCHAIN='auto'
& '<user-home>/scoop/shims/go.exe' version 2>&1 | ForEach-Object { Add-Log $_ }
Pop-Location
Write-Output 'environment log written'
