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

mkdir -p "$bin_dir" "$prefix/share"
if [ -e "$share_dir" ] && [ ! -d "$share_dir" ]; then
  echo "install.zsh: $share_dir exists and is not a directory" >&2; exit 1
fi
if [ -d "$share_dir" ] && [ -n "$(ls -A "$share_dir" 2>/dev/null || true)" ] && [ ! -f "$share_dir/$marker" ]; then
  echo "install.zsh: $share_dir is not a previous Tsubasa-Sharp CLI install; choose a different --prefix" >&2; exit 1
fi
if [ -e "$cli_link" ] && [ ! -L "$cli_link" ]; then
  echo "install.zsh: $cli_link already exists and is not a symlink; remove it or choose a different --prefix" >&2; exit 1
fi

rm -rf "$share_dir"
mkdir -p "$share_dir"
cp -R "$bundle/cli/." "$share_dir/"
chmod +x "$share_dir/tsubasa-sharp"
printf "%s\n" "tsubasa-sharp-install v1 (cli)" > "$share_dir/$marker"
ln -sfn "$share_dir/tsubasa-sharp" "$cli_link"
echo "Installed CLI: $cli_link -> $share_dir/tsubasa-sharp"

if [ "$install_app" -eq 1 ]; then
  app_src="$bundle/TsubasaSharp.app"
  app_dest="$app_dir/TsubasaSharp.app"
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
    rm -rf "$app_dest"
  fi
  mkdir -p "$app_dir"
  ditto "$app_src" "$app_dest"
  if command -v codesign >/dev/null 2>&1; then
    codesign --verify --deep --strict --verbose=2 "$app_dest"
  fi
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
echo "Verify the CLI with: $cli_link --version --json"
echo "The app is ad-hoc signed, not Developer ID signed or notarized. macOS Gatekeeper may"
echo "block the first launch. If you trust the release SHA256SUMS, see README.txt for the"
echo "manual quarantine-removal choice; this installer does not bypass Gatekeeper for you."
