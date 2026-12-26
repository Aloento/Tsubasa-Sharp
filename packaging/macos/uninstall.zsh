#!/bin/zsh
# Tsubasa-Sharp per-user uninstaller for macOS arm64. No sudo required.
set -euo pipefail

prefix="${HOME}/.local"
app_dir="${HOME}/Applications"
remove_app=1

usage() {
  cat <<EOF
Usage: zsh uninstall.zsh [options]

Remove a per-user Tsubasa-Sharp CLI and desktop app installed by install.zsh.

Options:
  --prefix DIR       CLI prefix used at install time (default: \$HOME/.local)
  --app-dir DIR      app directory used at install time (default: \$HOME/Applications)
  --no-app           do not remove the desktop app (CLI only)
  -h, --help         show this help
EOF
}

while [ "$#" -gt 0 ]; do
  case "$1" in
    --prefix) [ "$#" -ge 2 ] || { echo "uninstall.zsh: --prefix needs a directory" >&2; exit 2; }; prefix="$2"; shift 2 ;;
    --prefix=*) prefix="${1#--prefix=}"; shift ;;
    --app-dir) [ "$#" -ge 2 ] || { echo "uninstall.zsh: --app-dir needs a directory" >&2; exit 2; }; app_dir="$2"; shift 2 ;;
    --app-dir=*) app_dir="${1#--app-dir=}"; shift ;;
    --no-app|--cli-only) remove_app=0; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "uninstall.zsh: unknown option: $1 (try --help)" >&2; exit 2 ;;
  esac
done

if [ -z "$prefix" ] || [ -z "$app_dir" ]; then
  echo "uninstall.zsh: --prefix and --app-dir must not be empty" >&2; exit 2
fi
if [ "$(uname -s)" != "Darwin" ]; then echo "uninstall.zsh: this uninstaller requires macOS" >&2; exit 1; fi

share_dir="$prefix/share/tsubasa-sharp"
cli_link="$prefix/bin/tsubasa-sharp"
marker=".tsubasa-install-marker"

# Preflight every destination before removing anything: a refused uninstall must
# leave the CLI symlink, CLI tree and app bundle exactly as they were.
remove_cli=0
if [ -e "$share_dir" ] || [ -L "$share_dir" ]; then
  if [ ! -d "$share_dir" ] || [ -L "$share_dir" ]; then
    echo "Refusing to remove $share_dir: it is not a Tsubasa-Sharp CLI install directory" >&2
    exit 1
  fi
  if [ ! -f "$share_dir/$marker" ]; then
    echo "Refusing to remove $share_dir: it has no Tsubasa-Sharp install marker" >&2
    exit 1
  fi
  remove_cli=1
fi

remove_existing_app=0
if [ "$remove_app" -eq 1 ]; then
  app_dest="$app_dir/TsubasaSharp.app"
  if [ -e "$app_dest" ] || [ -L "$app_dest" ]; then
    if [ ! -d "$app_dest" ] || [ -L "$app_dest" ]; then
      echo "Refusing to remove $app_dest: not a Tsubasa-Sharp app bundle" >&2
      exit 1
    fi
    bundle_id="$(/usr/libexec/PlistBuddy -c "Print :CFBundleIdentifier" "$app_dest/Contents/Info.plist" 2>/dev/null || true)"
    if [ "$bundle_id" != "io.github.aloento.tsubasharp" ] || [ ! -f "$app_dest/Contents/MacOS/TsubasaSharp.App.Avalonia" ]; then
      echo "Refusing to remove $app_dest: not a Tsubasa-Sharp app bundle" >&2
      exit 1
    fi
    remove_existing_app=1
  fi
fi

if [ -L "$cli_link" ]; then
  link_target="$(readlink "$cli_link")"
  if [ "$link_target" = "$share_dir/tsubasa-sharp" ]; then
    rm -f "$cli_link"
    echo "Removed CLI symlink: $cli_link"
  else
    echo "Left untouched (symlink points elsewhere): $cli_link -> $link_target"
  fi
elif [ -e "$cli_link" ]; then
  echo "Left untouched (not a symlink created by install.zsh): $cli_link" >&2
fi

if [ "$remove_cli" -eq 1 ]; then
  rm -rf "$share_dir"
  echo "Removed CLI files: $share_dir"
fi

if [ "$remove_existing_app" -eq 1 ]; then
  rm -rf "$app_dest"
  echo "Removed app: $app_dest"
fi

echo "Tsubasa-Sharp uninstall complete. User configuration and downloaded release files were not touched."
