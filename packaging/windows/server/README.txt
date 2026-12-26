Tsubasa-Sharp server (Windows)
==============================

This archive is the NativeAOT CLI for Windows (win-x64 or win-arm64). The same executable provides the relay server and headless client commands.

Archive contents:

  tsubasa-sharp.exe        server / CLI executable
  gvisor-helper.exe        default TCP helper for local TUN clients
  wintun.dll               official Wintun 0.14.1 driver DLL (both Windows RIDs)
  wintun\LICENSE.txt, wintun\PROVENANCE.txt
  install-server.ps1       Windows service installer
  uninstall-server.ps1     Windows service uninstaller
  README.txt               this file
  VERSION, BUILD-INFO.txt, SHA256SUMS

On win-x64 the archive also carries WinDivert 2.2.2 files (WinDivert.dll, WinDivert64.sys, LICENSE.WinDivert, NOTICE.WinDivert). They support the optional Windows x64 fake-TCP carrier for relay/client sessions. The server itself does not need the gVisor helper; it is included because this archive also serves as a client CLI. The helper is located next to the executable by a local TUN client.

One-click install (already-elevated PowerShell 5.1+):

  irm https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server-en.ps1 | iex

  The bootstrap resolves the latest non-prerelease release (or the version in $env:TSUBASA_VERSION, without a leading v), downloads the matching win-x64/win-arm64 server archive and release SHA256SUMS, verifies SHA-256 and runs this archive's bundled install-server.ps1. The service install requires the elevated prompt. For a bare irm|iex use the English wrapper: the localized install-server-zh-CN.ps1 file starts with a UTF-8 BOM and works when run as a downloaded file. A downloaded copy of install-server-en.ps1 also accepts -Version and an offline archive when SHA256SUMS and tsubasa-sharp-<version>-win-<arch>.zip sit next to it.

  To pin from PowerShell, set the environment variable before the pipeline:
    $env:TSUBASA_VERSION = '0.4.0'; irm https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/install-server-en.ps1 | iex

The bootstrap scripts are not executed on a real Windows install path in this repository's local checks; CI exercises their logic with local fixture servers. Manual install from this archive:

Quick install (PowerShell 5.1+, elevated Administrator prompt):


  powershell -ExecutionPolicy Bypass -File .\install-server.ps1

  - InstallDir defaults to %ProgramData%\Tsubasa-Sharp\server.
  - Verifies SHA256SUMS, copies the payload to <InstallDir>\current, creates <InstallDir>\server.json when missing (setup server), and registers the automatic Windows service "TsubasaSharpServer" (display name "Tsubasa-Sharp Server") that runs under the Service Control Manager:
        tsubasa-sharp.exe serve --windows-service --config "<InstallDir>\server.json" --state-file "<InstallDir>\state\status.json"
  - The service runs as LocalSystem. The installer starts it unless -NoStart is passed and prints next steps. Administrator rights are required unless -NoService is passed.
  - Scheduled Tasks created by earlier installers are stopped and unregistered when found; their config is copied to ProgramData when the target config is new.
  - Options: -Port 443 -Listen 0.0.0.0:443 -HostName <host> -ConfigPath <path> -NoService -NoStart -SkipVerify -Force. -NoTask is a compatibility alias for -NoService; it installs files and config without registering a service and defaults InstallDir to %LOCALAPPDATA%\Programs\Tsubasa-Sharp\server.

Setup output includes the share URI and server password. Keep it private and share it only with people who should connect. The server config is JSON containing the password; protect the file with administrator/system permissions. `-NoService` is for staged files and does not create a service or Scheduled Task. The default `recommended` preset uses TLS-record outer obfuscation (`obfsPrefix: tls`) and `postQuantum: require`; clients must offer hybrid PQ and matching obfuscation. For older clients, create the config with `setup server --preset upstream-compatible` (alias `basic`), which writes `obfsPrefix: off` and `postQuantum: auto`. Explicit `--pq` overrides the policy. `--look-site HOST:PORT` enables optional Look instead, forces obfuscation off and requires UDP-compatible transport; it is resolved but not probed and has no fallback. Existing configs keep their values.

Using the one-click installers (release assets):

  install-server-en.ps1 or install-server-zh-CN.ps1 downloads the matching server archive for this CPU architecture, verifies it against the release SHA256SUMS, extracts it and runs the bundled install-server.ps1. It requires an elevated PowerShell prompt for a service install. Run the localized file as a downloaded file; for irm|iex use install-server-en.ps1. Pass -Version (or set $env:TSUBASA_VERSION) to pin a stable version; a downloaded script also works offline when SHA256SUMS and tsubasa-sharp-<version>-win-<arch>.zip sit next to it.

Manual use and options:

  .\tsubasa-sharp.exe --help
  .\tsubasa-sharp.exe setup server --port 443
  .\tsubasa-sharp.exe serve --config .\server.json --state-file .\status.json

Manage the installed service:

  Get-Service -Name TsubasaSharpServer
  Start-Service -Name TsubasaSharpServer
  Stop-Service -Name TsubasaSharpServer
  Restart-Service -Name TsubasaSharpServer

Firewall and carriers: the installer and serve do not change firewall rules. If clients connect from other hosts, allow the UDP port you chose (for example 443/UDP) in Windows Firewall with Advanced Security. Windows x64 can additionally serve fake-TCP when `serve` runs as Administrator with the WinDivert runtime files beside the executable; `transport: auto` keeps UDP available if fake-TCP setup fails, while explicit `fake-tcp` needs those prerequisites and a firewall/network that admits the raw TCP-looking carrier traffic. Windows arm64 does not support fake-TCP and rejects an explicit request with `E_TRANSPORT_UNSUPPORTED`. An installed LocalSystem service has the privilege for WinDivert if the files are present, but transport is still governed by the config.

Update: run the installer from the newer server archive again. Existing server.json is kept and the Windows service is replaced and restarted for the new payload. To roll back manually, stop the service and install a previously verified server archive with its matching files. There is no signed rollout controller on Windows.

Uninstall:

  powershell -ExecutionPolicy Bypass -File "<InstallDir>\uninstall-server.ps1"
  Add -PurgeConfig to also delete server.json. Uninstall must run elevated; it removes the TsubasaSharpServer service and any remaining Scheduled Task from earlier installs.

Signing: the executable is not Authenticode-signed; SmartScreen may warn. SHA-256 checksums detect changed bytes but are not publisher signatures. Verify the release bundle's signed metadata against trust material obtained through a trusted channel.