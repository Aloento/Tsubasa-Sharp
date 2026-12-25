Tsubasa-Sharp server (Windows)
==============================

This archive is the NativeAOT server CLI for Windows (win-x64 or win-arm64):

  tsubasa-sharp.exe        server / CLI executable (also usable headless)
  install-server.ps1       per-user server installer
  uninstall-server.ps1     per-user server uninstaller
  README.txt               this file
  VERSION, BUILD-INFO.txt, SHA256SUMS

Quick install (PowerShell 5.1+, no administrator rights):

  powershell -ExecutionPolicy Bypass -File .\install-server.ps1

  - InstallDir defaults to %LOCALAPPDATA%\Programs\Tsubasa-Sharp\server.
  - Verifies SHA256SUMS, copies the payload to <InstallDir>\current, creates
    <InstallDir>\server.json when missing (setup server), and registers the
    per-user Scheduled Task "Tsubasa-Sharp Server" that runs at logon:
        tsubasa-sharp.exe serve --config "<InstallDir>\server.json"
        --state-file "<InstallDir>\state\status.json"
  - Starts the task and prints next steps. This is a background Scheduled Task,
    not a Windows SCM service. A console window may stay visible while it runs.
  - Options: -Port 443 -Listen 0.0.0.0:443 -HostName <host> -ConfigPath <path>
    -NoTask -NoStart -SkipVerify -Force.

The setup server output prints the share URI and server password. Keep it
private and share it only with people who should connect. The server config is
stored as JSON; protect the file with your account permissions.

Using the attached one-click installers (release assets):

  install-server-en.ps1 or install-server-zh-CN.ps1 downloads the matching server
  archive for this CPU architecture, verifies it against the release SHA256SUMS,
  extracts it to a temporary folder and runs the bundled install-server.ps1.
  It also works offline when SHA256SUMS and tsubasa-sharp-<version>-win-<arch>.zip
  sit next to the script.

Manual use and options:

  .\tsubasa-sharp.exe --help
  .\tsubasa-sharp.exe setup server --port 443
  .\tsubasa-sharp.exe serve --config .\server.json --state-file .\status.json

Firewall: the installer and serve do not change firewall rules. If clients
connect from other hosts, allow the UDP port you chose yourself (for example
443/UDP) in Windows Firewall with Advanced Security.

Update: run the installer from the newer server archive again; existing
server.json is kept and the task is re-registered for the new payload.

Uninstall:

  powershell -ExecutionPolicy Bypass -File "<InstallDir>\uninstall-server.ps1"
  Add -PurgeConfig to also delete server.json.

Signing: the executable is not Authenticode signed; SmartScreen may warn.
Checksums detect changed bytes; they are not signatures.
