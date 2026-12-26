#!/bin/zsh
# Tsubasa-Sharp per-user installer for macOS arm64. No sudo required.
set -euo pipefail

script_dir="$(cd "$(dirname "$0")" && pwd)"
bundle="$script_dir"
prefix="${HOME}/.local"
app_dir="${HOME}/Applications"
install_app=1
verify=1

usage() {
  cat <<EOF
Usage: zsh install.zsh [options]

Install the bundled Tsubasa-Sharp CLI (and desktop app) for the current user.

Options:
  --prefix DIR       CLI prefix (default: \$HOME/.local)
                     installs DIR/bin/tsubasa-sharp and DIR/share/tsubasa-sharp/
                     The app auto-detects the CLI only at the default prefix.
                     With a custom --prefix, launch the app with
                     TSUBASA_CLI_PATH="DIR/bin/tsubasa-sharp" (or the installed
                     CLI path) when starting it from a terminal.
  --app-dir DIR      where to place TsubasaSharp.app (default: \$HOME/Applications)
  --no-app           do not install the desktop app (CLI only)
  --skip-verify      skip SHA256SUMS verification (not recommended)
  -h, --help         show this help

This bundle supports macOS arm64 only. It is ad-hoc signed, not notarized.
EOF
}

while [ "$#" -gt 0 ]; do
  case "$1" in
    --prefix) [ "$#" -ge 2 ] || { echo "install.zsh: --prefix needs a directory" >&2; exit 2; }; prefix="$2"; shift 2 ;;
    --prefix=*) prefix="${1#--prefix=}"; shift ;;
    --app-dir) [ "$#" -ge 2 ] || { echo "install.zsh: --app-dir needs a directory" >&2; exit 2; }; app_dir="$2"; shift 2 ;;
    --app-dir=*) app_dir="${1#--app-dir=}"; shift ;;
    --no-app|--cli-only) install_app=0; shift ;;
    --skip-verify) verify=0; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "install.zsh: unknown option: $1 (try --help)" >&2; exit 2 ;;
  esac
done

if [ -z "$prefix" ] || [ -z "$app_dir" ]; then
  echo "install.zsh: --prefix and --app-dir must not be empty" >&2
  exit 2
fi

if [ "$(uname -s)" != "Darwin" ]; then
  echo "install.zsh: this installer requires macOS" >&2
  exit 1
fi
if [ "$(uname -m)" != "arm64" ]; then
  echo "install.zsh: this bundle supports macOS arm64 (Apple silicon) only" >&2
  exit 1
fi

for required in VERSION SHA256SUMS cli/tsubasa-sharp; do
  if [ ! -f "$bundle/$required" ]; then
    echo "install.zsh: bundle is missing $required; extract the complete macOS installer first" >&2
    exit 1
  fi
done
if [ "$install_app" -eq 1 ]; then
  if [ ! -f "$bundle/TsubasaSharp.app/Contents/Info.plist" ] || [ ! -x "$bundle/TsubasaSharp.app/Contents/MacOS/TsubasaSharp.App.Avalonia" ]; then
    echo "install.zsh: bundle is missing TsubasaSharp.app; use --no-app for CLI only" >&2
    exit 1
  fi
fi

version="$(tr -d "\r\n" < "$bundle/VERSION")"
if [ -z "$version" ]; then echo "install.zsh: VERSION is empty" >&2; exit 1; fi

if [ "$verify" -eq 1 ]; then
  if ! command -v shasum >/dev/null 2>&1; then
    echo "install.zsh: shasum is required for SHA256SUMS verification (or pass --skip-verify)" >&2
    exit 1
  fi
  echo "Verifying SHA256SUMS..."
  (cd "$bundle" && shasum -a 256 -c SHA256SUMS)
else
  echo "Warning: skipping SHA256SUMS verification (--skip-verify)" >&2
fi

share_dir="$prefix/share/tsubasa-sharp"
bin_dir="$prefix/bin"
cli_link="$bin_dir/tsubasa-sharp"
marker=".tsubasa-install-marker"
app_src="$bundle/TsubasaSharp.app"
app_dest="$app_dir/TsubasaSharp.app"

if [ -e "$share_dir" ] && [ ! -d "$share_dir" ]; then
  echo "install.zsh: $share_dir exists and is not a directory" >&2; exit 1
