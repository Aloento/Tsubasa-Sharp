#Requires -Version 5.1
<#
.SYNOPSIS
  Installs the bundled Tsubasa-Sharp server CLI as a Windows service.
.DESCRIPTION
  Verifies SHA256SUMS, stages the payload under ProgramData, creates a server
  config when missing, and registers the auto-start Windows service
  "TsubasaSharpServer" (display name "Tsubasa-Sharp Server") that runs
  "tsubasa-sharp serve --windows-service" as LocalSystem under the Service
  Control Manager. Existing legacy "Tsubasa-Sharp Server" Scheduled Tasks are
  stopped and unregistered, and their config is copied to ProgramData when the
  target config is new. Config and state permissions allow LocalSystem and
  Administrators to read the config and local users to inspect running state.
  The script never edits firewall rules and never writes credentials to disk
  itself. Administrator rights are required unless -NoService is passed.
.PARAMETER InstallDir
  Target directory. Defaults to %ProgramData%\Tsubasa-Sharp\server for a
  service install and %LOCALAPPDATA%\Programs\Tsubasa-Sharp\server with -NoService.
.PARAMETER Port
  UDP listen port used when a new config is created (default: 443).
.PARAMETER Listen
  Listen address for a new config, for example 0.0.0.0:443.
.PARAMETER HostName
  Advertised host in the share URI for a new config.
.PARAMETER ConfigPath
  Server config path. Defaults to <InstallDir>\server.json.
.PARAMETER NoService
  Install files and config only; do not register or start the Windows service.
  Prints the command to run manually. -NoTask is accepted as a compatibility alias.
.PARAMETER NoStart
  Register the Windows service with automatic startup but do not start it.
.PARAMETER SkipVerify
  Skip SHA256SUMS verification (not recommended).
.PARAMETER Force
  Replace an existing non-Tsubasa-Sharp directory at InstallDir.
