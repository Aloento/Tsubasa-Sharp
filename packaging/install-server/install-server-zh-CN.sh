#!/usr/bin/env bash
# Tsubasa-Sharp Linux 服务器一键安装脚本（简体中文）。
#
# 可在线使用（从 GitHub Releases 下载对应的 NativeAOT 服务器压缩包和
# SHA256SUMS），也可离线使用（把 SHA256SUMS 和压缩包放在本脚本同目录，
# 或传 --archive）。校验通过后调用压缩包内的 install.sh，在缺少配置时创建
# /etc/tsubasa-sharp/server.json，执行 `rollout bootstrap` 启动并健康检查
# systemd 服务，设置开机启用并打印后续步骤。需要 curl、tar、sha256sum 和 sudo。
set -euo pipefail
umask 022

SELF=${0##*/}
SCRIPT_PATH=${BASH_SOURCE[0]:-}
if [ -n "$SCRIPT_PATH" ] && [ -f "$SCRIPT_PATH" ]; then
  SCRIPT_DIR=$(cd -- "$(dirname -- "$SCRIPT_PATH")" && pwd -P)
  HAVE_SCRIPT_FILE=1
else
  # 通过管道执行（curl ... | bash）时没有脚本目录，不能从 $PWD 猜测本地压缩包。
  SCRIPT_DIR=$PWD
  HAVE_SCRIPT_FILE=0
fi
REPO=Aloento/Tsubasa-Sharp
ROLLOUT_STATE=/var/lib/tsubasa-sharp/rollout/state.json
SEMVER_RE='^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$'
REQUESTED_VERSION=${TSUBASA_VERSION:-latest}
RELEASE_BASE=${TSUBASA_RELEASE_BASE_URL:-https://github.com/$REPO/releases/download}
LATEST_URL=${TSUBASA_LATEST_URL:-https://github.com/$REPO/releases/latest}
RID=""
ARCHIVE=""
PORT=443
LISTEN=""
ADVERT_HOST=""
NO_SERVICE=0
SKIP_VERIFY=0

say() { printf "%s: %s\n" "$SELF" "$*"; }
die() { printf "%s: error: %s\n" "$SELF" "$*" >&2; exit 1; }

trim_slashes() {
  local value=$1
  while [ "${#value}" -gt 0 ] && [ "${value%/}" != "$value" ]; do value=${value%/}; done
  printf "%s" "$value"
}

validate_url() {
  local url=$1 label=$2
  case "$url" in
    https://?*) return 0 ;;
    http://127.0.0.1|http://127.0.0.1[:/]*|http://localhost|http://localhost[:/]*|http://\[::1\]|http://\[::1\][:/]*) return 0 ;;
  esac
  die "$label 必须使用 https（只有回环测试服务器允许明文 http）：$url"
}

curl_fetch() {
  local url=$1
  shift
  case "$url" in
    http://*) curl --proto '=http,https' --proto-redir '=http,https' "$@" "$url" ;;
    *) curl --proto '=https' --proto-redir '=https' "$@" "$url" ;;
  esac
}



usage() {
  cat <<EOF
用法：sudo bash install-server-zh-CN.sh [选项]
      curl -fsSL <release>/install-server-zh-CN.sh | sudo bash

下载并为本机安装 Tsubasa-Sharp Linux 服务器，然后以 systemd 单元
tsubasa-sharp.service 启动并在开机时启用。

选项：
  --version VERSION   发布版本号，不带前缀 v（默认：最新发布）。
  --rid RID           linux-x64 或 linux-arm64（默认：按 uname -m 自动识别）。
  --archive PATH      不下载，直接使用该服务器压缩包。
  --port PORT         新建配置的 UDP 监听端口（默认：443）。
  --listen ADDR       新建配置的监听地址，例如 0.0.0.0:443。
  --host HOST         新建配置的分享 URI 中对外公布的主机。
  --no-service        只安装文件；不创建配置、不执行 bootstrap、不设置启用。
  --skip-verify       跳过 SHA-256 校验（仅用于本地开发）。
  -h, --help          显示本帮助。

环境变量：
  TSUBASA_VERSION            未传 --version 时使用的默认发布版本。
  TSUBASA_RELEASE_BASE_URL   发布下载基础地址（默认：GitHub Releases）。
  TSUBASA_LATEST_URL         通过重定向解析最新版本的 URL。
除回环测试服务器外，URL 必须使用 https。

离线使用：把 install-server-zh-CN.sh、SHA256SUMS 和
tsubasa-sharp-<version>-linux-<arch>.tar.gz 放在同一目录后运行脚本。
已存在的 /etc/tsubasa-sharp/server.json 永远不会被覆盖。
EOF
}

while [ "$#" -gt 0 ]; do
  case "$1" in
    --version) [ "$#" -ge 2 ] || die "--version 需要一个值"; REQUESTED_VERSION="$2"; shift 2 ;;
    --version=*) REQUESTED_VERSION="${1#--version=}"; shift ;;
    --rid) [ "$#" -ge 2 ] || die "--rid 需要一个值"; RID="$2"; shift 2 ;;
    --rid=*) RID="${1#--rid=}"; shift ;;
    --archive) [ "$#" -ge 2 ] || die "--archive 需要一个路径"; ARCHIVE="$2"; shift 2 ;;
    --archive=*) ARCHIVE="${1#--archive=}"; shift ;;
    --port) [ "$#" -ge 2 ] || die "--port 需要一个值"; PORT="$2"; shift 2 ;;
    --port=*) PORT="${1#--port=}"; shift ;;
    --listen) [ "$#" -ge 2 ] || die "--listen 需要一个值"; LISTEN="$2"; shift 2 ;;
    --listen=*) LISTEN="${1#--listen=}"; shift ;;
    --host) [ "$#" -ge 2 ] || die "--host 需要一个值"; ADVERT_HOST="$2"; shift 2 ;;
    --host=*) ADVERT_HOST="${1#--host=}"; shift ;;
    --no-service) NO_SERVICE=1; shift ;;
    --skip-verify) SKIP_VERIFY=1; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "$SELF: 未知选项：$1（试试 --help）" >&2; exit 2 ;;
  esac