fi
if [ -d "$share_dir" ] && [ -n "$(ls -A "$share_dir" 2>/dev/null || true)" ] && [ ! -f "$share_dir/$marker" ]; then
  echo "install.zsh: $share_dir is not a previous Tsubasa-Sharp CLI install; choose a different --prefix" >&2; exit 1
fi
if [ -e "$cli_link" ] && [ ! -L "$cli_link" ]; then
  echo "install.zsh: $cli_link already exists and is not a symlink; remove it or choose a different --prefix" >&2; exit 1
fi

# Validate the bundled app and any existing destination before changing
# anything under share_dir, bin_dir or app_dest.
if [ "$install_app" -eq 1 ]; then
  source_id="$(/usr/libexec/PlistBuddy -c "Print :CFBundleIdentifier" "$app_src/Contents/Info.plist")"
  if [ "$source_id" != "io.github.aloento.tsubasharp" ]; then
    echo "install.zsh: unexpected bundle identifier in the bundled app: $source_id" >&2; exit 1
  fi
  if [ -e "$app_dest" ]; then
    if [ ! -d "$app_dest" ] || [ ! -f "$app_dest/Contents/Info.plist" ]; then
      echo "install.zsh: $app_dest exists but is not a TsubasaSharp.app bundle" >&2; exit 1
    fi
    dest_id="$(/usr/libexec/PlistBuddy -c "Print :CFBundleIdentifier" "$app_dest/Contents/Info.plist" 2>/dev/null || true)"
    if [ "$dest_id" != "io.github.aloento.tsubasharp" ]; then
      echo "install.zsh: $app_dest belongs to a different app; choose another --app-dir" >&2; exit 1
    fi
  fi
  if ! command -v ditto >/dev/null 2>&1; then
    echo "install.zsh: ditto is required to install the desktop app" >&2; exit 1
  fi
fi

# Stage and verify everything first; any failure during the swaps below
# restores the previous CLI directory, launcher symlink and app bundle.
stage_cli=""
stage_app_root=""
stage_app=""
backup_cli_root=""
backup_cli=""
backup_app_root=""
backup_app=""
old_cli_exists=0
old_cli_target=""
cli_touched=0
link_touched=0
app_touched=0
committed=0

rollback() {
  local exit_status=$?
  local cli_restore_failed=0
  local app_restore_failed=0
  set +e
  trap - EXIT
  if [ "$committed" -ne 1 ]; then
    # A backup may exist even when the touched flag was not set yet (for example
    # when an interruption landed just after the backup move). Restore from that
    # evidence; an empty backup path after a failed move leaves the live tree alone.
    if [ "$app_touched" -eq 1 ] || { [ -n "$backup_app" ] && [ -e "$backup_app" ]; }; then
      rm -rf "$app_dest"
      if [ -n "$backup_app" ] && [ -e "$backup_app" ]; then
        if ! mv "$backup_app" "$app_dest"; then
          app_restore_failed=1
        fi
      fi
    fi
    if [ "$link_touched" -eq 1 ]; then
      rm -f "$cli_link"
      if [ "$old_cli_exists" -eq 1 ]; then
        ln -s "$old_cli_target" "$cli_link"
      fi
    fi
    if [ "$cli_touched" -eq 1 ] || { [ -n "$backup_cli" ] && [ -e "$backup_cli" ]; }; then
      rm -rf "$share_dir"
      if [ -n "$backup_cli" ] && [ -e "$backup_cli" ]; then
        if ! mv "$backup_cli" "$share_dir"; then
          cli_restore_failed=1
        fi
      fi
    fi
  fi
  [ -n "$stage_cli" ] && rm -rf "$stage_cli"
  [ -n "$stage_app_root" ] && rm -rf "$stage_app_root"
  # Keep any backup root that still holds data after a failed restore so the old
  # install remains recoverable. Clean backups only after rollback or commit.
  if [ "$committed" -eq 1 ] || [ "$cli_restore_failed" -eq 0 ]; then
    [ -n "$backup_cli_root" ] && rm -rf "$backup_cli_root"
  fi
  if [ "$committed" -eq 1 ] || [ "$app_restore_failed" -eq 0 ]; then
    [ -n "$backup_app_root" ] && rm -rf "$backup_app_root"
  fi
  if [ "$cli_restore_failed" -eq 1 ] && [ -n "$backup_cli" ]; then
    echo "install.zsh: failed to restore the previous CLI; backup retained at $backup_cli (move it back to $share_dir after resolving the error)" >&2
  fi
  if [ "$app_restore_failed" -eq 1 ] && [ -n "$backup_app" ]; then
    echo "install.zsh: failed to restore the previous app bundle; backup retained at $backup_app (move it back to $app_dest after resolving the error)" >&2
  fi
  exit "$exit_status"
}
trap rollback EXIT