#>
[CmdletBinding()]
param(
    [string]$InstallDir = '',
    [int]$Port = 443,
    [string]$Listen = '',
    [string]$HostName = '',
    [string]$ConfigPath = '',
    [Alias('NoTask')]
    [switch]$NoService,
    [switch]$NoStart,
    [switch]$SkipVerify,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Bundle = [IO.Path]::GetFullPath($PSScriptRoot)
$ServiceName = 'TsubasaSharpServer'
$ServiceDisplayName = 'Tsubasa-Sharp Server'
$ServiceDescription = 'Tsubasa-Sharp server relay managed by the Windows Service Control Manager.'
$TaskName = 'Tsubasa-Sharp Server'
$MarkerName = '.tsubasa-server-marker'
$MarkerText = 'tsubasa-sharp-server-install v1'
$LogFileName = 'serve.log'

function Test-IsAdministrator {
    $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object System.Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Test-BundleChecksums {
    param([string]$Root)
    $sums = Join-Path $Root 'SHA256SUMS'
    if (-not (Test-Path -LiteralPath $sums -PathType Leaf)) { throw "SHA256SUMS is missing from the bundle: $sums" }
    $rootFull = [IO.Path]::GetFullPath($Root).TrimEnd('\') + '\'
    $count = 0
    foreach ($line in [IO.File]::ReadAllLines($sums)) {
        if ($line.Length -eq 0) { continue }
        $m = [regex]::Match($line, '^([0-9a-f]{64})  (.+)$')
        if (-not $m.Success) { throw "SHA256SUMS has an invalid line: $line" }
        $expected = $m.Groups[1].Value
        $rel = $m.Groups[2].Value
        if ($rel.StartsWith('/') -or $rel.StartsWith('\') -or $rel.Contains(':')) { throw "Unsafe path in SHA256SUMS: $rel" }
        $parts = @($rel -split '[\\/]')
        if ($parts -contains '..' -or $parts -contains '') { throw "Unsafe path in SHA256SUMS: $rel" }
        $full = [IO.Path]::GetFullPath((Join-Path $Root $rel))
        if (-not $full.StartsWith($rootFull, [StringComparison]::OrdinalIgnoreCase)) { throw "Path escapes the bundle: $rel" }
        if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { throw "File listed in SHA256SUMS is missing: $rel" }
        $actual = (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $expected) { throw "SHA-256 mismatch for $rel" }
        $count++
    }
    if ($count -lt 1) { throw 'SHA256SUMS contains no entries' }
    Write-Host "SHA256SUMS: verified $count files"
}

function Set-ServiceFileAcl {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [switch]$AllowUsersRead
    )
    $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
    if ($null -eq $identity.User) { throw "Could not determine the current user SID for $Path" }
    $security = New-Object System.Security.AccessControl.FileSecurity
    $security.SetAccessRuleProtection($true, $false)
    $fullControlSids = @(
        $identity.User,
        (New-Object System.Security.Principal.SecurityIdentifier -ArgumentList @([System.Security.Principal.WellKnownSidType]::LocalSystemSid, $null)),
        (New-Object System.Security.Principal.SecurityIdentifier -ArgumentList @([System.Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null))
    )
    $seen = @{}
    foreach ($sid in $fullControlSids) {
        if ($seen.ContainsKey($sid.Value)) { continue }
        $seen[$sid.Value] = $true
        $rule = New-Object System.Security.AccessControl.FileSystemAccessRule -ArgumentList @($sid, [System.Security.AccessControl.FileSystemRights]::FullControl, [System.Security.AccessControl.AccessControlType]::Allow)
        $security.AddAccessRule($rule)
    }
    if ($AllowUsersRead) {
        $usersSid = New-Object System.Security.Principal.SecurityIdentifier -ArgumentList @([System.Security.Principal.WellKnownSidType]::BuiltinUsersSid, $null)
        $rule = New-Object System.Security.AccessControl.FileSystemAccessRule -ArgumentList @($usersSid, [System.Security.AccessControl.FileSystemRights]::Read, [System.Security.AccessControl.AccessControlType]::Allow)
        $security.AddAccessRule($rule)
    }
    Set-Acl -LiteralPath $Path -AclObject $security -ErrorAction Stop
}

function Grant-ServiceDirectoryAcl {
    param([Parameter(Mandatory = $true)][string]$Path)
    $icaclsArgs = @($Path, '/grant:r', '*S-1-5-18:(OI)(CI)F', '*S-1-5-32-544:(OI)(CI)F', '/Q')
    & icacls.exe @icaclsArgs | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls failed to grant LocalSystem and Administrators access to $Path (exit code $LASTEXITCODE)" }
}

function Wait-ScheduledTaskStopped {
    param([int]$TimeoutSeconds = 10)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
        if ($null -eq $task -or [string]$task.State -ne 'Running') { return }
        Start-Sleep -Milliseconds 200
    }
    throw "Scheduled Task '$TaskName' did not stop within $TimeoutSeconds seconds"
}

function Wait-ServiceStatus {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$Expected,
        [int]$TimeoutSeconds = 25
    )
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ($true) {
        $svc = Get-Service -Name $Name -ErrorAction SilentlyContinue
        if ($null -eq $svc) { throw "Windows service '$Name' disappeared while waiting for $Expected" }
        if ([string]$svc.Status -eq $Expected) { return }
        if ((Get-Date) -ge $deadline) { throw "Windows service '$Name' did not reach $Expected within $TimeoutSeconds seconds (current: $([string]$svc.Status))" }
        Start-Sleep -Milliseconds 250
    }
}

function Wait-ServiceRemoved {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [int]$TimeoutSeconds = 15
    )
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ($true) {
        if ($null -eq (Get-Service -Name $Name -ErrorAction SilentlyContinue)) { return }
        if ((Get-Date) -ge $deadline) { throw "Windows service '$Name' was not removed within $TimeoutSeconds seconds" }
        Start-Sleep -Milliseconds 250
    }
}

function Remove-TsubasaService {
    $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($null -eq $svc) { return }
    if ([string]$svc.Status -ne 'Stopped') {
        & sc.exe stop $ServiceName | Out-Null
        $stopExit = $LASTEXITCODE
        if ($stopExit -ne 0 -and $stopExit -ne 1062 -and $stopExit -ne 1060) {
            throw "sc.exe stop $ServiceName failed with exit code $stopExit"
        }
        if ($stopExit -ne 1060) { Wait-ServiceStatus -Name $ServiceName -Expected 'Stopped' -TimeoutSeconds 25 }
    }
    if ($null -eq (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) { return }
    & sc.exe delete $ServiceName | Out-Null
    $deleteExit = $LASTEXITCODE
    if ($deleteExit -ne 0 -and $deleteExit -ne 1060) {
        throw "sc.exe delete $ServiceName failed with exit code $deleteExit"
    }
    Wait-ServiceRemoved -Name $ServiceName -TimeoutSeconds 15
}

function Restore-PreviousService {
    param(
        [Parameter(Mandatory = $true)]$PreviousService,
        [bool]$WasRunning
    )
    $startupType = 'Manual'
    switch ([string]$PreviousService.StartMode) {
        'Auto' { $startupType = 'Automatic' }
        'Automatic' { $startupType = 'Automatic' }
        'Manual' { $startupType = 'Manual' }
        'Disabled' { $startupType = 'Disabled' }
    }
    New-Service -Name $ServiceName -BinaryPathName ([string]$PreviousService.PathName) -DisplayName ([string]$PreviousService.DisplayName) -StartupType $startupType -ErrorAction Stop | Out-Null
    $description = [string]$PreviousService.Description
    if ($description) {
        & sc.exe description $ServiceName $description | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "sc.exe description failed with exit code $LASTEXITCODE while restoring the previous service" }
    }
    if ($WasRunning) {
        & sc.exe start $ServiceName | Out-Null
        $startExit = $LASTEXITCODE
        if ($startExit -ne 0 -and $startExit -ne 1056) { throw "sc.exe start failed with exit code $startExit while restoring the previous service" }
        Wait-ServiceStatus -Name $ServiceName -Expected 'Running' -TimeoutSeconds 30
    }
}

function Wait-TsubasaServiceHealthy {
    param(
        [Parameter(Mandatory = $true)][string]$StateFile,
        [Parameter(Mandatory = $true)][string]$LogFile,
        [int]$TimeoutSeconds = 30
    )
    $startedAt = Get-Date
    $deadline = $startedAt.AddSeconds($TimeoutSeconds)
    while ($true) {
        $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
        if ($null -eq $svc) {
            throw "Windows service '$ServiceName' disappeared while starting. Inspect '$LogFile'."
        }
        if ([string]$svc.Status -eq 'Running' -and (Test-Path -LiteralPath $StateFile -PathType Leaf)) {
            try {
                $state = Get-Content -LiteralPath $StateFile -Raw | ConvertFrom-Json
                if ($null -ne $state -and [string]$state.state -eq 'running') { return }
            } catch {
            }
        }
        if ([string]$svc.Status -eq 'Stopped' -and ((Get-Date) - $startedAt).TotalSeconds -ge 2) {
            throw "Windows service '$ServiceName' is Stopped instead of Running. Inspect 'sc.exe query $ServiceName', '$StateFile', and '$LogFile'."
        }
        if ((Get-Date) -ge $deadline) {
            throw "Windows service '$ServiceName' did not report Running with state=running in '$StateFile' within $TimeoutSeconds seconds. Inspect 'sc.exe query $ServiceName', '$StateFile', and '$LogFile'."
        }
        Start-Sleep -Milliseconds 250
    }
}

if ($NoService -and $NoStart) {
    Write-Warning '-NoStart has no effect together with -NoService (no Windows service is registered)'
}

if (-not $NoService -and -not (Test-IsAdministrator)) {
    throw 'Installing the Tsubasa-Sharp Windows service requires an elevated PowerShell prompt (Run as Administrator). Re-run from an elevated prompt, or pass -NoService to install files only without registering a service.'
}

foreach ($required in @('tsubasa-sharp.exe', 'VERSION', 'SHA256SUMS', 'install-server.ps1', 'uninstall-server.ps1')) {
    if (-not (Test-Path -LiteralPath (Join-Path $Bundle $required) -PathType Leaf)) {
        throw "Bundle is missing $required; extract the complete server archive first"
    }
}
$version = ([IO.File]::ReadAllText((Join-Path $Bundle 'VERSION'))).Trim()
if ($version.Length -eq 0) { throw 'Bundle VERSION file is empty' }

if (-not $SkipVerify) { Test-BundleChecksums -Root $Bundle } else { Write-Warning 'Skipping SHA256SUMS verification (-SkipVerify)' }

$localAppData = $env:LOCALAPPDATA
if (-not $localAppData) { $localAppData = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData) }
$programDataRoot = $env:ProgramData
if (-not $programDataRoot) { $programDataRoot = [Environment]::GetFolderPath([Environment+SpecialFolder]::CommonApplicationData) }
$legacyInstallDir = Join-Path $localAppData 'Programs\Tsubasa-Sharp\server'
$serviceInstallDir = Join-Path $programDataRoot 'Tsubasa-Sharp\server'

if (-not $InstallDir) {
    if ($NoService) { $InstallDir = $legacyInstallDir } else { $InstallDir = $serviceInstallDir }
}
$InstallDir = [IO.Path]::GetFullPath($InstallDir)
if ($InstallDir -eq [IO.Path]::GetPathRoot($InstallDir)) { throw 'Refusing to install into a filesystem root' }
$InstallDir = $InstallDir.TrimEnd('\')
if (Test-Path -LiteralPath $InstallDir) {
    if (-not (Test-Path -LiteralPath $InstallDir -PathType Container)) { throw "InstallDir exists and is not a directory: $InstallDir" }
    $existing = @(Get-ChildItem -LiteralPath $InstallDir -Force)
    if ($existing.Count -gt 0 -and -not $Force -and -not (Test-Path -LiteralPath (Join-Path $InstallDir $MarkerName) -PathType Leaf)) {
        throw "InstallDir is not empty and is not a Tsubasa-Sharp server directory: $InstallDir (pass -Force to replace it)"
    }
}

$explicitConfig = -not [string]::IsNullOrEmpty($ConfigPath)
if (-not $ConfigPath) { $ConfigPath = Join-Path $InstallDir 'server.json' }
$ConfigPath = [IO.Path]::GetFullPath($ConfigPath)

$Current = Join-Path $InstallDir 'current'
$stateDir = Join-Path $InstallDir 'state'
$stateFile = Join-Path $stateDir 'status.json'
$logFile = Join-Path $stateDir $LogFileName

$legacyTask = $null
$legacyTaskXml = $null
$legacyTaskWasRunning = $false
$legacyTaskRemoved = $false
$legacyTaskConfigPath = $null
$previousService = $null
$previousServiceWasRunning = $false
$newServiceRegistered = $false
$migrationConfigSource = $null

if ($NoService) {
    $legacyTask = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    if ($null -ne $legacyTask) { $legacyTaskWasRunning = ([string]$legacyTask.State -eq 'Running') }
} else {
    $previousService = Get-CimInstance -ClassName Win32_Service -Filter "Name='$ServiceName'" -ErrorAction SilentlyContinue
    if ($null -ne $previousService) { $previousServiceWasRunning = ([string]$previousService.State -eq 'Running') }

    $legacyTask = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    if ($null -ne $legacyTask) {
        $legacyTaskWasRunning = ([string]$legacyTask.State -eq 'Running')
        $legacyTaskXml = Export-ScheduledTask -TaskName $TaskName -ErrorAction Stop
        foreach ($action in @($legacyTask.Actions)) {
            if ($null -eq $action) { continue }
            $argumentProperty = $action.PSObject.Properties['Arguments']
            if ($null -eq $argumentProperty) { continue }
            $argumentText = [string]$argumentProperty.Value
            $configMatch = [regex]::Match($argumentText, '(?:^|\s)--config\s+(?:"([^"]+)"|(\S+))')
            if ($configMatch.Success) {
                if ($configMatch.Groups[1].Success) { $legacyTaskConfigPath = $configMatch.Groups[1].Value }
                else { $legacyTaskConfigPath = $configMatch.Groups[2].Value }
                break
            }
        }
    }

    if (-not $explicitConfig -and -not (Test-Path -LiteralPath $ConfigPath -PathType Leaf)) {
        $candidates = @()
        if ($legacyTaskConfigPath) { $candidates += $legacyTaskConfigPath }
        $candidates += (Join-Path $legacyInstallDir 'server.json')
        foreach ($candidate in $candidates) {
            if ($candidate -and (Test-Path -LiteralPath $candidate -PathType Leaf)) {
                $migrationConfigSource = [IO.Path]::GetFullPath($candidate)
                break
            }
        }
    }
}

$stageDir = $null
$backupDir = $null
$oldCurrentMoved = $false
$newCurrentActivated = $false

try {
    if ($NoService) {
        if ($null -ne $legacyTask -and $legacyTaskWasRunning) {
            Stop-ScheduledTask -TaskName $TaskName -ErrorAction Stop
            Wait-ScheduledTaskStopped -TimeoutSeconds 10
            Write-Host "Stopped legacy Scheduled Task: $TaskName (registration kept)"
        }
    } else {
        if ($null -ne $legacyTask) {
            if ($legacyTaskWasRunning) {
                Stop-ScheduledTask -TaskName $TaskName -ErrorAction Stop
                Wait-ScheduledTaskStopped -TimeoutSeconds 10
            }
            Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction Stop
            $legacyTaskRemoved = $true
            Write-Host "Removed legacy Scheduled Task: $TaskName"
        }
        if ($null -ne $previousService) {
            Remove-TsubasaService
            Write-Host "Removed existing Windows service: $ServiceName"
        }
    }

    New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
    $stageDir = Join-Path $InstallDir ('.incoming-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
    foreach ($item in @(Get-ChildItem -LiteralPath $Bundle -File)) {
        Copy-Item -LiteralPath $item.FullName -Destination (Join-Path $stageDir $item.Name) -Force
    }
    # Keep the Wintun license and provenance beside the bundled DLL in Windows server installs.
    $wintunDir = Join-Path $Bundle 'wintun'
    if (Test-Path -LiteralPath $wintunDir -PathType Container) {
        Copy-Item -LiteralPath $wintunDir -Destination (Join-Path $stageDir 'wintun') -Recurse -Force
    }
    $stageExe = Join-Path $stageDir 'tsubasa-sharp.exe'
    if (-not (Test-Path -LiteralPath $stageExe -PathType Leaf)) { throw "Staged payload is missing tsubasa-sharp.exe" }

    if (Test-Path -LiteralPath $Current) {
        $backupDir = Join-Path $InstallDir ('.backup-' + [Guid]::NewGuid().ToString('N'))
        Move-Item -LiteralPath $Current -Destination $backupDir -ErrorAction Stop
        $oldCurrentMoved = $true
    }
    Move-Item -LiteralPath $stageDir -Destination $Current -ErrorAction Stop
    $newCurrentActivated = $true
    $stageDir = $null

    $exe = Join-Path $Current 'tsubasa-sharp.exe'
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Installed payload is missing tsubasa-sharp.exe: $exe" }
    New-Item -ItemType Directory -Force -Path $stateDir | Out-Null

    if (-not $NoService) {
        Grant-ServiceDirectoryAcl -Path $InstallDir
        Grant-ServiceDirectoryAcl -Path $stateDir
    }

    if ($migrationConfigSource -and -not (Test-Path -LiteralPath $ConfigPath -PathType Leaf)) {
        $configParent = Split-Path -Path $ConfigPath -Parent
        if ($configParent) { New-Item -ItemType Directory -Force -Path $configParent | Out-Null }
        Copy-Item -LiteralPath $migrationConfigSource -Destination $ConfigPath -Force -ErrorAction Stop
        Write-Host "Copied legacy server config: $migrationConfigSource -> $ConfigPath"
    }

    $newConfig = -not (Test-Path -LiteralPath $ConfigPath -PathType Leaf)
    if ($newConfig) {
        $configParent = Split-Path -Path $ConfigPath -Parent
        if ($configParent) { New-Item -ItemType Directory -Force -Path $configParent | Out-Null }
        Write-Host "Creating server config $ConfigPath (the share URI printed below contains the server password; keep it private)"
        $setup = @('setup', 'server', '--port', "$Port", '--config', $ConfigPath)
        if ($Listen) { $setup += @('--listen', $Listen) }
        if ($HostName) { $setup += @('--host', $HostName) }
        & $exe @setup
        if ($LASTEXITCODE -ne 0) { throw "tsubasa-sharp setup server failed with exit code $LASTEXITCODE" }
        if (-not (Test-Path -LiteralPath $ConfigPath -PathType Leaf)) { throw "setup server did not create $ConfigPath" }
    } else {
        try { $null = Get-Content -LiteralPath $ConfigPath -Raw | ConvertFrom-Json } catch { throw "Existing config is not valid JSON: $ConfigPath ($($_.Exception.Message))" }
        Write-Host "Existing config kept: $ConfigPath"
    }

    if (-not $NoService) {
        Set-ServiceFileAcl -Path $ConfigPath
        if (Test-Path -LiteralPath $stateFile -PathType Leaf) { Set-ServiceFileAcl -Path $stateFile -AllowUsersRead }
    }

    [IO.File]::WriteAllText((Join-Path $InstallDir $MarkerName), ($MarkerText + [Environment]::NewLine))
    Copy-Item -LiteralPath (Join-Path $Current 'uninstall-server.ps1') -Destination (Join-Path $InstallDir 'uninstall-server.ps1') -Force
    Copy-Item -LiteralPath (Join-Path $Current 'install-server.ps1') -Destination (Join-Path $InstallDir 'install-server.ps1') -Force

    if ($NoService) {
        Write-Host 'Windows service not registered (-NoService). Run the server manually:'
        Write-Host ('  "' + $exe + '" serve --config "' + $ConfigPath + '" --state-file "' + $stateFile + '"')
        if ($legacyTaskWasRunning) {
            $taskNow = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
            if ($null -ne $taskNow -and [string]$taskNow.State -ne 'Running') {
                Start-ScheduledTask -TaskName $TaskName -ErrorAction Stop
                Write-Host "Restarted legacy Scheduled Task: $TaskName"
            }
        }
    } else {
        if (Test-Path -LiteralPath $stateFile) { Remove-Item -LiteralPath $stateFile -Force }
        $binaryPath = '"' + $exe + '" serve --windows-service --config "' + $ConfigPath + '" --state-file "' + $stateFile + '"'
        New-Service -Name $ServiceName -BinaryPathName $binaryPath -DisplayName $ServiceDisplayName -StartupType Automatic -ErrorAction Stop | Out-Null
        $newServiceRegistered = $true

        $scCommands = @(
            @('description', $ServiceName, $ServiceDescription),
            @('failure', $ServiceName, 'reset=', '86400', 'actions=', 'restart/5000/restart/15000/restart/60000'),
            @('failureflag', $ServiceName, '1')
        )
        foreach ($scArgs in $scCommands) {
            & sc.exe @scArgs | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "sc.exe $($scArgs[0]) $ServiceName failed with exit code $LASTEXITCODE" }
        }

        if ($NoStart) {
            Write-Host "Windows service registered but not started (-NoStart): $ServiceName"
        } else {
            & sc.exe start $ServiceName | Out-Null
            $startExit = $LASTEXITCODE
            if ($startExit -ne 0) {
                throw "sc.exe start $ServiceName failed with exit code $startExit. Inspect the service and '$logFile'."
            }
            Wait-TsubasaServiceHealthy -StateFile $stateFile -LogFile $logFile -TimeoutSeconds 30
            $runningService = Get-Service -Name $ServiceName
            Write-Host "Windows service state: $([string]$runningService.Status) (service name: $ServiceName)"
        }
    }
} catch {
    $failure = $_
    $rollbackNotes = @()

    if ($newServiceRegistered) {
        try { Remove-TsubasaService } catch { $rollbackNotes += "remove new service: $($_.Exception.Message)" }
    }

    try {
        if ($oldCurrentMoved) {
            if ($backupDir -and (Test-Path -LiteralPath $backupDir)) {
                if (Test-Path -LiteralPath $Current) { Remove-Item -LiteralPath $Current -Recurse -Force }
                Move-Item -LiteralPath $backupDir -Destination $Current -ErrorAction Stop
                $oldCurrentMoved = $false
            } else {
                $rollbackNotes += "previous payload backup is missing: $backupDir"
            }
        } elseif ($newCurrentActivated -and (Test-Path -LiteralPath $Current)) {
            Remove-Item -LiteralPath $Current -Recurse -Force
            $newCurrentActivated = $false
        }
    } catch {
        $rollbackNotes += "payload restore: $($_.Exception.Message)"
    }

    if ($stageDir -and (Test-Path -LiteralPath $stageDir)) {
        try { Remove-Item -LiteralPath $stageDir -Recurse -Force } catch { $rollbackNotes += "stage cleanup: $($_.Exception.Message)" }
    }

    if ($null -ne $previousService) {
        try {
            $serviceNow = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
            if ($null -eq $serviceNow) {
                Restore-PreviousService -PreviousService $previousService -WasRunning $previousServiceWasRunning
            } elseif ($newServiceRegistered) {
                $rollbackNotes += "new service '$ServiceName' still exists; previous service was not restored"
            } elseif ($previousServiceWasRunning -and [string]$serviceNow.Status -eq 'Stopped') {
                & sc.exe start $ServiceName | Out-Null
                if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 1056) { throw "sc.exe start failed with exit code $LASTEXITCODE" }
                Wait-ServiceStatus -Name $ServiceName -Expected 'Running' -TimeoutSeconds 30
            }
        } catch {
            $rollbackNotes += "previous service restore: $($_.Exception.Message)"
        }
    }

    try {
        if ($null -ne $legacyTaskXml) {
            $taskNow = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
            if ($legacyTaskRemoved -and $null -eq $taskNow) {
                Register-ScheduledTask -TaskName $TaskName -Xml $legacyTaskXml -Force -ErrorAction Stop | Out-Null
                $taskNow = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
            }
            if ($legacyTaskWasRunning -and $null -ne $taskNow -and [string]$taskNow.State -ne 'Running') {
                Start-ScheduledTask -TaskName $TaskName -ErrorAction Stop
            }
        } elseif ($NoService -and $legacyTaskWasRunning) {
            $taskNow = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
            if ($null -ne $taskNow -and [string]$taskNow.State -ne 'Running') {
                Start-ScheduledTask -TaskName $TaskName -ErrorAction Stop
            }
        }
    } catch {
        $rollbackNotes += "legacy Scheduled Task restore: $($_.Exception.Message)"
    }

    if ($rollbackNotes.Count -gt 0) {
        throw ($failure.Exception.Message + ' Rollback also reported: ' + ($rollbackNotes -join '; '))
    }
    throw $failure
}

if ($backupDir -and (Test-Path -LiteralPath $backupDir)) {
    try { Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction Stop } catch { Write-Warning "Could not remove previous payload backup '$backupDir': $($_.Exception.Message)" }
}
if ($stageDir -and (Test-Path -LiteralPath $stageDir)) {
    try { Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction Stop } catch { Write-Warning "Could not remove staging directory '$stageDir': $($_.Exception.Message)" }
}

Write-Host "Installed Tsubasa-Sharp server $version"
Write-Host "  payload: $Current"
Write-Host "  config:  $ConfigPath"
Write-Host "  state:   $stateFile"
if (-not $NoService) {
    Write-Host "  service: $ServiceName (display name: $ServiceDisplayName, automatic startup, LocalSystem)"
    Write-Host "  log:     $logFile"
}
Write-Host 'Next steps:'
if ($NoService) {
    Write-Host '  1. Share the server URI printed by setup server only with people who should connect.'
    Write-Host '  2. Run the manual serve command printed above; no Windows service was registered.'
    Write-Host "  3. If clients connect from other hosts, allow UDP port $Port in Windows Firewall yourself."
} else {
    Write-Host '  1. Share the server URI printed by setup server only with people who should connect.'
    Write-Host "  2. Check the service with: sc.exe query $ServiceName; Get-Content '$stateFile'"
    Write-Host "  3. Service diagnostics: Get-Content '$logFile'"
    Write-Host "  4. If clients connect from other hosts, allow UDP port $Port in Windows Firewall yourself."
}
Write-Host ('  5. Uninstall: powershell -ExecutionPolicy Bypass -File "' + (Join-Path $InstallDir 'uninstall-server.ps1') + '"')
if ($NoService) {
    Write-Host 'Notes: files and config were installed without registering a Windows service; no firewall rules were changed.'
} else {
    Write-Host 'Notes: the SCM service runs as LocalSystem, starts automatically, restarts after failures, and was restarted by this install if it was already registered; no firewall rules were changed.'
}
