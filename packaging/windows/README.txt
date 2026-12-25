Tsubasa-Sharp desktop + CLI bundle — Windows (x64 / arm64)
===========================================================

Requirements: Windows 10 or later (x64 or arm64), PowerShell 5.1 or later.
No administrator rights are needed: this is a per-user installation.

The archive is tsubasa-sharp-client-<version>-win-x64.zip or
tsubasa-sharp-client-<version>-win-arm64.zip. Use install-server-en.ps1 or
install-server-zh-CN.ps1 from the GitHub Release to install only the server.

Install
-------
1. Extract this zip completely to a folder you can write to.
2. Open PowerShell in that folder and run:

     powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1

   (ExecutionPolicy Bypass is only for this process because release scripts
   are not code-signed. Read install.ps1 first if you prefer.)
3. Open a new terminal to use the CLI (the installer adds the cli folder
   to your user PATH unless you pass -NoPath), or launch "Tsubasa-Sharp"
   from the Start Menu / Desktop shortcut.

What gets installed
--------------------
  Default directory: %LOCALAPPDATA%\Programs\Tsubasa-Sharp
    cli\tsubasa-sharp.exe                 NativeAOT CLI (with server installer scripts)
    app\TsubasaSharp.App.Avalonia.exe     Avalonia desktop app
    uninstall.ps1, VERSION, README.txt, BUILD-INFO.txt, SHA256SUMS, .tsubasa-install-marker

install.ps1 first verifies every file against the bundled SHA256SUMS, then
copies the payload, adds the CLI directory to the user PATH, creates Desktop
and Start Menu shortcuts, and registers a per-user Apps & Features entry
under HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\Tsubasa-Sharp.

Options
-------
  -InstallDir <path>   Install somewhere else (must be writable by you).
  -NoPath              Do not modify the user PATH.
  -NoShortcuts         Do not create Desktop / Start Menu shortcuts.
  -NoRegistry          Do not add the Apps & Features entry.
  -SkipVerify          Skip SHA256SUMS verification (not recommended).
  -Force               Replace an existing non-Tsubasa-Sharp folder.

Example:
  powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1 -InstallDir "$env:USERPROFILE\Apps\Tsubasa-Sharp" -NoShortcuts

Signing and warnings
---------------------
  The Windows executables are NOT Authenticode-signed. Windows SmartScreen may
  show "Windows protected your PC" the first time you run them; choose "More
  info" then "Run anyway" only if you trust the source and SHA256SUMS matches.
  No installer bundle here ships a private signing key.

Uninstall
---------
  Use "Add or remove programs" (Tsubasa-Sharp entry) or run:

     powershell -NoProfile -ExecutionPolicy Bypass -File .\uninstall.ps1

  If you installed to a custom directory pass -InstallDir <path>. The uninstaller
  removes the owned cli/app folders, its shortcuts, the HKCU uninstall entry and
  the exact cli PATH entry. Other files and your own configuration are kept.

CLI quick check
---------------
  tsubasa-sharp --help
  tsubasa-sharp --version --json

Limitations
------------
  - No automatic update is included in this bundle; updating means installing a
    newer release over the old one.
  - The desktop app is distributed as a folder-based app, without a native
    MSIX/MSI installer.
  - See the release bundle SIGNING.txt and README.txt for the trust model.
