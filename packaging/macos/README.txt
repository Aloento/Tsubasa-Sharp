Tsubasa-Sharp desktop + CLI bundle — macOS (arm64)
===================================================

Requirements: macOS 12 or later on Apple silicon (arm64). Intel Macs are not
supported by this bundle. No sudo / administrator rights are required.

Install
-------
1. Extract the complete tarball:
     tar -xzf tsubasa-sharp-client-<version>-osx-arm64.tar.gz
     cd tsubasa-sharp-client-<version>-osx-arm64

   The archive contains TsubasaSharp.app/, cli/tsubasa-sharp, install.zsh,
   uninstall.zsh, README.txt, VERSION, BUILD-INFO.txt and SHA256SUMS.
2. Run the installer from Terminal:
     zsh install.zsh
3. Start the CLI with ~/.local/bin/tsubasa-sharp (add ~/.local/bin to PATH if
   needed) or open ~/Applications/TsubasaSharp.app.

Options
-------
  --prefix DIR       CLI prefix (default: $HOME/.local). Installs DIR/bin/tsubasa-sharp
                     and DIR/share/tsubasa-sharp/.
  --app-dir DIR      Destination folder for TsubasaSharp.app (default: $HOME/Applications).
  --no-app           Install the CLI only (alias: --cli-only).
  --skip-verify      Skip SHA256SUMS verification (not recommended).
  -h, --help         Show installer help.

Example: zsh install.zsh --prefix "$HOME/.local" --app-dir "$HOME/Applications"

What install.zsh does
---------------------
  - Verifies every file against the bundled SHA256SUMS with shasum -a 256 -c.
  - Copies the NativeAOT CLI into PREFIX/share/tsubasa-sharp/ and creates the
    symlink PREFIX/bin/tsubasa-sharp.
  - Copies TsubasaSharp.app to APP_DIR and verifies its code signature with
    codesign --verify --deep --strict when codesign is available.
  - Refuses to overwrite unrelated files or app bundles.

Signing, Gatekeeper and first launch
------------------------------------
  The desktop app is signed with an AD-HOC signature only (codesign --sign -).
  It is NOT signed with an Apple Developer ID, NOT notarized and NOT stapled.
  Gatekeeper therefore may block the first launch with a message such as
  "Apple could not verify TsubasaSharp.app is free of malware". The CLI and
  tarball are not notarized either; macOS may warn when running downloaded
  binaries. The bundle ships no Apple signing identity.

  Only proceed if you obtained the tarball from a source you trust and
  SHA256SUMS (plus the release signatures where applicable, see the release
  bundle SIGNING.txt) verifies. Your options as a user are:
    - Try right-click (or Control-click) > Open on the app; newer macOS
      versions may still refuse ad-hoc signed apps.
    - If you accept the risk for this app, remove the quarantine attribute:
        xattr -dr com.apple.quarantine "$HOME/Applications/TsubasaSharp.app"
      This is a manual security trade-off; install.zsh does not do it for you.
  The CLI symlink requires no app-bundle Gatekeeper approval, but the same
  notarization caveat applies to its binaries.

Uninstall
---------
  Run the uninstaller bundled here (or copied to PREFIX/share/tsubasa-sharp/):
     zsh uninstall.zsh
  Pass the same --prefix / --app-dir you used at install time if they were
  custom. Use --no-app to keep the desktop app. The uninstaller only removes
  its own symlink (exact target match), the CLI share directory with the
  Tsubasa-Sharp install marker, and a TsubasaSharp.app whose bundle identifier
  is io.github.aloento.tsubasharp. Other files are left untouched.

Quick checks
------------
  ~/.local/bin/tsubasa-sharp --help
  ~/.local/bin/tsubasa-sharp --version --json

Limitations
------------
  - No automatic update is included in this bundle; installing a newer release
    replaces the old one.
  - No .dmg or PKG installer is produced; the bundle is a tar.gz with a .app.
  - The bundle is ad-hoc signed; there is no notarization, Developer ID,
    hardened runtime ticket or universal binary (arm64 only).