done

REQUESTED_VERSION=${REQUESTED_VERSION#v}
case "$PORT" in ""|*[!0-9]*) die "--port 必须是数字" ;; esac
if [ "$REQUESTED_VERSION" != latest ]; then
  printf "%s" "$REQUESTED_VERSION" | grep -Eq "$SEMVER_RE" || die "发布版本无效：$REQUESTED_VERSION"
fi
RELEASE_BASE=$(trim_slashes "$RELEASE_BASE")
LATEST_URL=$(trim_slashes "$LATEST_URL")
validate_url "$RELEASE_BASE" "TSUBASA_RELEASE_BASE_URL"
validate_url "$LATEST_URL" "TSUBASA_LATEST_URL"

if [ "$(uname -s)" != "Linux" ]; then
  die "此安装脚本仅适用于 Linux；Windows 请使用 install-server-zh-CN.ps1"
fi
if [ -z "$RID" ]; then
  machine=$(uname -m)
  case "$machine" in
    x86_64|amd64) RID=linux-x64 ;;
    aarch64|arm64) RID=linux-arm64 ;;
    *) die "不支持的 CPU 架构：$machine（请使用 --rid linux-x64 或 linux-arm64）" ;;
  esac
fi
case "$RID" in linux-x64|linux-arm64) ;; *) die "--rid 必须是 linux-x64 或 linux-arm64" ;; esac
ARCH_SUFFIX=${RID#linux-}

WORK=""
cleanup() { if [ -n "$WORK" ] && [ -d "$WORK" ]; then rm -rf -- "$WORK"; fi; }
trap cleanup EXIT

VERSION=""
if [ -z "$ARCHIVE" ] && [ "$HAVE_SCRIPT_FILE" -eq 1 ]; then
  # 只在本脚本以文件方式运行时查找同目录压缩包（离线使用）。
  if [ "$REQUESTED_VERSION" = latest ]; then
    shopt -s nullglob
    candidates=("$SCRIPT_DIR"/tsubasa-sharp-[0-9]*-linux-"$ARCH_SUFFIX".tar.gz)
    shopt -u nullglob
  else
    candidates=("$SCRIPT_DIR/tsubasa-sharp-$REQUESTED_VERSION-$RID.tar.gz")
  fi
  if [ "${#candidates[@]}" -gt 1 ]; then
    die "在 $SCRIPT_DIR 中找到多个本地服务器压缩包；请传 --archive 或 --version"
  elif [ "${#candidates[@]}" -eq 1 ]; then
    ARCHIVE=${candidates[0]}
    base=${ARCHIVE##*/}
    base=${base#tsubasa-sharp-}
    VERSION=${base%-$RID.tar.gz}
    say "使用本地压缩包：$ARCHIVE"
  fi
fi

if [ -n "$ARCHIVE" ]; then
  [ -f "$ARCHIVE" ] || die "找不到压缩包：$ARCHIVE"
  if [ -z "$VERSION" ]; then
    base=${ARCHIVE##*/}
    if [ "$REQUESTED_VERSION" != latest ]; then
      VERSION=$REQUESTED_VERSION
    else
      VERSION=${base#tsubasa-sharp-}
      VERSION=${VERSION%-$RID.tar.gz}
      [ "$VERSION" != "$base" ] || die "无法从 $base 推断版本；请传 --version"
      printf "%s" "$VERSION" | grep -Eq "$SEMVER_RE" || die "无法从 $base 推断有效版本；请传 --version"
    fi
  fi
else
  command -v curl >/dev/null 2>&1 || die "下载发布需要 curl"
  if [ "$REQUESTED_VERSION" = latest ]; then
    latest_url=$(curl_fetch "$LATEST_URL" -fsSIL -o /dev/null -w "%{url_effective}" || true)
    case "$latest_url" in */v?*) ;; *) die "无法从 $LATEST_URL 解析最新发布版本（得到：$latest_url）；请传 --version" ;; esac
    VERSION=${latest_url##*/}
    VERSION=${VERSION#v}
    printf "%s" "$VERSION" | grep -Eq "$SEMVER_RE" || die "最新发布重定向返回了无效版本：$latest_url；请传 --version"
  else
    VERSION=$REQUESTED_VERSION
  fi
  asset="tsubasa-sharp-$VERSION-$RID.tar.gz"
  WORK=$(mktemp -d "${TMPDIR:-/tmp}/tsubasa-server-install.XXXXXX")
  say "正在从发布 v$VERSION 下载 $asset..."
  curl_fetch "$RELEASE_BASE/v$VERSION/$asset" -fsSL --retry 3 -o "$WORK/$asset" || die "下载失败：$asset"
  curl_fetch "$RELEASE_BASE/v$VERSION/SHA256SUMS" -fsSL --retry 3 -o "$WORK/SHA256SUMS" || die "下载失败：SHA256SUMS"
  ARCHIVE=$WORK/$asset
fi

base=${ARCHIVE##*/}
if [ "$SKIP_VERIFY" -eq 1 ]; then
  say "警告：跳过 SHA-256 校验（--skip-verify）"
else
  command -v sha256sum >/dev/null 2>&1 || die "需要 sha256sum（或传 --skip-verify）"
  sums="$(dirname "$ARCHIVE")/SHA256SUMS"
  [ -f "$sums" ] || sums="$SCRIPT_DIR/SHA256SUMS"
  expected=""
  if [ -f "$sums" ]; then
    expected=$(awk -v n="$base" '
      NF >= 2 && $2 == n { count++; value = $1 }
      END { if (count != 1) exit 1; print tolower(value) }
    ' "$sums") || die "SHA256SUMS 中必须恰好有一条 $base 的记录"
  elif [ -f "$ARCHIVE.sha256" ]; then
    expected=$(awk 'NR == 1 { print $1 }' "$ARCHIVE.sha256")
    [ -n "$expected" ] || die "在 SHA256SUMS 或 $base.sha256 中找不到 $base 的 SHA-256 记录；--skip-verify 仅用于本地开发构建"
  else
    die "在 SHA256SUMS 或 $base.sha256 中找不到 $base 的 SHA-256 记录；--skip-verify 仅用于本地开发构建"
  fi
  printf "%s" "$expected" | grep -Eq '^[0-9a-f]{64}$' || die "SHA256SUMS 中 $base 的 SHA-256 无效"
  actual=$(sha256sum "$ARCHIVE" | awk '{ print $1 }')
  [ "$actual" = "$expected" ] || die "$base 的 SHA-256 不匹配"
  say "SHA-256 校验通过：$base"
fi

[ -n "$WORK" ] || WORK=$(mktemp -d "${TMPDIR:-/tmp}/tsubasa-server-install.XXXXXX")
mkdir -p "$WORK/payload"
tar -xzf "$ARCHIVE" -C "$WORK/payload"
[ -f "$WORK/payload/install.sh" ] || die "压缩包中没有 install.sh：$base"
[ -f "$WORK/payload/VERSION" ] || die "压缩包中没有 VERSION：$base"
archive_version=$(tr -d "\r\n" < "$WORK/payload/VERSION")
printf "%s" "$archive_version" | grep -Eq "$SEMVER_RE" || die "压缩包内 VERSION 不是有效的语义化版本：$base"
[ "$archive_version" = "$VERSION" ] || die "压缩包内 VERSION（$archive_version）与请求版本 $VERSION 不一致"

if [ "$(id -u)" -eq 0 ]; then SUDO=""; elif command -v sudo >/dev/null 2>&1; then SUDO=sudo; else die "需要 root 权限，但找不到 sudo"; fi

# install.sh 只写入新的 seed payload，不会接管已有 rollout ledger；此时 bootstrap 只会重启已记录的发布。
# 在改动任何文件之前拒绝，避免旧版本仍在运行时却提示新版本已安装。
if $SUDO test -e "$ROLLOUT_STATE"; then
  die "检测到已有 rollout ledger：$ROLLOUT_STATE。此安装脚本只用于首次安装启动；没有修改任何文件或服务。已安装的服务器请使用签名的 rollout 升级流程（sudo tsubasa-sharp upgrade --manifest 路径 --artifact-dir 目录），不要重复运行此安装脚本。"
fi

say "正在安装 $VERSION 的文件（install.sh 不会启动服务）... "
if [ "$SKIP_VERIFY" -eq 1 ]; then
  ( cd "$WORK/payload" && $SUDO bash ./install.sh --skip-verify )
else
  ( cd "$WORK/payload" && $SUDO bash ./install.sh )
fi

if [ "$NO_SERVICE" -eq 1 ]; then
  cat <<EOF
只安装了文件（--no-service）。后续步骤：
  1. sudo tsubasa-sharp setup server --port $PORT
  2. sudo tsubasa-sharp rollout bootstrap --version $VERSION --release-dir /usr/local/lib/tsubasa-sharp/releases/$VERSION
  3. sudo systemctl enable tsubasa-sharp.service
没有创建配置、没有启动服务，也没有修改防火墙规则。
EOF
  exit 0
fi

CONFIG=/etc/tsubasa-sharp/server.json
if [ ! -f "$CONFIG" ]; then
  say "正在创建 $CONFIG（下面打印的分享 URI 包含服务器密码，请妥善保管）"
  setup_args=(setup server --port "$PORT" --config "$CONFIG")
  [ -n "$LISTEN" ] && setup_args+=(--listen "$LISTEN")
  [ -n "$ADVERT_HOST" ] && setup_args+=(--host "$ADVERT_HOST")
  $SUDO tsubasa-sharp "${setup_args[@]}"
else
  say "保留现有配置：$CONFIG"
fi

say "正在通过 rollout bootstrap 启动并健康检查 tsubasa-sharp.service..."
$SUDO tsubasa-sharp rollout bootstrap --version "$VERSION" --release-dir "/usr/local/lib/tsubasa-sharp/releases/$VERSION"
$SUDO systemctl enable tsubasa-sharp.service
$SUDO systemctl --no-pager --lines=0 status tsubasa-sharp.service || true

cat <<EOF
已安装 Tsubasa-Sharp 服务器 $VERSION。
后续步骤：
  1. setup server 打印的服务器 URI 只发给需要连接的人。
  2. 检查服务：sudo tsubasa-sharp doctor && sudo tsubasa-sharp rollout status
  3. 查看日志：sudo journalctl -u tsubasa-sharp.service -f
  4. 如果客户端从其他主机连接，请自行在防火墙放行 UDP 端口 $PORT。
  5. 卸载文件：sudo bash /usr/local/lib/tsubasa-sharp/uninstall.sh
本脚本没有修改防火墙规则。
EOF
