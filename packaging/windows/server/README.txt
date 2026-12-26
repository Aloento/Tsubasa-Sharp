Tsubasa-Sharp server (Windows)
==============================

This archive is the NativeAOT server CLI for Windows (win-x64 or win-arm64):

  tsubasa-sharp.exe        server / CLI executable (also usable headless)
  install-server.ps1       Windows service installer
  uninstall-server.ps1     Windows service uninstaller
  README.txt               this file
  VERSION, BUILD-INFO.txt, SHA256SUMS

Quick install (PowerShell 5.1+, elevated Administrator prompt):

  powershell -ExecutionPolicy Bypass -File .\install-server.ps1

  - InstallDir defaults to %ProgramData%\Tsubasa-Sharp\server.
  - Verifies SHA256SUMS, copies the payload to <InstallDir>\current, creates
    <InstallDir>\server.json when missing (setup server), and registers the
    automatic Windows service "TsubasaSharpServer" (display name
    "Tsubasa-Sharp Server") that runs under the Service Control Manager:
        tsubasa-sharp.exe serve --windows-service
        --config "<InstallDir>\server.json"
        --state-file "<InstallDir>\state\status.json"
  - The service runs as LocalSystem. The installer starts it unless -NoStart is
    passed and prints next steps. Administrator rights are required unless
    -NoService is passed.
  - Existing legacy "Tsubasa-Sharp Server" Scheduled Tasks are stopped and
    unregistered during upgrade, and their config is copied to ProgramData when
    the target config is new.
  - Options: -Port 443 -Listen 0.0.0.0:443 -HostName <host> -ConfigPath <path>
    -NoService -NoStart -SkipVerify -Force. -NoTask is a compatibility alias for
    -NoService; it installs files and config without registering a service and
    defaults InstallDir to %LOCALAPPDATA%\Programs\Tsubasa-Sharp\server.

The setup server output prints the share URI and server password. Keep it
private and share it only with people who should connect. The server config is
stored as JSON; protect the file with administrator and system permissions.

Using the attached one-click installers (release assets):

  install-server-en.ps1 or install-server-zh-CN.ps1 downloads the matching server
  archive for this CPU architecture, verifies it against the release SHA256SUMS,
  extracts it to a temporary folder and runs the bundled install-server.ps1.
  It requests an elevated prompt for a service install. It also works offline
  when SHA256SUMS and tsubasa-sharp-<version>-win-<arch>.zip sit next to the script.

Manual use and options:

  .\tsubasa-sharp.exe --help
  .\tsubasa-sharp.exe setup server --port 443
  .\tsubasa-sharp.exe serve --config .\server.json --state-file .\status.json

Manage the installed service:

  Get-Service -Name TsubasaSharpServer
  Start-Service -Name TsubasaSharpServer
  Stop-Service -Name TsubasaSharpServer
  Restart-Service -Name TsubasaSharpServer

Firewall: the installer and serve do not change firewall rules. If clients
connect from other hosts, allow the UDP port you chose yourself (for example
443/UDP) in Windows Firewall with Advanced Security.

Update: run the installer from the newer server archive again. Existing
server.json is kept and the Windows service is replaced and restarted for the
new payload.

Uninstall:

  powershell -ExecutionPolicy Bypass -File "<InstallDir>\uninstall-server.ps1"
  Add -PurgeConfig to also delete server.json. Uninstall must run elevated; it
  removes the TsubasaSharpServer service and the legacy Scheduled Task if present.

Signing: the executable is not Authenticode signed; SmartScreen may warn.
Checksums detect changed bytes; they are not signatures.