mkdir -p "$bin_dir" "$prefix/share"
if [ "$install_app" -eq 1 ]; then mkdir -p "$app_dir"; fi

stage_cli="$(mktemp -d "$prefix/share/.tsubasa-cli-install.XXXXXX")"
chmod 0755 "$stage_cli"
cp -R "$bundle/cli/." "$stage_cli/"
chmod +x "$stage_cli/tsubasa-sharp"
printf "%s\n" "tsubasa-sharp-install v1 (cli)" > "$stage_cli/$marker"

if [ "$install_app" -eq 1 ]; then
  stage_app_root="$(mktemp -d "$app_dir/.tsubasa-app-install.XXXXXX")"
  stage_app="$stage_app_root/TsubasaSharp.app"
  ditto "$app_src" "$stage_app"
  staged_id="$(/usr/libexec/PlistBuddy -c "Print :CFBundleIdentifier" "$stage_app/Contents/Info.plist")"
  if [ "$staged_id" != "io.github.aloento.tsubasharp" ]; then
    echo "install.zsh: staged app has unexpected bundle identifier: $staged_id" >&2
    exit 1
  fi
  if command -v codesign >/dev/null 2>&1; then
    codesign --verify --deep --strict --verbose=2 "$stage_app"
  fi
fi

if [ -L "$cli_link" ]; then
  old_cli_exists=1
  old_cli_target="$(readlink "$cli_link")"
fi

# Swap the CLI into place, keeping the previous directory for rollback. Only
# arm rollback after the backup move succeeded (or no old CLI existed), so a
# failed backup setup can never make rollback delete the live old directory.
if [ -d "$share_dir" ]; then
  backup_cli_root="$(mktemp -d "$prefix/share/.tsubasa-cli-backup.XXXXXX")"
  backup_cli="$backup_cli_root/old"
  mv "$share_dir" "$backup_cli"
fi
cli_touched=1
mv "$stage_cli" "$share_dir"
stage_cli=""

# Replace the launcher symlink only after the new CLI target is in place.
link_touched=1
rm -f "$cli_link"
ln -s "$share_dir/tsubasa-sharp" "$cli_link"

# Swap the verified app bundle into place, keeping the previous bundle for rollback.
if [ "$install_app" -eq 1 ]; then
  if [ -e "$app_dest" ]; then
    backup_app_root="$(mktemp -d "$app_dir/.tsubasa-app-backup.XXXXXX")"
    backup_app="$backup_app_root/TsubasaSharp.app"
    mv "$app_dest" "$backup_app"
  fi
  app_touched=1
  mv "$stage_app" "$app_dest"
  stage_app=""
fi

committed=1

echo "Installed CLI: $cli_link -> $share_dir/tsubasa-sharp"
if [ "$install_app" -eq 1 ]; then
  echo "Installed app: $app_dest"
fi

echo ""
echo "Installed Tsubasa-Sharp $version for the current user (no sudo used)."
echo "  CLI: $cli_link"
if [ "$install_app" -eq 1 ]; then echo "  App: $app_dir/TsubasaSharp.app"; fi
case ":${PATH}:" in
  *":${bin_dir}:"*) ;;
  *) echo "Note: $bin_dir is not on your PATH. Add: export PATH=\"$bin_dir:\$PATH\"" ;;
esac
if [ "$install_app" -eq 1 ] && [ "$prefix" != "${HOME}/.local" ]; then
  echo "Note: the app only auto-detects the CLI at the default prefix ($HOME/.local)."
  echo "For custom --prefix $prefix, start the app with TSUBASA_CLI_PATH=\"$cli_link\" (or pass it in the environment)."
fi
echo "Verify the CLI with: $cli_link --version --json"
echo "The app is ad-hoc signed, not Developer ID signed or notarized. macOS Gatekeeper may"
echo "block the first launch. If you trust the release SHA256SUMS, see README.txt for the"
echo "manual quarantine-removal choice; this installer does not bypass Gatekeeper for you."
