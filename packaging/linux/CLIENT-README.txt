Tsubasa-Sharp desktop client (Linux)
===================================

This archive is the self-contained Avalonia desktop client for Linux x64 or
arm64. It is a CoreCLR self-contained publish output: no .NET runtime is
required on the machine. It is not the server installer.

  install.sh        per-user desktop installer (recommended)
  uninstall.sh      removes the desktop client installed by install.sh
  README.txt        this file
  TsubasaSharp.App.Avalonia   desktop executable (start it directly if you prefer)
  VERSION, BUILD-INFO.txt, SHA256SUMS
  other publish files (libraries, runtime files, resources)

Install (no sudo):

  tar -xzf tsubasa-sharp-client-<version>-linux-<x64|arm64>.tar.gz
  cd tsubasa-sharp-client-<version>-linux-<x64|arm64>
  ./install.sh

  install.sh verifies SHA256SUMS, copies the payload to
  ${XDG_DATA_HOME:-$HOME/.local/share}/tsubasa-sharp/client/<version>, points the
  current symlink at it, writes the $HOME/.local/bin/tsubasa-sharp-client wrapper,
  and adds a desktop menu entry. Options: --prefix DIR, --bin-dir DIR,
  --no-desktop-entry, --skip-verify (development only).

  Run it from the application menu or with: ~/.local/bin/tsubasa-sharp-client
  Uninstall (default paths):
    bash ${XDG_DATA_HOME:-$HOME/.local/share}/tsubasa-sharp/client/uninstall.sh
  If you installed with --prefix or --bin-dir, pass the same options to the
  installed uninstaller:
    bash <PREFIX>/client/uninstall.sh --prefix <PREFIX> --bin-dir <BIN_DIR>

Direct run (without installing):

  ./TsubasaSharp.App.Avalonia

Notes:

  - The desktop client needs a graphical session (X11 or Wayland/XWayland).
  - The client launches the bundled/installed tsubasa-sharp CLI for tunnel sessions
    on desktop. Keep a tsubasa-sharp command on PATH (the server archive or the
    Windows/macOS bundles provide it); the Linux desktop installer does not install
    a CLI by itself.
  - No automatic updater is included; download a newer release to update.
  - This archive is not GPG-signed. SHA256SUMS detects changed bytes only.
